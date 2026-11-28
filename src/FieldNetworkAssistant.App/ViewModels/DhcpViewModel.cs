using FieldNetworkAssistant.Core.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>Shows the DHCP configuration of the selected interface. Nothing changes unless Renew is pressed.</summary>
public sealed partial class DhcpViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly NetworkViewModel _network;
    private int _version;

    [ObservableProperty]
    private IReadOnlyList<Field> _fields = [];

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenewCommand))]
    private bool _canRenew;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenewCommand))]
    private bool _isRenewing;

    public DhcpViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _ui = ui;
        _network = network;
        network.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(NetworkViewModel.SelectedAdapter) or nameof(NetworkViewModel.Ipv4Addresses) or nameof(NetworkViewModel.ConnectionStatus))
            {
                OnUi(() => _ = RefreshAsync());
            }
        };
    }

    public override string Title => L.T("DHCP inspector");

    public override string Icon => "M12,2A10,10 0 1 0 12.01,2Z M11,7H13V9H11Z M11,11H13V17H11Z";

    public NetworkViewModel Network => _network;

    /// <summary>The report behind the fields, for reports and tests.</summary>
    public DhcpReport? Report { get; private set; }

    public override void Activate() => _ = RefreshAsync();

    public override void Relocalize()
    {
        base.Relocalize();
        _ = RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var version = ++_version;
        var adapterId = _network.SelectedAdapter?.Id;
        try
        {
            var report = await Task.Run(async () =>
            {
                var adapter = _services.Platform.Environment.Capture().FindAdapter(adapterId);
                if (adapter is null)
                {
                    return null;
                }

                var lease = adapter.DhcpEnabled ? _services.Platform.DhcpInfo.Read(adapter) : null;
                var owned = await _services.Platform.Broker.GetOwnedAsync().ConfigureAwait(false);
                return DhcpInspector.Inspect(adapter, lease, DateTimeOffset.Now, owned);
            });
            if (version == _version)
            {
                Show(report, _services.Platform.Environment.Capture().FindAdapter(adapterId));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("DHCP information could not be read", ex);
            Fail(L.F("Network state could not be read: {0}", ex.Message));
        }
    }

    private void Show(DhcpReport? report, AdapterSnapshot? adapter)
    {
        Report = report;
        CanRenew = report is { DhcpEnabled: true, Connected: true } && adapter is not null && new AdapterPolicy(_services.Settings.Current.AllowVirtualAdapters).CanConfigure(adapter);
        if (report is null)
        {
            StatusText = L.T("Not present or disabled");
            Fields = [];
            return;
        }

        var unknown = L.T("Not reported");
        string Addresses(IReadOnlyList<Ipv4Address> list) => list.Count == 0 ? L.T("None") : string.Join(", ", list);
        string Time(DateTimeOffset? value) => value is { } time ? ReportBuilder.Time(time) : unknown;
        StatusText = DhcpInspector.Describe(report.Status);
        Fields =
        [
            new(L.T("Interface"), $"{report.AdapterName} - {report.AdapterDescription}"),
            new(L.T("Interface state"), report.Connected ? L.T("Connected") : L.T("Not connected")),
            new(L.T("DHCP"), report.DhcpEnabled ? L.T("Enabled") : L.T("Disabled (static)")),
            new(L.T("IPv4 address"), report.Address?.Address.ToString() ?? L.T("None")),
            new(L.T("Subnet mask"), report.Address is { } a ? $"{a.Subnet.Mask}  (/{a.PrefixLength})" : L.T("None")),
            new(L.T("Other addresses"), report.OtherAddresses.Count == 0 ? L.T("None") : string.Join(", ", report.OtherAddresses.Select(o => $"{o.Address}/{o.PrefixLength}"))),
            new(L.T("Default gateway"), Addresses(report.Gateways)),
            new(L.T("DNS servers"), Addresses(report.DnsServers)),
            new(L.T("DHCP server"), report.Server?.ToString() ?? unknown),
            new(L.T("Lease obtained"), Time(report.LeaseObtained)),
            new(L.T("Lease expires"), report.LeaseUnlimited ? L.T("Never (unlimited lease)") : Time(report.LeaseExpires)),
            new(L.T("Lease duration"), report.LeaseUnlimited ? L.T("Unlimited") : report.LeaseDuration is { } duration ? ReportBuilder.Duration(duration) : unknown),
            new(L.T("Renewal (T1)"), report.LeaseUnlimited ? L.T("Not applicable") : Time(report.Renewal)),
            new(L.T("Rebinding (T2)"), report.LeaseUnlimited ? L.T("Not applicable") : Time(report.Rebinding)),
            new(L.T("DNS suffix"), report.DomainName ?? unknown),
            new(L.T("MAC address"), report.Mac?.ToString() ?? unknown),
            new(L.T("Client identifier"), L.T("Not reported by Windows (by default it sends the MAC address)")),
            new(L.T("Read at"), ReportBuilder.Time(report.Captured)),
        ];
    }

    private bool RenewAllowed => CanRenew && !IsRenewing;

    [RelayCommand(CanExecute = nameof(RenewAllowed))]
    private async Task RenewAsync()
    {
        if (_network.SelectedAdapter is not { } adapter
            || !await _ui.ConfirmAsync(
                L.T("Renew DHCP lease"),
                L.F("Windows will ask the DHCP server for the lease of '{0}' again. The connection may drop for a moment, and if the server does not answer, the address can be lost. Administrator permission is needed. Continue?", adapter.Name),
                L.T("Renew")))
        {
            return;
        }

        IsRenewing = true;
        Info(L.T("Renewing the lease..."));
        try
        {
            var result = await _services.Platform.Broker.RenewDhcpAsync(adapter.Id);
            if (result.IsSuccess)
            {
                Info(result.Message);
            }
            else
            {
                Fail(result.Message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("DHCP renewal failed", ex);
            Fail(ex.Message);
        }
        finally
        {
            IsRenewing = false;
        }

        await RefreshAsync();
    }
}
