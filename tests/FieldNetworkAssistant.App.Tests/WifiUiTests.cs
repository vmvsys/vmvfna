using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FieldNetworkAssistant.App.Diagnostics;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Tests;
using FieldNetworkAssistant.Core.Wireless;
using FieldNetworkAssistant.Reports;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class WifiUiTests
{
    private static async Task<Harness> WithWifiAsync(double width = 1280)
    {
        var h = new Harness();
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")) with { Gateways = [A("192.168.1.1")] });
        h.Window.Width = width;
        await h.ShowAsync();
        h.Vm.CurrentPage = h.Vm.Wifi;
        await Harness.SettleAsync(300);
        return h;
    }

    [AvaloniaFact]
    public async Task The_page_exists_only_while_there_is_a_Wi_Fi_adapter()
    {
        await using var h = await new Harness().ShowAsync();
        Assert.DoesNotContain(h.Vm.Wifi, h.Vm.Pages);

        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")));
        await h.Vm.Network.RefreshAsync();
        await Harness.Until(() => h.Vm.Pages.Contains(h.Vm.Wifi));
        Assert.Equal(h.Vm.Pages.IndexOf(h.Vm.Network) + 1, h.Vm.Pages.IndexOf(h.Vm.Wifi));
        Assert.Equal(FakeNetwork.WifiId, h.Vm.Wifi.SelectedAdapter?.Id);

        h.Vm.CurrentPage = h.Vm.Wifi;
        await Harness.SettleAsync();
        Assert.Equal(0, h.WifiScanner.Scans);

        h.Network.RemoveAdapter(FakeNetwork.WifiId);
        await h.Vm.Network.RefreshAsync();
        await Harness.Until(() => !h.Vm.Pages.Contains(h.Vm.Wifi));
        Assert.Same(h.Vm.Network, h.Vm.CurrentPage);
    }

    [AvaloniaFact]
    public async Task A_scan_lists_networks_with_details_filters_and_channel_advice()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        Assert.Empty(page.Rows);
        await h.ScreenshotAsync("wifi-empty");

        await page.ScanCommand.ExecuteAsync(null);
        await Harness.SettleAsync(300);

        Assert.False(page.IsError, page.Message);
        Assert.Equal(6, page.Rows.Count);
        Assert.Null(page.Selected);
        var connected = Assert.Single(page.Rows, r => r.IsConnected);
        Assert.Equal("00:11:22:33:44:01", connected.Bssid);
        Assert.Contains("6 access points", page.Status);
        Assert.Contains("Connected to 'Site-Office'", page.Status);
        Assert.Contains(page.Rows, r => r.Name == "(hidden network)");
        await h.ScreenshotAsync("wifi-networks");

        page.Selected = connected;
        await Harness.SettleAsync(250);
        Assert.Contains(page.SelectedFields, f => f is { Label: "Channel width", Value: "80 MHz" });
        Assert.Contains(page.SelectedFields, f => f is { Label: "Security", Value: "WPA2/WPA3-Personal" });
        Assert.Contains(page.SelectedFields, f => f is { Label: "Roaming support", Value: "802.11k, 802.11r, 802.11v" });
        Assert.Contains(page.SelectedFields, f => f is { Label: "Saved Windows profile", Value: "Site-Office" });
        Assert.False(page.ConnectCommand.CanExecute(null));
        await page.CopyBssidCommand.ExecuteAsync(null);
        Assert.Equal("00:11:22:33:44:01", h.Ui.Clipboard);
        await h.ScreenshotAsync("wifi-details");

        page.Selected = page.Rows.Single(r => r.Name == "Guest");
        Assert.Contains("weak protection", page.SelectedNote);

        page.SelectedBandFilter = page.BandFilters.Single(f => f.Value == WifiBand.Band2400);
        Assert.Equal(3, page.Rows.Count);
        Assert.Equal("Guest", page.Selected?.Name);
        Assert.Equal(WifiBand.Band2400, page.GraphBand);
        page.SelectedBandFilter = page.BandFilters[0];
        page.ShowHidden = false;
        Assert.Equal(5, page.Rows.Count);
        page.ShowHidden = true;
        page.Search = "a4-2b";
        Assert.StartsWith("Neighbour", Assert.Single(page.Rows).Name);
        page.Search = "site";
        Assert.Equal(2, page.Rows.Count);
        page.Search = string.Empty;
        Assert.Equal(6, page.Rows.Count);

        // Channel use per band.
        Assert.Contains("Least crowded here: channel 1 (overlapping networks: 1)", page.Recommendation);
        Assert.Equal(13, page.Channels.Count);
        var tabs = h.Window.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedIndex = 1;
        await Harness.SettleAsync(300);
        await h.ScreenshotAsync("wifi-channels-24");
        page.SelectedGraphBand = page.GraphBands.Single(b => b.Value == WifiBand.Band5);
        Assert.Equal(25, page.Channels.Count);
        Assert.Equal(2, page.GraphAccessPoints.Count);
        await h.ScreenshotAsync("wifi-channels-5");
        page.SelectedGraphBand = page.GraphBands.Single(b => b.Value == WifiBand.Band6);
        await h.ScreenshotAsync("wifi-channels-6");

        // The report of this session includes what was heard.
        var data = await h.Vm.Reports.CollectAsync(null);
        Assert.Equal(6, data.Wifi.Count);
        h.Vm.Reports.Load();
        Assert.Contains(h.Vm.Reports.Sections, s => s.Section == ReportSections.Wifi && s.IsSelected);
    }

    [AvaloniaFact]
    public async Task A_loop_follows_the_signal_until_stopped()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        page.Pause = TimeSpan.FromMilliseconds(20);
        var run = page.LoopCommand.ExecuteAsync(null);
        await Harness.Until(() => h.WifiScanner.Scans >= 3);
        Assert.True(page.IsScanning);
        Assert.False(page.ScanCommand.CanExecute(null));
        page.Selected = page.Rows.Single(r => r.Name == "Lab 6E");

        // One access point goes silent, another weakens.
        h.WifiScanner.AccessPoints.RemoveAll(a => a.Ssid == "Guest");
        h.WifiScanner.AccessPoints[0] = h.WifiScanner.AccessPoints[0] with { RssiDbm = -75 };
        var before = h.WifiScanner.Scans;
        await Harness.Until(() => h.WifiScanner.Scans >= before + 3);

        Assert.Equal("Lab 6E", page.Selected?.Name);
        var guest = page.Rows.Single(r => r.Name == "Guest");
        Assert.True(guest.IsStale);
        Assert.Equal("-", guest.Signal);
        Assert.Equal("Lab 6E", page.Signals[0].Name.Split("  ")[0]);
        Assert.Contains(page.Signals, s => s.Samples.Select(x => x.RssiDbm).Distinct().Count() == 2);

        var tabs = h.Window.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedIndex = 2;
        await Harness.SettleAsync(200);
        await h.ScreenshotAsync("wifi-signal");

        page.StopCommand.Execute(null);
        await run;
        Assert.False(page.IsScanning);
        var scans = h.WifiScanner.Scans;
        await Harness.SettleAsync(200);
        Assert.Equal(scans, h.WifiScanner.Scans);

        // Another site starts with an empty list.
        h.Vm.SiteChanged();
        Assert.Empty(page.Rows);
        Assert.Empty(h.Services.WifiSurvey.Entries);
        Assert.Null(page.Selected);
        Assert.Empty(page.Signals);
    }

    [AvaloniaFact]
    public async Task Connecting_and_disconnecting_happen_only_after_confirmation()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        await page.ScanCommand.ExecuteAsync(null);

        // Without a saved profile there is nothing to connect with.
        page.Selected = page.Rows.Single(r => r.Name == "Lab 6E");
        Assert.False(page.ConnectCommand.CanExecute(null));

        page.Selected = page.Rows.Single(r => r.Name == "Guest");
        Assert.True(page.ConnectCommand.CanExecute(null));
        h.Ui.Answer = false;
        await page.ConnectCommand.ExecuteAsync(null);
        await page.DisconnectCommand.ExecuteAsync(null);
        Assert.Empty(h.WifiScanner.Actions);
        Assert.Contains("Guest network", h.Ui.Messages[0]);

        h.Ui.Answer = true;
        await page.ConnectCommand.ExecuteAsync(null);
        await Harness.SettleAsync(300);
        Assert.Equal(("connect", FakeNetwork.WifiId, "Guest network"), Assert.Single(h.WifiScanner.Actions));
        Assert.False(page.IsError, page.Message);
        Assert.Equal("Connected to 'Guest network'.", page.Message);
        Assert.Equal("Guest", page.Rows.Single(r => r.IsConnected).Name);
        Assert.False(page.ConnectCommand.CanExecute(null));

        h.WifiScanner.ConnectProblem = "Windows could not connect: the password was refused";
        page.Selected = page.Rows.First(r => r.Name == "Site-Office");
        await page.ConnectCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        Assert.Contains("password was refused", page.Message);

        await page.DisconnectCommand.ExecuteAsync(null);
        await Harness.SettleAsync(300);
        Assert.Equal("disconnect", h.WifiScanner.Actions[^1].Action);
        Assert.DoesNotContain(page.Rows, r => r.IsConnected);
    }

    [AvaloniaFact]
    public async Task Missing_Location_access_is_explained_and_ends_a_loop()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        h.WifiScanner.LocationDenied = true;
        page.Pause = TimeSpan.FromMilliseconds(10);

        await page.LoopCommand.ExecuteAsync(null);

        Assert.Equal(1, h.WifiScanner.Scans);
        Assert.True(page.IsLocationDenied);
        Assert.True(page.IsError);
        Assert.Empty(page.Rows);
        await h.ScreenshotAsync("wifi-location");
        page.OpenLocationSettingsCommand.Execute(null);
        Assert.Contains("ms-settings:privacy-location", h.Ui.Opened);

        h.WifiScanner.LocationDenied = false;
        h.WifiScanner.Problem = "The wireless service is stopped.";
        await page.ScanCommand.ExecuteAsync(null);
        Assert.False(page.IsLocationDenied);
        Assert.Equal("The wireless service is stopped.", page.Message);

        h.WifiScanner.Problem = null;
        await page.ScanCommand.ExecuteAsync(null);
        Assert.False(page.IsError);
        Assert.Equal(6, page.Rows.Count);
    }

    [AvaloniaFact]
    public async Task The_language_switches_while_results_are_shown()
    {
        await using var h = await WithWifiAsync(880);
        var page = h.Vm.Wifi;
        await page.ScanCommand.ExecuteAsync(null);
        page.Selected = page.Rows.Single(r => r.Name == "Guest");

        h.Vm.Settings.SelectedLanguage = h.Vm.Settings.Languages.Single(l => l.Value == Core.Localization.UiLanguage.Russian);
        await Harness.SettleAsync(400);

        Assert.Contains("точек доступа: 6", page.Status);
        Assert.Equal("Guest", page.Selected?.Name);
        Assert.Contains(page.SelectedFields, f => f is { Label: "Защита кадров управления" } or { Label: "Ширина канала" });
        Assert.Equal("Все диапазоны", page.SelectedBandFilter?.Name);
        Assert.Contains("канал 1 (", page.Recommendation);
        await h.ScreenshotAsync("ru-880-wifi-details");

        // Texts that grew with the switch have room, the headers of the tabs among them.
        var cut = LayoutAudit.Find(h.Window, text => LayoutTests.IsData(text) || text.StartsWith("Neighbour", StringComparison.Ordinal));
        Assert.True(cut.Count == 0, string.Join('\n', cut));
    }
}
