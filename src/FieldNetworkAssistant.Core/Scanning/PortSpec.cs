using System.Globalization;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Scanning;

/// <summary>Parses port lists such as "22, 80, 8000-8010".</summary>
public static class PortSpec
{
    public const int MaxPorts = 4096;

    public static bool TryParse(string? text, out IReadOnlyList<int> ports, out string error)
    {
        ports = [];
        error = string.Empty;
        var set = new SortedSet<int>();
        foreach (var token in (text ?? string.Empty).Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var range = token.Split('-');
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

            if (set.Count > MaxPorts)
            {
                error = L.F("Too many ports; at most {0} per profile.", MaxPorts);
                return false;
            }
        }

        ports = [.. set];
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
    public const string CustomId = "custom";

    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = string.Empty;

    /// <summary>Port list text; empty means no TCP scanning (ICMP and ARP only).</summary>
    public string Ports { get; init; } = string.Empty;

    public static List<PortProfile> CreateDefaults() =>
    [
        new() { Id = QuickId, Name = "Quick Network Scan (ICMP + ARP)", Ports = string.Empty },
        new() { Id = NetworkId, Name = "Network Equipment", Ports = "22, 23, 53, 80, 161, 443, 445, 8080, 8443" },
        new() { Id = VideoId, Name = "Video Surveillance", Ports = "80, 443, 554, 3702, 8000, 8080, 37777" },
        new() { Id = CustomId, Name = "Custom", Ports = "21, 80, 443, 8000-8010" },
    ];
}
