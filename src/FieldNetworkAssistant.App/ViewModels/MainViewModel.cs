using System.Collections.ObjectModel;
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
    private readonly IUserInterface _ui;
    private readonly DispatcherTimer _profileTimer = new() { Interval = TimeSpan.FromSeconds(2) };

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
        _ui = ui;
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
        Dhcp = new DhcpViewModel(services, ui, Network);
        Traceroute = new TracerouteViewModel(services, Network);
        Routes = new RoutesViewModel(services, Network);
        Onvif = new OnvifViewModel(services, actions, Network);
        Rtsp = new RtspViewModel(services, ui, Network);
        Upnp = new UpnpViewModel(services, actions, Network);
        Snmp = new SnmpViewModel(services, ui, Network);
        Sites = new SitesViewModel(services, ui, this);
        Reports = new ReportsViewModel(services, ui, Network, this);
        Wifi = new WifiViewModel(services, ui, Network);
        Infrastructure = new InfrastructureViewModel(services, ui, Network);
        Capture = new CaptureViewModel(services, ui, Network);
        Topology = new TopologyViewModel(services, ui, Network)
        {
            ShowSwitchPage = ShowSwitch,
            ShowDevicePage = ShowDevice,
            FindPortPage = (mac, address) => FindSwitchPort(mac, address),
        };
        About = new AboutViewModel(services, ui);
        Dashboard = new DashboardViewModel(services, this);

        Pages = [Sites, Dashboard, Network, Dhcp, Scanner, Traceroute, Routes, Onvif, Upnp, Rtsp, Snmp, Infrastructure, Capture, Devices, Topology, Monitor, Reports, Settings, About];
        Network.SnapshotChanged += (_, _) => ShowWifiPage(Wifi.Update(Network.Snapshot));
        _currentPage = Sites;
        services.MonitorList = Monitor.Entries;
        Monitor.Load(services.Sites.Active.Settings.Monitors);

        services.Configuration.StatusChanged += (_, status) =>
            Dispatcher.UIThread.Post(() => ConfigurationSummary = status.Message);
        services.Inventory.Changed += (_, _) => Dispatcher.UIThread.Post(UpdateDeviceSummary);
        services.ResultsChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            RefreshPageResults();
            UpdateProfileSummary();
        });
        ConfigurationSummary = services.Configuration.Status.Message;
        UpdateDeviceSummary();

        // Anything the pages adjusted while loading is the starting point, unless the last run left work unsaved.
        if (!services.Sites.IsResumed)
        {
            services.Sites.MarkClean(Monitor.Entries());
        }

        _profileTimer.Tick += (_, _) => UpdateProfileSummary();
        _profileTimer.Start();
        UpdateProfileSummary();

        var warnings = new[] { services.Settings.LoadWarning, services.Inventory.LoadWarning, services.Fingerprint.Rules.Warning }
            .Concat(services.Sites.Warnings)
            .Where(w => w is not null)
            .ToList();
        if (warnings.Count > 0)
        {
            Network.Warn(string.Join(" ", warnings));
            _currentPage = Network;
        }
    }

    public DashboardViewModel Dashboard { get; }

    public DhcpViewModel Dhcp { get; }

    public TracerouteViewModel Traceroute { get; }

    public RoutesViewModel Routes { get; }

    public OnvifViewModel Onvif { get; }

    public RtspViewModel Rtsp { get; }

    public UpnpViewModel Upnp { get; }

    public SnmpViewModel Snmp { get; }

    public SitesViewModel Sites { get; }

    public WifiViewModel Wifi { get; }

    public InfrastructureViewModel Infrastructure { get; }

    public CaptureViewModel Capture { get; }

    public TopologyViewModel Topology { get; }

    public AboutViewModel About { get; }

    public ReportsViewModel Reports { get; }

    partial void OnCurrentPageChanged(PageViewModel value)
    {
        // A password shown for a moment does not stay behind another page.
        Wifi.HidePassword();
        Wifi.IsShown = value == Wifi;
        Routes.IsShown = value == Routes;
        Topology.IsShown = value == Topology;
        Dashboard.IsShown = value == Dashboard;
        value.Activate();
        RefreshPageResults();
    }

    public void OpenRtsp(Ipv4Address address, Core.Inventory.RtspFacts? known)
    {
        Rtsp.Prepare(address, known);
        CurrentPage = Rtsp;
    }

    public void OpenSnmp(Ipv4Address address)
    {
        Snmp.Prepare(address, _services.Inventory.Find(address, null)?.SnmpAgent is not null);
        CurrentPage = Snmp;
    }

    public void ShowSwitch(string address)
    {
        Infrastructure.ShowSwitch(address);
        CurrentPage = Infrastructure;
    }

    public void ShowDevice(Guid id)
    {
        Devices.Select(id);
        CurrentPage = Devices;
    }

    public void FindSwitchPort(MacAddress? mac, Ipv4Address address)
    {
        Infrastructure.FindPort(mac, address);
        CurrentPage = Infrastructure;
    }

    /// <summary>Stops everything that is running, removing added addresses. False when they could not be removed.</summary>
    public async Task<bool> StopActivitiesAsync()
    {
        CancelOperations();

        // A running capture is completed before the program ends.
        await Capture.EndAsync();
        await Infrastructure.Neighbors.EndAsync();
        if (Monitor.IsRunning)
        {
            await Monitor.StopCommand.ExecuteAsync(null);
        }

        if (Network.IsRunning)
        {
            Network.ConfigurationError = null;
            await Network.StopCoreAsync();
            return Network.ConfigurationError is null;
        }

        return true;
    }

    /// <summary>Cancels searches and tests that are in progress.</summary>
    public void CancelOperations()
    {
        Scanner.CancelCommand.Execute(null);
        Traceroute.Stop();
        Onvif.Stop();
        Rtsp.Cancel();
        Upnp.Stop();
        Snmp.Cancel();
        Infrastructure.Cancel();
        Capture.Stop();
        Wifi.Stop();
        Devices.CancelIdentification();
    }

    /// <summary>Replaces everything on screen that belongs to the previous site.</summary>
    public void SiteChanged()
    {
        Devices.SiteChanged();
        Scanner.SiteChanged();
        Monitor.Load(_services.Sites.Active.Settings.Monitors);
        Traceroute.Clear();
        Onvif.Clear();
        Rtsp.Clear();
        Upnp.Clear();
        Snmp.Clear();
        Infrastructure.SiteChanged();
        Capture.Clear();
        Topology.Clear();
        Wifi.Clear();
        _services.LastTrace = null;
        Reports.Load();
        UpdateDeviceSummary();
        Network.SelectPreferredAdapter();
        if (_services.Sites.Scans(_services.Sites.Active.Id).LoadAll().FirstOrDefault() is { } last)
        {
            Scanner.Restore(last);
        }

        RefreshPageResults();
    }

    /// <summary>The program, its version and the open profile.</summary>
    public string WindowTitle => ProfileSummary.Length == 0 ? BuildInfo.Display : $"{BuildInfo.Display} - {ProfileSummary}";

    public NetworkViewModel Network { get; }

    public ScannerViewModel Scanner { get; }

    public DevicesViewModel Devices { get; }

    public MonitorViewModel Monitor { get; }

    public SettingsViewModel Settings { get; }

    /// <summary>The pages of the navigation pane; Wi-Fi is listed only while the computer has a Wi-Fi adapter.</summary>
    public ObservableCollection<PageViewModel> Pages { get; }

    private void ShowWifiPage(bool present)
    {
        if (present == Pages.Contains(Wifi))
        {
            return;
        }

        if (present)
        {
            Pages.Insert(Pages.IndexOf(Network) + 1, Wifi);
            return;
        }

        if (CurrentPage == Wifi)
        {
            CurrentPage = Network;
        }

        Pages.Remove(Wifi);
    }

    /// <summary>Applies a language change to everything on screen without restarting.</summary>
    public void Relocalize()
    {
        foreach (var page in Pages)
        {
            page.Relocalize();
        }

        if (!Pages.Contains(Wifi))
        {
            Wifi.Relocalize();
        }

        ConfigurationSummary = Network.ConfigurationStatus;
        UpdateDeviceSummary();
        UpdateInterfaceSummary();
        UpdateProfileSummary();
        RefreshPageResults();
    }

    private void UpdateInterfaceSummary() =>
        InterfaceSummary = Network.SelectedAdapter is { } a ? L.F("Interface: {0}", a.Name) : string.Empty;

    /// <summary>Runs once the window is visible.</summary>
    public async Task InitializeAsync()
    {
        await Network.RefreshAsync();
        if (!_services.Sites.IsResumed)
        {
            // Choosing an interface by itself is not work of the user.
            _services.Sites.MarkClean(Monitor.Entries());
        }
        else
        {
            Sites.Done(L.T("The program was not closed in the usual way last time. The unsaved data is here again."));
        }

        UpdateProfileSummary();
        CurrentPage.Activate();
        if (_services.Settings.Current.Startup.StartConfigurationOnLaunch && Network.IsSelectionChosenByUser && Network.StartCommand.CanExecute(null))
        {
            await Network.StartOnLaunchAsync();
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
