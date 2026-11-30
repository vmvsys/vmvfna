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

    private static async Task<WifiViewModel> ScannedAsync(Harness h)
    {
        await h.Vm.Wifi.ScanCommand.ExecuteAsync(null);
        await Harness.SettleAsync(250);
        return h.Vm.Wifi;
    }

    private static WifiRow Row(WifiViewModel page, string name) => page.Rows.First(r => r.Name.StartsWith(name, StringComparison.Ordinal) && !r.IsConnected);

    [AvaloniaFact]
    public async Task A_new_network_is_saved_with_its_password_after_confirmation()
    {
        await using var h = await WithWifiAsync();
        var page = await ScannedAsync(h);
        page.Selected = Row(page, "Neighbour");
        await Harness.SettleAsync(250);
        Assert.True(page.IsJoinFormShown);
        Assert.True(page.NeedsPassword);
        Assert.False(page.NeedsName);
        Assert.False(page.CanChangePassword);
        var box = h.Find<TextBox>(t => t.Name == "PasswordBox");
        Assert.Equal('●', box.PasswordChar);
        Assert.False(box.RevealPassword);

        page.Password = "short";
        await page.JoinCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        Assert.Empty(h.Ui.Confirmations);

        page.Password = "neighbour-key-1";
        h.Ui.Answer = false;
        await page.JoinCommand.ExecuteAsync(null);
        Assert.Empty(h.WifiScanner.Actions);
        await h.ScreenshotAsync("wifi-join");

        // A wrong password leaves nothing behind, in Windows or in the field.
        h.Ui.Answer = true;
        h.WifiScanner.ConnectProblem = "Windows could not connect: the password was refused";
        await page.JoinCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        Assert.Contains("password was refused", page.Message);
        Assert.Contains("removed again", page.Message);
        Assert.Equal(3, h.WifiScanner.Saved.Count);
        Assert.Equal(string.Empty, page.Password);

        h.WifiScanner.ConnectProblem = null;
        page.Password = "neighbour-key-1";
        page.AutoConnect = true;
        await page.JoinCommand.ExecuteAsync(null);
        await Harness.SettleAsync(300);
        Assert.False(page.IsError, page.Message);
        var saved = h.WifiScanner.Saved["Neighbour with a very long netwo"];
        Assert.Equal(WifiProfileScope.CurrentUser, saved.Scope);
        var details = WifiProfileXml.Parse(saved.Xml)!;
        Assert.Equal(("neighbour-key-1", true), (details.Key, details.AutoConnect));
        Assert.True(page.Selected!.IsConnected);
        Assert.False(page.IsJoinFormShown);
        Assert.Equal(string.Empty, page.Password);
        Assert.All(h.Ui.Messages, m => Assert.DoesNotContain("neighbour-key-1", m));
    }

    [AvaloniaFact]
    public async Task A_hidden_network_needs_its_name_and_unsupported_ones_point_to_Windows()
    {
        await using var h = await WithWifiAsync();
        var enterprise = h.WifiScanner.AccessPoints[4];
        var page = await ScannedAsync(h);
        page.Selected = Row(page, "(hidden");
        Assert.False(page.IsJoinFormShown);
        Assert.Contains("Windows Wi-Fi settings", page.JoinNote);

        h.WifiScanner.AccessPoints[4] = enterprise with { Details = enterprise.Details with { Authentication = ["PSK"] } };
        page = await ScannedAsync(h);
        Assert.True(page.IsJoinFormShown);
        Assert.True(page.NeedsName);
        page.NetworkName = "Back office";
        page.Password = "back office 2026";
        await page.JoinCommand.ExecuteAsync(null);

        var xml = h.WifiScanner.Saved["Back office"].Xml;
        Assert.Contains("<nonBroadcast>true</nonBroadcast>", xml);
        Assert.Contains(Convert.ToHexString("Back office"u8), xml);
    }

    [AvaloniaFact]
    public async Task A_saved_password_can_be_replaced_and_typing_survives_a_loop()
    {
        await using var h = await WithWifiAsync();
        var page = await ScannedAsync(h);
        page.Selected = Row(page, "Site-Office");
        Assert.True(page.CanChangePassword);
        Assert.False(page.IsJoinFormShown);
        page.ChangePasswordCommand.Execute(null);
        Assert.True(page.IsJoinFormShown);
        Assert.False(page.CanChooseAutoConnect);

        page.Password = "typing";
        page.Pause = TimeSpan.FromMilliseconds(20);
        var run = page.LoopCommand.ExecuteAsync(null);
        var before = h.WifiScanner.Scans;
        await Harness.Until(() => h.WifiScanner.Scans >= before + 4);
        page.Stop();
        await run;
        Assert.Equal("typing", page.Password);
        Assert.True(page.IsJoinFormShown);

        // A profile of all users that this account may not change stays as it was.
        var old = h.WifiScanner.Saved["Site-Office"];
        h.WifiScanner.ProtectAllUserProfiles = true;
        page.Password = "new-office-key";
        await page.JoinCommand.ExecuteAsync(null);
        Assert.Contains("replaced", h.Ui.Messages[^1]);
        Assert.Contains("does not let your account", page.Message);
        Assert.Equal(old, h.WifiScanner.Saved["Site-Office"]);

        h.WifiScanner.ProtectAllUserProfiles = false;
        page.Password = "new-office-key";
        await page.JoinCommand.ExecuteAsync(null);
        Assert.False(page.IsError, page.Message);
        Assert.Equal("new-office-key", WifiProfileXml.Parse(h.WifiScanner.Saved["Site-Office"].Xml)!.Key);
    }

    [AvaloniaFact]
    public async Task A_new_password_goes_into_the_profile_Windows_uses_for_the_network()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        h.WifiScanner.Add("Neighbour at home", WifiJoinSecurity.Wpa2Personal, "old password 1", WifiProfileScope.CurrentUser, ssid: "Neighbour with a very long netwo");
        h.WifiScanner.Networks.Add(new WifiNetwork { Ssid = "Neighbour with a very long netwo", ProfileName = "Neighbour at home" });
        await ScannedAsync(h);
        page.Selected = Row(page, "Neighbour");
        page.ChangePasswordCommand.Execute(null);
        page.Password = "new password 2";
        await page.JoinCommand.ExecuteAsync(null);

        Assert.False(page.IsError, page.Message);
        Assert.Contains("'Neighbour at home' will be replaced", h.Ui.Messages[^1]);
        Assert.Equal(4, h.WifiScanner.Saved.Count);
        var details = WifiProfileXml.Parse(h.WifiScanner.Saved["Neighbour at home"].Xml)!;
        Assert.Equal(("new password 2", "Neighbour with a very long netwo"), (details.Key, details.Ssid));
    }

    [AvaloniaFact]
    public async Task Saved_passwords_are_shown_only_on_request_and_taken_off_the_screen_again()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        var tabs = h.Window.GetVisualDescendants().OfType<TabControl>().Single();
        tabs.SelectedIndex = WifiViewModel.SavedTab;
        await Harness.Until(() => page.Profiles.Count == 3);
        Assert.Equal(["Guest network", "Site-Office", "Workshop router"], page.Profiles.Select(p => p.Name));
        Assert.Equal("All users", page.Profiles[1].Owner);
        Assert.False(page.ShowKeyCommand.CanExecute(null));
        Assert.DoesNotContain(h.WifiScanner.Actions, a => a.Action == "read-key");

        var workshop = page.Profiles[2];
        page.SelectedProfile = workshop;
        h.Ui.Answer = false;
        await page.ShowKeyCommand.ExecuteAsync(null);
        Assert.False(page.IsKeyShown);
        Assert.DoesNotContain(h.WifiScanner.Actions, a => a.Action == "read-key");

        h.Ui.Answer = true;
        await page.ShowKeyCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.Equal("workshop pass 7", page.ShownKey);
        Assert.Equal("workshop pass 7", h.Find<SelectableTextBlock>(t => t.Name == "ShownKeyText").Text);
        await h.ScreenshotAsync("wifi-saved-password");
        await page.CopyKeyCommand.ExecuteAsync(null);
        Assert.Equal("workshop pass 7", h.Ui.Clipboard);

        // Another network, another tab and another page each take it off the screen.
        page.SelectedProfile = page.Profiles[0];
        Assert.False(page.IsKeyShown);
        page.SelectedProfile = workshop;
        await page.ShowKeyCommand.ExecuteAsync(null);
        tabs.SelectedIndex = 0;
        await Harness.SettleAsync();
        Assert.False(page.IsKeyShown);
        tabs.SelectedIndex = WifiViewModel.SavedTab;
        await Harness.SettleAsync();
        await page.ShowKeyCommand.ExecuteAsync(null);
        h.Vm.CurrentPage = h.Vm.Reports;
        Assert.False(page.IsKeyShown);
        var report = JsonExport.Write(await h.Vm.Reports.CollectAsync(null), ReportSections.Default);
        Assert.DoesNotContain("workshop pass 7", report);
        h.Vm.CurrentPage = page;
        await Harness.SettleAsync(200);

        page.SelectedProfile = page.Profiles[0];
        await page.ShowKeyCommand.ExecuteAsync(null);
        Assert.False(page.IsKeyShown);
        Assert.Equal("This network has no shared password.", page.Message);

        // A password of all users needs administrator rights, which are explained first.
        page.SelectedProfile = page.Profiles[1];
        var asked = h.Ui.Confirmations.Count;
        h.Ui.Answers.Enqueue(true);
        h.Ui.Answers.Enqueue(false);
        await page.ShowKeyCommand.ExecuteAsync(null);
        Assert.Equal(asked + 2, h.Ui.Confirmations.Count);
        Assert.Contains("administrator", h.Ui.Messages[^1]);
        Assert.False(page.IsKeyShown);
        Assert.DoesNotContain(h.WifiScanner.Actions, a => a.Action == "admin-read-key");
        await page.ShowKeyCommand.ExecuteAsync(null);
        Assert.Equal("office-secret-1", page.ShownKey);
        Assert.Contains(h.WifiScanner.Actions, a => a.Action == "admin-read-key");
        page.HideKeyCommand.Execute(null);
        Assert.False(page.IsKeyShown);
    }

    [AvaloniaFact]
    public async Task Saved_networks_are_removed_and_used_only_after_confirmation()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        page.Tab = WifiViewModel.SavedTab;
        await Harness.Until(() => page.Profiles.Count == 3);

        page.SelectedProfile = page.Profiles.Single(p => p.Name == "Workshop router");
        h.Ui.Answer = false;
        await page.DeleteProfileCommand.ExecuteAsync(null);
        await page.ConnectProfileCommand.ExecuteAsync(null);
        Assert.Empty(h.WifiScanner.Actions);

        h.Ui.Answer = true;
        await page.ConnectProfileCommand.ExecuteAsync(null);
        Assert.Equal(("connect", FakeNetwork.WifiId, "Workshop router"), h.WifiScanner.Actions[^1]);
        await page.DeleteProfileCommand.ExecuteAsync(null);
        await Harness.SettleAsync(200);
        Assert.False(page.IsError, page.Message);
        Assert.Equal(2, page.Profiles.Count);

        h.WifiScanner.ProtectAllUserProfiles = true;
        page.SelectedProfile = page.Profiles.Single(p => p.Name == "Site-Office");
        h.Ui.Answers.Enqueue(true);
        h.Ui.Answers.Enqueue(false);
        await page.DeleteProfileCommand.ExecuteAsync(null);
        Assert.Equal(2, h.WifiScanner.Saved.Count);
        Assert.Equal("Nothing was changed.", page.Message);

        page.SelectedProfile = page.Profiles.Single(p => p.Name == "Site-Office");
        await page.DeleteProfileCommand.ExecuteAsync(null);
        await Harness.SettleAsync(200);
        Assert.Contains(h.WifiScanner.Actions, a => a.Action == "admin-delete");
        Assert.Equal(["Guest network"], page.Profiles.Select(p => p.Name));
    }

    [AvaloniaFact]
    public async Task Each_band_shows_a_recommended_channel_without_counting_the_own_network()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        Assert.False(page.HasAdvice);
        await ScannedAsync(h);

        Assert.Equal(["2.4 GHz", "5 GHz", "6 GHz"], page.Advice.Select(c => c.Band));
        Assert.Equal("Connected: Site-Office", page.SelectedOwn!.Name);
        var two = page.Advice[0];
        Assert.Equal("channel 1", two.Channel);
        Assert.StartsWith("Your channel now: 6", two.Current);

        // The own access point on 36 is not a neighbour: nothing else is in that block.
        var five = page.Advice[1];
        Assert.Equal("channel 36, up to 80 MHz", five.Channel);
        Assert.True(five.IsClean);
        Assert.Equal("Your channel 36: keep it.", five.Current);
        Assert.Contains(h.Window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "channel 36, up to 80 MHz");

        // Counting every network, the own one makes channel 36 look taken.
        page.SelectedOwn = page.OwnChoices.Single(c => c.Name.StartsWith("None", StringComparison.Ordinal));
        Assert.NotEqual("channel 36, up to 80 MHz", page.Advice[1].Channel);
        Assert.Equal(string.Empty, page.Advice[1].Current);

        // Another network can be named as the own one, and the choice survives the next scan.
        page.SelectedOwn = page.OwnChoices.Single(c => c.Name == "Guest");
        await ScannedAsync(h);
        Assert.Equal("Guest", page.SelectedOwn!.Name);
        Assert.Equal("channel 11", page.Advice[0].Channel);
        Assert.Equal("Your channel 11: keep it.", page.Advice[0].Current);
        await h.ScreenshotAsync("wifi-advice");
    }

    [AvaloniaFact]
    public async Task The_loop_button_stops_the_loop_it_started()
    {
        await using var h = await WithWifiAsync();
        var page = h.Vm.Wifi;
        page.Pause = TimeSpan.FromMilliseconds(20);
        Assert.DoesNotContain(h.Window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Stop");

        page.ToggleLoopCommand.Execute(null);
        await Harness.Until(() => h.WifiScanner.Scans >= 2);
        Assert.Equal("Stop loop", h.Find<Button>(b => b.Name == "LoopButton").Content);
        Assert.False(page.ToggleScanCommand.CanExecute(null));
        page.ToggleLoopCommand.Execute(null);
        await Harness.Until(() => !page.IsScanning);
        Assert.Equal("Loop scan", page.LoopButtonText);

        // A single scan is stopped by its own button.
        h.WifiScanner.Delay = TimeSpan.FromSeconds(30);
        page.ToggleScanCommand.Execute(null);
        await Harness.SettleAsync();
        Assert.Equal("Stop", h.Find<Button>(b => b.Name == "ScanButton").Content);
        Assert.False(page.ToggleLoopCommand.CanExecute(null));
        page.ToggleScanCommand.Execute(null);
        await Harness.Until(() => !page.IsScanning);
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

        // Texts that grew with the switch have room, the headers of the tabs among them. Linux has other fonts, so
        // fitting is checked where they are close to those of Windows.
        if (!OperatingSystem.IsLinux())
        {
            var cut = LayoutAudit.Find(h.Window, text => LayoutTests.IsData(text) || text.StartsWith("Neighbour", StringComparison.Ordinal));
            Assert.True(cut.Count == 0, string.Join('\n', cut));
        }
    }
}
