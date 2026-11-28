using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Diagnostics;

/// <summary>What Windows remembers about the DHCP lease of an interface. Missing values are unknown, not zero.</summary>
public sealed record DhcpLeaseDetails
{
    public Ipv4Address? Server { get; init; }

    public DateTimeOffset? Obtained { get; init; }

    public DateTimeOffset? Expires { get; init; }

    /// <summary>When the client tries to renew with the same server (T1).</summary>
    public DateTimeOffset? Renewal { get; init; }

    /// <summary>When the client asks any server (T2).</summary>
    public DateTimeOffset? Rebinding { get; init; }

    public string? DomainName { get; init; }

    /// <summary>The server granted a lease without an end.</summary>
    public bool Unlimited { get; init; }

    /// <summary>
    /// Windows stores the end of a lease as a 32-bit time. For an unlimited lease (a duration of all ones, usual in
    /// some cloud and industrial networks) it wraps around to just before the start, and T1 and T2 are meaningless.
    /// </summary>
    /// <param name="leaseSeconds">The lease duration the DHCP client recorded, when known.</param>
    public DhcpLeaseDetails Normalize(uint? leaseSeconds)
    {
        var wrapped = Obtained is { } start && Expires is { } end && end <= start;
        if (leaseSeconds == uint.MaxValue || (wrapped && Obtained!.Value - Expires!.Value <= TimeSpan.FromSeconds(2)))
        {
            return this with { Unlimited = true, Expires = null, Renewal = null, Rebinding = null };
        }

        // Any other end before the start cannot be right; unknown is better than "expired".
        return wrapped ? this with { Expires = null } : this;
    }
}

public interface IDhcpInfoProvider
{
    /// <summary>Reads only. Returns null when Windows reports nothing for the interface.</summary>
    DhcpLeaseDetails? Read(AdapterSnapshot adapter);
}

/// <summary>Asks Windows to renew the lease of one interface. Requires administrator rights.</summary>
public interface IDhcpRenewer
{
    /// <returns>A Windows error code; 0 means success.</returns>
    int Renew(AdapterSnapshot adapter);
}

public enum DhcpStatus
{
    Disabled,
    NotConnected,
    Bound,

    /// <summary>The recorded lease end has passed.</summary>
    Expired,

    /// <summary>Windows fell back to a 169.254.x.x address because no server answered.</summary>
    NoServerApipa,
    NoLease,
}

public sealed record DhcpReport
{
    public required string AdapterName { get; init; }

    public required string AdapterDescription { get; init; }

    public MacAddress? Mac { get; init; }

    public bool Connected { get; init; }

    public bool DhcpEnabled { get; init; }

    public DhcpStatus Status { get; init; }

    /// <summary>The address received from DHCP, or the first address when DHCP is not in use.</summary>
    public AdapterAddress? Address { get; init; }

    public IReadOnlyList<AdapterAddress> OtherAddresses { get; init; } = [];

    public IReadOnlyList<Ipv4Address> Gateways { get; init; } = [];

    public IReadOnlyList<Ipv4Address> DnsServers { get; init; } = [];

    public Ipv4Address? Server { get; init; }

    public DateTimeOffset? LeaseObtained { get; init; }

    public DateTimeOffset? LeaseExpires { get; init; }

    public TimeSpan? LeaseDuration => LeaseObtained is { } from && LeaseExpires is { } to && to > from ? to - from : null;

    public bool LeaseUnlimited { get; init; }

    public DateTimeOffset? Renewal { get; init; }

    public DateTimeOffset? Rebinding { get; init; }

    public string? DomainName { get; init; }

    public DateTimeOffset Captured { get; init; }
}

public static class DhcpInspector
{
    /// <summary>Combines the adapter state with the lease details. Changes nothing.</summary>
    public static DhcpReport Inspect(AdapterSnapshot adapter, DhcpLeaseDetails? lease, DateTimeOffset now, IReadOnlyList<OwnedAddress>? owned = null)
    {
        bool Added(AdapterAddress a) => owned is not null && OwnershipRules.IsOwned(owned, adapter.Id, a);
        var leased = adapter.Addresses.FirstOrDefault(a => a.Origin == AddressOrigin.Dhcp && !a.IsLinkLocal);
        var shown = leased
                    ?? adapter.Addresses.FirstOrDefault(a => !a.IsLinkLocal && !Added(a))
                    ?? adapter.Addresses.FirstOrDefault(a => !Added(a));

        var status = !adapter.DhcpEnabled ? DhcpStatus.Disabled
            : !adapter.IsLinkUp ? DhcpStatus.NotConnected
            : leased is not null ? (lease?.Expires is { } end && end < now ? DhcpStatus.Expired : DhcpStatus.Bound)
            : adapter.Addresses.Any(a => a.IsLinkLocal) ? DhcpStatus.NoServerApipa
            : DhcpStatus.NoLease;

        // Lease times of a static or disconnected interface describe the past and would mislead.
        var current = status is DhcpStatus.Bound or DhcpStatus.Expired;
        return new DhcpReport
        {
            AdapterName = adapter.Name,
            AdapterDescription = adapter.Description,
            Mac = adapter.Mac,
            Connected = adapter.IsLinkUp,
            DhcpEnabled = adapter.DhcpEnabled,
            Status = status,
            Address = shown,
            OtherAddresses = adapter.Addresses.Where(a => a != shown).ToList(),
            Gateways = adapter.Gateways,
            DnsServers = adapter.DnsServers,
            Server = current ? lease?.Server ?? (adapter.DhcpServers.Count > 0 ? adapter.DhcpServers[0] : null) : null,
            LeaseObtained = current ? lease?.Obtained : null,
            LeaseExpires = current ? lease?.Expires : null,
            Renewal = current ? lease?.Renewal : null,
            Rebinding = current ? lease?.Rebinding : null,
            DomainName = current ? lease?.DomainName : null,
            LeaseUnlimited = current && lease?.Unlimited == true,
            Captured = now,
        };
    }

    public static string Describe(DhcpStatus status) => status switch
    {
        DhcpStatus.Disabled => L.T("Disabled (static configuration)"),
        DhcpStatus.NotConnected => L.T("Not connected"),
        DhcpStatus.Bound => L.T("Address leased from a DHCP server"),
        DhcpStatus.Expired => L.T("The recorded lease has expired"),
        DhcpStatus.NoServerApipa => L.T("No DHCP server answered (169.254.x.x address)"),
        _ => L.T("No DHCP lease"),
    };
}
