using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One line of the network table.</summary>
public sealed class WifiRow(SurveyEntry entry, string? vendor) : ObservableObject
{
    public SurveyEntry Entry { get; } = entry;

    public (MacAddress, int) Key => WifiSurvey.Key(Entry.Latest);

    public WifiAccessPoint AccessPoint => Entry.Latest;

    public string? VendorKey { get; } = vendor;

    public bool IsConnected { get; private set; }

    public string Mark => IsConnected ? "●" : string.Empty;

    public string Name => AccessPoint.Ssid ?? L.T("(hidden network)");

    public string Bssid => AccessPoint.Bssid.ToString();

    public string Maker => VendorKey is null ? string.Empty : L.T(VendorKey);

    public string Signal => Entry.HeardNow ? L.F("{0} dBm", AccessPoint.RssiDbm) : "-";

    /// <summary>Networks not heard in the last scan sort after all others.</summary>
    public int SignalSort => Entry.HeardNow ? AccessPoint.RssiDbm : AccessPoint.RssiDbm - 1000;

    public string Channel => AccessPoint.Channel?.ToString(CultureInfo.InvariantCulture) ?? "-";

    public int ChannelSort => AccessPoint.FrequencyMhz;

    public string Band => WifiViewModel.BandText(AccessPoint.Band);

    public string Width => L.F("{0} MHz", AccessPoint.WidthMhz);

    public int WidthSort => AccessPoint.WidthMhz;

    public string Standard => AccessPoint.Generation;

    public string Security => L.T(AccessPoint.Security) + (AccessPoint.Details.Wps ? ", WPS" : string.Empty);

    public bool IsWeak => AccessPoint.IsWeak;

    public string LastHeard => Entry.HeardNow ? L.T("Now") : Entry.LastSeen.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public bool IsStale => !Entry.HeardNow;

    public void Update(bool connected)
    {
        IsConnected = connected;
        OnPropertyChanged(string.Empty);
    }
}

public sealed record ChannelRow(string Channel, string Networks, string Strongest, double Load, string Note, bool IsRecommended);

/// <summary>The recommended channel of one band, as shown above the tabs.</summary>
public sealed record AdviceCard(string Band, string Channel, string Rating, bool IsClean, bool IsBusy, string Detail, string Current);

/// <summary>One line of the signal graph.</summary>
public sealed record SignalSeries(string Name, IReadOnlyList<SignalSample> Samples, int Color);

/// <summary>
/// Wi-Fi networks around the computer: a scan on request or in a loop, details of each access point, channel use,
/// signal over time, connecting, and the networks Windows has saved.
/// </summary>
public sealed partial class WifiViewModel : PageViewModel
{
    /// <summary>The position of the tab with the saved networks.</summary>
    public const int SavedTab = 3;

    private const string LocationSettings = "ms-settings:privacy-location";
    private const string WifiSettings = "ms-settings:network-wifi";
    private const int GraphedStrongest = 4;

    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly NetworkViewModel _network;
    private readonly Dictionary<(MacAddress, int), WifiRow> _all = [];
    private CancellationTokenSource? _stop;
    private Func<string>? _statusText;
    private string? _heardThrough;
    private bool _building;
    private (MacAddress, int)? _formFor;
    private bool _readingConnection;

    [ObservableProperty]
    private IReadOnlyList<AdapterChoice> _adapters = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    private AdapterChoice? _selectedAdapter;

    [ObservableProperty]
    private IReadOnlyList<Choice<int>> _intervals = [];

    [ObservableProperty]
    private Choice<int>? _selectedInterval;

    [ObservableProperty]
    private IReadOnlyList<Choice<WifiBand>> _bandFilters = [];

    [ObservableProperty]
    private Choice<WifiBand>? _selectedBandFilter;

    [ObservableProperty]
    private IReadOnlyList<Choice<WifiBand>> _graphBands = [];

    [ObservableProperty]
    private Choice<WifiBand>? _selectedGraphBand;

    [ObservableProperty]
    private string _search = string.Empty;

