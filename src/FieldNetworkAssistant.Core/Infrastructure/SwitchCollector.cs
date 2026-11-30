using System.Globalization;
using System.Net.Sockets;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Infrastructure;

public sealed record CollectionOptions
{
    public IReadOnlySet<CollectionSection> Sections { get; init; } = new HashSet<CollectionSection>(Enum.GetValues<CollectionSection>());

    /// <summary>
    /// Also reads the bridge table of every VLAN separately, with "community@vlan" or the context "vlan-N". Cisco
    /// IOS switches show only one VLAN otherwise.
    /// </summary>
    public bool PerVlanBridge { get; init; }

    /// <summary>Rows after which one table is cut off.</summary>
    public int MaxRows { get; init; } = 50_000;

    public int MaxVlanInstances { get; init; } = 256;
}

public sealed record CollectionProgress(CollectionSection Section, int Rows, int? Vlan = null);

/// <param name="Failure">Set when the device could not be read at all.</param>
public sealed record CollectionResult(SnmpFailure Failure, SwitchSnapshot? Snapshot, string Detail = "");

/// <summary>
/// Reads the tables that describe a switch. Every table is optional: what a device does not provide is reported as
/// such and nothing is filled in for it. Only reading requests are used.
/// </summary>
public sealed partial class SwitchCollector(SnmpClient client, TimeProvider? time = null, IAppLog? log = null)
{
    private const string BridgeAddress = "1.3.6.1.2.1.17.1.1.0";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly IAppLog _log = log ?? NullLog.Instance;

    public async Task<CollectionResult> CollectAsync(SnmpRequestOptions options, SnmpCredential credential, CollectionOptions? collection = null,
        IProgress<CollectionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        collection ??= new CollectionOptions();
        try
        {
            using var session = await client.OpenAsync(options, credential, cancellationToken).ConfigureAwait(false);
            var system = await session.GetAsync(SnmpSystemReader.Oids, cancellationToken).ConfigureAwait(false);
            if (!system.IsSuccess)
            {
                return new(system.Failure, null, system.Detail);
            }

            var snapshot = new SwitchSnapshot
            {
                Address = options.Target.ToString(),
                CollectedAt = _time.GetUtcNow(),
                System = SnmpSystemReader.Parse(system.Bindings),
            };

            var reader = new TableReader(session, collection, progress);
            snapshot = await ReadSectionsAsync(snapshot, reader, options, credential, collection, progress, cancellationToken).ConfigureAwait(false);
            _log.Info("Device tables read", ("target", options.Target), ("interfaces", snapshot.Interfaces.Count),
                ("addresses", snapshot.ForwardingTable.Count), ("neighbours", snapshot.LldpNeighbors.Count + snapshot.CdpNeighbors.Count));
            return new(SnmpFailure.None, snapshot);
        }
        catch (SocketException ex)
        {
            return new(SnmpFailure.NetworkError, null, ex.SocketErrorCode.ToString());
        }
    }

    private async Task<SwitchSnapshot> ReadSectionsAsync(SwitchSnapshot snapshot, TableReader reader, SnmpRequestOptions options,
        SnmpCredential credential, CollectionOptions collection, IProgress<CollectionProgress>? progress, CancellationToken ct)
    {
        var results = new List<SectionResult>();

        async Task Section(CollectionSection section, Func<Task> read)
        {
            // LLDP, CDP and LAG results are tied to interfaces; the order of the sections takes care of that.
            if (!collection.Sections.Contains(section))
            {
                results.Add(new(section, SectionState.NotCollected));
                return;
            }

            if (reader.DeviceSilent)
            {
                results.Add(new(section, SectionState.NotCollected, 0, "the device stopped answering"));
                return;
            }

            reader.Begin(section);
            await read().ConfigureAwait(false);
            results.Add(reader.End());
        }

        await Section(CollectionSection.Interfaces, async () =>
            snapshot = snapshot with { Interfaces = await ReadInterfacesAsync(reader, ct).ConfigureAwait(false) }).ConfigureAwait(false);

        await Section(CollectionSection.Lag, async () =>
            snapshot = snapshot with { Interfaces = await ReadAggregationAsync(reader, snapshot.Interfaces, ct).ConfigureAwait(false) }).ConfigureAwait(false);

        await Section(CollectionSection.Bridge, async () =>
        {
            var address = await reader.GetAsync([BridgeAddress], ct).ConfigureAwait(false);
            snapshot = snapshot with
            {
                BridgeAddress = address.FirstOrDefault() is { } value ? Mac(value.Content) : null,
                BridgePorts = await ReadBridgePortsAsync(reader, null, ct).ConfigureAwait(false),
            };
        }).ConfigureAwait(false);

        await Section(CollectionSection.Vlans, async () =>
        {
            var (vlans, portVlans) = await ReadVlansAsync(reader, ct).ConfigureAwait(false);
            snapshot = snapshot with { Vlans = vlans, PortVlans = portVlans };
        }).ConfigureAwait(false);

        await Section(CollectionSection.ForwardingTable, async () =>
        {
            var entries = await ReadForwardingAsync(reader, snapshot.Vlans, ct).ConfigureAwait(false);
            if (collection.PerVlanBridge)
            {
                var (more, ports) = await ReadPerVlanAsync(reader, options, credential, collection, snapshot.Vlans, progress, ct).ConfigureAwait(false);
                entries = Merge(entries, more);
                snapshot = snapshot with { BridgePorts = [.. snapshot.BridgePorts, .. ports] };
            }

            snapshot = snapshot with { ForwardingTable = entries };
        }).ConfigureAwait(false);

        await Section(CollectionSection.Lldp, async () =>
        {
            var (chassis, neighbors) = await ReadLldpAsync(reader, snapshot, ct).ConfigureAwait(false);
            snapshot = snapshot with { LldpChassisId = chassis, LldpNeighbors = neighbors };
        }).ConfigureAwait(false);

        await Section(CollectionSection.Cdp, async () =>
            snapshot = snapshot with { CdpNeighbors = await ReadCdpAsync(reader, ct).ConfigureAwait(false) }).ConfigureAwait(false);

        await Section(CollectionSection.Entity, async () =>
            snapshot = snapshot with { Entities = await ReadEntitiesAsync(reader, ct).ConfigureAwait(false) }).ConfigureAwait(false);

        await Section(CollectionSection.Poe, async () =>
        {
            var (ports, supplies) = await ReadPoeAsync(reader, ct).ConfigureAwait(false);
            snapshot = snapshot with { PoePorts = ports, PoeSupplies = supplies };
        }).ConfigureAwait(false);

        return snapshot with { Sections = results };
    }

