using System.Globalization;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>How far the tables support the statement "the device is connected to this port".</summary>
public enum PortConfidence
{
    /// <summary>The address is seen through this port, but another device is expected in between.</summary>
    Low,

    /// <summary>A few addresses share the port.</summary>
    Medium,

    /// <summary>The only address learned on a port without a known switch behind it.</summary>
    High,

    /// <summary>The device on the port identified itself with LLDP or CDP.</summary>
    Confirmed,
}

public sealed record PortCandidate
{
    public required SwitchSnapshot Switch { get; init; }

    public int? IfIndex { get; init; }

    /// <summary>The port of the bridge table; absent when only a neighbour protocol named the device.</summary>
    public int? BridgePort { get; init; }

    public required string PortName { get; init; }

    public IReadOnlyList<int> Vlans { get; init; } = [];

    public required PortConfidence Confidence { get; init; }

    /// <summary>Distinct addresses learned on the port.</summary>
    public int AddressesOnPort { get; init; }

    /// <summary>Names of the member ports when the port is an aggregation.</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    /// <summary>The switch, router or access point behind the port.</summary>
    public Neighbor? Beyond { get; init; }

    /// <summary>The facts the result rests on, one per line.</summary>
    public IReadOnlyList<string> Evidence { get; init; } = [];

    public SwitchInterface? Interface => Switch.Interface(IfIndex);
}

public sealed record PortMapping
{
    public required MacAddress Mac { get; init; }

    /// <summary>The best first.</summary>
    public IReadOnlyList<PortCandidate> Candidates { get; init; } = [];

    /// <summary>Contradictions, gaps in the data, and why nothing was found.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>
    /// The port the device is connected to, when the data supports one answer. Ports leading to other switches never
    /// qualify.
    /// </summary>
    public PortCandidate? Best => Candidates.Count > 0 && Candidates[0].Confidence != PortConfidence.Low
        && (Candidates.Count == 1 || Candidates[0].Confidence > Candidates[1].Confidence) ? Candidates[0] : null;
}

/// <summary>
/// Finds the switch port of a device: address -> forwarding table -> bridge port -> interface -> port. Every step comes
/// from a table that was read; where a step is missing, the result says so.
/// </summary>
public static class PortMapper
{
    /// <summary>More addresses than this on one port mean that something with several devices is connected.</summary>
    public const int FewAddresses = 3;

    private const int Invalid = 2;

    public static PortMapping Find(MacAddress mac, IReadOnlyList<SwitchSnapshot> snapshots, Ipv4Address? address = null) =>
        Index(snapshots).Find(mac, address);

    /// <summary>Prepares the tables once for looking up many addresses.</summary>
    public static Lookup Index(IReadOnlyList<SwitchSnapshot> snapshots) => new(snapshots);

    public sealed class Lookup
    {
        private readonly IReadOnlyList<SwitchSnapshot> _snapshots;
        private readonly List<SwitchTables> _tables;

        internal Lookup(IReadOnlyList<SwitchSnapshot> snapshots)
        {
            _snapshots = snapshots;
            _tables = [.. snapshots.Select(s => new SwitchTables(s))];
        }

        public PortMapping Find(MacAddress mac, Ipv4Address? address = null) => PortMapper.Find(mac, address, _snapshots, _tables);
    }

    /// <summary>The tables of one switch, arranged for looking up addresses.</summary>
    internal sealed class SwitchTables
    {
        private readonly Dictionary<(int Port, int? Vlan), int> _ports = [];

        public SwitchTables(SwitchSnapshot snapshot)
        {
            Snapshot = snapshot;
            Neighbors = [.. snapshot.Neighbors()];
            foreach (var map in snapshot.BridgePorts)
            {
                _ports.TryAdd((map.Port, map.Vlan), map.IfIndex);
            }

            var learned = snapshot.ForwardingTable.Where(e => e.Status is not (Invalid or FdbEntry.Self)).ToList();
            ByAddress = learned.ToLookup(e => e.Mac);
            foreach (var entry in learned)
            {
                var ifIndex = IfIndex(entry.BridgePort, entry.Vlan);
                var (map, key) = ifIndex is { } known ? (OnInterface, known) : (OnUnmappedPort, entry.BridgePort);
                (map.TryGetValue(key, out var set) ? set : map[key] = []).Add(entry.Mac);
            }
        }

        public SwitchSnapshot Snapshot { get; }

        public List<Neighbor> Neighbors { get; }

        public ILookup<MacAddress, FdbEntry> ByAddress { get; }

        public Dictionary<int, HashSet<MacAddress>> OnInterface { get; } = [];

        public Dictionary<int, HashSet<MacAddress>> OnUnmappedPort { get; } = [];

        public int? IfIndex(int port, int? vlan) =>
            _ports.TryGetValue((port, vlan), out var found) || _ports.TryGetValue((port, null), out found) ? found : null;
    }

