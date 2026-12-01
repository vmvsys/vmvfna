using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Topology;

/// <summary>How a relationship is known, from the strongest to the weakest.</summary>
public enum LinkClass
{
    /// <summary>Both ends report each other, or Windows reports the association of this computer.</summary>
    Confirmed,

    /// <summary>One end reports the other with LLDP or CDP.</summary>
    Neighbor,

    /// <summary>The forwarding table of a switch shows the only device on a port.</summary>
    Snmp,

    /// <summary>Concluded from tables that allow other explanations.</summary>
    Inferred,

    /// <summary>A relationship is known, the physical path is not.</summary>
    Unknown,
}

public enum NodeKind
{
    Unknown,
    ThisComputer,
    Switch,
    Router,
    AccessPoint,
    Phone,
    Camera,
    Recorder,
    Server,
    Computer,
    Printer,
    Other,
}

public sealed record TopologyNode
{
    public required string Id { get; init; }

    public required string Label { get; init; }

    public NodeKind Kind { get; init; }

    public string? Address { get; init; }

    public MacAddress? Mac { get; init; }

    public string? Vendor { get; init; }

    public string? Model { get; init; }

    /// <summary>The address of the device whose tables were read, for switches that were queried.</summary>
    public string? SnapshotAddress { get; init; }

    /// <summary>The record in the device inventory.</summary>
    public Guid? DeviceId { get; init; }

    /// <summary>The default gateway of this computer.</summary>
    public bool IsGateway { get; init; }

    public bool IsInfrastructure => Kind is NodeKind.Switch or NodeKind.Router or NodeKind.AccessPoint || SnapshotAddress is not null;

    /// <summary>Whether a text typed into the search box fits this node.</summary>
    public bool Matches(string text) =>
        new[] { Label, Address, Mac?.ToString(), Vendor, Model }.Any(v => v?.Contains(text, StringComparison.OrdinalIgnoreCase) == true)
        || (MacAddress.TryParse(text, out var mac) && mac == Mac);
}

public sealed record TopologyEdge
{
    public required string From { get; init; }

    public required string To { get; init; }

    public LinkClass Class { get; init; }

    public string? FromPort { get; init; }

    public string? ToPort { get; init; }

    /// <summary>Where the relationship comes from, for example "LLDP from sw1".</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    public IReadOnlyList<int> Vlans { get; init; } = [];

    public bool Touches(string node) => From == node || To == node;
}

public sealed record TopologyGraph(IReadOnlyList<TopologyNode> Nodes, IReadOnlyList<TopologyEdge> Edges, DateTimeOffset? OldestData = null)
{
    public static readonly TopologyGraph Empty = new([], []);

    public TopologyNode? Node(string id) => Nodes.FirstOrDefault(n => n.Id == id);

    /// <summary>The nodes and links that remain when only some link classes and kinds are shown.</summary>
    public TopologyGraph Filter(IReadOnlySet<LinkClass> classes, bool endDevices, bool unconnected)
    {
        var nodes = Nodes.Where(n => endDevices || n.IsInfrastructure || n.Kind == NodeKind.ThisComputer).ToDictionary(n => n.Id);
        var edges = Edges.Where(e => classes.Contains(e.Class) && nodes.ContainsKey(e.From) && nodes.ContainsKey(e.To)).ToList();
        var linked = edges.SelectMany(e => new[] { e.From, e.To }).ToHashSet();
        return this with
        {
            Nodes = [.. Nodes.Where(n => nodes.ContainsKey(n.Id) && (unconnected || linked.Contains(n.Id) || n.SnapshotAddress is not null))],
            Edges = edges,
        };
    }

    public static string ClassName(LinkClass value) => value switch
    {
        LinkClass.Confirmed => L.T("Confirmed physical"),
        LinkClass.Neighbor => L.T("LLDP/CDP"),
        LinkClass.Snmp => L.T("Forwarding table (SNMP)"),
        LinkClass.Inferred => L.T("Inferred"),
        _ => L.T("Physical path unknown"),
    };

    public static string KindName(NodeKind kind) => kind switch
    {
        NodeKind.ThisComputer => L.T("This computer"),
        NodeKind.Switch => L.T("Switch"),
        NodeKind.Router => L.T("Router"),
        NodeKind.AccessPoint => L.T("Access point"),
        NodeKind.Phone => L.T("Telephone"),
        NodeKind.Camera => L.T("Camera"),
        NodeKind.Recorder => L.T("Recorder"),
        NodeKind.Server => L.T("Server"),
        NodeKind.Computer => L.T("Computer"),
        NodeKind.Printer => L.T("Printer"),
        NodeKind.Other => L.T("Other"),
        _ => L.T("Unknown"),
    };

    internal static NodeKind KindOf(DeviceCategory category) => category switch
    {
        DeviceCategory.Camera => NodeKind.Camera,
        DeviceCategory.Recorder => NodeKind.Recorder,
        DeviceCategory.Switch => NodeKind.Switch,
        DeviceCategory.Router => NodeKind.Router,
        DeviceCategory.AccessPoint => NodeKind.AccessPoint,
        DeviceCategory.Computer => NodeKind.Computer,
        DeviceCategory.Printer => NodeKind.Printer,
        DeviceCategory.Server => NodeKind.Server,
        DeviceCategory.Unknown => NodeKind.Unknown,
        _ => NodeKind.Other,
    };
}
