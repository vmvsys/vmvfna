using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class ScannerSubnetListTests
{
    private static ComboBox SubnetBox(Harness h) => h.Find<ComboBox>(c => c.IsEditable && c.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task Lists_the_networks_the_adapter_is_in_and_follows_them()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.CurrentPage = scanner;
        await Harness.SettleAsync(300);

        // Without automatic configuration only the network from DHCP can be reached, and it is chosen.
        Assert.Equal(["192.168.1.0/24"], scanner.Suggestions);
        Assert.Equal("192.168.1.0/24", scanner.SubnetText);
        Assert.Equal("192.168.1.0/24", SubnetBox(h).Text);

        // With configuration running the configured subnets join it, the DHCP one first.
        await h.Vm.Network.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => scanner.Suggestions.Count == 3);
        Assert.Equal(["192.168.1.0/24", "192.168.0.0/24", "192.168.100.0/24"], scanner.Suggestions);
        Assert.Equal("192.168.1.0/24", scanner.SubnetText);

        // Picking from the drop-down writes the field, and the choice survives later refreshes.
        var box = SubnetBox(h);
        box.SelectedIndex = 2;
        await Harness.SettleAsync();
        Assert.Equal("192.168.100.0/24", scanner.SubnetText);
        await h.Vm.Network.RefreshAsync();
        await Harness.SettleAsync(300);
        Assert.Equal("192.168.100.0/24", scanner.SubnetText);
        Assert.Equal("192.168.100.0/24", box.Text);
        await h.ScreenshotAsync("2-scanner-subnets");

        // When the chosen subnet goes away, the DHCP network is chosen again.
        await h.Vm.Network.StopCommand.ExecuteAsync(null);
        await Harness.Until(() => scanner.Suggestions.Count == 1);
        await Harness.SettleAsync();
        Assert.Equal("192.168.1.0/24", scanner.SubnetText);
        Assert.Equal("192.168.1.0/24", box.Text);
    }

    [AvaloniaFact]
    public async Task Keeps_what_the_user_typed_and_shows_a_wide_DHCP_network_as_its_24()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.CurrentPage = scanner;
        await Harness.SettleAsync(300);

        SubnetBox(h).Text = "172.16.5.0/24";
        await Harness.SettleAsync();
        Assert.Equal("172.16.5.0/24", scanner.SubnetText);

        h.Network.Put(FakeNetwork.Ethernet(FakeNetwork.Dhcp("10.1.2.3/16")) with { Gateways = [A("10.1.0.1")] });
        await Harness.Until(() => scanner.Suggestions.SequenceEqual(["10.1.2.0/24"]));
        await Harness.SettleAsync();
        Assert.Equal("172.16.5.0/24", scanner.SubnetText);

        // An emptied field follows the network again.
        scanner.SubnetText = string.Empty;
        h.Network.Put(FakeNetwork.Ethernet(FakeNetwork.Dhcp("192.168.7.20/22")));
        await Harness.Until(() => scanner.SubnetText == "192.168.4.0/22");
    }
}

public class LoopScanUiTests
{
    private static TileViewModel Tile(ScannerViewModel scanner, int host) => scanner.Tiles.Single(t => t.Label == host.ToString());

    [AvaloniaFact]
    public async Task Lists_devices_that_appear_and_disappear_and_marks_their_tiles()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        scanner.LoopPause = TimeSpan.FromMilliseconds(50);
        scanner.HighlightDuration = TimeSpan.FromSeconds(30);
        Assert.True(scanner.ShowLog);
        Assert.True(scanner.IsLogEmpty);

        var loop = scanner.LoopCommand.ExecuteAsync(null);
        await Harness.Until(() => scanner.Passes >= 2);
        Assert.True(scanner.IsScanning && scanner.IsLooping);
        Assert.False(scanner.StartCommand.CanExecute(null));
        var note = Assert.Single(scanner.Log);
        Assert.True(note.IsNote);
        Assert.StartsWith("Watching 192.168.1.0/24: 6 device(s)", note.Text);
        Assert.DoesNotContain(scanner.Tiles, t => t.IsChanged);
        Assert.Equal("1 ms", Tile(scanner, 1).Marker);

