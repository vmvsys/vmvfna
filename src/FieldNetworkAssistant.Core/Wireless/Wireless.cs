using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Wireless;

/// <summary>WLAN_INTERFACE_STATE, shifted by one so that zero means unknown.</summary>
public enum WirelessState
{
    Unknown,
    NotReady,
    Connected,
    AdHocNetworkFormed,
    Disconnecting,
    Disconnected,
    Associating,
    Discovering,
    Authenticating,
}

/// <summary>Whether the network name and access point address may be read (Windows gates them behind Location access).</summary>
public enum NetworkNameAccess
{
    NotRequested,
    Granted,
    Denied,
    Unavailable,
}

public enum WirelessEventKind
{
    Connected,
    Disconnected,
    RoamingStarted,
    RoamingEnded,
    AccessPointChanged,
    NetworkChanged,
}

public sealed record WirelessEvent(DateTimeOffset Time, WirelessEventKind Kind, string Detail = "");

/// <summary>Wi-Fi specific information. Everything is optional: drivers and Windows policy may withhold any item.</summary>
public sealed record WirelessInfo
{
    public required string AdapterId { get; init; }

    public bool IsAvailable { get; init; }

    /// <summary>Why nothing Wi-Fi specific can be shown.</summary>
    public string? UnavailableReason { get; init; }

    public WirelessState State { get; init; }

    public bool? RadioOn { get; init; }

    public NetworkNameAccess NameAccess { get; init; }

    public string? Ssid { get; init; }

    public MacAddress? Bssid { get; init; }

    /// <summary>Driver reported link quality, 0-100.</summary>
    public int? SignalPercent { get; init; }

    public int? RssiDbm { get; init; }

    public int? Channel { get; init; }

    public int? FrequencyMhz { get; init; }

    public string? Standard { get; init; }

    public long? ReceiveKbps { get; init; }

    public long? TransmitKbps { get; init; }

    public string? Security { get; init; }

    /// <summary>802.1X (enterprise) authentication is in use.</summary>
    public bool? EnterpriseAuthentication { get; init; }

    public static WirelessInfo Unavailable(string adapterId, string reason) =>
        new() { AdapterId = adapterId, UnavailableReason = reason, NameAccess = NetworkNameAccess.Unavailable };
}

/// <summary>Read-only access to Wi-Fi information. Implementations never connect, disconnect, scan or change profiles.</summary>
public interface IWirelessInfoProvider
{
    /// <summary>Raised on an arbitrary thread when a connection changes.</summary>
    event EventHandler? Changed;

    /// <param name="includeNetworkName">Also read SSID, BSSID and security, which may prompt for Location access.</param>
    WirelessInfo Query(string adapterId, bool includeNetworkName);

    /// <summary>Recent connection and roaming events, newest first.</summary>
    IReadOnlyList<WirelessEvent> History(string adapterId);

    /// <summary>Increases every time a connection is established on the interface.</summary>
    long ConnectionCount(string adapterId);
}

public sealed class NoWirelessInfo : IWirelessInfoProvider
{
    public static readonly NoWirelessInfo Instance = new();

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public WirelessInfo Query(string adapterId, bool includeNetworkName) =>
        WirelessInfo.Unavailable(adapterId, L.T("Wi-Fi information is not supported on this system."));

    public IReadOnlyList<WirelessEvent> History(string adapterId) => [];

    public long ConnectionCount(string adapterId) => 0;
}

/// <summary>Keeps the last events per interface and derives roaming from changes of the access point address.</summary>
public sealed class WirelessHistory(TimeProvider? time = null)
{
    private const int Retained = 20;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<WirelessEvent>> _events = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string? Ssid, MacAddress? Bssid)> _last = new(StringComparer.OrdinalIgnoreCase);

    public void Add(string adapterId, WirelessEventKind kind, string detail = "")
    {
        lock (_gate)
        {
            if (!_events.TryGetValue(adapterId, out var list))
            {
                _events[adapterId] = list = [];
            }

            list.Insert(0, new WirelessEvent(_time.GetLocalNow(), kind, detail));
            if (list.Count > Retained)
            {
                list.RemoveRange(Retained, list.Count - Retained);
            }
        }
    }

    /// <summary>Compares with the previous observation. Needs the network name information to detect anything.</summary>
    public void Observe(WirelessInfo info)
    {
        if (info.Ssid is null && info.Bssid is null)
        {
            return;
        }

        (string? Ssid, MacAddress? Bssid) previous;
        bool known;
        lock (_gate)
        {
            known = _last.TryGetValue(info.AdapterId, out previous);
            _last[info.AdapterId] = (info.Ssid, info.Bssid);
        }

        if (!known)
        {
            return;
        }

        if (previous.Ssid is not null && info.Ssid is not null && previous.Ssid != info.Ssid)
        {
            Add(info.AdapterId, WirelessEventKind.NetworkChanged, $"{previous.Ssid} -> {info.Ssid}");
        }
        else if (previous.Bssid is { } before && info.Bssid is { } after && before != after)
        {
            Add(info.AdapterId, WirelessEventKind.AccessPointChanged, $"{before} -> {after}");
        }
    }

    public IReadOnlyList<WirelessEvent> Get(string adapterId)
    {
        lock (_gate)
        {
            return _events.TryGetValue(adapterId, out var list) ? [.. list] : [];
        }
    }
}

public static class WirelessFormat
{
    public static int? Channel(int frequencyMhz) => frequencyMhz switch
    {
        2484 => 14,
        >= 2412 and <= 2472 => (frequencyMhz - 2407) / 5,
        >= 5160 and <= 5885 => (frequencyMhz - 5000) / 5,
        5935 => 2,
        >= 5955 and <= 7115 => (frequencyMhz - 5950) / 5,
        _ => null,
    };

    public static string? Band(int frequencyMhz) => frequencyMhz switch
    {
        >= 2400 and < 2500 => "2.4 GHz",
        >= 5150 and < 5925 => "5 GHz",
        >= 5925 and <= 7125 => "6 GHz",
        _ => null,
    };

    /// <summary>DOT11_PHY_TYPE.</summary>
    public static string? Standard(int phyType) => phyType switch
    {
        2 => "802.11 DSSS",
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "802.11n (Wi-Fi 4)",
        8 => "802.11ac (Wi-Fi 5)",
        9 => "802.11ad",
        10 => "802.11ax (Wi-Fi 6)",
        11 => "802.11be (Wi-Fi 7)",
        _ => null,
    };

    /// <summary>DOT11_AUTH_ALGORITHM.</summary>
    public static string? Security(int algorithm) => algorithm switch
    {
        1 => "Open (no encryption)",
        2 => "WEP (shared key)",
        3 => "WPA-Enterprise",
        4 => "WPA-Personal",
        6 => "WPA2-Enterprise",
        7 => "WPA2-Personal",
        8 => "WPA3-Enterprise 192-bit",
        9 => "WPA3-Personal",
        10 => "Enhanced Open (OWE)",
        11 => "WPA3-Enterprise",
        _ => null,
    };
}
