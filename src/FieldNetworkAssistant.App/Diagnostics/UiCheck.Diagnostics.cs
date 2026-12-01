using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.Diagnostics;

public sealed partial class UiCheck
{
    /// <summary>Uses each diagnostic page on the real network. Everything here only reads.</summary>
    private async Task DiagnosticsAsync(MainWindow window, MainViewModel vm)
    {
        var adapter = vm.Network.Snapshot.FindAdapter(vm.Network.SelectedAdapter?.Id);
        var own = adapter?.Addresses.FirstOrDefault(a => !a.IsLinkLocal)?.Address ?? Ipv4Address.Parse("127.0.0.1");

        vm.CurrentPage = vm.Dhcp;
        await WaitAsync(() => vm.Dhcp.Report is not null);
        var lease = vm.Dhcp.Report;
        _report.Check(
            "The DHCP inspector shows the lease",
            lease is { Status: DhcpStatus.Bound, Server: not null } && (lease.LeaseUnlimited || lease.LeaseExpires is not null),
            $"{vm.Dhcp.StatusText}; server {lease?.Server}; unlimited {lease?.LeaseUnlimited}");
        await Task.Delay(300);
        Capture(window, "6-dhcp");

        vm.CurrentPage = vm.Routes;
        await WaitAsync(() => vm.Routes.Rows.Count > 0);
        _report.Check("The route table is shown with a default route", vm.Routes.Rows.Any(r => r.IsDefault), vm.Routes.CountText);
        await Task.Delay(300);
        Capture(window, "7-routes");

        vm.CurrentPage = vm.Traceroute;
        vm.Traceroute.Target = own.ToString();
        vm.Traceroute.Rounds = 3;
        await vm.Traceroute.StartCommand.ExecuteAsync(null);
        _report.Check(
            "Traceroute to an own address reaches it and measures it",
            vm.Traceroute.Hops is [{ Statistics: { Sent: 3, Lost: 0 } }] && !vm.Traceroute.ShowTimelines,
            $"{vm.Traceroute.Summary} {vm.Traceroute.RoundTrip} {vm.Traceroute.Message}");
        await Task.Delay(300);
        Capture(window, "8-traceroute");

        vm.CurrentPage = vm.Onvif;
        vm.Onvif.Seconds = 2;
        await vm.Onvif.StartCommand.ExecuteAsync(null);
        _report.Check("ONVIF discovery runs and finishes", !vm.Onvif.IsRunning && !vm.Onvif.IsError, $"{vm.Onvif.Status} {vm.Onvif.Message}");
        await Task.Delay(300);
        Capture(window, "9-onvif");

        vm.CurrentPage = vm.Rtsp;
        vm.Rtsp.Url = $"rtsp://{own}:9/";
        await vm.Rtsp.StartCommand.ExecuteAsync(null);
        _report.Check("The RTSP test reports a closed port", vm.Rtsp.Result is { TcpConnected: false }, $"{vm.Rtsp.Summary} {vm.Rtsp.Message}");
        await Task.Delay(300);
        Capture(window, "10-rtsp");

        vm.CurrentPage = vm.Upnp;
        vm.Upnp.Seconds = 2;
        await vm.Upnp.StartCommand.ExecuteAsync(null);
        _report.Check("UPnP discovery runs and finishes", !vm.Upnp.IsRunning && !vm.Upnp.IsError, $"{vm.Upnp.Status} {vm.Upnp.Message}");
        await Task.Delay(300);
        Capture(window, "9b-upnp");

        vm.CurrentPage = vm.Snmp;
        vm.Snmp.Host = own.ToString();
        vm.Snmp.Port = 9;
        vm.Snmp.Input.Community = "ui-check";
        await vm.Snmp.QueryCommand.ExecuteAsync(null);
        _report.Check("The SNMP page reports a device that does not answer", !vm.Snmp.IsRunning && vm.Snmp.Result is null && vm.Snmp.Summary.Length > 0, $"{vm.Snmp.Summary} {vm.Snmp.Message}");
        await Task.Delay(300);
        Capture(window, "10b-snmp");
        vm.Snmp.Input.Forget();

        // The longer version 3 form is the one the layout check below should see.
        vm.Snmp.Input.Version = vm.Snmp.Input.Versions[^1];

        // A second completed scan gives the comparison something to work with.
        vm.OpenScanner(new Ipv4Subnet(own, 28));
        await vm.Scanner.StartCommand.ExecuteAsync(null);
        vm.CurrentPage = vm.Sites;
        vm.Sites.NewName = $"UI check {DateTime.Now:HHmmssfff}";
        vm.Sites.CreateCommand.Execute(null);
        vm.Sites.SelectedSite = vm.Sites.Sites.First(s => s.IsActive);
        await Task.Delay(300);
        var comparable = vm.Sites.Scans.Count >= 2;
        if (comparable)
        {
            vm.Sites.CompareCommand.Execute(null);
        }

        _report.Check("Saved scans can be compared", comparable && vm.Sites.ComparisonText.Length > 0, vm.Sites.ComparisonText);
        await Task.Delay(300);
        Capture(window, "11-sites");

        vm.CurrentPage = vm.Reports;
        await Task.Delay(500);
        Capture(window, "12-reports");
        var data = await vm.Reports.CollectAsync(null);
        _report.Check("Report data is collected from the live system", data.Routes.Count > 0 && data.Dhcp is not null && data.Devices.Count > 0, $"{data.Routes.Count} routes, {data.Devices.Count} devices");

        vm.CurrentPage = vm.Dashboard;
        await Task.Delay(1500);
        var tiles = vm.Dashboard.Interfaces;
        _report.Check("The dashboard shows every interface with its settings", tiles.Any(t => t.IsUp && t.Facts.Count > 3 && t.Totals.Length > 0) && vm.Dashboard.LastScan.Count > 1,
            string.Join("; ", tiles.Select(t => $"{t.Name}: {t.State}, {t.Facts.Count} facts")));
        Capture(window, "0-dashboard");
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(100);
        }
    }
}
