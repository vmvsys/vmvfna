using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>A part of what is read from a device; each succeeds or fails on its own.</summary>
public enum CollectionSection
{
    Interfaces,
    Lag,
    Bridge,
    Vlans,
    ForwardingTable,
    Lldp,
    Cdp,
    Entity,
    Poe,
}

public enum SectionState
{
    Collected,

    /// <summary>
    /// The device returned nothing: the table is not supported, not visible to this credential, or empty. These cannot
    /// be told apart.
    /// </summary>
    Empty,

    /// <summary>Some rows were read; a limit or a failure ended the reading early.</summary>
    Partial,
    Failed,

    /// <summary>Not asked for, or not tried after the device stopped answering.</summary>
    NotCollected,
}

public sealed record SectionResult(CollectionSection Section, SectionState State, int Rows = 0, string Detail = "")
{
    /// <summary>Whether the absence of a row means that the device does not have it.</summary>
    public bool IsComplete => State == SectionState.Collected;

    public bool HasData => State is SectionState.Collected or SectionState.Partial;
}

public sealed record SwitchInterface
{
    public required int Index { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    /// <summary>The port description set by whoever manages the switch (ifAlias).</summary>
    public string? Alias { get; init; }

    public int? Type { get; init; }

    public long? SpeedBitsPerSecond { get; init; }

    public bool? AdminUp { get; init; }

    /// <summary>ifOperStatus: 1 up, 2 down, 3 testing, 4 unknown, 5 dormant, 6 not present, 7 lower layer down.</summary>
    public int? OperStatus { get; init; }

    public MacAddress? Mac { get; init; }

    public int? Mtu { get; init; }

    public ulong? InOctets { get; init; }

    public ulong? OutOctets { get; init; }

    public ulong? InErrors { get; init; }

    public ulong? OutErrors { get; init; }

    public ulong? InDiscards { get; init; }

    public ulong? OutDiscards { get; init; }

    /// <summary>The octet counters are the 64-bit ones; 32-bit counters wrap quickly on fast links.</summary>
    public bool LargeCounters { get; init; }

    /// <summary>The aggregation (LAG) this interface is a member of.</summary>
    public int? LagIndex { get; init; }

    public string Label => Name ?? Description ?? $"ifIndex {Index}";
}

/// <summary>A bridge port number and the interface it stands for.</summary>
public sealed record BridgePortMap(int Port, int IfIndex, int? Vlan = null);

public enum FdbSource
{
    BridgeMib,
    QBridgeMib,

    /// <summary>BRIDGE-MIB read once for every VLAN, as Cisco switches require.</summary>
    BridgeMibPerVlan,
}

/// <summary>One learned address.</summary>
/// <param name="Vlan">Known only when the table says it; a filtering database number is not taken for a VLAN.</param>
/// <param name="Status">1 other, 2 invalid, 3 learned, 4 the device itself, 5 configured by management.</param>
public sealed record FdbEntry(MacAddress Mac, int BridgePort, int Status, FdbSource Source, int? Vlan = null, int? FdbId = null)
{
    public const int Learned = 3;
    public const int Self = 4;
}

public sealed record VlanInfo(int Id, string? Name = null, int? FdbId = null);

public sealed record PortVlan(int BridgePort, int Vlan);

public enum LocalPortSource
{
    Unknown,

    /// <summary>The device's own port identifier or description matches exactly one interface.</summary>
    Matched,

    /// <summary>Assumed from the port number; not stated by the device.</summary>
    Inferred,
}

public sealed record LldpNeighbor
{
    public required int LocalPort { get; init; }

    public int? LocalIfIndex { get; init; }

    public LocalPortSource LocalSource { get; init; }

    public string? LocalPortId { get; init; }

    public string? ChassisId { get; init; }

    public int? ChassisIdSubtype { get; init; }

    public string? PortId { get; init; }

    public int? PortIdSubtype { get; init; }

    public string? PortDescription { get; init; }

    public string? SystemName { get; init; }

    public string? SystemDescription { get; init; }

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public IReadOnlyList<string> ManagementAddresses { get; init; } = [];

    public int? PortVlan { get; init; }
}

public sealed record CdpNeighbor
{
    public required int LocalIfIndex { get; init; }

    public string? DeviceId { get; init; }

    public string? PortId { get; init; }

    public string? Platform { get; init; }

    public string? SoftwareVersion { get; init; }

    public string? Address { get; init; }

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public int? NativeVlan { get; init; }
}

public sealed record EntityItem
{
    public required int Index { get; init; }

    /// <summary>entPhysicalClass: 3 chassis, 6 power supply, 7 fan, 9 module, 10 port, 11 stack.</summary>
    public int? Class { get; init; }

    public string? Name { get; init; }

    public string? Description { get; init; }

    public string? Manufacturer { get; init; }

    public string? Model { get; init; }

    public string? Serial { get; init; }

