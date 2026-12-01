using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Scanning;

public enum ScanMode
{
    Fast,
    Detailed,
}

public enum NeighborState
{
    Unreachable = 0,
    Incomplete = 1,
    Probe = 2,
    Delay = 3,
    Stale = 4,
    Reachable = 5,
    Permanent = 6,
}

public sealed record NeighborEntry(Ipv4Address Address, MacAddress? Mac, NeighborState State)
{
    /// <summary>True when the entry maps the address to a real station.</summary>
    public bool IndicatesPresence =>
        State is NeighborState.Probe or NeighborState.Delay or NeighborState.Stale or NeighborState.Reachable or NeighborState.Permanent
        && Mac is { IsZero: false, IsMulticast: false };
}

public sealed record PingReply(bool Success, long RoundTripMs, string? Error = null);

public interface IPingService
{
    Task<PingReply> PingAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default);
}

public interface IArpService
{
    /// <summary>
    /// Asks Windows to resolve an on-link address. Windows may answer from its neighbor cache, so a result on its own
    /// does not prove that the device is online right now. Returns null when nothing answered.
    /// </summary>
    Task<MacAddress?> ResolveAsync(Ipv4Address target, Ipv4Address source, CancellationToken cancellationToken = default);

    IReadOnlyList<NeighborEntry> GetNeighbors(int interfaceIndex);

    NeighborEntry? GetNeighbor(int interfaceIndex, Ipv4Address address);
}

public interface IHostNameResolver
{
    Task<string?> ResolveAsync(Ipv4Address address, CancellationToken cancellationToken = default);
}

/// <summary>How strong the ARP information about a host is.</summary>
public enum ArpEvidence
{
    None,

    /// <summary>The device answered ARP during this scan (neighbor entry confirmed reachable).</summary>
    Fresh,

    /// <summary>Only a neighbor cache entry exists; it may describe a device that has since left.</summary>
    Cached,
}

public enum HostState
{
    Pending,
    Scanning,

    /// <summary>Answered ICMP echo (green).</summary>
    Responded,

    /// <summary>No ICMP answer, but ARP shows a device (yellow).</summary>
    ArpOnly,

    /// <summary>Nothing detected by the configured methods. This does not prove the address is unused (gray).</summary>
    NoResponse,
}

public enum PortStatus
{
    Open,
    Closed,
    TimedOut,
    Unreachable,
    Error,
}

public sealed record PortResult(int Port, PortStatus Status, long ElapsedMs, string? Service = null, string? Banner = null, string? Error = null)
{
    /// <summary>The engine of an SNMPv3 agent that answered on UDP 161.</summary>
    public string? EngineId { get; init; }
}

public interface ITcpPortProbe
{
    Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, bool identify, CancellationToken cancellationToken = default);
}

public sealed record HostResult
{
    public required Ipv4Address Address { get; init; }

    public HostState State { get; init; } = HostState.Pending;

    public MacAddress? Mac { get; init; }

    public string? Vendor { get; init; }

    public string? HostName { get; init; }

    /// <summary>Round-trip time of the ICMP reply, when there was one.</summary>
    public long? PingMs { get; init; }

    public string? PingDetail { get; init; }

    public ArpEvidence Arp { get; init; }

    public NeighborState? NeighborState { get; init; }

    /// <summary>The address belongs to this computer.</summary>
    public bool IsLocal { get; init; }

    /// <summary>All probes of the selected ports, or empty when ports were not scanned.</summary>
    public IReadOnlyList<PortResult> Ports { get; init; } = [];

    public bool PortsScanned { get; init; }

    /// <summary>The probes of UDP ports.</summary>
    public IReadOnlyList<PortResult> UdpPorts { get; init; } = [];

    /// <summary>UDP ports that answered.</summary>
    public IEnumerable<PortResult> OpenUdpPorts => UdpPorts.Where(p => p.Status == PortStatus.Open);

    /// <summary>An SNMPv3 agent that answered while ports were checked.</summary>
    public Snmp.SnmpEngine? Snmp { get; init; }

    public DateTimeOffset? LastSeen { get; init; }

    public bool IsPresent => State is HostState.Responded or HostState.ArpOnly;

    public IEnumerable<PortResult> OpenPorts => Ports.Where(p => p.Status == PortStatus.Open);

    public string DiscoveryMethod
    {
        get
        {
            if (IsLocal)
            {
                return L.T("This computer");
            }

            var methods = new List<string>(3);
            if (PingMs is not null)
            {
                methods.Add("ICMP");
            }

            if (Arp == ArpEvidence.Fresh)
            {
                methods.Add(L.T("ARP reply"));
            }
            else if (Arp == ArpEvidence.Cached)
            {
                methods.Add(L.T("ARP cache"));
            }

            if (OpenPorts.Any())
            {
                methods.Add("TCP");
            }

            return string.Join(" + ", methods);
        }
    }
}
