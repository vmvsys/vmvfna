using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed partial class SettingsViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly NetworkViewModel _network;

    private bool _buildingLanguages;

    [ObservableProperty]
    private IReadOnlyList<Choice<UiLanguage>> _languages = [];

    [ObservableProperty]
    private Choice<UiLanguage>? _selectedLanguage;

    [ObservableProperty]
    private SubnetProfile? _selectedProfile;

    [ObservableProperty]
    private string _profileNetwork = string.Empty;

    [ObservableProperty]
    private string _profilePrefix = "24";

    [ObservableProperty]
    private string _profileHost = string.Empty;

    [ObservableProperty]
    private string _profileDescription = string.Empty;

    [ObservableProperty]
    private bool _profileEnabled = true;

    [ObservableProperty]
    private PortProfile? _selectedPortProfile;

    [ObservableProperty]
    private string _portProfileName = string.Empty;

    [ObservableProperty]
    private string _portProfilePorts = string.Empty;

    [ObservableProperty]
    private decimal? _dhcpWaitSeconds;

    [ObservableProperty]
    private bool _checkNeighborCache;

    [ObservableProperty]
    private decimal? _dadTimeoutSeconds;

    [ObservableProperty]
    private decimal? _maxCandidates;

    [ObservableProperty]
    private decimal? _concurrency;

    [ObservableProperty]
    private decimal? _icmpTimeoutMs;

    [ObservableProperty]
    private decimal? _tcpTimeoutMs;

    [ObservableProperty]
    private decimal? _tcpConcurrency;

    [ObservableProperty]
    private decimal? _monitorIntervalSeconds;

    [ObservableProperty]
    private decimal? _monitorTimeoutMs;

    [ObservableProperty]
    private bool _startConfigurationOnLaunch;

    [ObservableProperty]
    private bool _removeAddressesOnExit;

    [ObservableProperty]
    private bool _launchAtSignIn;

    [ObservableProperty]
    private bool _rememberDiscoveredDevices;

    [ObservableProperty]
    private bool _allowVirtualAdapters;

    [ObservableProperty]
    private bool _readWirelessNetworkName;

    [ObservableProperty]
    private string _vendorInfo = string.Empty;

    [ObservableProperty]
    private bool _isUpdatingVendors;

    public SettingsViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _ui = ui;
        _network = network;
        services.Settings.Changed += (_, _) => OnUi(() =>
        {
            LoadLists();
            ReadWirelessNetworkName = _services.Settings.Current.ReadWirelessNetworkName;
        });
        BuildLanguages();
        LoadValues();
        LoadLists();
        ShowVendorInfo();
    }

    public override string Title => L.T("Settings");

    public override string Icon => "M10,2H14L14.6,5L17,6L19.6,4.4L22,7.6L20,10L20.4,12L23,13.4L21.4,17L18.6,16.4L17,18L17.4,21L14,22L12.6,19.4H11.4L10,22L6.6,21L7,18L5.4,16.4L2.6,17L1,13.4L3.6,12L4,10L2,7.6L4.4,4.4L7,6L9.4,5Z M12,9A3,3 0 1 0 12.01,9Z";

    public ObservableCollection<SubnetProfile> Profiles { get; } = [];

    public ObservableCollection<PortProfile> PortProfiles { get; } = [];

    public string DataDirectory => _services.DataDirectory;

    public string VersionText => BuildInfo.Display;

    public override void Relocalize()
    {
        base.Relocalize();
        BuildLanguages();

        // The lists are filled again so that built-in names are shown in the new language; the editors keep their text.
        var (profile, portProfile) = (SelectedProfile?.Id, SelectedPortProfile?.Id);
        var editor = (ProfileNetwork, ProfilePrefix, ProfileHost, ProfileDescription, ProfileEnabled, PortProfileName, PortProfilePorts);
        Profiles.Clear();
        PortProfiles.Clear();
        LoadLists();
        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == profile);
        SelectedPortProfile = PortProfiles.FirstOrDefault(p => p.Id == portProfile);
        (ProfileNetwork, ProfilePrefix, ProfileHost, ProfileDescription, ProfileEnabled, PortProfileName, PortProfilePorts) = editor;
        ShowVendorInfo();
    }

    /// <summary>The language is applied as soon as it is chosen.</summary>
    partial void OnSelectedLanguageChanged(Choice<UiLanguage>? value)
    {
        if (!_buildingLanguages && value is not null && value.Value != _services.Settings.Current.Language)
        {
            Fail(_services.Settings.Update(s => s.Language = value.Value));
        }
    }

    private void BuildLanguages()
    {
        _buildingLanguages = true;
        var current = _services.Settings.Current.Language;
        Languages =
        [
            new(UiLanguage.System, L.T("Automatic (Windows language)")),
            new(UiLanguage.English, "English"),
            new(UiLanguage.Russian, "Русский"),
        ];
        SelectedLanguage = Languages.First(l => l.Value == current);
        _buildingLanguages = false;
    }

    [RelayCommand]
    private void NewProfile()
    {
        SelectedProfile = null;
        ProfileNetwork = ProfileHost = ProfileDescription = string.Empty;
        ProfilePrefix = "24";
        ProfileEnabled = true;
    }

    [RelayCommand]
    private void SaveProfile()
    {
        if (!SubnetProfile.TryCreate(ProfileNetwork, ProfilePrefix, ProfileHost, ProfileDescription, ProfileEnabled, out var profile, out var error))
        {
            Fail(error);
            return;
        }

        var id = SelectedProfile?.Id ?? profile.Id;
        profile = profile with { Id = id };
        if (_services.Settings.Current.Profiles.Any(p => p.Id != id && p.Subnet == profile.Subnet))
        {
            Fail(L.F("{0} is already in the list.", profile.Subnet));
            return;
        }

        var saveError = _services.Settings.Update(s =>
        {
            var index = s.Profiles.FindIndex(p => p.Id == id);
            if (index >= 0)
            {
                s.Profiles[index] = profile;
            }
            else
            {
                s.Profiles.Add(profile);
            }
        });
        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == id);
        Report(saveError, L.F("{0} saved.", profile.Subnet));
    }

    [RelayCommand]
    private async Task DeleteProfileAsync()
    {
        if (SelectedProfile is not { } profile
            || !await _ui.ConfirmAsync(L.T("Delete subnet"), L.F("Delete the subnet profile {0}?", profile.Subnet), L.T("Delete")))
        {
            return;
        }

        var error = _services.Settings.Update(s => s.Profiles.RemoveAll(p => p.Id == profile.Id));
        NewProfile();
        Report(error, L.F("{0} deleted.", profile.Subnet));
    }

    [RelayCommand]
    private async Task ResetProfilesAsync()
    {
        if (await _ui.ConfirmAsync(L.T("Reset subnets"), L.T("Replace the subnet list with the default collection?"), L.T("Reset")))
        {
            var error = _services.Settings.Update(s => s.Profiles = SubnetProfile.CreateDefaults());
            NewProfile();
            Report(error, L.T("Default subnets restored."));
        }
    }

    [RelayCommand]
    private void NewPortProfile()
    {
        SelectedPortProfile = null;
        PortProfileName = PortProfilePorts = string.Empty;
    }

    [RelayCommand]
    private void SavePortProfile()
    {
        if (string.IsNullOrWhiteSpace(PortProfileName))
        {
            Fail(L.T("Give the port profile a name."));
            return;
        }

        if (!PortSpec.TryParse(PortProfilePorts, out _, out var portError))
        {
            Fail(portError);
            return;
        }

        var profile = (SelectedPortProfile ?? new PortProfile()) with { Name = PortProfileName.Trim(), Ports = PortProfilePorts.Trim() };
        var error = _services.Settings.Update(s =>
        {
            var index = s.PortProfiles.FindIndex(p => p.Id == profile.Id);
            if (index >= 0)
            {
                s.PortProfiles[index] = profile;
            }
            else
            {
                s.PortProfiles.Add(profile);
            }
        });
        SelectedPortProfile = PortProfiles.FirstOrDefault(p => p.Id == profile.Id);
        Report(error, L.T("Port profile saved."));
    }

    [RelayCommand]
    private void DeletePortProfile()
    {
        if (SelectedPortProfile is not { } profile)
        {
            return;
        }

        if (PortProfile.CreateDefaults().Any(p => p.Id == profile.Id))
        {
            Fail(L.T("Built-in port profiles can be edited but not deleted."));
            return;
        }

        var error = _services.Settings.Update(s => s.PortProfiles.RemoveAll(p => p.Id == profile.Id));
        NewPortProfile();
        Report(error, L.T("Port profile deleted."));
    }

    [RelayCommand]
    private void ResetPortProfiles()
    {
        var error = _services.Settings.Update(s => s.PortProfiles = PortProfile.CreateDefaults());
        NewPortProfile();
        Report(error, L.T("Default port profiles restored."));
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var signInChanged = LaunchAtSignIn != _services.Settings.Current.Startup.LaunchAtSignIn;
        string? signInError = signInChanged ? _services.Platform.Startup.Set(LaunchAtSignIn) : null;
        if (signInError is not null)
        {
            LaunchAtSignIn = !LaunchAtSignIn;
        }

        var error = _services.Settings.Update(s =>
        {
            s.DhcpWaitSeconds = Value(DhcpWaitSeconds, s.DhcpWaitSeconds);
            s.ConflictDetection.CheckNeighborCache = CheckNeighborCache;
            s.ConflictDetection.DadTimeoutSeconds = Value(DadTimeoutSeconds, s.ConflictDetection.DadTimeoutSeconds);
            s.ConflictDetection.MaxCandidates = Value(MaxCandidates, s.ConflictDetection.MaxCandidates);
            s.Scanner.Concurrency = Value(Concurrency, s.Scanner.Concurrency);
            s.Scanner.IcmpTimeoutMs = Value(IcmpTimeoutMs, s.Scanner.IcmpTimeoutMs);
            s.Scanner.TcpTimeoutMs = Value(TcpTimeoutMs, s.Scanner.TcpTimeoutMs);
            s.Scanner.TcpConcurrency = Value(TcpConcurrency, s.Scanner.TcpConcurrency);
            s.Monitoring.IntervalSeconds = Value(MonitorIntervalSeconds, s.Monitoring.IntervalSeconds);
            s.Monitoring.TimeoutMs = Value(MonitorTimeoutMs, s.Monitoring.TimeoutMs);
            s.Startup.StartConfigurationOnLaunch = StartConfigurationOnLaunch;
            s.Startup.RemoveAddressesOnExit = RemoveAddressesOnExit;
            s.Startup.LaunchAtSignIn = LaunchAtSignIn;
            s.RememberDiscoveredDevices = RememberDiscoveredDevices;
            s.AllowVirtualAdapters = AllowVirtualAdapters;
            s.ReadWirelessNetworkName = ReadWirelessNetworkName;
        });
        await _network.RefreshAsync();

        // Show the values as stored (out-of-range input is clamped).
        LoadValues();
        Report(error ?? signInError ?? _services.Inventory.Save(), L.T("Settings saved."));
    }

    [RelayCommand]
    private async Task ResetAllAsync()
    {
        if (!await _ui.ConfirmAsync(L.T("Reset settings"), L.T("Restore all settings, subnets and port profiles to their defaults? Devices and favorites are kept."), L.T("Reset")))
        {
            return;
        }

        if (_services.Settings.Current.Startup.LaunchAtSignIn)
        {
            _services.Platform.Startup.Set(false);
        }

        var error = _services.Settings.Reset();
        BuildLanguages();
        LoadValues();
        NewProfile();
        NewPortProfile();
        Report(error, L.T("Settings were reset."));
    }

    [RelayCommand]
    private async Task RemoveAddressesAsync()
    {
        await _network.RemoveAddedCommand.ExecuteAsync(null);
        Report(_network.ConfigurationError, L.T("All addresses added by this application have been removed."));
    }

    [RelayCommand]
    private async Task UpdateVendorsAsync()
    {
        if (!await _ui.ConfirmAsync(L.T("Update vendor database"), L.T("Download the current MAC address registry from standards-oui.ieee.org (about 6 MB)? Internet access is required."), L.T("Download")))
        {
            return;
        }

        IsUpdatingVendors = true;
        Info(L.T("Downloading the IEEE registry..."));
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var count = await Task.Run(() => _services.Vendors.UpdateFromIeeeAsync(client));
            Info(L.F("Vendor database updated: {0:N0} assignments.", count));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
        {
            _services.Log.Error("Vendor database update failed", ex);
            Fail(L.F("Update failed, the existing database was kept: {0}", ex.Message));
        }

        IsUpdatingVendors = false;
        ShowVendorInfo();
    }

    [RelayCommand]
    private async Task ImportVendorsAsync()
    {
        var files = await _ui.PickCsvFilesAsync();
        if (files.Count == 0)
        {
            return;
        }

        try
        {
            var count = await Task.Run(() => _services.Vendors.Import(files));
            Info(L.F("Imported {0:N0} assignments.", count));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Fail(L.F("Import failed: {0}", ex.Message));
        }

        ShowVendorInfo();
    }

    [RelayCommand]
    private void RevertVendors()
    {
        try
        {
            _services.Vendors.RemoveUserDatabase();
            Info(L.T("Using the built-in vendor database."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(ex.Message);
        }

        ShowVendorInfo();
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        Directory.CreateDirectory(DataDirectory);
        Fail(_ui.Open(DataDirectory));
    }

    partial void OnSelectedProfileChanged(SubnetProfile? value)
    {
        if (value is null)
        {
            return;
        }

        ProfileNetwork = value.Subnet.Network.ToString();
        ProfilePrefix = value.Subnet.PrefixLength.ToString();
        ProfileHost = value.PreferredAddress.ToString();
        ProfileDescription = value.Description;
        ProfileEnabled = value.Enabled;
    }

    partial void OnSelectedPortProfileChanged(PortProfile? value)
    {
        if (value is not null)
        {
            PortProfileName = value.Name;
            PortProfilePorts = value.Ports;
        }
    }

    private static int Value(decimal? input, int fallback) =>
        input is { } v ? (int)Math.Clamp(v, int.MinValue, int.MaxValue) : fallback;

    private void Report(string? error, string success)
    {
        if (error is null)
        {
            Info(success);
        }
        else
        {
            Fail(error);
        }
    }

    private void LoadValues()
    {
        var s = _services.Settings.Current;
        DhcpWaitSeconds = s.DhcpWaitSeconds;
        CheckNeighborCache = s.ConflictDetection.CheckNeighborCache;
        DadTimeoutSeconds = s.ConflictDetection.DadTimeoutSeconds;
        MaxCandidates = s.ConflictDetection.MaxCandidates;
        Concurrency = s.Scanner.Concurrency;
        IcmpTimeoutMs = s.Scanner.IcmpTimeoutMs;
        TcpTimeoutMs = s.Scanner.TcpTimeoutMs;
        TcpConcurrency = s.Scanner.TcpConcurrency;
        MonitorIntervalSeconds = s.Monitoring.IntervalSeconds;
        MonitorTimeoutMs = s.Monitoring.TimeoutMs;
        StartConfigurationOnLaunch = s.Startup.StartConfigurationOnLaunch;
        RemoveAddressesOnExit = s.Startup.RemoveAddressesOnExit;
        LaunchAtSignIn = s.Startup.LaunchAtSignIn;
        RememberDiscoveredDevices = s.RememberDiscoveredDevices;
        AllowVirtualAdapters = s.AllowVirtualAdapters;
        ReadWirelessNetworkName = s.ReadWirelessNetworkName;
    }

    private void LoadLists()
    {
        Sync(Profiles, _services.Settings.Current.Profiles);
        Sync(PortProfiles, _services.Settings.Current.PortProfiles);
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        if (!target.SequenceEqual(source))
        {
            target.Clear();
            foreach (var item in source)
            {
                target.Add(item);
            }
        }
    }

    private void ShowVendorInfo()
    {
        var database = _services.Vendors.Database;
        VendorInfo = database.Count == 0
            ? L.T("No vendor database. MAC addresses are shown without manufacturer names.")
            : L.F("{0:N0} IEEE assignments, dated {1} ({2}).", database.Count, database.Generated ?? L.T("unknown"), L.T(_services.Vendors.Origin));
    }
}