    private static PortMapping Find(MacAddress mac, Ipv4Address? address, IReadOnlyList<SwitchSnapshot> snapshots, List<SwitchTables> tables)
    {
        var candidates = new List<PortCandidate>();
        var notes = new List<string>();
        var ip = address?.ToString();

        foreach (var table in tables)
        {
            var snapshot = table.Snapshot;
            if (snapshot.BridgeAddress == mac || snapshot.Interfaces.Any(i => i.Mac == mac))
            {
                notes.Add(L.F("The address belongs to {0} itself.", snapshot.DisplayName));
                continue;
            }

            candidates.AddRange(Candidates(mac, ip, table, snapshots, notes));
        }

        candidates = [.. candidates.OrderByDescending(c => c.Confidence)
            .ThenBy(c => c.AddressesOnPort)
            .ThenByDescending(c => c.Switch.CollectedAt)
            .ThenBy(c => c.Switch.DisplayName, StringComparer.OrdinalIgnoreCase)];

        var edges = candidates.Where(c => c.Confidence >= PortConfidence.Medium).ToList();
        if (edges.Count > 1)
        {
            notes.Add(L.T("The address appears on several ports that do not lead to a known switch. The device may have moved, one table may be older than another, or a switch in between was not read."));
        }

        if (candidates.Count > 0 && edges.Count == 0)
        {
            notes.Add(L.T("The address was found only on ports that lead further. Read the tables of the switch behind the port to find the device itself."));
        }

        if (candidates.Count == 0)
        {
            Explain(snapshots, notes);
        }

        return new PortMapping { Mac = mac, Candidates = candidates, Notes = [.. notes.Distinct()] };
    }

    private static IEnumerable<PortCandidate> Candidates(MacAddress mac, string? ip, SwitchTables table,
        IReadOnlyList<SwitchSnapshot> all, List<string> notes)
    {
        var snapshot = table.Snapshot;
        var neighbors = table.Neighbors;
        var own = neighbors.Where(n => n.ChassisMac == mac || n.PortMac == mac || (ip is not null && n.Addresses.Contains(ip))).ToList();
        var entries = table.ByAddress[mac].ToList();
        var listed = new HashSet<int>();

        foreach (var group in entries.GroupBy(e => (IfIndex: table.IfIndex(e.BridgePort, e.Vlan), Port: e.BridgePort)))
        {
            var (ifIndex, port) = group.Key;
            if (port == 0)
            {
                notes.Add(L.F("{0} knows the address but does not say on which port.", snapshot.DisplayName));
                continue;
            }

            if (ifIndex is { } found && !listed.Add(found))
            {
                continue;
            }

            // The same interface may appear under several bridge port numbers, one per VLAN.
            var sameInterface = ifIndex is null ? group.ToList() : entries.Where(e => table.IfIndex(e.BridgePort, e.Vlan) == ifIndex).ToList();
            yield return Candidate(mac, table, all, own, ifIndex, port, sameInterface);
        }

        // A neighbour protocol can name a device whose address has already left the forwarding table.
        foreach (var neighbor in own)
        {
            if (neighbor.LocalIfIndex is { } local && listed.Add(local))
            {
                yield return Candidate(mac, table, all, own, local, null, []);
            }
        }
    }

