using System.Globalization;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Topology;

/// <summary>This computer, as Windows describes it.</summary>
public sealed record LocalComputer(string Name)
{
    public string? Address { get; init; }

    public MacAddress? Mac { get; init; }

    public string? Gateway { get; init; }

    /// <summary>The access point this computer is associated with.</summary>
    public MacAddress? AccessPoint { get; init; }

    public string? Network { get; init; }
}

public sealed record TopologyInput
{
    public IReadOnlyList<SwitchSnapshot> Switches { get; init; } = [];

    public IReadOnlyList<DeviceRecord> Devices { get; init; } = [];

    public LocalComputer? Computer { get; init; }

    public Func<MacAddress, string?>? Vendor { get; init; }

    /// <summary>Also show addresses from forwarding tables that nothing else is known about.</summary>
    public bool UnknownAddresses { get; init; } = true;
}

/// <summary>
/// Puts the collected data together into a graph. Each relationship keeps its sources and the weakest assumption it
/// rests on; a link is not drawn when nothing supports it.
/// </summary>
public static partial class TopologyBuilder
{
    private sealed class Node
    {
        public required string Id { get; init; }

        public string? Description { get; set; }

        public string? SystemName { get; set; }

        public string? HostName { get; set; }

        public string? Address { get; set; }

        public MacAddress? Mac { get; set; }

        public NodeKind Kind { get; set; }

        public string? Vendor { get; set; }

        public string? Model { get; set; }

        public SwitchSnapshot? Snapshot { get; set; }

        public Guid? DeviceId { get; set; }

        public bool IsGateway { get; set; }

        public TopologyNode Result() => new()
        {
            Id = Id,
            Label = Description ?? SystemName ?? HostName ?? Address ?? Mac?.ToString() ?? Id,
            Kind = Kind,
            Address = Address,
            Mac = Mac,
            Vendor = Vendor,
            Model = Model,
            SnapshotAddress = Snapshot?.Address,
            DeviceId = DeviceId,
            IsGateway = IsGateway,
        };
    }

    private sealed class Link
    {
        public required Node From { get; init; }

        public required Node To { get; init; }

        public LinkClass Class { get; set; }

        public string? FromPort { get; set; }

        public string? ToPort { get; set; }

        /// <summary>Normalised port names, for comparing the two ends' descriptions of one cable.</summary>
        public HashSet<string> FromNames { get; } = [];

        public HashSet<string> ToNames { get; } = [];

        public HashSet<string> Reporters { get; } = [];

        public List<string> Sources { get; } = [];

        public SortedSet<int> Vlans { get; } = [];
    }

    private sealed class Registry
    {
        private readonly Dictionary<MacAddress, Node> _byMac = [];
        private readonly Dictionary<string, Node> _byAddress = new(StringComparer.Ordinal);

        public List<Node> Nodes { get; } = [];

        public Node? Find(MacAddress? mac, IEnumerable<string>? addresses = null)
        {
            if (mac is { } m && _byMac.TryGetValue(m, out var byMac))
            {
                return byMac;
            }

            foreach (var address in addresses ?? [])
            {
                if (_byAddress.TryGetValue(address, out var node))
                {
                    return node;
                }
            }

            return null;
        }

        public Node Add(MacAddress? mac, string? address)
        {
            var node = new Node { Id = "n" + (Nodes.Count + 1).ToString(CultureInfo.InvariantCulture) };
            Nodes.Add(node);
            Know(node, mac, address);
            return node;
        }

        /// <summary>Further addresses of a node; those that already belong to another one are left alone.</summary>
        public void Know(Node node, MacAddress? mac, string? address = null)
        {
            if (mac is { IsZero: false, IsMulticast: false } m && _byMac.TryAdd(m, node))
            {
                node.Mac ??= m;
            }

            if (!string.IsNullOrEmpty(address) && address != "0.0.0.0" && _byAddress.TryAdd(address, node))
            {
                node.Address ??= address;
            }
        }
    }

    public static TopologyGraph Build(TopologyInput input)
    {
        var registry = new Registry();
        var links = new List<Link>();
        var switches = input.Switches.OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Address, StringComparer.Ordinal).ToList();

        var nodeOf = AddSwitches(registry, switches);
        AddNeighbors(registry, links, switches, nodeOf);
        AddForwarding(input, registry, links, switches, nodeOf);
        AddBehindPorts(links, switches, nodeOf);
        AddInventory(input, registry);
        AddComputer(input, registry, links);

        foreach (var node in registry.Nodes.Where(n => n.Vendor is null && n.Mac is { IsLocallyAdministered: false }))
        {
            node.Vendor = input.Vendor?.Invoke(node.Mac!.Value);
        }

