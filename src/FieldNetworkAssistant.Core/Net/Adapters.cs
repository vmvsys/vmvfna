namespace FieldNetworkAssistant.Core.Net;

public enum AdapterKind
{
    Ethernet,
    Wireless,
    Tunnel,
    Loopback,
    Other,
}

/// <summary>Where Windows says an address came from (NL_PREFIX_ORIGIN, simplified).</summary>
public enum AddressOrigin
{
    Other,
    Manual,
    Dhcp,
    LinkLocal,
}

/// <summary>Duplicate address detection state (NL_DAD_STATE).</summary>
public enum DadState
{
    Invalid = 0,
    Tentative = 1,
    Duplicate = 2,
    Deprecated = 3,
    Preferred = 4,
}

public sealed record AdapterAddress(
    Ipv4Address Address,
    int PrefixLength,
    AddressOrigin Origin,
    DadState State,
    long CreationTimestamp = 0)
{
    public Ipv4Subnet Subnet => new(Address, PrefixLength);

    public bool IsLinkLocal => Address.IsLinkLocal;
}

public sealed record AdapterSnapshot
{
    /// <summary>Interface GUID in the "{...}" form used by Windows; stable across restarts.</summary>
    public required string Id { get; init; }

    public ulong Luid { get; init; }

    public int Index { get; init; }

    public required string Name { get; init; }

    public string Description { get; init; } = string.Empty;

    public AdapterKind Kind { get; init; } = AdapterKind.Other;

    /// <summary>True for a hardware interface as reported by NDIS (excludes VPN, Hyper-V, loopback...).</summary>
    public bool IsPhysical { get; init; }

    public bool IsUp { get; init; }

    public bool MediaConnected { get; init; }

    public bool DhcpEnabled { get; init; }

    public MacAddress? Mac { get; init; }

    public long LinkSpeedBitsPerSecond { get; init; }

    /// <summary>Number of ARP probes Windows sends during duplicate address detection; 0 disables detection.</summary>
    public int? DadTransmits { get; init; }

    public IReadOnlyList<AdapterAddress> Addresses { get; init; } = [];

    public IReadOnlyList<Ipv4Address> Gateways { get; init; } = [];

    public IReadOnlyList<Ipv4Address> DnsServers { get; init; } = [];

    public IReadOnlyList<Ipv4Address> DhcpServers { get; init; } = [];

    public bool IsLinkUp => IsUp && MediaConnected;

    /// <summary>The application only ever changes physical wired Ethernet adapters.</summary>
    public bool IsEligibleForConfiguration => Kind == AdapterKind.Ethernet && IsPhysical;
}

public sealed record RouteEntry(int InterfaceIndex, Ipv4Subnet Destination, Ipv4Address NextHop);

public sealed record NetworkSnapshot(IReadOnlyList<AdapterSnapshot> Adapters, IReadOnlyList<RouteEntry> Routes)
{
    public static readonly NetworkSnapshot Empty = new([], []);

    public AdapterSnapshot? FindAdapter(string? id) =>
        Adapters.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Read-only view of the operating system network configuration.</summary>
public interface INetworkEnvironment
{
    /// <summary>Raised (on an arbitrary thread) when interfaces, addresses or routes change.</summary>
    event EventHandler? Changed;

    NetworkSnapshot Capture();
}