    private static PortCandidate Candidate(MacAddress mac, SwitchTables tables, IReadOnlyList<SwitchSnapshot> all,
        List<Neighbor> own, int? ifIndex, int? bridgePort, List<FdbEntry> entries)
    {
        var snapshot = tables.Snapshot;
        var neighbors = tables.Neighbors;
        var evidence = new List<string>();
        var port = snapshot.Interface(ifIndex);
        var name = port?.Label ?? (ifIndex is { } index ? $"ifIndex {index}" : L.F("bridge port {0}", bridgePort));
        var vlans = entries.Where(e => e.Vlan is not null).Select(e => e.Vlan!.Value).Distinct().Order().ToList();

        foreach (var entry in entries.DistinctBy(e => (e.Source, e.Vlan, e.FdbId, e.BridgePort)))
        {
            var table = entry.Source == FdbSource.QBridgeMib ? "Q-BRIDGE-MIB" : "BRIDGE-MIB";
            evidence.Add(entry.Vlan is { } vlan ? L.F("The address is learned on bridge port {0} in VLAN {1} ({2}).", entry.BridgePort, vlan, table)
                : entry.FdbId is { } database ? L.F("The address is learned on bridge port {0} in filtering database {1} ({2}); the VLAN is not stated.", entry.BridgePort, database, table)
                : L.F("The address is learned on bridge port {0} ({1}).", entry.BridgePort, table));
        }

        if (bridgePort is not null)
        {
            evidence.Add(ifIndex is null
                ? L.F("The device does not say which interface bridge port {0} is.", bridgePort)
                : L.F("Bridge port {0} is interface {1} (BRIDGE-MIB).", bridgePort, name));
        }

        // The port, the members of the aggregation, and the aggregation a member port belongs to.
        var related = new HashSet<int>();
        var members = new List<string>();
        if (ifIndex is { } mine)
        {
            related.Add(mine);
            foreach (var member in snapshot.Interfaces.Where(i => i.LagIndex == mine))
            {
                related.Add(member.Index);
                members.Add(member.Label);
            }

            if (port?.LagIndex is { } lag)
            {
                related.Add(lag);
            }
        }

        if (members.Count > 0)
        {
            evidence.Add(L.F("The port is an aggregation of {0}.", string.Join(", ", members)));
        }

        var count = entries.Count == 0 && bridgePort is null ? 0
            : ifIndex is null ? tables.OnUnmappedPort.GetValueOrDefault(bridgePort!.Value)?.Count ?? 0
            : related.SelectMany(i => tables.OnInterface.GetValueOrDefault(i) ?? []).Distinct().Count();
        if (count > 0)
        {
            evidence.Add(L.F("Addresses learned on this port: {0}.", count));
        }

        var here = neighbors.Where(n => n.LocalIfIndex is { } local && related.Contains(local)).ToList();
        var itself = here.FirstOrDefault(own.Contains);
        var beyond = here.Where(n => !own.Contains(n))
            .FirstOrDefault(n => n.IsNetworkDevice || n.IsAccessPoint || n.FindDevice(all) is not null);
        foreach (var neighbor in here)
        {
            var protocol = neighbor.Protocol == DiscoveryProtocol.Lldp ? "LLDP" : "CDP";
            evidence.Add(own.Contains(neighbor)
                ? L.F("{0} on this port identifies the device itself: {1}.", protocol, neighbor.DisplayName)
                : L.F("{0} neighbour on this port: {1}.", protocol, neighbor.DisplayName));
            if (neighbor.LocalSource == LocalPortSource.Inferred)
            {
                evidence.Add(L.F("The port of this {0} entry is inferred from its number.", protocol));
            }

            if (neighbor.IsPhone && !own.Contains(neighbor))
            {
                evidence.Add(L.T("A telephone is connected to the port; other devices may be connected through it."));
            }
        }

        PortConfidence confidence;
        if (itself is not null)
        {
            confidence = itself.LocalSource == LocalPortSource.Inferred ? PortConfidence.High : PortConfidence.Confirmed;
        }
        else if (ifIndex is null)
        {
            confidence = PortConfidence.Low;
        }
        else if (beyond is not null)
        {
            confidence = PortConfidence.Low;
            evidence.Add(L.F("The port leads to {0}: the device is expected behind it.", beyond.DisplayName));
        }
        else if (count > FewAddresses)
        {
            confidence = PortConfidence.Low;
            evidence.Add(L.T("Many addresses on one port: probably an uplink, a switch without LLDP, an access point or a virtualization host."));
        }
        else if (members.Count > 0)
        {
            confidence = PortConfidence.Medium;
        }
        else
        {
            confidence = count == 1 ? PortConfidence.High : PortConfidence.Medium;
        }

        // A table that was cut off may hide further addresses on the port.
        var forwarding = snapshot.Section(CollectionSection.ForwardingTable);
        if (confidence == PortConfidence.High && itself is null && forwarding.State != SectionState.Collected)
        {
            confidence = PortConfidence.Medium;
            evidence.Add(L.T("The forwarding table was read only partly, so the port may have more addresses."));
        }

        if (confidence == PortConfidence.High && itself is null && !snapshot.Section(CollectionSection.Lldp).HasData && !snapshot.Section(CollectionSection.Cdp).HasData)
        {
            evidence.Add(L.T("No neighbour information was read from this switch: a switch behind the port cannot be ruled out."));
        }

        evidence.Add(L.F("Tables read: {0}.", snapshot.CollectedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
        return new PortCandidate
        {
            Switch = snapshot,
            IfIndex = ifIndex,
            BridgePort = bridgePort,
            PortName = name,
            Vlans = vlans,
            Confidence = confidence,
            AddressesOnPort = count,
            Members = members,
            Beyond = beyond,
            Evidence = evidence,
        };
    }

    private static void Explain(IReadOnlyList<SwitchSnapshot> snapshots, List<string> notes)
    {
        if (snapshots.Count == 0)
        {
            notes.Add(L.T("No switch tables have been read yet."));
            return;
        }

        foreach (var snapshot in snapshots)
        {
            var table = snapshot.Section(CollectionSection.ForwardingTable);
            switch (table.State)
            {
                case SectionState.Empty:
                    notes.Add(L.F("{0} returned no forwarding table: not supported, not permitted for this credential, or readable only per VLAN.", snapshot.DisplayName));
                    break;
                case SectionState.Failed or SectionState.NotCollected:
                    notes.Add(L.F("The forwarding table of {0} was not read.", snapshot.DisplayName));
                    break;
                case SectionState.Partial:
                    notes.Add(L.F("The forwarding table of {0} was read only partly.", snapshot.DisplayName));
                    break;
            }
        }

        notes.Add(L.T("Switches forget silent devices after a few minutes. Contact the device (for example with ping) and read the tables again."));
        notes.Add(L.T("The device may be connected to a switch whose tables were not read, or be in another network segment."));
    }
}
