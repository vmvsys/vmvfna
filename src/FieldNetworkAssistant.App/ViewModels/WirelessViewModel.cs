using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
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
            ? $"{info.UnavailableReason} Address configuration, scanning and monitoring work normally."
            : info.NameAccess == NetworkNameAccess.Denied
                ? "Windows withholds the network name and access point until Location access is allowed (Settings > Privacy & security > Location)."
                : info.RadioOn == false
                    ? "The Wi-Fi radio is switched off."
                    : null;

        State = info.IsAvailable ? Describe(info.State) : "-";
        Network = Named(info, info.Ssid, wanted);
        var vendor = info.Bssid is { } bssid ? $"  {services.Vendors.Lookup(bssid).Name}" : string.Empty;
        AccessPoint = Named(info, info.Bssid?.ToString(), wanted) + vendor;
        Signal = Join(info.SignalPercent is { } s ? $"{s} %" : null, info.RssiDbm is { } r ? $"{r} dBm" : null);
        RadioChannel = Join(
            info.FrequencyMhz is { } f ? WirelessFormat.Band(f) : null,
            info.Channel is { } c ? $"channel {c}" : null,
            info.FrequencyMhz is { } mhz ? $"{mhz} MHz" : null);
        LinkSpeed = Join(
            info.Standard,
            info.ReceiveKbps is > 0 and var rx ? $"receive {rx / 1000} Mbit/s" : null,
            info.TransmitKbps is > 0 and var tx ? $"transmit {tx / 1000} Mbit/s" : null);
        Security = Join(info.Security, info.EnterpriseAuthentication == true ? "802.1X: the network may reject addresses it did not assign" : null);
        Events = history.Count == 0
            ? "No connection changes seen since the application started."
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
            NetworkNameAccess.Denied => "Not accessible (Location access is off)",
            NetworkNameAccess.NotRequested when info.IsAvailable && !wanted => "Not read (needs Windows Location access)",
            _ => "-",
        };

    private static string Join(params string?[] parts)
    {
        var text = string.Join(",  ", parts.Where(p => !string.IsNullOrEmpty(p)));
        return text.Length == 0 ? "-" : text;
    }

    private static string Describe(WirelessState state) => state switch
    {
        WirelessState.Connected => "Connected",
        WirelessState.Disconnected => "Not connected",
        WirelessState.Associating => "Associating",
        WirelessState.Authenticating => "Authenticating",
        WirelessState.Discovering => "Looking for the network",
        WirelessState.Disconnecting => "Disconnecting",
        WirelessState.NotReady => "Not ready",
        WirelessState.AdHocNetworkFormed => "Ad hoc network",
        _ => "Unknown",
    };

    private static string Describe(WirelessEventKind kind) => kind switch
    {
        WirelessEventKind.Connected => "Connected",
        WirelessEventKind.Disconnected => "Disconnected",
        WirelessEventKind.RoamingStarted => "Roaming started",
        WirelessEventKind.RoamingEnded => "Roaming finished",
        WirelessEventKind.AccessPointChanged => "Access point changed",
        WirelessEventKind.NetworkChanged => "Network changed",
        _ => kind.ToString(),
    };
}
