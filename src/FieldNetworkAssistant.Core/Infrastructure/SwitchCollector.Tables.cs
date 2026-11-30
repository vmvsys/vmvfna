using System.Globalization;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>The tables: IF-MIB, IEEE8023-LAG-MIB, BRIDGE-MIB, Q-BRIDGE-MIB and CISCO-VTP-MIB.</summary>
public sealed partial class SwitchCollector
{
    private const string IfEntry = "1.3.6.1.2.1.2.2.1.";
    private const string IfXEntry = "1.3.6.1.2.1.31.1.1.1.";
    private const string IfStackStatus = "1.3.6.1.2.1.31.1.2.1.3";
    private const string LagAttached = "1.2.840.10006.300.43.1.2.1.1.13";
    private const string BasePortIfIndex = "1.3.6.1.2.1.17.1.4.1.2";
    private const string FdbPort = "1.3.6.1.2.1.17.4.3.1.2";
    private const string FdbStatus = "1.3.6.1.2.1.17.4.3.1.3";
    private const string QFdbPort = "1.3.6.1.2.1.17.7.1.2.2.1.2";
    private const string QFdbStatus = "1.3.6.1.2.1.17.7.1.2.2.1.3";
    private const string VlanFdbId = "1.3.6.1.2.1.17.7.1.4.2.1.3";
    private const string VlanStaticName = "1.3.6.1.2.1.17.7.1.4.3.1.1";
    private const string Pvid = "1.3.6.1.2.1.17.7.1.4.5.1.1";
    private const string VtpVlanState = "1.3.6.1.4.1.9.9.46.1.3.1.1.2";

    private const int LagInterfaceType = 161;

    private static async Task<IReadOnlyList<SwitchInterface>> ReadInterfacesAsync(TableReader reader, CancellationToken ct)
    {
        Task<Dictionary<int, SnmpVarBind>> Column(string oid) => reader.ByNumberAsync(oid, ct);

        var descriptions = await Column(IfEntry + "2").ConfigureAwait(false);
        var types = await Column(IfEntry + "3").ConfigureAwait(false);
        var mtu = await Column(IfEntry + "4").ConfigureAwait(false);
        var speed = await Column(IfEntry + "5").ConfigureAwait(false);
        var macs = await Column(IfEntry + "6").ConfigureAwait(false);
        var admin = await Column(IfEntry + "7").ConfigureAwait(false);
        var oper = await Column(IfEntry + "8").ConfigureAwait(false);
        var inOctets = await Column(IfEntry + "10").ConfigureAwait(false);
        var inDiscards = await Column(IfEntry + "13").ConfigureAwait(false);
        var inErrors = await Column(IfEntry + "14").ConfigureAwait(false);
        var outOctets = await Column(IfEntry + "16").ConfigureAwait(false);
        var outDiscards = await Column(IfEntry + "19").ConfigureAwait(false);
        var outErrors = await Column(IfEntry + "20").ConfigureAwait(false);
        var names = await Column(IfXEntry + "1").ConfigureAwait(false);
        var largeIn = await Column(IfXEntry + "6").ConfigureAwait(false);
        var largeOut = await Column(IfXEntry + "10").ConfigureAwait(false);
        var highSpeed = await Column(IfXEntry + "15").ConfigureAwait(false);
        var aliases = await Column(IfXEntry + "18").ConfigureAwait(false);

        var result = new List<SwitchInterface>();
        foreach (var index in descriptions.Keys.Union(names.Keys).Order())
        {
            var low = Number(speed, index);
            var high = Number(highSpeed, index);
            var large = Counter(largeIn, index) is not null && Counter(largeOut, index) is not null;
            result.Add(new SwitchInterface
            {
                Index = index,
                Name = Text(names, index),
                Description = Text(descriptions, index),
                Alias = Text(aliases, index),
                Type = (int?)Number(types, index),
                Mtu = (int?)Number(mtu, index),

                // ifSpeed ends at about 4.29 Gbit/s; above that only ifHighSpeed (in Mbit/s) is right.
                SpeedBitsPerSecond = high > 0 && (low is null || low >= uint.MaxValue) ? high * 1_000_000 : low,
                Mac = macs.TryGetValue(index, out var mac) ? Mac(mac.Content) : null,
                AdminUp = Number(admin, index) is { } a ? a == 1 : null,
                OperStatus = (int?)Number(oper, index),
                InOctets = large ? Counter(largeIn, index) : Counter(inOctets, index),
                OutOctets = large ? Counter(largeOut, index) : Counter(outOctets, index),
                LargeCounters = large,
                InErrors = Counter(inErrors, index),
                OutErrors = Counter(outErrors, index),
                InDiscards = Counter(inDiscards, index),
                OutDiscards = Counter(outDiscards, index),
            });
        }

        return result;
    }

