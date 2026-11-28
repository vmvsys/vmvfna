using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record AdapterChoice(string Id, string Display, bool Eligible)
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

    public string Description => Profile.Description;

    public bool IsActive => State == ProfileState.Active;

    public bool IsProblem => State is ProfileState.Failed or ProfileState.Blocked;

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
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _refreshTimer;
    private int _refreshVersion;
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
    private string _configurationStatus = "Automatic configuration is stopped.";

    [ObservableProperty]
    private string? _configurationError;

    [ObservableProperty]
    private string? _adapterWarning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _recoveryNotice;

    [ObservableProperty]
    private int _deviceCount;

    [ObservableProperty]
    private string _newNetwork = string.Empty;

    [ObservableProperty]
    private string _newPrefix = "24";

    [ObservableProperty]
    private string _newHost = string.Empty;

    [ObservableProperty]
    private string _newDescription = string.Empty;

    public NetworkViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _refreshTimer.Start();
        services.Platform.Environment.Changed += (_, _) => Dispatcher.UIThread.Post(async () => await RefreshAsync());
        services.Settings.Changed += (_, _) => OnUi(SyncProfiles);
        services.Configuration.StatusChanged += (_, status) => OnUi(() => Apply(status));
        SyncProfiles();
    }

    public override string Title => "Network";

    public override string Icon => "M3,3H21V15H3Z M5,5V13H19V5Z M11,15H13V18H20V20H4V18H11Z";

    public ObservableCollection<AdapterChoice> Adapters { get; } = [];

    public ObservableCollection<ProfileRow> Profiles { get; } = [];

    public NetworkSnapshot Snapshot { get; private set; } = NetworkSnapshot.Empty;

    private bool CanStart => !IsRunning && SelectedAdapter is { Eligible: true };

    public void Warn(string message) => Fail(message);

    public async Task RefreshAsync()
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
            Fail($"Network state could not be read: {ex.Message}");
            return;
        }

        // A newer refresh has started while this one was reading.
        if (version != _refreshVersion)
        {
            return;
        }

        Snapshot = snapshot;
        UpdateAdapterList(snapshot);
        ShowAdapter(snapshot, owned);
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
            Info("All addresses added by this application have been removed.");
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
            Fail("The adapter has no address to scan yet.");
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
            Fail($"{profile.Subnet} is already in the list.");
            return;
        }

        var saveError = _services.Settings.Update(s => s.Profiles.Add(profile));
        if (saveError is null)
        {
            Info($"{profile.Subnet} added.");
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
                s.Profiles.Add(new SubnetProfile { Subnet = subnet, PreferredHostOffset = SubnetProfile.DefaultOffsetFor(subnet), Enabled = true, Description = "Added from scanner" });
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
            // Changing the adapter while running moves the added addresses to the newly selected one.
            if (IsRunning && value.Eligible)
            {
                await _services.Configuration.StartAsync(value.Id);
            }
            else if (IsRunning)
            {
                await StopAsync();
            }

            await RefreshAsync();
        });
    }

    partial void OnShowAllAdaptersChanged(bool value) => UpdateAdapterList(Snapshot);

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
        var choices = snapshot.Adapters
            .Where(a => a.Kind != AdapterKind.Loopback && (ShowAllAdapters || a.IsEligibleForConfiguration))
            .OrderByDescending(a => a.IsEligibleForConfiguration)
            .ThenByDescending(a => a.IsLinkUp)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(a => new AdapterChoice(
                a.Id,
                $"{a.Name} - {a.Description}{(a.IsEligibleForConfiguration ? string.Empty : "  (read only)")}",
                a.IsEligibleForConfiguration))
            .ToList();

        // A remembered adapter that is temporarily gone (USB adapter unplugged) stays selected.
        var current = SelectedAdapter?.Id ?? _services.Settings.Current.SelectedAdapterId;
        if (current is not null && choices.All(c => c.Id != current) && snapshot.FindAdapter(current) is null)
        {
            choices.Add(new AdapterChoice(current, "Selected adapter (not present or disabled)", true));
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
            ? $"{liveOwned} address(es) added by this application are still active."
            : null;

        if (adapter is null)
        {
            IsConnected = false;
            ConnectionStatus = Adapters.Count == 0 ? "No Ethernet adapter found" : "Not present or disabled";
            DhcpStatus = Ipv4Addresses = Gateway = Dns = Hardware = "-";
            AdapterWarning = null;
            return;
        }

        IsConnected = adapter.IsLinkUp;
        ConnectionStatus = adapter.IsLinkUp ? "Connected" : adapter.MediaConnected ? "Down" : "Cable disconnected";
        var baseAddresses = adapter.Addresses.Where(a => !OwnershipRules.IsOwned(owned, adapter.Id, a)).ToList();

        DhcpStatus = DescribeDhcp(adapter, baseAddresses);
        Ipv4Addresses = adapter.Addresses.Count == 0
            ? "None"
            : string.Join(Environment.NewLine, adapter.Addresses.Select(a => Describe(a, OwnershipRules.IsOwned(owned, adapter.Id, a))));
        Gateway = adapter.Gateways.Count == 0 ? "None" : string.Join(", ", adapter.Gateways);
        Dns = adapter.DnsServers.Count == 0 ? "None" : string.Join(", ", adapter.DnsServers);
        Hardware = string.Join("    ", new[]
        {
            adapter.Mac?.ToString(),
            adapter.IsLinkUp && adapter.LinkSpeedBitsPerSecond > 0 ? $"{adapter.LinkSpeedBitsPerSecond / 1_000_000:N0} Mbit/s" : null,
        }.Where(t => t is not null));
        AdapterWarning = !adapter.IsEligibleForConfiguration
            ? "This is not a physical Ethernet adapter. The application will never change it."
            : adapter.DadTransmits == 0
                ? "Windows address conflict detection is disabled on this adapter (DadTransmits = 0)."
                : null;
    }

    private string DescribeDhcp(AdapterSnapshot adapter, List<AdapterAddress> baseAddresses)
    {
        if (!adapter.DhcpEnabled)
        {
            return "Disabled (static)";
        }

        // While running, the service knows how long DHCP has been trying; otherwise only the present state is known.
        var status = _services.Configuration.Status;
        var running = status.Running && status.AdapterId == adapter.Id;
        var state = running
            ? status.Link
            : DhcpStateEvaluator.Evaluate(adapter, baseAddresses, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        return state switch
        {
            LinkState.WaitingForDhcp when !running => "Enabled - No DHCP address",
            LinkState.DhcpReady or LinkState.Apipa or LinkState.WaitingForDhcp or LinkState.NoDhcpLease =>
                $"Enabled - {DhcpStateEvaluator.Describe(state)}",
            _ => "Enabled",
        };
    }

    private static string Describe(AdapterAddress address, bool owned)
    {
        var origin = owned ? "added by this app"
            : address.Origin switch
            {
                AddressOrigin.Dhcp => "DHCP",
                AddressOrigin.LinkLocal => "APIPA",
                AddressOrigin.Manual => "manual",
                _ => "other",
            };
        var state = address.State == DadState.Preferred ? string.Empty : $", {address.State.ToString().ToLowerInvariant()}";
        return $"{address.Address}/{address.PrefixLength}  ({origin}{state})";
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
                ProfileState.Active => $"Active: {item.Address}",
                ProfileState.Pending => "Checking address...",
                ProfileState.Blocked => $"Skipped: {item.Detail}",
                ProfileState.Failed => $"Failed: {item.Detail}",
                _ => item.Detail,
            };
        }

        if (!status.Busy)
        {
            Dispatcher.UIThread.Post(async () => await RefreshAsync());
        }
    }
}