    public string? SoftwareRevision { get; init; }
}

/// <summary>A port of the power sourcing equipment, as read. Power values of the Cisco extension are in milliwatts.</summary>
public sealed record PoePortReading
{
    public required int Group { get; init; }

    public required int Port { get; init; }

    public bool? AdminEnabled { get; init; }

    /// <summary>1 disabled, 2 searching, 3 delivering power, 4 fault, 5 test, 6 other fault.</summary>
    public int? Detection { get; init; }

    public int? Priority { get; init; }

    /// <summary>pethPsePortPowerClassifications: 1 is class 0 ... 5 is class 4.</summary>
    public int? Classification { get; init; }

    public string? TypeText { get; init; }

    public long? PowerAbsentCount { get; init; }

    public long? InvalidSignatureCount { get; init; }

    public long? PowerDeniedCount { get; init; }

    public long? OverloadCount { get; init; }

    public long? ShortCount { get; init; }

    public long? MaximumMilliwatts { get; init; }

    public long? AllocatedMilliwatts { get; init; }

    public long? AvailableMilliwatts { get; init; }

    public long? ConsumptionMilliwatts { get; init; }

    public long? PeakMilliwatts { get; init; }

    public bool HasVendorPower => MaximumMilliwatts is not null || AllocatedMilliwatts is not null || AvailableMilliwatts is not null
        || ConsumptionMilliwatts is not null || PeakMilliwatts is not null;
}

/// <summary>The power supply of one group of ports (pethMainPseTable); power in watts.</summary>
public sealed record PoeSupply
{
    public required int Group { get; init; }

    public long? BudgetWatts { get; init; }

    /// <summary>1 on, 2 off, 3 faulty.</summary>
    public int? Status { get; init; }

    public long? ConsumptionWatts { get; init; }

    public int? ThresholdPercent { get; init; }
}

/// <summary>Everything read from one device at one time.</summary>
public sealed record SwitchSnapshot
{
    public required string Address { get; init; }

    public required DateTimeOffset CollectedAt { get; init; }

    public SnmpSystemInfo System { get; init; } = new();

    /// <summary>The bridge's own address (dot1dBaseBridgeAddress).</summary>
    public MacAddress? BridgeAddress { get; init; }

    public string? LldpChassisId { get; init; }

    public IReadOnlyList<SectionResult> Sections { get; init; } = [];

    public IReadOnlyList<SwitchInterface> Interfaces { get; init; } = [];

    public IReadOnlyList<BridgePortMap> BridgePorts { get; init; } = [];

    public IReadOnlyList<FdbEntry> ForwardingTable { get; init; } = [];

    public IReadOnlyList<VlanInfo> Vlans { get; init; } = [];

    public IReadOnlyList<PortVlan> PortVlans { get; init; } = [];

    public IReadOnlyList<LldpNeighbor> LldpNeighbors { get; init; } = [];

    public IReadOnlyList<CdpNeighbor> CdpNeighbors { get; init; } = [];

    public IReadOnlyList<EntityItem> Entities { get; init; } = [];

    public IReadOnlyList<PoePortReading> PoePorts { get; init; } = [];

    public IReadOnlyList<PoeSupply> PoeSupplies { get; init; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(System.Name) ? Address : System.Name;

    /// <summary>Lists missing from a hand-edited or imported file become empty ones.</summary>
    public SwitchSnapshot Normalize() => this with
    {
        Address = Address ?? string.Empty,
        System = System ?? new(),
        Sections = Present(Sections),
        Interfaces = Present(Interfaces),
        BridgePorts = Present(BridgePorts),
        ForwardingTable = Present(ForwardingTable),
        Vlans = Present(Vlans),
        PortVlans = Present(PortVlans),
        LldpNeighbors = [.. Present(LldpNeighbors).Select(n => n with { Capabilities = n.Capabilities ?? [], ManagementAddresses = n.ManagementAddresses ?? [] })],
        CdpNeighbors = [.. Present(CdpNeighbors).Select(n => n with { Capabilities = n.Capabilities ?? [] })],
        Entities = Present(Entities),
        PoePorts = Present(PoePorts),
        PoeSupplies = Present(PoeSupplies),
    };

    private static IReadOnlyList<T> Present<T>(IReadOnlyList<T>? list)
        where T : class => list is null ? [] : list.Any(v => v is null) ? [.. list.Where(v => v is not null)] : list;

    public SectionResult Section(CollectionSection section) =>
        Sections.FirstOrDefault(s => s.Section == section) ?? new SectionResult(section, SectionState.NotCollected);

    public SwitchInterface? Interface(int? index) => index is null ? null : Interfaces.FirstOrDefault(i => i.Index == index);

    /// <summary>The interface of a bridge port; per-VLAN maps win over the general one.</summary>
    public int? IfIndexOfBridgePort(int port, int? vlan = null) =>
        (BridgePorts.FirstOrDefault(p => p.Port == port && p.Vlan == vlan) ?? BridgePorts.FirstOrDefault(p => p.Port == port && p.Vlan is null))?.IfIndex;
}
