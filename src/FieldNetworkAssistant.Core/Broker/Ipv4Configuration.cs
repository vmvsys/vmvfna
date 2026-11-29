using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Broker;

/// <summary>
/// How an interface gets its IPv4 settings: from a DHCP server, or typed by the user. This is the persistent
/// configuration of Windows, the same one its network settings change.
/// </summary>
public sealed record Ipv4Configuration
{
    public const int MinPrefixLength = 8;
    public const int MaxPrefixLength = 30;
    public const int MaxDnsServers = 3;

    public bool Dhcp { get; init; }

    /// <summary>The fields below apply only without DHCP.</summary>
    public Ipv4Address Address { get; init; }

    public int PrefixLength { get; init; }

    /// <summary>Null when the interface has no default gateway.</summary>
    public Ipv4Address? Gateway { get; init; }

    public IReadOnlyList<Ipv4Address> DnsServers { get; init; } = [];

    public static readonly Ipv4Configuration Automatic = new() { Dhcp = true };

    /// <summary>Why the settings cannot be applied, or null. Checked again by the process that applies them.</summary>
    public string? Validate()
    {
        if (Dhcp)
        {
            return null;
        }

        if (PrefixLength is < MinPrefixLength or > MaxPrefixLength)
        {
            return L.F("Prefix length /{0} is not allowed.", PrefixLength);
        }

        var subnet = new Ipv4Subnet(Address, PrefixLength);
        if (!Address.IsAssignableUnicast || !subnet.ContainsHost(Address))
        {
            return L.F("{0}/{1} is not a usable host address.", Address, PrefixLength);
        }

        if (Gateway is { } gateway && (gateway == Address || !gateway.IsAssignableUnicast || !subnet.ContainsHost(gateway)))
        {
            return L.F("The gateway {0} must be another host in {1}.", gateway, subnet);
        }

        if (DnsServers.Count > MaxDnsServers)
        {
            return L.F("At most {0} DNS servers can be set.", MaxDnsServers);
        }

        // A DNS server on the computer itself is legitimate.
        foreach (var server in DnsServers)
        {
            if (!(server.IsAssignableUnicast || server.IsLoopback))
            {
                return L.F("{0} is not a usable DNS server address.", server);
            }
        }

        return null;
    }
}

/// <summary>Writes the IPv4 settings of an interface. Runs only in the elevated process.</summary>
public interface IIpConfigurator
{
    /// <summary>Returns a Windows error code (0 = success) and, on failure, what Windows said.</summary>
    Task<(int Code, string Detail)> ApplyAsync(AdapterSnapshot adapter, Ipv4Configuration configuration, CancellationToken cancellationToken);
}
