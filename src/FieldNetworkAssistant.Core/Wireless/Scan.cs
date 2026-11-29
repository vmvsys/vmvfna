using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Wireless;

public enum WifiBand
{
    Unknown,
    Band2400,
    Band5,
    Band6,
}

/// <summary>One radio network heard from one access point (a BSS).</summary>
public sealed record WifiAccessPoint
{
    public required MacAddress Bssid { get; init; }

    /// <summary>The name exactly as received, in hexadecimal; needed to save the network. Null when hidden.</summary>
    public string? SsidHex { get; init; }

    public int RssiDbm { get; init; }

    /// <summary>Driver reported link quality, 0-100.</summary>
    public int Quality { get; init; }

    /// <summary>Centre of the primary 20 MHz channel.</summary>
    public int FrequencyMhz { get; init; }

    /// <summary>A direct connection between computers rather than an access point.</summary>
    public bool IsAdHoc { get; init; }

    /// <summary>Interval between beacons, in units of 1.024 ms.</summary>
    public int BeaconInterval { get; init; }

    /// <summary>The privacy bit: some form of encryption is required.</summary>
    public bool Privacy { get; init; }

    /// <summary>Highest rate of the legacy rate set, Mbit/s.</summary>
    public int LegacyMaxMbps { get; init; }

    public BeaconDetails Details { get; init; } = BeaconDetails.Empty;

    /// <summary>Null when the network does not announce its name.</summary>
    public string? Ssid => Details.Ssid;

    public int? Channel => WirelessFormat.Channel(FrequencyMhz);

    public WifiBand Band => BandOf(FrequencyMhz);

    public int WidthMhz => Details.WidthMhz;

    /// <summary>Middle of the occupied block of spectrum.</summary>
    public int CenterMhz => Details.CenterMhz ?? FrequencyMhz;

    public static WifiBand BandOf(int frequencyMhz) => frequencyMhz switch
    {
        >= 2400 and < 2500 => WifiBand.Band2400,
        >= 5150 and < 5925 => WifiBand.Band5,
        >= 5925 and <= 7125 => WifiBand.Band6,
        _ => WifiBand.Unknown,
    };

    /// <summary>The newest standard the access point announces.</summary>
    public string Generation => Details switch
    {
        { Eht: true } => "Wi-Fi 7 (be)",
        { He: true } => Band == WifiBand.Band6 ? "Wi-Fi 6E (ax)" : "Wi-Fi 6 (ax)",
        { Vht: true } => "Wi-Fi 5 (ac)",
        { Ht: true } => "Wi-Fi 4 (n)",
        _ => Band == WifiBand.Band2400 ? (LegacyMaxMbps > 11 ? "802.11g" : "802.11b") : "802.11a",
    };

    /// <summary>
    /// The kind of protection, from the announced suites. The values are English keys; translate them for display.
    /// </summary>
    public string Security
    {
        get
        {
            var suites = Details.Authentication;
            bool Has(params string[] any) => suites.Any(s => any.Contains(s));
            var sae = Has("SAE", "FT-SAE", "SAE-EXT", "FT-SAE-EXT");
            var psk = Has("PSK", "FT-PSK", "PSK-SHA256");
            var suiteB = Has("802.1X-SuiteB-192", "FT-802.1X-SHA384");
            var enterprise = Has("802.1X", "FT-802.1X", "802.1X-SHA256", "802.1X-SuiteB");
            if (sae)
            {
                return psk ? "WPA2/WPA3-Personal" : "WPA3-Personal";
            }

            if (psk)
            {
                return !Details.Rsn ? "WPA-Personal" : Details.Wpa ? "WPA/WPA2-Personal" : "WPA2-Personal";
            }

            if (suiteB)
            {
                return "WPA3-Enterprise 192-bit";
            }

            if (enterprise)
            {
                return !Details.Rsn ? "WPA-Enterprise"
                    : Details.PmfRequired && Has("802.1X-SHA256") ? "WPA3-Enterprise"
                    : Details.Wpa ? "WPA/WPA2-Enterprise"
                    : "WPA2-Enterprise";
            }

            if (Has("OWE"))
            {
                return "Enhanced Open (OWE)";
            }

            if (Details.Rsn || Details.Wpa)
            {
                return "Protected (type not recognised)";
            }

            return Privacy ? "WEP" : "Open (no encryption)";
        }
    }

    /// <summary>Weak protection that is worth pointing out.</summary>
    public bool IsWeak => Security is "Open (no encryption)" or "WEP" or "WPA-Personal" or "WPA-Enterprise";

