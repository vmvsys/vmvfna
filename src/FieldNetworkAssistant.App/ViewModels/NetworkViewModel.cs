using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record AdapterChoice(string Id, string Display, bool Eligible, string Name = "")
{
    public override string ToString() => Display;
}

public sealed partial class ProfileRow : ObservableObject
{
    private readonly Action<Guid, bool> _toggle;
    private bool _updating;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsProblem))]
    private ProfileState _state = ProfileState.Disabled;

    public ProfileRow(SubnetProfile profile, Action<Guid, bool> toggle)
    {
        _toggle = toggle;
        Profile = profile;
        _isEnabled = profile.Enabled;
    }

    public SubnetProfile Profile { get; private set; }

    public string Subnet => Profile.Subnet.ToString();

    public string PreferredHost => Profile.PreferredAddress.ToString();

    public string Description => L.T(Profile.Description);

    public bool IsActive => State == ProfileState.Active;

    public bool IsProblem => State is ProfileState.Failed or ProfileState.Blocked;

    public void Relocalize()
    {
        Status = string.Empty;
        OnPropertyChanged(string.Empty);
    }

    public void Update(SubnetProfile profile)
    {
        _updating = true;
        Profile = profile;
        IsEnabled = profile.Enabled;
        _updating = false;
        OnPropertyChanged(string.Empty);
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_updating)
        {
            _toggle(Profile.Id, value);
        }
    }
}

