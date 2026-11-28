using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppServices _services;

    [ObservableProperty]
    private PageViewModel _currentPage;

    [ObservableProperty]
    private string _configurationSummary = string.Empty;

    [ObservableProperty]
    private string _deviceSummary = string.Empty;

    [ObservableProperty]
    private bool _isClosing;

    [ObservableProperty]
    private string _interfaceSummary = string.Empty;

    public MainViewModel(AppServices services, IUserInterface ui)
    {
        _services = services;
        var actions = new DeviceActions(services, ui, this);
        Network = new NetworkViewModel(services, ui, this);
        Network.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkViewModel.SelectedAdapter))
            {
                UpdateInterfaceSummary();
            }
        };
        Scanner = new ScannerViewModel(services, actions, Network);
        Devices = new DevicesViewModel(services, ui, actions);
        Monitor = new MonitorViewModel(services, Network);
        Settings = new SettingsViewModel(services, ui, Network);
        Pages = [Network, Scanner, Devices, Monitor, Settings];
        _currentPage = Network;

        services.Configuration.StatusChanged += (_, status) =>
            Dispatcher.UIThread.Post(() => ConfigurationSummary = status.Message);
        services.Inventory.Changed += (_, _) => Dispatcher.UIThread.Post(UpdateDeviceSummary);
        ConfigurationSummary = services.Configuration.Status.Message;
        UpdateDeviceSummary();

        var warnings = new[] { services.Settings.LoadWarning, services.Inventory.LoadWarning }.Where(w => w is not null).ToList();
        if (warnings.Count > 0)
        {
            Network.Warn(string.Join(" ", warnings));
        }
    }

    public string WindowTitle { get; } = BuildInfo.Display;

    public NetworkViewModel Network { get; }

    public ScannerViewModel Scanner { get; }

    public DevicesViewModel Devices { get; }

    public MonitorViewModel Monitor { get; }

    public SettingsViewModel Settings { get; }

    public IReadOnlyList<PageViewModel> Pages { get; }

    /// <summary>Applies a language change to everything on screen without restarting.</summary>
    public void Relocalize()
    {
        foreach (var page in Pages)
        {
            page.Relocalize();
        }

        ConfigurationSummary = Network.ConfigurationStatus;
        UpdateDeviceSummary();
        UpdateInterfaceSummary();
    }

    private void UpdateInterfaceSummary() =>
        InterfaceSummary = Network.SelectedAdapter is { } a ? L.F("Interface: {0}", a.Name) : string.Empty;

    /// <summary>Runs once the window is visible.</summary>
    public async Task InitializeAsync()
    {
        await Network.RefreshAsync();
        if (_services.Settings.Current.Startup.StartConfigurationOnLaunch && Network.IsSelectionChosenByUser && Network.StartCommand.CanExecute(null))
        {
            await Network.StartCommand.ExecuteAsync(null);
        }
    }

    public void OpenScanner(Ipv4Subnet subnet)
    {
        Scanner.Open(subnet);
        CurrentPage = Scanner;
    }

    public void AddToMonitor(Ipv4Address address, string name)
    {
        Monitor.AddTarget(address, name);
        CurrentPage = Monitor;
    }

    private void UpdateDeviceSummary()
    {
        var records = _services.Inventory.Records;
        DeviceSummary = L.F("Devices: {0}    Favorites: {1}", records.Count, records.Count(r => r.IsFavorite));
        Network.DeviceCount = records.Count;
    }
}
