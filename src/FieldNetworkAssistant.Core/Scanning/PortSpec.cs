using System.Globalization;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Scanning;

/// <summary>Parses port lists such as "22, 80, 8000-8010".</summary>
public static class PortSpec
{
    public const int MaxPorts = 4096;

    /// <summary>The TCP ports of a list; its UDP ports are checked for correctness and left out.</summary>
    public static bool TryParse(string? text, out IReadOnlyList<int> ports, out string error) => TryParse(text, out ports, out _, out error);

    /// <summary>Reads "22, 80, 8000-8010, 161/udp": a port or range is TCP unless "/udp" follows it.</summary>
    public static bool TryParse(string? text, out IReadOnlyList<int> tcp, out IReadOnlyList<int> udp, out string error)
    {
        tcp = udp = [];
        error = string.Empty;
        var tcpSet = new SortedSet<int>();
        var udpSet = new SortedSet<int>();
        foreach (var token in (text ?? string.Empty).Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var set = tcpSet;
            var numbers = token;
            if (token.EndsWith("/udp", StringComparison.OrdinalIgnoreCase))
            {
                (set, numbers) = (udpSet, token[..^4]);
            }
            else if (token.EndsWith("/tcp", StringComparison.OrdinalIgnoreCase))
            {
                numbers = token[..^4];
            }

            var range = numbers.Split('-');
            if (range.Length > 2
                || !TryPort(range[0], out var from)
                || !TryPort(range[^1], out var to))
            {
                error = L.F("'{0}' is not a port or port range (valid ports are 1-65535).", token);
                return false;
            }

            if (from > to)
            {
                error = L.F("Range '{0}' is reversed.", token);
                return false;
            }

            if (to - from + 1 > MaxPorts)
            {
                error = L.F("Range '{0}' is too large; at most {1} ports per profile.", token, MaxPorts);
                return false;
            }

            for (var port = from; port <= to; port++)
            {
                set.Add(port);
            }

            if (tcpSet.Count + udpSet.Count > MaxPorts)
            {
                error = L.F("Too many ports; at most {0} per profile.", MaxPorts);
                return false;
            }
        }

        (tcp, udp) = ([.. tcpSet], [.. udpSet]);
        return true;
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
}

public sealed record PortProfile
{
    public const string QuickId = "quick";
    public const string NetworkId = "network";
    public const string VideoId = "video";
    public const string KnownId = "known";
    public const string CustomId = "custom";

    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = string.Empty;

    /// <summary>Port list text, UDP ports marked "/udp"; empty means no port scanning (ICMP and ARP only).</summary>
    public string Ports { get; init; } = string.Empty;

    public static List<PortProfile> CreateDefaults() =>
    [
        new() { Id = QuickId, Name = "Quick Network Scan (ICMP + ARP)", Ports = string.Empty },
        new() { Id = NetworkId, Name = "Network Equipment", Ports = NetworkPorts },
        new() { Id = VideoId, Name = "Video Surveillance", Ports = VideoPorts },
        new() { Id = KnownId, Name = "All known ports (TCP and UDP)", Ports = KnownPorts() },
        new() { Id = CustomId, Name = "Custom", Ports = "21, 80, 443, 8000-8010, 161/udp" },
    ];

    private const string NetworkPorts =
        "21, 22, 23, 53, 80, 443, 445, 830, 2000, 4786, 7547, 8080, 8291, 8443, 8728, 8729, "
        + "53/udp, 67/udp, 69/udp, 123/udp, 161/udp, 500/udp, 623/udp, 1812/udp, 3478/udp, 5678/udp, 10001/udp";

    private const string VideoPorts =
        "80, 443, 554, 1935, 4520, 7660, 8000, 8080, 8200, 8554, 9000, 34567, 34599, 37777, "
        + "161/udp, 1900/udp, 3702/udp, 5353/udp, 37020/udp, 37778/udp, 37810/udp";

    private static string KnownPorts() => string.Join(", ", PortCatalog.Ports(PortProtocol.Tcp).Select(p => p.ToString(CultureInfo.InvariantCulture))
        .Concat(PortCatalog.Ports(PortProtocol.Udp).Select(p => p.ToString(CultureInfo.InvariantCulture) + "/udp")));

    /// <summary>A built-in profile that still has the list an earlier version gave it receives the present one.</summary>
    public PortProfile Updated() => (Id, Ports) switch
    {
        (NetworkId, "22, 23, 53, 80, 161, 443, 445, 8080, 8443") => this with { Ports = NetworkPorts },
        (VideoId, "80, 443, 554, 3702, 8000, 8080, 37777") => this with { Ports = VideoPorts },
        _ => this,
    };
}
