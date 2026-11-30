using System.Globalization;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>
/// Chooses which captured packets to show. All words must fit: a protocol ("dns"), an address ("10.0.0.5",
/// "ip=10.0.0.5"), "port=554", "mac=00:11:22:33:44:55", "vlan=10", or any text. "!" in front reverses a word.
/// </summary>
public sealed class DisplayFilter
{
    private static readonly string[] KnownProtocols =
    [
        "ethernet", "vlan", "arp", "ipv4", "ipv6", "icmp", "icmpv6", "igmp", "tcp", "udp", "dhcp", "dns", "mdns", "llmnr", "rtsp", "http", "onvif",
        "ws-discovery", "ssdp", "snmp", "lldp", "cdp", "stp", "llc", "eapol",
    ];

    private readonly List<Func<DecodedPacket, bool>> _terms = [];

    public static DisplayFilter Everything { get; } = new();

    public bool Matches(DecodedPacket packet) => _terms.All(t => t(packet));

    public static bool TryParse(string? text, out DisplayFilter filter, out string error)
    {
        filter = new DisplayFilter();
        error = string.Empty;
        foreach (var word in (text ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var negated = word.StartsWith('!');
            var term = negated ? word[1..] : word;
            if (term.Length == 0)
            {
                continue;
            }

            if (Term(term) is not { } match)
            {
                error = L.F("The filter word '{0}' is not understood.", word);
                return false;
            }

            filter._terms.Add(negated ? p => !match(p) : match);
        }

        return true;
    }

    private static Func<DecodedPacket, bool>? Term(string term)
    {
        var equals = term.IndexOf('=');
        if (equals > 0)
        {
            var (key, value) = (term[..equals].ToLowerInvariant(), term[(equals + 1)..]);
            switch (key)
            {
                case "ip" when Ipv4Address.TryParse(value, out _):
                    return p => p.SourceIp == value || p.DestinationIp == value;
                case "port" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 0 and <= 65535:
                    return p => p.SourcePort == port || p.DestinationPort == port;
                case "vlan" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var vlan):
                    return p => p.Vlans.Contains(vlan);
                case "mac" when MacAddress.TryParse(value, out var mac):
                    return p => p.SourceMac == mac || p.DestinationMac == mac;
                default:
                    return null;
            }
        }

        var lower = term.ToLowerInvariant();
        if (KnownProtocols.Contains(lower))
        {
            return p => p.Protocols.Contains(lower);
        }

        if (Ipv4Address.TryParse(term, out _) && term.Count(c => c == '.') == 3)
        {
            return p => p.SourceIp == term || p.DestinationIp == term;
        }

        return p => p.Info.Contains(term, StringComparison.OrdinalIgnoreCase) || p.Source.Contains(term, StringComparison.OrdinalIgnoreCase)
            || p.Destination.Contains(term, StringComparison.OrdinalIgnoreCase);
    }
}
