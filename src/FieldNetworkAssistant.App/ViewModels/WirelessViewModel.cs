using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>Wi-Fi specific details of the selected adapter, kept apart from the generic IP information.</summary>
public sealed partial class WirelessViewModel(AppServices services, IUserInterface ui, Func<Task> refresh) : ObservableObject
{
    private const string LocationSettings = "ms-settings:privacy-location";

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isAvailable;

    [ObservableProperty]
    private string? _notice;

    [ObservableProperty]
    private string _state = "-";

    [ObservableProperty]
    private string _network = "-";

    [ObservableProperty]
    private string _accessPoint = "-";

    [ObservableProperty]
    private string _signal = "-";

    [ObservableProperty]
    private string _radioChannel = "-";

    [ObservableProperty]
    private string _linkSpeed = "-";

    [ObservableProperty]
    private string _security = "-";

    [ObservableProperty]
    private string _events = "-";

    [ObservableProperty]
    private bool _canRequestName;

    [ObservableProperty]
    private bool _canStopReadingName;

    [ObservableProperty]
    private bool _isNameDenied;

    public void Hide() => IsVisible = false;

    public void Show(WirelessInfo info, IReadOnlyList<WirelessEvent> history)
    {
        var wanted = services.Settings.Current.ReadWirelessNetworkName;
        IsVisible = true;
        IsAvailable = info.IsAvailable;
        CanRequestName = info.IsAvailable && !wanted;
        CanStopReadingName = wanted;
        IsNameDenied = info.NameAccess == NetworkNameAccess.Denied;
        Notice = !info.IsAvailable
            ? L.F("{0} Address configuration, scanning and monitoring work normally.", info.UnavailableReason)
            : info.NameAccess == NetworkNameAccess.Denied
                ? L.T("Windows withholds the network name and access point until Location access is allowed (Settings > Privacy & security > Location).")
                : info.RadioOn == false
                    ? L.T("The Wi-Fi radio is switched off.")
                    : null;

        State = info.IsAvailable ? Describe(info.State) : "-";
        Network = Named(info, info.Ssid, wanted);
        var vendor = info.Bssid is { } bssid ? $"  {services.Vendors.Lookup(bssid).Name}" : string.Empty;
        AccessPoint = Named(info, info.Bssid?.ToString(), wanted) + vendor;
        Signal = Join(info.SignalPercent is { } s ? $"{s} %" : null, info.RssiDbm is { } r ? L.F("{0} dBm", r) : null);
        RadioChannel = Join(
            info.FrequencyMhz is { } f && WirelessFormat.Band(f) is { } band ? L.T(band) : null,
            info.Channel is { } c ? L.F("channel {0}", c) : null,
            info.FrequencyMhz is { } mhz ? L.F("{0} MHz", mhz) : null);
        LinkSpeed = Join(
            info.Standard,
            info.ReceiveKbps is > 0 and var rx ? L.F("receive {0} Mbit/s", rx / 1000) : null,
            info.TransmitKbps is > 0 and var tx ? L.F("transmit {0} Mbit/s", tx / 1000) : null);
        Security = Join(info.Security is { } security ? L.T(security) : null, info.EnterpriseAuthentication == true ? L.T("802.1X: the network may reject addresses it did not assign") : null);
        Events = history.Count == 0
            ? L.T("No connection changes seen since the application started.")
            : string.Join(Environment.NewLine, history.Take(5).Select(e => $"{e.Time:HH:mm:ss}  {Describe(e.Kind)}  {e.Detail}"));
    }

    [RelayCommand]
    private async Task ShowNetworkNameAsync()
    {
        // Reading these items may make Windows ask for Location access, so it happens only on this request.
        var error = services.Settings.Update(s => s.ReadWirelessNetworkName = true);
        await refresh();
        Notice = error ?? Notice;
    }

    [RelayCommand]
    private async Task HideNetworkNameAsync()
    {
        var error = services.Settings.Update(s => s.ReadWirelessNetworkName = false);
        await refresh();
        Notice = error ?? Notice;
    }

    [RelayCommand]
    private void OpenLocationSettings() => Notice = ui.Open(LocationSettings) ?? Notice;

    private static string Named(WirelessInfo info, string? value, bool wanted) => value
        ?? info.NameAccess switch
        {
            NetworkNameAccess.Denied => L.T("Not accessible (Location access is off)"),
            NetworkNameAccess.NotRequested when info.IsAvailable && !wanted => L.T("Not read (needs Windows Location access)"),
            _ => "-",
        };

    private static string Join(params string?[] parts)
    {
        var text = string.Join(",  ", parts.Where(p => !string.IsNullOrEmpty(p)));
        return text.Length == 0 ? "-" : text;
    }

    private static string Describe(WirelessState state) => state switch
    {
        WirelessState.Connected => L.T("Connected"),
        WirelessState.Disconnected => L.T("Not connected"),
        WirelessState.Associating => L.T("Associating"),
        WirelessState.Authenticating => L.T("Authenticating"),
        WirelessState.Discovering => L.T("Looking for the network"),
        WirelessState.Disconnecting => L.T("Disconnecting"),
        WirelessState.NotReady => L.T("Not ready"),
        WirelessState.AdHocNetworkFormed => L.T("Ad hoc network"),
        _ => L.T("Unknown"),
    };

    private static string Describe(WirelessEventKind kind) => kind switch
    {
        WirelessEventKind.Connected => L.T("Connected"),
        WirelessEventKind.Disconnected => L.T("Disconnected"),
        WirelessEventKind.RoamingStarted => L.T("Roaming started"),
        WirelessEventKind.RoamingEnded => L.T("Roaming finished"),
        WirelessEventKind.AccessPointChanged => L.T("Access point changed"),
        WirelessEventKind.NetworkChanged => L.T("Network changed"),
        _ => kind.ToString(),
    };
}