        // A new cable is plugged in, another device is unplugged, and a third one is swapped.
        h.AddHost("192.168.1.200", "02:11:22:33:44:55", ping: 3);
        await Harness.Until(() => scanner.Log.Any(r => r.IsAppeared));
        h.RemoveHost("192.168.1.65");
        await Harness.Until(() => scanner.Log.Any(r => r.IsVanished));
        h.Network.ArpResponders[A("192.168.1.23")] = MacAddress.Parse("02:AA:BB:CC:DD:EE");
        await Harness.Until(() => scanner.Log.Any(r => r.IsReplaced));
        var passes = scanner.Passes;
        await Harness.Until(() => scanner.Passes >= passes + 2);

        // Each change is listed once, the newest first.
        Assert.Equal(4, scanner.Log.Count);
        Assert.True(scanner.Log[0].IsReplaced);
        Assert.StartsWith("192.168.1.65 disappeared", scanner.Log[1].Text);
        Assert.StartsWith("192.168.1.200 appeared", scanner.Log[2].Text);
        Assert.Contains("02:11:22:33:44:55", scanner.Log[2].Text);
        Assert.True(Tile(scanner, 200).IsChanged && Tile(scanner, 200).IsResponded && Tile(scanner, 200).Marker == "3 ms");
        Assert.True(Tile(scanner, 65).IsChanged && Tile(scanner, 65).IsNoResponse);
        Assert.Equal(h.Services.Inventory.Find(A("192.168.1.200"), null)!.IpAddress, A("192.168.1.200"));
        await h.ScreenshotAsync("2-scanner-loop");

        // The frame blinks.
        var phase = Tile(scanner, 200).IsBlinkOn;
        await Harness.Until(() => Tile(scanner, 200).IsBlinkOn != phase);

        // A changed tile stays in view whatever the filter says.
        scanner.SelectedFilter = scanner.Filters.Single(f => f.Value == TileFilter.Responded);
        Assert.True(Tile(scanner, 65).IsVisible);
        Assert.False(Tile(scanner, 7).IsVisible);
        scanner.SelectedFilter = scanner.Filters[0];

        // A log line opens its device; the cross brings the log back.
        scanner.ShowChangeCommand.Execute(scanner.Log[2]);
        await Harness.SettleAsync();
        Assert.Equal("192.168.1.200", scanner.Details!.IpText);
        Assert.False(scanner.ShowLog);

        // The grid scrolls to the device, which was below the visible part.
        await Harness.SettleAsync(300);
        var grid = h.Find<ScrollViewer>(s => s.Name == "TileScroll");
        var chosen = h.Find<Button>(b => b.Classes.Contains("tile") && b.Classes.Contains("selected"));
        var top = chosen.TranslatePoint(default, grid)!.Value.Y;
        Assert.InRange(top, 0, grid.Bounds.Height - chosen.Bounds.Height + 1);
        await h.ScreenshotAsync("2-scanner-loop-details");
        var close = h.Find<Button>(b => b.Classes.Contains("close") && b.IsEffectivelyVisible);
        close.Command!.Execute(close.CommandParameter);
        Assert.Null(scanner.Details);
        Assert.True(scanner.ShowLog);

        scanner.CancelCommand.Execute(null);
        await loop;
        Assert.False(scanner.IsScanning || scanner.IsLooping);
        Assert.StartsWith("Loop scan stopped after", scanner.ProgressText);

