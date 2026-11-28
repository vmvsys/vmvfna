using FieldNetworkAssistant.Core.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>The state of the connection and of the current site at a glance. Reads only.</summary>
public sealed partial class DashboardViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private int _version;

    [ObservableProperty]
    private IReadOnlyList<Field> _connection = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _site = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _inventory = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _lastScan = [];

    [ObservableProperty]
    private string _configurationText = string.Empty;

    public DashboardViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        services.Inventory.Changed += (_, _) => OnUi(() => ShowInventory());
        services.Sites.Changed += (_, _) => OnUi(() => _ = RefreshAsync());
        main.Network.PropertyChanged += (_, e) =>
        {
            // The network page keeps this text in the current language.
            if (e.PropertyName == nameof(NetworkViewModel.ConfigurationStatus))
            {
                OnUi(() => ConfigurationText = main.Network.ConfigurationStatus);
            }

            if (e.PropertyName is nameof(NetworkViewModel.SelectedAdapter) or nameof(NetworkViewModel.Ipv4Addresses) or nameof(NetworkViewModel.ConnectionStatus))
            {
                OnUi(() => _ = RefreshAsync());
            }
        };
        ConfigurationText = main.Network.ConfigurationStatus;
    }

    public override string Title => L.T("Dashboard");

    public override string Icon => "M3,3H11V13H3Z M13,3H21V9H13Z M13,11H21V21H13Z M3,15H11V21H3Z";

    public NetworkViewModel Network => _main.Network;

    public override void Activate() => _ = RefreshAsync();

    public override void Relocalize()
    {
        base.Relocalize();
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        var version = ++_version;
        var adapterId = Network.SelectedAdapter?.Id;
        try
        {
            var (adapter, lease, last) = await Task.Run(() =>
            {
                var found = _services.Platform.Environment.Capture().FindAdapter(adapterId);
                var details = found is { DhcpEnabled: true } ? _services.Platform.DhcpInfo.Read(found) : null;
                return (found, details, _services.Sites.Scans(_services.Sites.Active.Id).LoadAll().FirstOrDefault());
            });
            if (version != _version)
            {
                return;
            }

            ShowConnection(adapter, lease);
            ShowSite();
            ShowInventory();
            ShowLastScan(last);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("The overview could not be read", ex);
            Fail(L.F("Network state could not be read: {0}", ex.Message));
        }
    }

    private void ShowConnection(AdapterSnapshot? adapter, DhcpLeaseDetails? lease)
    {
        if (adapter is null)
        {
            Connection = [new(L.T("Interface"), L.T("Not present or disabled"))];
            return;
        }

        var dhcp = DhcpInspector.Inspect(adapter, lease, DateTimeOffset.Now);
        var fields = new List<Field>
        {
            new(L.T("Interface"), $"{adapter.Name} ({InterfaceClassifier.Describe(adapter.Category)})"),
            new(L.T("State"), adapter.IsLinkUp ? L.T("Connected") : L.T("Not connected")),
            new(L.T("IPv4 addresses"), adapter.Addresses.Count == 0 ? L.T("None") : string.Join(", ", adapter.Addresses.Select(a => $"{a.Address}/{a.PrefixLength}"))),
            new(L.T("Gateway"), adapter.Gateways.Count == 0 ? L.T("None") : string.Join(", ", adapter.Gateways)),
            new("DNS", adapter.DnsServers.Count == 0 ? L.T("None") : string.Join(", ", adapter.DnsServers)),
            new("DHCP", DhcpInspector.Describe(dhcp.Status)),
        };
        if (dhcp.LeaseUnlimited)
        {
            fields.Add(new(L.T("Lease expires"), L.T("Never (unlimited lease)")));
        }
        else if (dhcp.LeaseExpires is { } expires)
        {
            fields.Add(new(L.T("Lease expires"), ReportBuilder.Time(expires)));
        }

        Connection = fields;
    }

    private void ShowSite()
    {
        var site = _services.Sites.Active;
        var fields = new List<Field> { new(L.T("Name"), SiteManager.DisplayName(site)) };
        if (site.Description.Length > 0)
        {
            fields.Add(new(L.T("Description"), site.Description));
        }

        fields.Add(new(L.T("Subnets selected"), _services.Settings.Current.Profiles.Count(p => p.Enabled).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Site = fields;
    }

    private void ShowInventory()
    {
        var records = _services.Inventory.Records;
        var fields = new List<Field>
        {
            new(L.T("Devices"), records.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(L.T("Favorites"), records.Count(r => r.IsFavorite).ToString(System.Globalization.CultureInfo.InvariantCulture)),
        };
        fields.AddRange(records
            .Where(r => r.Fingerprint is { TypeId: not FingerprintEngine.Unknown })
            .GroupBy(r => r.Fingerprint!.TypeId)
            .OrderByDescending(g => g.Count())
            .Take(6)
            .Select(g => new Field(_services.Fingerprint.CategoryName(g.Key), L.F("{0} (by guess)", g.Count()))));
        Inventory = fields;
    }

    private void ShowLastScan(ScanSnapshot? scan) => LastScan = scan is null
        ? [new(L.T("Last scan"), L.T("No scans yet."))]
        :
        [
            new(L.T("Started"), ReportBuilder.Time(scan.Taken)),
            new(L.T("Subnet"), scan.Subnet.ToString()),
            new(L.T("Interface"), scan.InterfaceName),
            new(L.T("Devices detected"), scan.Hosts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ];

    [RelayCommand]
    private void Scan()
    {
        Network.ScanLocalCommand.Execute(null);
        if (_main.CurrentPage == this)
        {
            _main.CurrentPage = _main.Scanner;
        }
    }

    [RelayCommand]
    private void OpenNetwork() => _main.CurrentPage = Network;

    [RelayCommand]
    private void OpenDhcp() => _main.CurrentPage = _main.Dhcp;

    [RelayCommand]
    private void OpenOnvif() => _main.CurrentPage = _main.Onvif;

    [RelayCommand]
    private void OpenSites() => _main.CurrentPage = _main.Sites;

    [RelayCommand]
    private void OpenReports() => _main.CurrentPage = _main.Reports;
}