    private static async Task<IReadOnlyList<SwitchInterface>> ReadAggregationAsync(TableReader reader, IReadOnlyList<SwitchInterface> interfaces, CancellationToken ct)
    {
        var members = new Dictionary<int, int>();

        // ifStackTable: which interface runs on top of which. Only layers under a LAG interface are memberships.
        var types = interfaces.ToDictionary(i => i.Index, i => i.Type);
        foreach (var (index, value) in await reader.ColumnAsync(IfStackStatus, ct).ConfigureAwait(false))
        {
            if (index.Length == 2 && value.Number == 1 && index[0] > 0 && index[1] > 0
                && types.GetValueOrDefault((int)index[0]) == LagInterfaceType)
            {
                members[(int)index[1]] = (int)index[0];
            }
        }

        // The IEEE table states the membership directly and wins.
        foreach (var (port, value) in await reader.ByNumberAsync(LagAttached, ct).ConfigureAwait(false))
        {
            if (value.Number is > 0 and <= int.MaxValue and var aggregator && aggregator != port)
            {
                members[port] = (int)aggregator;
            }
        }

        return [.. interfaces.Select(i => members.TryGetValue(i.Index, out var lag) ? i with { LagIndex = lag } : i)];
    }

    private static async Task<List<BridgePortMap>> ReadBridgePortsAsync(TableReader reader, int? vlan, CancellationToken ct) =>
        [.. (await reader.ByNumberAsync(BasePortIfIndex, ct).ConfigureAwait(false))
            .Where(p => p.Value.Number is > 0 and <= int.MaxValue)
            .Select(p => new BridgePortMap(p.Key, (int)p.Value.Number!.Value, vlan))];

    private static async Task<(IReadOnlyList<VlanInfo>, IReadOnlyList<PortVlan>)> ReadVlansAsync(TableReader reader, CancellationToken ct)
    {
        var vlans = new SortedDictionary<int, VlanInfo>();
        VlanInfo Vlan(int id) => vlans.TryGetValue(id, out var known) ? known : vlans[id] = new VlanInfo(id);

        // dot1qVlanCurrentTable is indexed by a time mark and the VLAN.
        foreach (var (index, value) in await reader.ColumnAsync(VlanFdbId, ct).ConfigureAwait(false))
        {
            if (index.Length == 2 && IsVlan(index[1]) && value.Number is >= 0 and <= int.MaxValue)
            {
                var id = (int)index[1];
                vlans[id] = Vlan(id) with { FdbId = (int)value.Number.Value };
            }
        }

        foreach (var (id, value) in await reader.ByNumberAsync(VlanStaticName, ct).ConfigureAwait(false))
        {
            if (IsVlan((uint)id))
            {
                vlans[id] = Vlan(id) with { Name = value.Text };
            }
        }

        // Cisco: vtpVlanState is indexed by the management domain and the VLAN.
        foreach (var (index, value) in await reader.ColumnAsync(VtpVlanState, ct).ConfigureAwait(false))
        {
            // 1002-1005 are reserved for old media and carry no addresses.
            if (index.Length == 2 && value.Number == 1 && IsVlan(index[1]) && index[1] is < 1002 or > 1005)
            {
                Vlan((int)index[1]);
            }
        }

        var portVlans = (await reader.ByNumberAsync(Pvid, ct).ConfigureAwait(false))
            .Where(p => p.Value.Number is >= 1 and <= 4094)
            .Select(p => new PortVlan(p.Key, (int)p.Value.Number!.Value))
            .ToList();
        return (vlans.Values.ToList(), portVlans);

        static bool IsVlan(uint id) => id is >= 1 and <= 4094;
    }