        return new TopologyGraph(
            [.. registry.Nodes.Select(n => n.Result())],
            [.. links.Select(l => new TopologyEdge
            {
                From = l.From.Id,
                To = l.To.Id,
                Class = l.Class,
                FromPort = l.FromPort,
                ToPort = l.ToPort,
                Sources = l.Sources,
                Vlans = [.. l.Vlans],
            })],
            switches.Count > 0 ? switches.Min(s => s.CollectedAt) : null);
    }

    private static Dictionary<SwitchSnapshot, Node> AddSwitches(Registry registry, List<SwitchSnapshot> switches)
    {
        var nodes = new Dictionary<SwitchSnapshot, Node>(ReferenceEqualityComparer.Instance);
        foreach (var snapshot in switches)
        {
            // The same device read through two of its addresses is one node.
            var mac = snapshot.BridgeAddress ?? (MacAddress.TryParse(snapshot.LldpChassisId, out var chassis) ? chassis : null);
            var node = registry.Find(mac, [snapshot.Address]) ?? registry.Add(mac, snapshot.Address);
            registry.Know(node, mac, snapshot.Address);
            if (node.Snapshot is null || node.Snapshot.CollectedAt < snapshot.CollectedAt)
            {
                node.Snapshot = snapshot;
                node.SystemName = snapshot.System.Name;
                node.Model = snapshot.Entities.FirstOrDefault(e => e.Class == 3 && e.Model is not null)?.Model;
                node.Kind = snapshot.BridgePorts.Count == 0 && snapshot.ForwardingTable.Count == 0 && ((snapshot.System.Services ?? 0) & 4) != 0
                    ? NodeKind.Router : NodeKind.Switch;
            }

            nodes[snapshot] = node;
        }

        // Interface addresses identify a switch in other tables; shared ones belong to the first.
        foreach (var snapshot in switches)
        {
            foreach (var mac in snapshot.Interfaces.Where(i => i.Mac is not null).Select(i => i.Mac!.Value).Distinct())
            {
                registry.Know(nodes[snapshot], mac);
            }
        }

        return nodes;
    }

    private static void AddNeighbors(Registry registry, List<Link> links, List<SwitchSnapshot> switches, Dictionary<SwitchSnapshot, Node> nodeOf)
    {
        var named = new List<Node>();
        foreach (var snapshot in switches)
        {
            var from = nodeOf[snapshot];

            // LLDP entries first: they usually identify the neighbour by address, CDP then finds the same node.
            foreach (var neighbor in snapshot.Neighbors().OrderBy(n => n.Protocol))
            {
                Node to;
                if (neighbor.FindDevice(switches) is { } collected)
                {
                    to = nodeOf[collected];
                }
                else
                {
                    var found = registry.Find(neighbor.ChassisMac, neighbor.Addresses)
                        ?? (neighbor.Name is { } name ? named.FirstOrDefault(n => NeighborReading.SameName(n.SystemName, name)) : null);
                    to = found ?? registry.Add(neighbor.ChassisMac, neighbor.Addresses.FirstOrDefault());
                    if (found is null && neighbor.Name is not null)
                    {
                        named.Add(to);
                    }

                    registry.Know(to, neighbor.ChassisMac, neighbor.Addresses.FirstOrDefault());
                    registry.Know(to, neighbor.PortMac);
                    to.SystemName ??= neighbor.Name;
                    if (to.Snapshot is null && to.Kind == NodeKind.Unknown)
                    {
                        to.Kind = neighbor.IsPhone ? NodeKind.Phone
                            : neighbor.IsAccessPoint ? NodeKind.AccessPoint
                            : neighbor.Capabilities.Contains("router") && !neighbor.Capabilities.Any(c => c is "bridge" or "switch") ? NodeKind.Router
                            : neighbor.IsNetworkDevice ? NodeKind.Switch
                            : NodeKind.Unknown;
                    }
                }

                if (to == from)
                {
                    continue;
                }

                var local = snapshot.Interface(neighbor.LocalIfIndex);
                var protocol = neighbor.Protocol == DiscoveryProtocol.Lldp ? "LLDP" : "CDP";
                var localPort = local?.Label ?? (neighbor.LocalIfIndex is { } index ? $"ifIndex {index}" : null);
                AddReport(links, from, to, localPort, Names(local, localPort), neighbor.PortId, Names(null, neighbor.PortId),
                    L.F("{0} from {1}", protocol, snapshot.DisplayName), snapshot.Address,
                    neighbor.LocalSource == LocalPortSource.Inferred);
            }
        }
    }

    /// <summary>Adds what one device says about a link, joining it with what is already known about the same cable.</summary>
    private static void AddReport(List<Link> links, Node from, Node to, string? fromPort, HashSet<string> fromNames, string? toPort,
        HashSet<string> toNames, string source, string reporter, bool inferredPort)
    {
        foreach (var link in links.Where(l => (l.From == from && l.To == to) || (l.From == to && l.To == from)))
        {
            var forward = link.From == from;
            var (here, there) = forward ? (link.FromNames, link.ToNames) : (link.ToNames, link.FromNames);

            // The same cable: no port name contradicts the other report.
            var hereFits = here.Count == 0 || fromNames.Count == 0 || here.Overlaps(fromNames);
            var thereFits = there.Count == 0 || toNames.Count == 0 || there.Overlaps(toNames);
            var anyAgrees = here.Overlaps(fromNames) || there.Overlaps(toNames);

            // With a single link between the two, a report from the other side confirms it even if the names differ.
            var onlyLink = links.Count(l => (l.From == from && l.To == to) || (l.From == to && l.To == from)) == 1;
            var otherSide = !link.Reporters.Contains(reporter);
            if (!((hereFits && thereFits && (anyAgrees || onlyLink)) || (onlyLink && otherSide && (hereFits || thereFits))))
            {
                continue;
            }

            here.UnionWith(fromNames);
            there.UnionWith(toNames);
            if (forward)
            {
                link.FromPort ??= fromPort;
                link.ToPort ??= toPort;
            }
            else
            {
                link.ToPort = fromPort ?? link.ToPort;
                link.FromPort ??= toPort;
            }

            if (!link.Sources.Contains(source))
            {
                link.Sources.Add(source);
            }

            link.Reporters.Add(reporter);
            if (link.Reporters.Count > 1)
            {
                link.Class = LinkClass.Confirmed;
            }

            return;
        }

        var added = new Link { From = from, To = to, Class = inferredPort ? LinkClass.Inferred : LinkClass.Neighbor, FromPort = fromPort, ToPort = toPort };
        added.FromNames.UnionWith(fromNames);
        added.ToNames.UnionWith(toNames);
        added.Sources.Add(source);
        added.Reporters.Add(reporter);
        links.Add(added);
    }

    /// <summary>Devices that a forwarding table shows alone, or nearly alone, on a port.</summary>
    private static void AddForwarding(TopologyInput input, Registry registry, List<Link> links, List<SwitchSnapshot> switches, Dictionary<SwitchSnapshot, Node> nodeOf)
    {
        // Only addresses seen on a port with few addresses can be placed; the rest are passing through.
        var candidates = new HashSet<MacAddress>();
        foreach (var snapshot in switches)
        {
            var learned = snapshot.ForwardingTable.Where(e => e.Status is not (2 or FdbEntry.Self) && e.BridgePort != 0 && !e.Mac.IsMulticast);
            foreach (var port in learned.GroupBy(e => snapshot.IfIndexOfBridgePort(e.BridgePort, e.Vlan)))
            {
                var addresses = port.Select(e => e.Mac).Distinct().ToList();
                if (port.Key is not null && addresses.Count <= PortMapper.FewAddresses)
                {
                    candidates.UnionWith(addresses);
                }
            }
        }

        var addressOf = input.Devices.Where(d => d.Mac is not null).GroupBy(d => d.Mac!.Value)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.LastSeen).First());
        var lookup = PortMapper.Index(switches);
        foreach (var mac in candidates.OrderBy(m => m.Value))
        {
            var node = registry.Find(mac);
            if (node is { Snapshot: not null })
            {
                continue;
            }

            var device = addressOf.GetValueOrDefault(mac);
            if (node is null && device is null && !input.UnknownAddresses)
            {
                continue;
            }

            var best = lookup.Find(mac, device?.IpAddress).Best;
            if (best is null)
            {
                continue;
            }

            node ??= registry.Find(null, device is null ? [] : [device.IpAddress.ToString()]) ?? registry.Add(mac, device?.IpAddress.ToString());
            registry.Know(node, mac, device?.IpAddress.ToString());
            var from = nodeOf[best.Switch];

            // A neighbour protocol already placed it.
            var existing = links.FirstOrDefault(l => (l.From == from && l.To == node) || (l.From == node && l.To == from));
            if (existing is not null)
            {
                existing.Vlans.UnionWith(best.Vlans);
                continue;
            }

            if (links.Any(l => l.To == node || l.From == node))
            {
                continue;
            }

            var link = new Link
            {
                From = from,
                To = node,
                Class = best.Confidence >= PortConfidence.High ? LinkClass.Snmp : LinkClass.Inferred,
                FromPort = best.PortName,
            };
            link.Sources.Add(L.F("Forwarding table of {0}", best.Switch.DisplayName));
            link.Vlans.UnionWith(best.Vlans);
            links.Add(link);
        }
    }

    /// <summary>
    /// Two collected switches without neighbour information: when one sees the other alone among the collected switches
    /// behind a port, a path through that port is inferred.
    /// </summary>
    private static void AddBehindPorts(List<Link> links, List<SwitchSnapshot> switches, Dictionary<SwitchSnapshot, Node> nodeOf)
    {
        foreach (var snapshot in switches)
        {
            var from = nodeOf[snapshot];
            var withNeighbors = snapshot.Neighbors().Where(n => n.IsNetworkDevice).Select(n => n.LocalIfIndex).ToHashSet();
            var seen = new Dictionary<int, HashSet<Node>>();
            foreach (var other in switches)
            {
                var to = nodeOf[other];
                if (to == from)
                {
                    continue;
                }

                var own = other.Interfaces.Where(i => i.Mac is not null).Select(i => i.Mac!.Value).ToHashSet();
                if (other.BridgeAddress is { } bridge)
                {
                    own.Add(bridge);
                }

                foreach (var entry in snapshot.ForwardingTable.Where(e => own.Contains(e.Mac) && e.Status is not (2 or FdbEntry.Self)))
                {
                    if (snapshot.IfIndexOfBridgePort(entry.BridgePort, entry.Vlan) is { } port)
                    {
                        (seen.TryGetValue(port, out var set) ? set : seen[port] = []).Add(to);
                    }
                }
            }

            foreach (var (port, behind) in seen.OrderBy(p => p.Key))
            {
                if (behind.Count != 1 || withNeighbors.Contains(port))
                {
                    continue;
                }

                var to = behind.First();
                if (links.Any(l => (l.From == from && l.To == to) || (l.From == to && l.To == from)))
                {
                    continue;
                }

                var link = new Link { From = from, To = to, Class = LinkClass.Inferred, FromPort = snapshot.Interface(port)?.Label ?? $"ifIndex {port}" };
                link.Sources.Add(L.F("Address of {0} in the forwarding table of {1}; switches may be in between", to.SystemName ?? to.Address, snapshot.DisplayName));
                links.Add(link);
            }
        }
    }

    private static void AddInventory(TopologyInput input, Registry registry)
    {
        foreach (var device in input.Devices.OrderByDescending(d => d.LastSeen))
        {
            var address = device.IpAddress.ToString();
            var node = registry.Find(device.Mac, [address]) ?? registry.Add(device.Mac, address);

            // Two records for one node (an address that moved): the more recent one describes it.
            if (node.DeviceId is not null)
            {
                continue;
            }

            registry.Know(node, device.Mac, address);
            node.DeviceId = device.Id;
            node.Description = string.IsNullOrWhiteSpace(device.Description) ? null : device.Description.Trim();
            node.HostName ??= device.HostName;
            node.Vendor ??= device.Vendor;
            node.Model ??= device.Onvif?.Model ?? device.Upnp?.ModelName;

            // What the user chose wins; a guess is only used when nothing else says what the device is.
            if (device.Category != DeviceCategory.Unknown)
            {
                node.Kind = TopologyGraph.KindOf(device.Category);
            }
            else if (node.Kind == NodeKind.Unknown && device.Fingerprint is { Confidence: >= 0.6 } guess)
            {
                node.Kind = guess.TypeId switch
                {
                    "camera" => NodeKind.Camera,
                    "recorder" => NodeKind.Recorder,
                    "switch" => NodeKind.Switch,
                    "router" => NodeKind.Router,
                    "accesspoint" => NodeKind.AccessPoint,
                    "server" => NodeKind.Server,
                    "workstation" => NodeKind.Computer,
                    "printer" => NodeKind.Printer,
                    _ => NodeKind.Other,
                };
            }
        }
    }

    private static void AddComputer(TopologyInput input, Registry registry, List<Link> links)
    {
        if (input.Computer is not { } computer)
        {
            return;
        }

        var node = registry.Find(computer.Mac, computer.Address is null ? [] : [computer.Address]);

        // A switch whose tables were read is not this computer, whatever addresses say.
        if (node is null or { Snapshot: not null })
        {
            node = registry.Add(computer.Mac, computer.Address);
            node.Address ??= computer.Address;
        }

        registry.Know(node, computer.Mac, computer.Address);
        node.Kind = NodeKind.ThisComputer;
        node.Description = computer.Name;

        // On Wi-Fi the switches see this computer behind the access point; the association is the better statement.
        Node? point = null;
        if (computer.AccessPoint is { } bssid)
        {
            var found = registry.Find(bssid) ?? registry.Add(bssid, null);
            if (found != node)
            {
                point = found;
                point.Kind = point.Kind == NodeKind.Unknown ? NodeKind.AccessPoint : point.Kind;
                point.SystemName ??= computer.Network;
                links.RemoveAll(l => ((l.From == node && l.To != point) || (l.To == node && l.From != point)) && l.Class is LinkClass.Snmp or LinkClass.Inferred);
                if (!links.Any(l => (l.From == point && l.To == node) || (l.From == node && l.To == point)))
                {
                    var link = new Link { From = point, To = node, Class = LinkClass.Confirmed };
                    link.Sources.Add(L.T("Wi-Fi association reported by Windows"));
                    links.Add(link);
                }
            }
        }

        if (computer.Gateway is { Length: > 0 } gateway && gateway != "0.0.0.0")
        {
            AddGateway(registry, links, node, point, gateway);
        }
    }

    /// <summary>
    /// The default gateway is on the same local network as this computer. So whatever the computer is attached to (an
    /// access point, a switch port) lies between the two: the gateway is drawn behind it, not beside it.
    /// </summary>
    private static void AddGateway(Registry registry, List<Link> links, Node computer, Node? point, string gateway)
    {
        var router = registry.Find(null, [gateway]) ?? registry.Add(null, gateway);
        if (router == computer)
        {
            return;
        }

        router.Kind = router.Kind == NodeKind.Unknown ? NodeKind.Router : router.Kind;
        router.IsGateway = true;

        // The access point may be the gateway itself, as in a router with built-in Wi-Fi.
        if (router == point || links.Any(l => (l.From == router && l.To == computer) || (l.From == computer && l.To == router)))
        {
            return;
        }

        var attached = point ?? links.Where(l => l.From == computer || l.To == computer)
            .Select(l => l.From == computer ? l.To : l.From)
            .FirstOrDefault();
        if (attached is null)
        {
            var direct = new Link { From = router, To = computer, Class = LinkClass.Unknown };
            direct.Sources.Add(L.T("Default gateway of this computer"));
            links.Add(direct);
            return;
        }

        // Cabling that is already known leads there; nothing has to be assumed.
        if (Connected(links, attached, router, computer))
        {
            return;
        }

        var path = new Link { From = router, To = attached, Class = LinkClass.Inferred };
        path.Sources.Add(point is null
            ? L.T("The default gateway of this computer is reached through this device; switches may be in between")
            : L.T("The default gateway of this computer is reached through the access point; switches may be in between, or both are one device"));
        links.Add(path);
    }

    /// <summary>Whether known links lead from one node to another without passing through <paramref name="avoid"/>.</summary>
    private static bool Connected(List<Link> links, Node from, Node to, Node avoid)
    {
        var seen = new HashSet<Node> { avoid, from };
        var next = new Queue<Node>([from]);
        while (next.TryDequeue(out var node))
        {
            if (node == to)
            {
                return true;
            }

            foreach (var link in links.Where(l => l.From == node || l.To == node))
            {
                var other = link.From == node ? link.To : link.From;
                if (seen.Add(other))
                {
                    next.Enqueue(other);
                }
            }
        }

        return false;
    }

    /// <summary>The spellings under which one port is reported.</summary>
    private static HashSet<string> Names(SwitchInterface? port, string? text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { text, port?.Name, port?.Description, port?.Alias, port?.Mac?.ToString() })
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(PortName(name));
            }
        }

        return names;
    }

    /// <summary>"TenGigabitEthernet1/0/1" and "Te1/0/1" are the same port.</summary>
    internal static string PortName(string name)
    {
        var compact = name.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var match = LongName().Match(compact);
        if (!match.Success)
        {
            return compact;
        }

        var prefix = match.Groups[1].Value switch
        {
            "fastethernet" => "fa",
            "gigabitethernet" or "gige" or "ge" => "gi",
            "tengigabitethernet" or "tengige" => "te",
            "twentyfivegige" or "twentyfivegigabitethernet" => "twe",
            "fortygigabitethernet" or "fortygige" => "fo",
            "hundredgigabitethernet" or "hundredgige" => "hu",
            "ethernet" or "eth" => "et",
            "port-channel" => "po",
            var other => other,
        };
        return prefix + match.Groups[2].Value;
    }

    [GeneratedRegex(@"^([a-z\-]+)(\d[\d/.:]*)$")]
    private static partial Regex LongName();
}
