using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Configuration;

/// <summary>An additional subnet the engineer wants the laptop to be present in.</summary>
public sealed record SubnetProfile
{
    public const int MinPrefixLength = 8;
    public const int MaxPrefixLength = 30;
    public const uint DefaultHostOffset = 249;

    public Guid Id { get; init; } = Guid.NewGuid();

    public Ipv4Subnet Subnet { get; init; }

    /// <summary>Offset of the preferred host address from the network address (249 means x.x.x.249 in a /24).</summary>
    public uint PreferredHostOffset { get; init; } = DefaultHostOffset;

    public bool Enabled { get; init; }

    public string Description { get; init; } = string.Empty;

    public Ipv4Address PreferredAddress => new(Subnet.Network.Value + PreferredHostOffset);

    /// <summary>.249 where it fits, otherwise a few addresses below the top of a small subnet.</summary>
    public static uint DefaultOffsetFor(Ipv4Subnet subnet)
    {
        var lastOffset = (uint)Math.Max(1, subnet.Size - 2);
        return lastOffset >= DefaultHostOffset ? DefaultHostOffset : (uint)Math.Max(1, (long)lastOffset - 5);
    }

    /// <summary>Returns null when valid, otherwise a message suitable for the user.</summary>
    public string? Validate()
    {
        if (Subnet.PrefixLength is < MinPrefixLength or > MaxPrefixLength)
        {
            return L.F("Prefix length must be between /{0} and /{1}.", MinPrefixLength, MaxPrefixLength);
        }

        if (!Subnet.Network.IsAssignableUnicast || !Subnet.Broadcast.IsAssignableUnicast)
        {
            return L.T("The subnet must be a unicast range (not 0.x, loopback, link-local, multicast or reserved).");
        }

        if (PreferredHostOffset < 1 || PreferredHostOffset > Subnet.Size - 2)
        {
            return L.F("The preferred host must be between {0} and {1}.", Subnet.FirstHost, Subnet.LastHost);
        }

        return null;
    }

    /// <summary>Builds a profile from user text. The preferred host may be a full address, a last octet / offset, or empty.</summary>
    public static bool TryCreate(string? network, string? prefix, string? preferredHost, string? description, bool enabled, out SubnetProfile profile, out string error)
    {
        profile = new SubnetProfile();
        if (!Ipv4Address.TryParse(network, out var address))
        {
            error = L.T("Enter the subnet address as four numbers, for example 172.16.10.0.");
            return false;
        }

        if (!int.TryParse(prefix?.Trim().TrimStart('/'), out var length) || length is < MinPrefixLength or > MaxPrefixLength)
        {
            error = L.F("Prefix length must be a number from {0} to {1}.", MinPrefixLength, MaxPrefixLength);
            return false;
        }

        var subnet = new Ipv4Subnet(address, length);
        uint offset;
        if (string.IsNullOrWhiteSpace(preferredHost))
        {
            offset = DefaultOffsetFor(subnet);
        }
        else if (Ipv4Address.TryParse(preferredHost, out var host))
        {
            if (!subnet.ContainsHost(host))
            {
                error = L.F("{0} is not a host address in {1}.", host, subnet);
                return false;
            }

            offset = host.Value - subnet.Network.Value;
        }
        else if (!uint.TryParse(preferredHost.Trim().TrimStart('.'), out offset))
        {
            error = L.T("Preferred host must be an address or a host number such as 249.");
            return false;
        }

        profile = new SubnetProfile
        {
            Subnet = subnet,
            PreferredHostOffset = offset,
            Description = description?.Trim() ?? string.Empty,
            Enabled = enabled,
        };
        error = profile.Validate() ?? string.Empty;
        return error.Length == 0;
    }

    public static List<SubnetProfile> CreateDefaults()
    {
        // Enabled by default: the factory ranges most often met in the field. Everything else is one click away.
        (string Cidr, bool Enabled, string Description)[] items =
        [
            ("192.168.0.0/24", true, "Common router / camera default"),
            ("192.168.1.0/24", true, "Common router / camera default"),
            ("192.168.2.0/24", false, "Router default"),
            ("192.168.10.0/24", false, "Engineering LAN"),
            ("192.168.100.0/24", true, "Modem / media converter default"),
            ("192.168.168.0/24", false, "Firewall / radio default"),
            ("172.16.0.0/24", false, "Private range"),
            ("172.17.0.0/24", false, "Private range"),
            ("172.20.0.0/24", false, "Private range"),
            ("172.30.0.0/24", false, "Private range"),
            ("10.0.0.0/24", false, "Private range"),
            ("10.1.1.0/24", false, "Private range"),
            ("10.10.0.0/24", false, "Private range"),
            ("10.20.0.0/24", false, "Private range"),
        ];

        return
        [
            .. items.Select(i => new SubnetProfile
            {
                Subnet = Ipv4Subnet.Parse(i.Cidr),
                Enabled = i.Enabled,
                Description = i.Description,
            }),
        ];
    }
}