public sealed partial class NetworkViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly MainViewModel _main;
    private bool _refreshingWireless;
    private readonly DispatcherTimer _refreshTimer;
    private int _refreshVersion;
    private Task _latestRefresh = Task.CompletedTask;
    private bool _updatingAdapters;

    [ObservableProperty]
    private AdapterChoice? _selectedAdapter;

    [ObservableProperty]
    private bool _showAllAdapters;

    [ObservableProperty]
    private string _connectionStatus = "-";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _dhcpStatus = "-";

    [ObservableProperty]
    private string _ipv4Addresses = "-";

    [ObservableProperty]
    private string _gateway = "-";

    [ObservableProperty]
    private string _dns = "-";

    [ObservableProperty]
    private string _hardware = "-";

    [ObservableProperty]
    private string _configurationStatus = L.T("Automatic configuration is stopped.");

    [ObservableProperty]
    private string? _configurationError;

    [ObservableProperty]
    private string? _adapterWarning;

    [ObservableProperty]
    private string _interfaceType = "-";

    [ObservableProperty]
    private string? _sharedSubnetNote;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _recoveryNotice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DevicesText))]
    private int _deviceCount;

    [ObservableProperty]
    private string _newNetwork = string.Empty;

    [ObservableProperty]
    private string _newPrefix = "24";

    [ObservableProperty]
    private string _newHost = string.Empty;

    [ObservableProperty]
    private string _newDescription = string.Empty;

    public NetworkViewModel(AppServices services, IUserInterface ui, MainViewModel main)
    {
        _services = services;
        _ui = ui;
        _main = main;
        Wireless = new WirelessViewModel(services, ui, RefreshAsync);
        services.Platform.Wireless.Changed += (_, _) => Dispatcher.UIThread.Post(async () => await RefreshAsync());
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _refreshTimer.Start();
        services.Platform.Environment.Changed += (_, _) => Dispatcher.UIThread.Post(async () => await RefreshAsync());
        services.Settings.Changed += (_, _) => OnUi(SyncProfiles);
        services.Configuration.StatusChanged += (_, status) => OnUi(() => Apply(status));
        SyncProfiles();
    }

    public override string Title => L.T("Network interfaces");

    public override string Icon => "M3,3H21V15H3Z M5,5V13H19V5Z M11,15H13V18H20V20H4V18H11Z";

    public ObservableCollection<AdapterChoice> Adapters { get; } = [];

    public WirelessViewModel Wireless { get; }

    private AdapterPolicy Policy => new(_services.Settings.Current.AllowVirtualAdapters);

    public ObservableCollection<ProfileRow> Profiles { get; } = [];

    public NetworkSnapshot Snapshot { get; private set; } = NetworkSnapshot.Empty;

    /// <summary>The network was read again; interfaces and addresses may have changed.</summary>
    public event EventHandler? SnapshotChanged;

    private bool CanStart => !IsRunning && SelectedAdapter is { Eligible: true };

    /// <summary>Start on launch applies only to an adapter the user chose, never to one picked automatically.</summary>
    public bool IsSelectionChosenByUser => SelectedAdapter?.Id == _services.Settings.Current.SelectedAdapterId;

    public void Warn(string message) => Fail(message);

    public string DevicesText => L.F("Devices in inventory: {0}", DeviceCount);

    public override void Relocalize()
    {
        base.Relocalize();
        ConfigurationError = null;
        foreach (var row in Profiles)
        {
            row.Relocalize();
        }

        OnPropertyChanged(nameof(DevicesText));
        if (_services.Configuration.IsRunning)
        {
            // The service reports its state again, in the new language.
            _services.Configuration.Retry();
        }
        else
        {
            ConfigurationStatus = L.T("Automatic configuration is stopped.");
        }

        Dispatcher.UIThread.Post(async () => await RefreshAsync());
    }

    /// <summary>Reads the network again. When the returned task completes, the screen shows what was read.</summary>
    public Task RefreshAsync() => _latestRefresh = ReadNetworkAsync();

    private async Task ReadNetworkAsync()
    {
        var version = ++_refreshVersion;
        NetworkSnapshot snapshot;
        IReadOnlyList<OwnedAddress> owned;
        try
        {
            snapshot = await Task.Run(_services.Platform.Environment.Capture);
            owned = await _services.Platform.Broker.GetOwnedAsync();
        }
        catch (Exception ex)
        {
            _services.Log.Error("Network state could not be read", ex);
            Fail(L.F("Network state could not be read: {0}", ex.Message));
            return;
        }

        // A newer refresh has started while this one was reading; its result is the one to show and to wait for.
        if (version != _refreshVersion)
        {
            await _latestRefresh;
            return;
        }

        Snapshot = snapshot;
        UpdateAdapterList(snapshot);
        ShowAdapter(snapshot, owned);
        SnapshotChanged?.Invoke(this, EventArgs.Empty);
        await ShowWirelessAsync(snapshot);
    }

    private async Task ShowWirelessAsync(NetworkSnapshot snapshot)
    {
        var adapter = snapshot.FindAdapter(SelectedAdapter?.Id);
        if (adapter is not { Category: InterfaceCategory.WiFi })
        {
            Wireless.Hide();
            return;
        }

        if (_refreshingWireless)
        {
            return;
        }

        _refreshingWireless = true;
        try
        {
            var includeName = _services.Settings.Current.ReadWirelessNetworkName;
            var info = await Task.Run(() => _services.Platform.Wireless.Query(adapter.Id, includeName));
            if (SelectedAdapter?.Id == adapter.Id)
            {
                Wireless.Show(info, _services.Platform.Wireless.History(adapter.Id));
            }
        }
        catch (Exception ex)
        {
            // Wi-Fi details are optional; nothing else may depend on them.
            _services.Log.Error("Wi-Fi information could not be read", ex);
            Wireless.Show(Core.Wireless.WirelessInfo.Unavailable(adapter.Id, L.T("Wi-Fi information could not be read.")), []);
        }
        finally
        {
            _refreshingWireless = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        ConfigurationError = null;
        var result = await _services.Configuration.StartAsync(SelectedAdapter!.Id);
        IsRunning = result.IsSuccess;
        if (!result.IsSuccess)
        {
            ConfigurationError = result.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private async Task StopAsync()
    {
        var result = await _services.Configuration.StopAsync(removeAddresses: true);
        IsRunning = false;
        if (!result.IsSuccess)
        {
            ConfigurationError = result.Message;
        }

        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RemoveAddedAsync()
    {
        ConfigurationError = null;
        var result = IsRunning
            ? await _services.Configuration.StopAsync(removeAddresses: true)
            : await _services.Platform.Broker.RemoveAllAsync();
        IsRunning = false;
        if (result.IsSuccess)
        {
            Info(L.T("All addresses added by this application have been removed."));
        }
        else
        {
            ConfigurationError = result.Message;
        }

        await RefreshAsync();
    }

    [RelayCommand]
    private void Retry() => _services.Configuration.Retry();

    [RelayCommand]
    private void Scan(ProfileRow? row)
    {
        if (row is not null)
        {
            _main.OpenScanner(row.Profile.Subnet);
        }
    }

    [RelayCommand]
    private void ScanLocal()
    {
        var local = Snapshot.FindAdapter(SelectedAdapter?.Id)?.Addresses
            .Where(a => !a.IsLinkLocal)
            .OrderBy(a => a.Origin != AddressOrigin.Dhcp)
            .FirstOrDefault();
        var subnet = local?.Subnet ?? Profiles.FirstOrDefault(p => p.IsEnabled)?.Profile.Subnet;
        if (subnet is not { } target)
        {
            Fail(L.T("The adapter has no address to scan yet."));
            return;
        }

        // Large DHCP networks are scanned around the laptop's own address.
        _main.OpenScanner(target.PrefixLength < 24 && local is not null ? new Ipv4Subnet(local.Address, 24) : target);
    }

    [RelayCommand]
    private void AddProfile()
    {
        if (!SubnetProfile.TryCreate(NewNetwork, NewPrefix, NewHost, NewDescription, enabled: true, out var profile, out var error))
        {
            Fail(error);
            return;
        }

        if (_services.Settings.Current.Profiles.Any(p => p.Subnet == profile.Subnet))
        {
            Fail(L.F("{0} is already in the list.", profile.Subnet));
            return;
        }

        var saveError = _services.Settings.Update(s => s.Profiles.Add(profile));
        if (saveError is null)
        {
            Info(L.F("{0} added.", profile.Subnet));
            NewNetwork = NewHost = NewDescription = string.Empty;
        }
        else
        {
            Fail(saveError);
        }
    }

    /// <summary>Selects the subnet (creating a profile if needed) and makes sure configuration is running.</summary>
    public async Task EnsureSubnetAsync(Ipv4Subnet subnet)
    {
        Fail(_services.Settings.Update(s =>
        {
            var index = s.Profiles.FindIndex(p => p.Subnet == subnet);
            if (index >= 0)
            {
                s.Profiles[index] = s.Profiles[index] with { Enabled = true };
            }
            else
            {
                s.Profiles.Add(new SubnetProfile { Subnet = subnet, PreferredHostOffset = SubnetProfile.DefaultOffsetFor(subnet), Enabled = true, Description = L.T("Added from scanner") });
            }
        }));

        if (IsRunning)
        {
            _services.Configuration.Retry();
        }
        else if (StartCommand.CanExecute(null))
        {
            await StartCommand.ExecuteAsync(null);
        }
    }

    partial void OnSelectedAdapterChanged(AdapterChoice? value)
    {
        StartCommand.NotifyCanExecuteChanged();
        if (_updatingAdapters || value is null)
        {
            return;
        }

        Fail(_services.Settings.Update(s => s.SelectedAdapterId = value.Id));
        Dispatcher.UIThread.Post(async () =>
        {
            // Addresses are only ever added to an interface the user has started configuration for.
            if (IsRunning && _services.Configuration.Status.AdapterId != value.Id)
            {
                await StopAsync();
                Info(L.F("Configuration stopped and the added addresses were removed. Press Start to configure '{0}'.", value.Name));
            }

            await RefreshAsync();
        });
    }

    partial void OnShowAllAdaptersChanged(bool value) => UpdateAdapterList(Snapshot);

    /// <summary>Selects the interface the activated site prefers, if it is present. Nothing is configured.</summary>
    public void SelectPreferredAdapter()
    {
        var preferred = _services.Settings.Current.SelectedAdapterId;
        if (Adapters.FirstOrDefault(a => string.Equals(a.Id, preferred, StringComparison.OrdinalIgnoreCase)) is { } choice)
        {
            SelectedAdapter = choice;
        }

        Message = null;
    }

    private void SyncProfiles()
    {
        var profiles = _services.Settings.Current.Profiles;
        for (var i = Profiles.Count - 1; i >= 0; i--)
        {
            if (profiles.All(p => p.Id != Profiles[i].Profile.Id))
            {
                Profiles.RemoveAt(i);
            }
        }

        for (var i = 0; i < profiles.Count; i++)
        {
            var row = Profiles.FirstOrDefault(r => r.Profile.Id == profiles[i].Id);
            if (row is null)
            {
                Profiles.Insert(Math.Min(i, Profiles.Count), new ProfileRow(profiles[i], Toggle));
            }
            else if (row.Profile != profiles[i])
            {
                row.Update(profiles[i]);
                if (!profiles[i].Enabled && !IsRunning)
                {
                    row.State = ProfileState.Disabled;
                    row.Status = string.Empty;
                }
            }
        }
    }

    private void Toggle(Guid id, bool enabled) => Fail(_services.Settings.Update(s =>
    {
        var index = s.Profiles.FindIndex(p => p.Id == id);
        if (index >= 0)
        {
            s.Profiles[index] = s.Profiles[index] with { Enabled = enabled };
        }
    }));

    private void UpdateAdapterList(NetworkSnapshot snapshot)
    {
        var policy = Policy;
        var choices = snapshot.Adapters
            .Where(a => a.Category != InterfaceCategory.Loopback && (ShowAllAdapters || policy.CanConfigure(a)))
            .OrderByDescending(policy.CanConfigure)
            .ThenByDescending(a => a.IsLinkUp)
            .ThenBy(a => a.Category)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AdapterChoice(
                a.Id,
                $"[{InterfaceClassifier.Describe(a.Category)}] {a.Name} - {a.Description}{(policy.CanConfigure(a) ? string.Empty : "  " + L.T("(not configurable)"))}",
                policy.CanConfigure(a),
                a.Name))
            .ToList();

        // A remembered adapter that is temporarily gone (USB adapter unplugged) stays selected.
        var current = SelectedAdapter?.Id ?? _services.Settings.Current.SelectedAdapterId;
        if (current is not null && choices.All(c => c.Id != current) && snapshot.FindAdapter(current) is null)
        {
            choices.Add(new AdapterChoice(current, L.T("Selected adapter (not present or disabled)"), true, L.T("selected adapter")));
        }

        _updatingAdapters = true;
        if (!choices.SequenceEqual(Adapters))
        {
            Adapters.Clear();
            foreach (var choice in choices)
            {
                Adapters.Add(choice);
            }
        }

        SelectedAdapter = Adapters.FirstOrDefault(c => c.Id == current)
                          ?? Adapters.FirstOrDefault(c => c.Eligible)
                          ?? Adapters.FirstOrDefault();
        _updatingAdapters = false;
    }

    private void ShowAdapter(NetworkSnapshot snapshot, IReadOnlyList<OwnedAddress> owned)
    {
        var adapter = snapshot.FindAdapter(SelectedAdapter?.Id);
        var liveOwned = snapshot.Adapters.Sum(a => a.Addresses.Count(x => OwnershipRules.IsOwned(owned, a.Id, x)));
        RecoveryNotice = !IsRunning && liveOwned > 0
            ? L.F("{0} address(es) added by this application are still active.", liveOwned)
            : null;

        ShowIpSwitch(adapter);
        if (adapter is null)
        {
            IsConnected = false;
            ConnectionStatus = Adapters.Count == 0 ? L.T("No network adapter found") : L.T("Not present or disabled");
            DhcpStatus = Ipv4Addresses = Gateway = Dns = Hardware = InterfaceType = "-";
            AdapterWarning = null;
            SharedSubnetNote = null;
            return;
        }

        IsConnected = adapter.IsLinkUp;
        ConnectionStatus = adapter.IsLinkUp ? L.T("Connected")
            : adapter.MediaConnected ? L.T("Down")
            : adapter.Category == InterfaceCategory.WiFi ? L.T("Not connected") : L.T("Cable disconnected");
        InterfaceType = InterfaceClassifier.Describe(adapter.Category);
        SharedSubnetNote = DescribeSharedSubnets(snapshot, adapter);
        var baseAddresses = adapter.Addresses.Where(a => !OwnershipRules.IsOwned(owned, adapter.Id, a)).ToList();

        DhcpStatus = DescribeDhcp(adapter, baseAddresses);
        Ipv4Addresses = adapter.Addresses.Count == 0
            ? L.T("None")
            : string.Join(Environment.NewLine, adapter.Addresses.Select(a => Describe(a, OwnershipRules.IsOwned(owned, adapter.Id, a))));
        Gateway = adapter.Gateways.Count == 0 ? L.T("None") : string.Join(", ", adapter.Gateways);
        Dns = adapter.DnsServers.Count == 0 ? L.T("None") : string.Join(", ", adapter.DnsServers);
        Hardware = string.Join("    ", new[]
        {
            adapter.Mac?.ToString(),
            adapter.IsLinkUp && adapter.LinkSpeedBitsPerSecond > 0 ? L.F("{0:N0} Mbit/s", adapter.LinkSpeedBitsPerSecond / 1_000_000) : null,
        }.Where(t => t is not null));
        AdapterWarning = Policy.Refusal(adapter) is { } refusal
            ? L.F("{0} It can still be inspected and scanned.", refusal)
            : adapter.DadTransmits == 0
                ? L.T("Windows address conflict detection is disabled on this adapter (DadTransmits = 0).")
                : null;
    }

    private static string? DescribeSharedSubnets(NetworkSnapshot snapshot, AdapterSnapshot selected)
    {
        var shared = snapshot.Adapters
            .Where(a => a.Id != selected.Id && a.IsLinkUp && a.Category != InterfaceCategory.Loopback)
            .Where(a => a.Addresses.Any(x => !x.IsLinkLocal && selected.Addresses.Any(y => !y.IsLinkLocal && y.Subnet.Overlaps(x.Subnet))))
            .Select(a => $"'{a.Name}'")
            .ToList();
        return shared.Count == 0
            ? null
            : L.F("{0} is on the same IP network. Scans, pings and monitoring use '{1}'; other programs, including a web browser, follow Windows routing and may use the other interface.", string.Join(", ", shared), selected.Name);
    }

    private string DescribeDhcp(AdapterSnapshot adapter, List<AdapterAddress> baseAddresses)
    {
        if (!adapter.DhcpEnabled)
        {
            return L.T("Disabled (static)");
        }

        // While running, the service knows how long DHCP has been trying; otherwise only the present state is known.
        var status = _services.Configuration.Status;
        var running = status.Running && status.AdapterId == adapter.Id;
        var state = running
            ? status.Link
            : DhcpStateEvaluator.Evaluate(adapter, baseAddresses, TimeSpan.Zero, TimeSpan.FromSeconds(1), Policy);
        return state switch
        {
            LinkState.WaitingForDhcp when !running => L.T("Enabled - No DHCP address"),
            LinkState.DhcpReady or LinkState.Apipa or LinkState.WaitingForDhcp or LinkState.NoDhcpLease =>
                L.F("Enabled - {0}", DhcpStateEvaluator.Describe(state)),
            _ => L.T("Enabled"),
        };
    }

    private static string Describe(AdapterAddress address, bool owned)
    {
        var origin = owned ? L.T("added by this app")
            : address.Origin switch
            {
                AddressOrigin.Dhcp => "DHCP",
                AddressOrigin.LinkLocal => "APIPA",
                AddressOrigin.Manual => L.T("manual"),
                _ => L.T("other"),
            };
        var state = address.State == DadState.Preferred ? string.Empty : $", {L.T(address.State.ToString().ToLowerInvariant())}";
        return $"{address.Address}/{address.PrefixLength}  ({L.T(origin)}{state})";
    }

    private void Apply(ConfigurationStatus status)
    {
        IsRunning = status.Running || (status.Busy && _services.Configuration.IsRunning);
        IsBusy = status.Busy;
        ConfigurationStatus = status.Message;
        ConfigurationError = status.Error;
        foreach (var row in Profiles)
        {
            var item = status.Profiles.FirstOrDefault(p => p.ProfileId == row.Profile.Id);
            row.State = item?.State ?? ProfileState.Disabled;
            row.Status = item is null ? string.Empty : item.State switch
            {
                ProfileState.Disabled => string.Empty,
                ProfileState.Active => L.F("Active: {0}", item.Address),
                ProfileState.Pending => L.T("Checking address..."),
                ProfileState.Blocked => L.F("Skipped: {0}", item.Detail),
                ProfileState.Failed => L.F("Failed: {0}", item.Detail),
                _ => item.Detail,
            };
        }

        if (!status.Busy)
        {
            Dispatcher.UIThread.Post(async () => await RefreshAsync());
        }
    }
}