        // The state at the start and at the end of the loop is kept for comparison.
        Assert.Equal(2, h.Services.Sites.Scans(h.Services.Sites.Active.Id).LoadAll().Count());
        scanner.ClearLogCommand.Execute(null);
        Assert.True(scanner.IsLogEmpty);
    }

    [AvaloniaFact]
    public async Task The_frame_stops_blinking_after_its_time()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        scanner.HighlightDuration = TimeSpan.FromMilliseconds(600);
        await scanner.StartCommand.ExecuteAsync(null);
        h.AddHost("192.168.1.200", "02:11:22:33:44:55", ping: 3);
        await scanner.StartCommand.ExecuteAsync(null);
        Assert.True(Tile(scanner, 200).IsChanged);

        await Harness.Until(() => !Tile(scanner, 200).IsChanged);
        Assert.False(Tile(scanner, 200).IsBlinkOn);
    }

    [AvaloniaFact]
    public async Task Another_subnet_starts_a_new_picture()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        await scanner.StartCommand.ExecuteAsync(null);
        h.RemoveHost("192.168.1.65");
        await scanner.StartCommand.ExecuteAsync(null);
        Assert.Equal(2, scanner.Log.Count);

        h.Vm.OpenScanner(S("192.168.1.0/28"));
        Assert.True(scanner.IsLogEmpty);
        await scanner.StartCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(scanner.Log).IsNote);
    }

    [AvaloniaFact]
    public async Task The_port_profile_singles_out_matching_devices_and_says_what_it_does()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        scanner.SelectedPortProfile = scanner.PortProfiles.First(p => p.Id == PortProfile.QuickId);
        Assert.Equal("Devices are found by ping and ARP. This profile checks no ports.", scanner.ProfileNote);

        scanner.SelectedPortProfile = scanner.PortProfiles.First(p => p.Id == PortProfile.VideoId);
        Assert.Contains("554", scanner.ProfileNote);
        Assert.Contains("Dot: port 554, 4520, 7660, 8000, 8200, 8554, 9000, 34567, ... (10 in all) open.", scanner.ProfileNote);
        Assert.Contains("UDP ports asked: 161, 1900, 3702", scanner.ProfileNote);
        await scanner.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        // The same devices are found; the camera port singles one out.
        Assert.Equal(6, scanner.RespondedCount + scanner.ArpOnlyCount);
        Assert.Equal(["64"], scanner.Tiles.Where(t => t.IsMatch).Select(t => t.Label));
        scanner.SelectedFilter = scanner.Filters.Single(f => f.Value == TileFilter.ProfileMatch);
        Assert.Equal(["64"], scanner.Tiles.Where(t => t.IsVisible).Select(t => t.Label));
        await h.ScreenshotAsync("2-scanner-match");

        scanner.SelectedPortProfile = scanner.PortProfiles.First(p => p.Id == PortProfile.NetworkId);
        Assert.Contains("Scan again", scanner.ProfileNote);
    }
}

public class WindowPlacementUiTests
{
    [AvaloniaFact]
    public async Task The_window_opens_where_and_how_it_was_closed()
    {
        using var directory = new TempDirectory();
        await using (var first = await new Harness(directory).ShowAsync())
        {
            first.Window.Position = new PixelPoint(60, 40);
            first.Window.Width = 1000;
            first.Window.Height = 700;
            await Harness.SettleAsync(300);
        }

        await using (var second = await new Harness(directory, keepWindow: true).ShowAsync())
        {
            Assert.Equal((1000d, 700d), (second.Window.Width, second.Window.Height));
            Assert.Equal(new PixelPoint(60, 40), second.Window.Position);
            Assert.Equal(WindowState.Normal, second.Window.WindowState);
            second.Window.WindowState = WindowState.Maximized;
            await Harness.SettleAsync(300);
        }

        await using (var third = await new Harness(directory, keepWindow: true).ShowAsync())
        {
            Assert.Equal(WindowState.Maximized, third.Window.WindowState);
        }

        // The size for the restored window is the one from before it was maximized.
        var saved = new WindowPlacementStore(directory.Path, Core.Logging.NullLog.Instance).Load()!;
        Assert.Equal((true, 1000d, 700d, 60, 40), (saved.Maximized, saved.Width, saved.Height, saved.X, saved.Y));
    }

    [AvaloniaFact]
    public async Task A_position_off_every_screen_or_a_damaged_file_is_not_used()
    {
        using var directory = new TempDirectory();
        new WindowPlacementStore(directory.Path, Core.Logging.NullLog.Instance).Save(new WindowPlacement { X = 100000, Y = 100000, Width = 200, Height = 100 });
        await using (var h = await new Harness(directory, keepWindow: true).ShowAsync())
        {
            Assert.NotEqual(new PixelPoint(100000, 100000), h.Window.Position);

            // Never smaller than the window allows.
            Assert.Equal((h.Window.MinWidth, h.Window.MinHeight), (h.Window.Width, h.Window.Height));
        }

        File.WriteAllText(directory.File("window.json"), "{ not json");
        await using var damaged = await new Harness(directory, keepWindow: true).ShowAsync();
        Assert.True(damaged.Window.Width >= damaged.Window.MinWidth);
    }
}