    private static async Task<List<FdbEntry>> ReadForwardingAsync(TableReader reader, IReadOnlyList<VlanInfo> vlans, CancellationToken ct)
    {
        // A filtering database stands for a VLAN only when exactly one VLAN uses it.
        var vlanOfDatabase = vlans.Where(v => v.FdbId is not null)
            .GroupBy(v => v.FdbId!.Value)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Id);

        var entries = new List<FdbEntry>();
        var ports = await reader.ColumnAsync(QFdbPort, ct).ConfigureAwait(false);
        if (ports.Count > 0)
        {
            var status = (await reader.ColumnAsync(QFdbStatus, ct).ConfigureAwait(false))
                .ToDictionary(r => string.Join('.', r.Index), r => r.Value.Number);
            foreach (var (index, value) in ports)
            {
                if (index.Length == 7 && MacFromIndex(index.AsSpan(1)) is { } mac && value.Number is >= 0 and <= int.MaxValue)
                {
                    var database = (int)Math.Min(index[0], int.MaxValue);
                    entries.Add(new FdbEntry(mac, (int)value.Number.Value, (int)(status.GetValueOrDefault(string.Join('.', index)) ?? FdbEntry.Learned),
                        FdbSource.QBridgeMib, vlanOfDatabase.TryGetValue(database, out var vlan) ? vlan : null, database));
                }
            }
        }