    [ObservableProperty]
    private bool _showHidden = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleLoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleScanCommand))]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    [NotifyPropertyChangedFor(nameof(ScanButtonText))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleLoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleScanCommand))]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    [NotifyPropertyChangedFor(nameof(ScanButtonText))]
    private bool _isLooping;

    /// <summary>The recommended channel of each band.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAdvice))]
    private IReadOnlyList<AdviceCard> _advice = [];

    /// <summary>Which network is the user's own and so is not counted as a neighbour.</summary>
    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _ownChoices = [];

    [ObservableProperty]
    private Choice<string>? _selectedOwn;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowKeyCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectProfileCommand))]
    private bool _isChangingConnection;

    [ObservableProperty]
    private bool _isLocationDenied;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private WifiRow? _selected;

    [ObservableProperty]
    private IReadOnlyList<Field> _selectedFields = [];

    [ObservableProperty]
    private string? _selectedNote;

    [ObservableProperty]
    private IReadOnlyList<WifiAccessPoint> _graphAccessPoints = [];

    [ObservableProperty]
    private WifiBand _graphBand = WifiBand.Band2400;

    [ObservableProperty]
    private MacAddress? _highlighted;

    [ObservableProperty]
    private IReadOnlyList<ChannelRow> _channels = [];

    [ObservableProperty]
    private string _recommendation = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<SignalSeries> _signals = [];

    public WifiViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _ui = ui;
        _network = network;
        View = new DataGridCollectionView(Rows);
        Connection = new WirelessViewModel(services, ui, RefreshConnectionAsync);
        BuildChoices();
        SetStatus(Prompt);
        ShowChannels();
    }

    public override string Title => "Wi-Fi";

    public override string Icon => "M12,17A2,2 0 1 0 12.01,17Z M12,12C9.8,12 7.9,12.9 6.5,14.3L8.3,16.1C9.2,15.2 10.5,14.6 12,14.6S14.8,15.2 15.7,16.1L17.5,14.3C16.1,12.9 14.2,12 12,12Z M12,7C8.4,7 5.2,8.5 2.9,10.8L4.7,12.6C6.6,10.7 9.1,9.6 12,9.6S17.4,10.7 19.3,12.6L21.1,10.8C18.8,8.5 15.6,7 12,7Z";

    /// <summary>The rows that pass the filters, in the order they were first heard unless the user sorts them.</summary>
    public ObservableCollection<WifiRow> Rows { get; } = [];

    public DataGridCollectionView View { get; }

    /// <summary>The state of the adapter's own connection.</summary>
    public WirelessViewModel Connection { get; }

    /// <summary>The page is the visible one; only then is the connection read.</summary>
    public bool IsShown { get; set; }

    public bool HasAdvice => Advice.Count > 0;

    public string LoopButtonText => IsLooping ? L.T("Stop loop") : L.T("Loop scan");

    public string ScanButtonText => IsScanning && !IsLooping ? L.T("Stop") : L.T("Scan");

    private bool CanToggleLoop => IsScanning ? IsLooping : SelectedAdapter is not null;

    private bool CanToggleScan => IsScanning ? !IsLooping : SelectedAdapter is not null;

    public override void Activate() => _ = RefreshConnectionAsync();

    public async Task RefreshConnectionAsync()
    {
        if (SelectedAdapter is not { } adapter)
        {
            Connection.Hide();
            return;
        }

        if (_readingConnection)
        {
            return;
        }

        _readingConnection = true;
        try
        {
            var includeName = _services.Settings.Current.ReadWirelessNetworkName;
            var info = await Task.Run(() => _services.Platform.Wireless.Query(adapter.Id, includeName));
            if (SelectedAdapter?.Id == adapter.Id)
            {
                Connection.Show(info, _services.Platform.Wireless.History(adapter.Id));
            }
        }
        catch (Exception ex)
        {
            // Wi-Fi details are optional; nothing else may depend on them.
            _services.Log.Error("Wi-Fi information could not be read", ex);
            Connection.Show(WirelessInfo.Unavailable(adapter.Id, L.T("Wi-Fi information could not be read.")), []);
        }
        finally
        {
            _readingConnection = false;
        }
    }
    public bool HasSelection => Selected is not null;

    /// <summary>Tests shorten the pause between the scans of a loop.</summary>
    public TimeSpan? Pause { get; set; }

    private bool CanScan => !IsScanning && SelectedAdapter is not null;

    private static Func<string> Prompt => () => L.T("Press Scan to look for Wi-Fi networks.");

    private WifiScanResult? Last => _services.WifiSurvey.Last;

    public static string BandText(WifiBand band) => band switch
    {
        WifiBand.Band2400 => L.T("2.4 GHz"),
        WifiBand.Band5 => L.T("5 GHz"),
        WifiBand.Band6 => L.T("6 GHz"),
        _ => "-",
    };

    /// <summary>Follows the Wi-Fi adapters of the computer. Returns whether there is at least one.</summary>
    public bool Update(NetworkSnapshot snapshot)
    {
        var present = snapshot.Adapters
            .Where(a => a.Category == InterfaceCategory.WiFi)
            .Select(a => new AdapterChoice(a.Id, a.Name, true, a.Name))
            .ToList();
        if (!present.Select(a => (a.Id, a.Display)).SequenceEqual(Adapters.Select(a => (a.Id, a.Display))))
        {
            var selected = SelectedAdapter?.Id ?? _network.SelectedAdapter?.Id;
            Adapters = present;
            SelectedAdapter = present.FirstOrDefault(a => a.Id == selected) ?? present.FirstOrDefault();
        }

        if (present.Count == 0)
        {
            _stop?.Cancel();
        }

        DisconnectCommand.NotifyCanExecuteChanged();
        ToggleLoopCommand.NotifyCanExecuteChanged();
        ToggleScanCommand.NotifyCanExecuteChanged();
        if (IsShown)
        {
            _ = RefreshConnectionAsync();
        }

        return present.Count > 0;
    }

    partial void OnSelectedAdapterChanged(AdapterChoice? value)
    {
        // What one adapter heard does not describe what another one hears.
        if (value is not null && _heardThrough is not null && value.Id != _heardThrough)
        {
            Clear();
        }
        else if (value is not null && _savedFor is not null && value.Id != _savedFor)
        {
            ForgetProfiles();
        }

        ToggleLoopCommand.NotifyCanExecuteChanged();
        ToggleScanCommand.NotifyCanExecuteChanged();
        if (IsShown)
        {
            _ = RefreshConnectionAsync();
        }
    }

    public override void Relocalize()
    {
        base.Relocalize();
        HidePassword();
        BuildChoices();
        OnPropertyChanged(nameof(LoopButtonText));
        OnPropertyChanged(nameof(ScanButtonText));
        Status = _statusText?.Invoke() ?? string.Empty;
        Rebuild();
        ShowProfiles();
    }

    private void BuildChoices()
    {
        _building = true;
        var interval = SelectedInterval?.Value ?? 5;
        Intervals = new[] { 5, 10, 30, 60 }.Select(s => new Choice<int>(s, L.F("{0} s", s))).ToList();
        SelectedInterval = Intervals.First(c => c.Value == interval);

        var filter = SelectedBandFilter?.Value ?? WifiBand.Unknown;
        BandFilters = new[] { WifiBand.Unknown, WifiBand.Band2400, WifiBand.Band5, WifiBand.Band6 }
            .Select(b => new Choice<WifiBand>(b, b == WifiBand.Unknown ? L.T("All bands") : BandText(b)))
            .ToList();
        SelectedBandFilter = BandFilters.First(c => c.Value == filter);

        var graph = SelectedGraphBand?.Value ?? WifiBand.Band2400;
        GraphBands = new[] { WifiBand.Band2400, WifiBand.Band5, WifiBand.Band6 }.Select(b => new Choice<WifiBand>(b, BandText(b))).ToList();
        SelectedGraphBand = GraphBands.First(c => c.Value == graph);
        _building = false;
    }

    partial void OnSearchChanged(string value) => Rebuild();

    partial void OnShowHiddenChanged(bool value) => Rebuild();

    partial void OnSelectedBandFilterChanged(Choice<WifiBand>? value)
    {
        if (_building || value is null)
        {
            return;
        }

        if (value.Value != WifiBand.Unknown)
        {
            SelectedGraphBand = GraphBands.First(c => c.Value == value.Value);
        }

        Rebuild();
    }

    partial void OnSelectedGraphBandChanged(Choice<WifiBand>? value)
    {
        if (!_building && value is not null)
        {
            ShowChannels();
        }
    }

    partial void OnSelectedChanged(WifiRow? value)
    {
        if (_building)
        {
            return;
        }

        ShowSelected();
        Highlighted = value?.AccessPoint.Bssid;
        ShowSignals();
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task ScanAsync() => RunAsync(loop: false);

    [RelayCommand(CanExecute = nameof(CanScan))]
    private Task LoopAsync() => RunAsync(loop: true);

    [RelayCommand(CanExecute = nameof(IsScanning))]
    public void Stop() => _stop?.Cancel();

    /// <summary>The loop button starts the loop and, pressed again, stops it.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleLoop))]
    private void ToggleLoop()
    {
        if (IsScanning)
        {
            Stop();
        }
        else
        {
            LoopCommand.Execute(null);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleScan))]
    private void ToggleScan()
    {
        if (IsScanning)
        {
            Stop();
        }
        else
        {
            ScanCommand.Execute(null);
        }
    }

    private async Task RunAsync(bool loop)
    {
        if (SelectedAdapter is not { } adapter)
        {
            return;
        }

        Fail(null);
        IsLocationDenied = false;
        IsLooping = loop;
        IsScanning = true;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        SetStatus(() => L.F("Scanning through '{0}'...", adapter.Name));
        try
        {
            do
            {
                if (!await ScanOnceAsync(adapter, stop.Token) || !loop)
                {
                    break;
                }

                await Task.Delay(Pause ?? TimeSpan.FromSeconds(SelectedInterval?.Value ?? 5), stop.Token);
            }
            while (!stop.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The user stopped the scan; what was heard stays.
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("The Wi-Fi scan failed", ex);
            Fail(L.F("The Wi-Fi scan failed: {0}", ex.Message));
        }
        finally
        {
            _stop = null;
            IsScanning = false;
            IsLooping = false;
            if (_services.WifiSurvey.Last is { } heard && _heardThrough == adapter.Id)
            {
                _services.KeepResult(Core.Sites.ResultMaps.Wifi(adapter.Name, heard.AccessPoints));
            }
            if (Last is null)
            {
                SetStatus(Prompt);
            }
            else
            {
                SetStatus(Summary);
            }
        }
    }

    /// <summary>One scan. False when there is no point in scanning again.</summary>
    private async Task<bool> ScanOnceAsync(AdapterChoice adapter, CancellationToken token)
    {
        var result = await _services.Platform.WifiScanner.ScanAsync(adapter.Id, token);
        if (token.IsCancellationRequested || SelectedAdapter?.Id != adapter.Id)
        {
            return false;
        }

        if (result.LocationDenied)
        {
            IsLocationDenied = true;
            Fail(L.T("Windows does not let programs see Wi-Fi networks until Location access is allowed (Settings > Privacy & security > Location, including access for desktop apps)."));
            return false;
        }

        if (result.Problem is { } problem)
        {
            Fail(problem);
            return false;
        }

        _heardThrough = adapter.Id;
        _services.WifiSurvey.Add(result);
        Rebuild();
        if (IsScanning)
        {
            SetStatus(Summary);
        }

        return true;
    }

    private string Summary()
    {
        if (Last is not { } last)
        {
            return Prompt();
        }

        int In(WifiBand band) => last.AccessPoints.Count(a => a.Band == band);
        var text = L.F(
            "Scan {0} at {1}: {2} access points heard (2.4 GHz: {3}, 5 GHz: {4}, 6 GHz: {5}).",
            _services.WifiSurvey.Scans,
            last.Time.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            last.AccessPoints.Count,
            In(WifiBand.Band2400),
            In(WifiBand.Band5),
            In(WifiBand.Band6));
        if (ConnectedEntry(last) is { } connected)
        {
            text += " " + L.F("Connected to '{0}'.", connected.Latest.Ssid ?? connected.Latest.Bssid.ToString());
        }

        if (!last.IsFresh)
        {
            text += " " + L.T("Windows did not complete a new scan; the list may be older.");
        }

        if (IsScanning)
        {
            text += " " + L.T("Scanning continues.");
        }

        return text;
    }

    private SurveyEntry? ConnectedEntry(WifiScanResult last) => last.ConnectedBssid is { } bssid
        ? _services.WifiSurvey.Entries.FirstOrDefault(e => e.Latest.Bssid == bssid && e.HeardNow)
        : null;

    private bool Passes(WifiRow row)
    {
        var accessPoint = row.AccessPoint;
        if (SelectedBandFilter is { Value: not WifiBand.Unknown } band && accessPoint.Band != band.Value)
        {
            return false;
        }

        if (!ShowHidden && accessPoint.Ssid is null)
        {
            return false;
        }

        var wanted = Search.Trim();
        return wanted.Length == 0
               || row.Name.Contains(wanted, StringComparison.CurrentCultureIgnoreCase)
               || row.Bssid.Contains(wanted.Replace('-', ':'), StringComparison.OrdinalIgnoreCase)
               || row.Maker.Contains(wanted, StringComparison.CurrentCultureIgnoreCase);
    }

    private void Rebuild()
    {
        var connected = Last?.ConnectedBssid;
        var selected = Selected?.Key;

        // The table may clear the selection while its rows move.
        _building = true;
        foreach (var entry in _services.WifiSurvey.Entries.OrderByDescending(e => e.HeardNow).ThenByDescending(e => e.Latest.RssiDbm).ToList())
        {
            var key = WifiSurvey.Key(entry.Latest);
            if (!_all.TryGetValue(key, out var row) || row.Entry != entry)
            {
                _all[key] = row = new WifiRow(entry, _services.VendorName(entry.Latest.Bssid));
            }

            row.Update(entry.HeardNow && entry.Latest.Bssid == connected);
            var shown = Rows.Contains(row);
            if (Passes(row) != shown)
            {
                if (shown)
                {
                    Rows.Remove(row);
                }
                else
                {
                    Rows.Add(row);
                }
            }
        }

        // Keeps a sort order chosen by the user up to date; not while something is being typed beside the table,
        // because reordering takes the keyboard away.
        if (View.SortDescriptions.Count > 0 && Password.Length == 0 && NetworkName.Length == 0)
        {
            View.Refresh();
        }

        Selected = selected is { } wanted ? Rows.FirstOrDefault(r => r.Key == wanted) : null;
        _building = false;

        ShowSelected();
        OnPropertyChanged(nameof(Selected));
        Highlighted = Selected?.AccessPoint.Bssid;
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        ShowChannels();
        ShowSignals();
    }

    private WifiNetwork? NetworkOf(WifiAccessPoint accessPoint) => accessPoint.Ssid is null
        ? null
        : Last?.Networks
            .Where(n => n.Ssid == accessPoint.Ssid)
            .OrderByDescending(n => n.IsConnected)
            .ThenByDescending(n => n.ProfileName is not null)
            .FirstOrDefault();

    private void ShowSelected()
    {
        ShowJoinForm();
        if (Selected is not { } row)
        {
            SelectedFields = [];
            SelectedNote = null;
            return;
        }

        var a = row.AccessPoint;
        var d = a.Details;
        var network = NetworkOf(a);
        string Yes(bool value) => value ? L.T("Yes") : L.T("No");
        var unknown = L.T("Not reported");
        var fields = new List<Field>
        {
            new(L.T("Network (SSID)"), row.Name),
            new(L.T("Access point"), row.Bssid),
            new(L.T("Maker"), row.Maker),
            new(L.T("Signal"), L.F("{0} dBm", a.RssiDbm) + $", {a.Quality} %"),
            new(L.T("Strongest / weakest"), row.Entry.Strongest is { } max && row.Entry.Weakest is { } min ? L.F("{0} / {1} dBm", max, min) : unknown),
            new(L.T("Band and channel"), $"{row.Band}, {L.F("channel {0}", row.Channel)}"),
            new(L.T("Channel width"), row.Width),
            new(L.T("Frequency"), a.CenterMhz == a.FrequencyMhz ? L.F("{0} MHz", a.FrequencyMhz) : L.F("{0} MHz, block centred at {1} MHz", a.FrequencyMhz, a.CenterMhz)),
            new(L.T("Standard"), a.Generation),
            new(L.T("Highest possible rate"), a.MaxRateMbps is { } rate ? L.F("{0} Mbit/s", rate) : unknown),
            new(L.T("Spatial streams"), d.Streams > 0 ? d.Streams.ToString(CultureInfo.InvariantCulture) : unknown),
            new(L.T("Security"), L.T(a.Security)),
        };
        if (d.Authentication.Count > 0)
        {
            fields.Add(new(L.T("Authentication"), string.Join(", ", d.Authentication)));
        }

        if (d.Ciphers.Count > 0)
        {
            fields.Add(new(L.T("Encryption"), string.Join(", ", d.Ciphers)));
        }

        if (d.Rsn)
        {
            fields.Add(new(L.T("Protected management frames"), d.PmfRequired ? L.T("Required") : d.PmfCapable ? L.T("Supported") : L.T("No")));
        }

        fields.Add(new("WPS", !d.Wps ? L.T("Not announced") : d.WpsSetupLocked ? L.T("Announced, setup locked") : L.T("Announced")));
        var device = string.Join(", ", new[] { d.WpsManufacturer, d.WpsModel, d.WpsDeviceName }.Where(t => t is not null));
        if (device.Length > 0)
        {
            fields.Add(new(L.T("Announced device"), device));
        }

        fields.Add(new(L.T("Connected clients"), d.Stations?.ToString(CultureInfo.InvariantCulture) ?? unknown));
        fields.Add(new(L.T("Channel busy"), d.ChannelBusyPercent is { } busy ? $"{busy} %" : unknown));
        fields.Add(new(L.T("Roaming support"), string.Join(", ", new[]
        {
            d.RadioMeasurement ? "802.11k" : null,
            d.FastTransition ? "802.11r" : null,
            d.TransitionManagement ? "802.11v" : null,
        }.Where(t => t is not null)) is { Length: > 0 } roaming ? roaming : L.T("Not announced")));
        fields.Add(new(L.T("Beacon interval"), a.BeaconInterval > 0 ? L.F("{0} ms", (a.BeaconInterval * 1.024).ToString("0", CultureInfo.InvariantCulture)) : unknown));
        fields.Add(new(L.T("Country code"), d.Country ?? unknown));
        if (a.IsAdHoc)
        {
            fields.Add(new(L.T("Ad hoc network"), Yes(true)));
        }

        fields.Add(new(L.T("First heard"), row.Entry.FirstSeen.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)));
        fields.Add(new(L.T("Last heard"), row.LastHeard));
        fields.Add(new(L.T("Saved Windows profile"), network?.ProfileName ?? L.T("None")));
        SelectedFields = fields;
        SelectedNote = a.IsWeak
            ? L.T("This network uses weak protection or none: others nearby may read the traffic.")
            : d.Wps && !d.WpsSetupLocked ? L.T("WPS is announced. Its PIN method is a known weakness; consider switching WPS off on the access point.") : null;
    }

    private const string OwnConnected = "";
    private const string OwnNone = "\u0001";

    partial void OnSelectedOwnChanged(Choice<string>? value)
    {
        if (!_building && value is not null)
        {
            ShowChannels();
        }
    }

    /// <summary>The networks that can be chosen as the own one; the connected one is the default.</summary>
    private void ShowOwnChoices()
    {
        var selected = SelectedOwn?.Value ?? OwnConnected;
        var connected = Last is { } last ? ConnectedEntry(last)?.Latest.Ssid : null;
        var choices = new List<Choice<string>>
        {
            new(OwnConnected, connected is null ? L.T("The connected network") : L.F("Connected: {0}", connected)),
            new(OwnNone, L.T("None: count every network")),
        };
        choices.AddRange((Last?.AccessPoints ?? [])
            .Select(a => a.Ssid)
            .OfType<string>()
            .Append(selected is OwnConnected or OwnNone ? null : selected)
            .OfType<string>()
            .Distinct()
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(name => new Choice<string>(name, name)));

        // Replacing the list clears the drop-down, so it happens only when something changed.
        var building = _building;
        _building = true;
        if (!choices.SequenceEqual(OwnChoices))
        {
            OwnChoices = choices;
        }

        SelectedOwn = OwnChoices.First(c => c.Value == selected);
        _building = building;
    }

    private IReadOnlyList<WifiAccessPoint> OwnAccessPoints(WifiScanResult last) => (SelectedOwn?.Value ?? OwnConnected) switch
    {
        OwnConnected => ChannelAnalysis.OwnNetwork(last.AccessPoints, last.ConnectedBssid),
        OwnNone => [],
        var name => ChannelAnalysis.OwnNetwork(last.AccessPoints, null, name),
    };

    private static string Describe(ChannelQuality quality) => quality switch
    {
        ChannelQuality.Clean => L.T("clean"),
        ChannelQuality.Good => L.T("good"),
        _ => L.T("busy"),
    };

    private AdviceCard Card(WifiBand band, WifiScanResult last, IReadOnlyList<WifiAccessPoint> own)
    {
        var advice = ChannelAnalysis.Advise(band, last.AccessPoints, own, last.ConnectedBssid)!;

        // An adapter without 6 GHz hears nothing there; proposing a channel would mislead.
        if (!advice.AnyHeard && band == WifiBand.Band6)
        {
            return new(BandText(band), "-", L.T("Nothing heard"), false, false, L.T("The adapter may not support this band."), string.Empty);
        }

        var best = advice.Best;
        var channel = L.F("channel {0}", best.Channel) + (best.CleanWidthMhz > 20 ? L.F(", up to {0} MHz", best.CleanWidthMhz) : string.Empty) + (best.IsDfs ? " (DFS)" : string.Empty);
        var detail = !advice.AnyHeard ? L.T("Nothing heard in this band.")
            : best.Networks == 0 ? L.T("No other networks on it.")
            : L.F("Other networks: {0}, strongest {1} dBm.", best.Networks, best.StrongestDbm);
        var current = advice.Current is not { } mine ? string.Empty
            : advice.KeepCurrent ? L.F("Your channel {0}: keep it.", mine.Channel)
            : L.F("Your channel now: {0} ({1}).", mine.Channel, Describe(mine.Quality));
        return new(BandText(band), channel, Describe(best.Quality), best.Quality == ChannelQuality.Clean, best.Quality == ChannelQuality.Busy, detail, current);
    }

    private void ShowChannels()
    {
        ShowOwnChoices();
        var band = SelectedGraphBand?.Value ?? WifiBand.Band2400;
        var heard = Last?.AccessPoints ?? [];
        GraphBand = band;
        GraphAccessPoints = heard.Where(a => a.Band == band).ToList();
        if (Last is not { } last)
        {
            Advice = [];
            Channels = [];
            Recommendation = L.T("Scan first to see how the channels are used.");
            return;
        }

        var own = OwnAccessPoints(last);
        Advice = new[] { WifiBand.Band2400, WifiBand.Band5, WifiBand.Band6 }.Select(b => Card(b, last, own)).ToList();
        var loads = ChannelAnalysis.Channels(band, heard.Except(own));
        var best = ChannelAnalysis.Recommend(loads);
        var scale = Math.Max(1, loads.Max(l => l.Score));
        Channels = loads.Select(l => new ChannelRow(
            l.Channel.ToString(CultureInfo.InvariantCulture),
            l.Networks.ToString(CultureInfo.InvariantCulture),
            l.StrongestDbm is { } dbm ? L.F("{0} dBm", dbm) : "-",
            l.Score / scale * 100,
            l.Channel == best?.Channel ? L.T("Recommended") : l.IsDfs ? L.T("DFS (radar detection)") : string.Empty,
            l.Channel == best?.Channel)).ToList();

        if (heard.All(a => a.Band != band))
        {
            Recommendation = L.F("No networks were heard in the {0} band. The adapter may not support it.", BandText(band));
        }
        else if (best is not null)
        {
            Recommendation = L.F("Least crowded here: channel {0} (overlapping networks: {1}).", best.Channel, best.Networks) + " "
                + (own.Count > 0 ? L.T("Your own network is not counted.") + " " : string.Empty)
                + L.T("An estimate from the networks heard at this place; it does not measure traffic or other interference.");
        }
    }

    private void ShowSignals()
    {
        var chosen = new List<SurveyEntry>();
        if (Selected is { } selected)
        {
            chosen.Add(selected.Entry);
        }

        if (Last is { } last && ConnectedEntry(last) is { } connected && !chosen.Contains(connected))
        {
            chosen.Add(connected);
        }

        var shown = Rows.Select(r => r.Entry).ToHashSet();
        chosen.AddRange(_services.WifiSurvey.Entries
            .Where(e => e.HeardNow && shown.Contains(e) && !chosen.Contains(e))
            .OrderByDescending(e => e.Latest.RssiDbm)
            .Take(GraphedStrongest)
            .ToList());
        Signals = chosen.Select((e, i) => new SignalSeries(
            $"{e.Latest.Ssid ?? L.T("(hidden network)")}  {e.Latest.Bssid}  ({BandText(e.Latest.Band)})",
            e.History.ToList(),
            i)).ToList();
    }

    private bool CanConnect => !IsChangingConnection && Selected is { IsConnected: false } row && NetworkOf(row.AccessPoint) is { ProfileName: not null, IsConnected: false };

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (SelectedAdapter is { } adapter && Selected is { } row && NetworkOf(row.AccessPoint) is { ProfileName: { } profile })
        {
            await ConnectWithAsync(adapter, profile);
        }
    }

    private async Task ConnectWithAsync(AdapterChoice adapter, string profile)
    {
        var message = L.F("'{0}' will connect '{1}' using the profile Windows has saved. An existing Wi-Fi connection of this adapter is ended, and connections through it are interrupted. Windows chooses the access point.", profile, adapter.Name);
        if (!await _ui.ConfirmAsync(L.T("Connect to the network"), message, L.T("Connect")))
        {
            return;
        }

        await ChangeConnectionAsync(
            adapter,
            () => _services.Platform.WifiScanner.ConnectAsync(adapter.Id, profile),
            L.F("Connecting to '{0}'...", profile),
            L.F("Connected to '{0}'.", profile));
    }

    private bool CanDisconnect => !IsChangingConnection && SelectedAdapter is { } adapter && _network.Snapshot.FindAdapter(adapter.Id) is { IsLinkUp: true };

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        if (SelectedAdapter is not { } adapter)
        {
            return;
        }

        var message = L.F("'{0}' will leave its Wi-Fi network. Connections through it are cut, including remote access over it. Windows may connect again by itself only when you or its settings ask for it.", adapter.Name);
        if (!await _ui.ConfirmAsync(L.T("Disconnect Wi-Fi"), message, L.T("Disconnect")))
        {
            return;
        }

        await ChangeConnectionAsync(
            adapter,
            () => _services.Platform.WifiScanner.DisconnectAsync(adapter.Id),
            L.T("Disconnecting..."),
            L.T("The disconnect request was sent."));
    }

    private async Task ChangeConnectionAsync(AdapterChoice adapter, Func<Task<string?>> change, string working, string done)
    {
        IsChangingConnection = true;
        Info(working);
        try
        {
            if (await change() is { } problem)
            {
                Fail(problem);
            }
            else
            {
                Info(done);
            }

            await _network.RefreshAsync();
            await ReloadProfilesAsync(adapter);

            // The table shows which access point is in use; a running loop will see it by itself.
            if (!IsScanning && Last is not null)
            {
                using var once = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var shown = (Message, IsError);
                await ScanOnceAsync(adapter, once.Token);
                if (!IsError)
                {
                    (Message, IsError) = shown;
                }

                SetStatus(Summary);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            _services.Log.Error("The Wi-Fi connection could not be changed", ex);
            Fail(L.F("The Wi-Fi connection could not be changed: {0}", ex.Message));
        }
        finally
        {
            IsChangingConnection = false;
            DisconnectCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private async Task CopyBssidAsync()
    {
        if (Selected is { } row)
        {
            await _ui.SetClipboardAsync(row.Bssid);
            Info(L.T("Access point address copied."));
        }
    }

    [RelayCommand]
    private void CloseDetails() => Selected = null;

    [RelayCommand]
    private void OpenLocationSettings() => Fail(_ui.Open(LocationSettings));

    [RelayCommand]
    private void OpenWifiSettings() => Fail(_ui.Open(WifiSettings));

    /// <summary>Forgets everything heard, for another site or adapter.</summary>
    public void Clear()
    {
        _stop?.Cancel();
        _services.WifiSurvey.Clear();
        _heardThrough = null;
        ForgetProfiles();
        _all.Clear();
        Rows.Clear();
        IsLocationDenied = false;
        SetStatus(Prompt);
        Rebuild();
    }

    private void SetStatus(Func<string> text)
    {
        _statusText = text;
        Status = text();
    }
}