    /// <summary>
    /// The highest rate the announced standard, width and number of streams allow, with the shortest guard interval.
    /// A real connection is slower. Null when the access point does not state its streams.
    /// </summary>
    public int? MaxRateMbps
    {
        get
        {
            var d = Details;
            if (!(d.Ht || d.Vht || d.He || d.Eht))
            {
                return LegacyMaxMbps > 0 ? LegacyMaxMbps : null;
            }

            if (d.Streams == 0)
            {
                return null;
            }

            var step = WidthMhz switch { >= 320 => 4, >= 160 => 3, >= 80 => 2, >= 40 => 1, _ => 0 };
            double perStream =
                d.Eht ? new[] { 172.1, 344.1, 720.6, 1441.2, 2882.4 }[step]
                : d.He ? new[] { 143.4, 286.8, 600.5, 1201.0, 1201.0 }[step]
                : d.Vht && Band != WifiBand.Band2400 ? new[] { 86.7, 200.0, 433.3, 866.7, 866.7 }[step]
                : new[] { 72.2, 150.0, 150.0, 150.0, 150.0 }[step];
            return (int)Math.Round(perStream * d.Streams);
        }
    }
}

/// <summary>One entry of the Windows network list: what Windows knows about a network name.</summary>
public sealed record WifiNetwork
{
    public string? Ssid { get; init; }

    /// <summary>The saved Windows profile that would be used to connect, if there is one.</summary>
    public string? ProfileName { get; init; }

    public bool IsConnected { get; init; }

    public bool Connectable { get; init; } = true;

    public int SignalPercent { get; init; }
}

public sealed record WifiScanResult
{
    public required string AdapterId { get; init; }

    public DateTimeOffset Time { get; init; }

    public IReadOnlyList<WifiAccessPoint> AccessPoints { get; init; } = [];

    public IReadOnlyList<WifiNetwork> Networks { get; init; } = [];

    /// <summary>The access point the adapter is connected to.</summary>
    public MacAddress? ConnectedBssid { get; init; }

    /// <summary>False when Windows did not complete a new scan and the list may be older.</summary>
    public bool IsFresh { get; init; } = true;

    /// <summary>Windows withholds Wi-Fi scan results until Location access is allowed.</summary>
    public bool LocationDenied { get; init; }

    /// <summary>Why nothing could be read.</summary>
    public string? Problem { get; init; }

    public bool Succeeded => Problem is null && !LocationDenied;
}

/// <summary>
/// Active Wi-Fi functions, each used only when the user asks: scanning, connecting and disconnecting, and the saved
/// profiles of Windows - listing, creating, reading out and removing them. Passwords pass through; the application
/// never stores or logs them.
/// </summary>
public interface IWirelessScanner : IWifiProfileStore
{
    Task<WifiScanResult> ScanAsync(string adapterId, CancellationToken cancellationToken = default);

    /// <summary>Connects using a saved profile. Returns null on success, otherwise what went wrong.</summary>
    Task<string?> ConnectAsync(string adapterId, string profileName, CancellationToken cancellationToken = default);

    /// <summary>Returns null on success, otherwise what went wrong.</summary>
    Task<string?> DisconnectAsync(string adapterId, CancellationToken cancellationToken = default);

    /// <summary>The saved profiles of the adapter, without passwords.</summary>
    Task<WifiProfileList> ListProfilesAsync(string adapterId, CancellationToken cancellationToken = default);

    /// <summary>Stores a profile description in Windows.</summary>
    Task<WifiProfileResult> SaveProfileAsync(string adapterId, string xml, WifiProfileScope scope, bool overwrite, CancellationToken cancellationToken = default);
}

public sealed class NoWirelessScanner : IWirelessScanner
{
    public static readonly NoWirelessScanner Instance = new();

    private static string Unsupported => L.T("Wi-Fi information is not supported on this system.");

    public Task<WifiScanResult> ScanAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiScanResult { AdapterId = adapterId, Time = DateTimeOffset.Now, Problem = Unsupported });

    public Task<string?> ConnectAsync(string adapterId, string profileName, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(Unsupported);

    public Task<string?> DisconnectAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(Unsupported);

    public Task<WifiProfileList> ListProfilesAsync(string adapterId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiProfileList([], Unsupported));

    public Task<WifiProfileRead> ReadProfileAsync(string adapterId, string name, bool withKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiProfileRead(new(WifiProfileStatus.Failed, Unsupported)));

    public Task<WifiProfileResult> SaveProfileAsync(string adapterId, string xml, WifiProfileScope scope, bool overwrite, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiProfileResult(WifiProfileStatus.Failed, Unsupported));

    public Task<WifiProfileResult> DeleteProfileAsync(string adapterId, string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiProfileResult(WifiProfileStatus.Failed, Unsupported));
}