        return Merge(entries, await ReadBridgeTableAsync(reader, null, null, FdbSource.BridgeMib, ct).ConfigureAwait(false));
    }

    private static async Task<List<FdbEntry>> ReadBridgeTableAsync(TableReader reader, SnmpSession? session, int? vlan, FdbSource source, CancellationToken ct)
    {
        Task<List<(uint[] Index, SnmpVarBind Value)>> Column(string oid) =>
            session is null ? reader.ColumnAsync(oid, ct) : reader.ColumnAsync(session, oid, ct);

        var ports = await Column(FdbPort).ConfigureAwait(false);
        if (ports.Count == 0)
        {
            return [];
        }

        var status = (await Column(FdbStatus).ConfigureAwait(false)).ToDictionary(r => string.Join('.', r.Index), r => r.Value.Number);
        var entries = new List<FdbEntry>();
        foreach (var (index, value) in ports)
        {
            if (index.Length == 6 && MacFromIndex(index) is { } mac && value.Number is >= 0 and <= int.MaxValue)
            {
                entries.Add(new FdbEntry(mac, (int)value.Number.Value, (int)(status.GetValueOrDefault(string.Join('.', index)) ?? FdbEntry.Learned), source, vlan));
            }
        }

        return entries;
    }

    private async Task<(List<FdbEntry>, List<BridgePortMap>)> ReadPerVlanAsync(TableReader reader, SnmpRequestOptions options, SnmpCredential credential,
        CollectionOptions collection, IReadOnlyList<VlanInfo> vlans, IProgress<CollectionProgress>? progress, CancellationToken ct)
    {
        var entries = new List<FdbEntry>();
        var maps = new List<BridgePortMap>();
        if (vlans.Count == 0)
        {
            reader.Problem("no VLAN list: the per-VLAN tables were not read", truncated: true);
            return (entries, maps);
        }

        if (vlans.Count > collection.MaxVlanInstances)
        {
            reader.Problem(string.Create(CultureInfo.InvariantCulture, $"only the first {collection.MaxVlanInstances} VLANs were read"), truncated: true);
        }

        foreach (var vlan in vlans.Take(collection.MaxVlanInstances))
        {
            ct.ThrowIfCancellationRequested();
            if (reader.DeviceSilent)
            {
                break;
            }

            var id = vlan.Id.ToString(CultureInfo.InvariantCulture);
            var scoped = credential.Version == SnmpVersion.V3
                ? credential.With(contextName: "vlan-" + id)
                : credential.With(community: credential.Community + "@" + id);
            if (scoped.Problem() is not null)
            {
                reader.Problem("the community is too long for per-VLAN reading", truncated: true);
                break;
            }

            progress?.Report(new(CollectionSection.ForwardingTable, entries.Count, vlan.Id));
            try
            {
                using var session = await client.OpenAsync(options, scoped, ct).ConfigureAwait(false);
                var found = await ReadBridgeTableAsync(reader, session, vlan.Id, FdbSource.BridgeMibPerVlan, ct).ConfigureAwait(false);
                if (found.Count == 0)
                {
                    continue;
                }

                entries.AddRange(found);
                foreach (var (port, value) in await reader.ColumnAsync(session, BasePortIfIndex, ct).ConfigureAwait(false))
                {
                    if (port.Length == 1 && value.Number is > 0 and <= int.MaxValue)
                    {
                        maps.Add(new BridgePortMap((int)port[0], (int)value.Number.Value, vlan.Id));
                    }
                }
            }
            catch (SocketException ex)
            {
                reader.Problem(ex.SocketErrorCode.ToString(), truncated: false);
                break;
            }
        }

        return (entries, maps);
    }

    /// <summary>
    /// Joins two tables. An entry without a VLAN is left out when the same address on the same port is already known
    /// with one.
    /// </summary>
    internal static List<FdbEntry> Merge(IReadOnlyList<FdbEntry> first, IReadOnlyList<FdbEntry> second)
    {
        var all = first.Concat(second).Distinct().ToList();
        var withVlan = all.Where(e => e.Vlan is not null || e.FdbId is not null).Select(e => (e.Mac, e.BridgePort)).ToHashSet();
        return [.. all.Where(e => e.Vlan is not null || e.FdbId is not null || !withVlan.Contains((e.Mac, e.BridgePort)))
            .DistinctBy(e => (e.Mac, e.BridgePort, e.Vlan, e.FdbId))];
    }

    private static MacAddress? MacFromIndex(ReadOnlySpan<uint> index)
    {
        ulong value = 0;
        foreach (var part in index)
        {
            if (part > 255)
            {
                return null;
            }

            value = (value << 8) | part;
        }

        return index.Length == 6 ? new MacAddress(value) : null;
    }

    private static MacAddress? Mac(byte[] content)
    {
        if (content.Length != 6)
        {
            return null;
        }

        var mac = MacAddress.FromBytes(content);
        return mac.IsZero ? null : mac;
    }

    private static long? Number(Dictionary<int, SnmpVarBind> column, int index) => column.TryGetValue(index, out var value) ? value.Number : null;

    private static string? Text(Dictionary<int, SnmpVarBind> column, int index) => column.TryGetValue(index, out var value) ? value.Text : null;

    private static ulong? Counter(Dictionary<int, SnmpVarBind> column, int index) => column.TryGetValue(index, out var value) ? Counter(value) : null;

    private static ulong? Counter(SnmpVarBind value) =>
        value.Tag is BerTag.Counter32 or BerTag.Counter64 or BerTag.Gauge32 && value.Content.Length is > 0 and <= 9
        && (value.Content.Length < 9 || value.Content[0] == 0)
            ? BerReader.ToUnsigned(value.Content)
            : null;
}