    /// <summary>Reads columns and keeps count of what happened in the current section.</summary>
    private sealed class TableReader(SnmpSession session, CollectionOptions options, IProgress<CollectionProgress>? progress)
    {
        private readonly List<string> _problems = [];
        private CollectionSection _section;
        private int _rows;
        private bool _failed;
        private bool _truncated;
        private int _silentInARow;

        /// <summary>Two requests in a row without an answer: further sections would only wait for time-outs.</summary>
        public bool DeviceSilent => _silentInARow >= 2;

        public void Begin(CollectionSection section)
        {
            _section = section;
            _rows = 0;
            _failed = false;
            _truncated = false;
            _problems.Clear();
            progress?.Report(new(section, 0));
        }

        public SectionResult End()
        {
            var state = _failed && _rows == 0 ? SectionState.Failed
                : _failed || _truncated ? SectionState.Partial
                : _rows == 0 ? SectionState.Empty
                : SectionState.Collected;
            return new(_section, state, _rows, string.Join("; ", _problems.Distinct()));
        }

        public void Problem(string text, bool truncated)
        {
            _problems.Add(text);
            _truncated |= truncated;
            _failed |= !truncated;
        }

        /// <summary>The rows of one column, keyed by the numbers that follow its identifier.</summary>
        public Task<List<(uint[] Index, SnmpVarBind Value)>> ColumnAsync(string root, CancellationToken ct) => ColumnAsync(session, root, ct);

        public async Task<List<(uint[] Index, SnmpVarBind Value)>> ColumnAsync(SnmpSession from, string root, CancellationToken ct)
        {
            if (DeviceSilent)
            {
                _failed = true;
                return [];
            }

            var result = await from.WalkAsync(root, new SnmpWalkOptions { MaxRows = options.MaxRows }, null, ct).ConfigureAwait(false);
            Note(result.Failure);
            if (result.Failure != SnmpFailure.None)
            {
                _failed = true;
                _problems.Add(result.Detail.Length > 0 ? $"{result.Failure}: {result.Detail}" : result.Failure.ToString());
            }
            else if (result.Truncated)
            {
                _truncated = true;
                _problems.Add(result.Detail);
            }

            _rows += result.Bindings.Count;
            progress?.Report(new(_section, _rows));
            return [.. result.Bindings.Where(b => b.HasValue).Select(b => (Oid.Suffix(b.Oid, root), b))];
        }

        /// <summary>A column indexed by one number.</summary>
        public async Task<Dictionary<int, SnmpVarBind>> ByNumberAsync(string root, CancellationToken ct)
        {
            var rows = new Dictionary<int, SnmpVarBind>();
            foreach (var (index, value) in await ColumnAsync(root, ct).ConfigureAwait(false))
            {
                if (index.Length == 1 && index[0] <= int.MaxValue)
                {
                    rows[(int)index[0]] = value;
                }
            }

            return rows;
        }

        public async Task<List<SnmpVarBind>> GetAsync(IReadOnlyList<string> oids, CancellationToken ct)
        {
            var response = await session.GetAsync(oids, ct).ConfigureAwait(false);
            Note(response.Failure);

            // A missing object is not a failure of the section: SNMPv1 reports it as an error.
            if (!response.IsSuccess && response.Failure != SnmpFailure.Refused)
            {
                _failed = true;
                _problems.Add(response.Failure.ToString());
            }

            return [.. response.Bindings.Where(b => b.HasValue)];
        }

        private void Note(SnmpFailure failure) => _silentInARow = failure == SnmpFailure.NoAnswer ? _silentInARow + 1 : 0;
    }
}
