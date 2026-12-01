using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

[assembly: AvaloniaTestApplication(typeof(FieldNetworkAssistant.App.Tests.TestAppBuilder))]

// The language is a process-wide setting.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace FieldNetworkAssistant.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

internal sealed class FakeStartup : IStartupRegistration
{
    public bool? Value { get; private set; }

    public string? Error { get; set; }

    public string? Set(bool enabled)
    {
        if (Error is null)
        {
            Value = enabled;
        }

        return Error;
    }
}

internal sealed class FakeDhcpInfo : IDhcpInfoProvider
{
    public DhcpLeaseDetails? Details { get; set; } = new()
    {
        Server = A("192.168.1.1"),
        Obtained = DateTimeOffset.Now.AddHours(-2),
        Expires = DateTimeOffset.Now.AddHours(22),
        Renewal = DateTimeOffset.Now.AddHours(10),
        Rebinding = DateTimeOffset.Now.AddHours(19),
        DomainName = "site.example",
    };

    public DhcpLeaseDetails? Read(AdapterSnapshot adapter) => Details;
}

internal sealed class FakeRoutes : IRouteTableProvider
{
    public List<RouteRecord> Table { get; } =
    [
        new() { Destination = S("0.0.0.0/0"), NextHop = A("192.168.1.1"), InterfaceIndex = 10, InterfaceMetric = 25, Protocol = 3 },
        new() { Destination = S("0.0.0.0/0"), NextHop = A("192.168.1.1"), InterfaceIndex = 20, InterfaceMetric = 50, Protocol = 19 },
        new() { Destination = S("192.168.1.0/24"), InterfaceIndex = 10, RouteMetric = 256, InterfaceMetric = 25, Protocol = 2 },
        new() { Destination = S("127.0.0.0/8"), InterfaceIndex = 1, RouteMetric = 256, InterfaceMetric = 75, Protocol = 2, Loopback = true },
        new() { Destination = S("224.0.0.0/4"), InterfaceIndex = 10, RouteMetric = 256, InterfaceMetric = 25, Protocol = 2 },
        new() { Destination = S("10.20.0.0/16"), NextHop = A("192.168.1.254"), InterfaceIndex = 10, RouteMetric = 10, InterfaceMetric = 25, Protocol = 10006 },
    ];

    public IReadOnlyList<RouteRecord> Read() => Table;
}

internal sealed class FakePath : ITtlProbe
{
    public TimeSpan Delay { get; set; }

    public System.Collections.Concurrent.ConcurrentBag<Ipv4Address?> Sources { get; } = [];

    public async Task<HopReply> ProbeAsync(Ipv4Address target, Ipv4Address? source, int ttl, int timeoutMs, CancellationToken cancellationToken = default)
    {
        Sources.Add(source);
        await Task.Delay(Delay, cancellationToken);
        return ttl switch
        {
            1 => new(HopStatus.Intermediate, A("192.168.1.1"), 1),
            2 => new(HopStatus.TimedOut, null, 0),
            _ => new(HopStatus.Destination, target, 12),
        };
    }
}

internal sealed class MemoryCredentials : ICredentialStore
{
    public Dictionary<string, DeviceCredential> Stored { get; } = [];

    public bool IsAvailable => true;

    public DeviceCredential? Read(string key) => Stored.GetValueOrDefault(key);

    public bool Save(string key, DeviceCredential credential)
    {
        Stored[key] = credential;
        return true;
    }

    public void Delete(string key) => Stored.Remove(key);
}

/// <summary>The real window and view models over a simulated network.</summary>
internal sealed class Harness : IAsyncDisposable
{
    private readonly bool _ownsDirectory;

    /// <param name="keepWindow">Leave the window as the program restored it instead of giving it the usual test size.</param>
    public Harness(TempDirectory? directory = null, bool systemRussian = false, System.Net.IPEndPoint? discovery = null, System.Net.IPEndPoint? ssdp = null, bool keepWindow = false)
    {
        _ownsDirectory = directory is null;
        Directory = directory ?? new TempDirectory();
        Network = FakeNetwork.WithDhcpLan();
        Configurator = new FakeConfigurator(Network);
        var broker = new AddressBroker(Network, Network, new MemoryOwnedStore(), options: new AddressBrokerOptions { PollInterval = TimeSpan.FromMilliseconds(5), Configurator = Configurator, WifiProfiles = WifiScanner.Administrator });
        var platform = new PlatformServices(Network, broker, Network, Ping, Tcp, new FakeNames(), Startup, Wireless, systemRussian)
        {
            DhcpInfo = Dhcp,
            Udp = Udp,
            Routes = Routes,
            TtlProbe = Path,
            Credentials = Credentials,
            WifiScanner = WifiScanner,
            DiscoveryDestination = discovery,
            SsdpDestination = ssdp,
            CaptureBackends = [MonitorCapture, LiveCapture],
        };
        Services = new AppServices(
            Directory.Path,
            platform,
            NullLog.Instance,
            new AutoConfigurationOptions { Debounce = TimeSpan.FromMilliseconds(10), PollInterval = TimeSpan.FromMilliseconds(100) });
        Window = new MainWindow(Services, Ui);
        if (!keepWindow)
        {
            Window.Width = 1280;
            Window.Height = 820;
        }

        AddHost("192.168.1.1", "00:00:0C:11:22:33", ping: 1);
        AddHost("192.168.1.23", "28:57:BE:10:20:30", ping: 4);
        AddHost("192.168.1.64", "3C:EF:8C:AA:BB:CC", ping: null);
        AddHost("192.168.1.65", "BC:AD:28:01:02:03", ping: 2);
        Network.Neighbors[A("192.168.1.90")] = new NeighborEntry(A("192.168.1.90"), MacAddress.Parse("DA:11:22:33:44:55"), NeighborState.Stale);
        Tcp.Open.Add((A("192.168.1.1"), 80));
        Tcp.Open.Add((A("192.168.1.1"), 443));
        Tcp.Open.Add((A("192.168.1.64"), 554));
    }

    public TempDirectory Directory { get; }

    public FakeNetwork Network { get; }

    public FakePing Ping { get; } = new();

    public FakeTcp Tcp { get; } = new();

    public FakeUdp Udp { get; } = new();

    public FakeStartup Startup { get; } = new();

    public FakeWireless Wireless { get; } = new();

    public FakeDhcpInfo Dhcp { get; } = new();

    public FakeWifiScanner WifiScanner { get; } = new();

    public FakeRoutes Routes { get; } = new();

    internal FakeCapture MonitorCapture { get; } = new("pktmon", false);

    internal FakeCapture LiveCapture { get; } = new("npcap", true);

    public FakePath Path { get; } = new();

    public FakeConfigurator Configurator { get; private set; } = null!;

    public MemoryCredentials Credentials { get; } = new();

    public RecordingUi Ui { get; } = new();

    public AppServices Services { get; }

    public MainWindow Window { get; }

    public MainViewModel Vm => Window.ViewModel!;

    public async Task<Harness> ShowAsync()
    {
        Window.Show();
        await Window.InitializeAsync();
        await SettleAsync();
        return this;
    }

    public static async Task SettleAsync(int milliseconds = 150)
    {
        await Task.Delay(milliseconds);
        Dispatcher.UIThread.RunJobs();
    }

    public static async Task Until(Func<bool> condition, int timeoutMs = 10000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.ElapsedMilliseconds < timeoutMs, "Condition was not reached.");
            await SettleAsync(20);
        }
    }

    /// <summary>Saves a screenshot when FNA_SCREENSHOTS names a folder, and checks that something was drawn.</summary>
    public async Task ScreenshotAsync(string name)
    {
        await SettleAsync();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("FNA_SCREENSHOTS") is { Length: > 0 } folder)
        {
            System.IO.Directory.CreateDirectory(folder);
            frame.Save(System.IO.Path.Combine(folder, name + ".png"), new PngBitmapEncoderOptions());
        }
    }

    public T Find<T>(Func<T, bool>? predicate = null)
        where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => predicate?.Invoke(c) ?? true);

    public async ValueTask DisposeAsync()
    {
        if (Window.IsVisible)
        {
            Window.Close();
            await Until(() => !Window.IsVisible);
        }

        await Services.DisposeAsync();
        FieldNetworkAssistant.Core.Localization.L.Use(false);
        if (_ownsDirectory)
        {
            Directory.Dispose();
        }
    }

    /// <summary>The device is unplugged: it answers neither ARP nor ping.</summary>
    public void RemoveHost(string ip)
    {
        Network.ArpResponders.Remove(A(ip));
        Network.Neighbors.Remove(A(ip));
        Ping.Responders.TryRemove(A(ip), out _);
    }

    public void AddHost(string ip, string mac, long? ping)
    {
        Network.ArpResponders[A(ip)] = MacAddress.Parse(mac);
        if (ping is { } ms)
        {
            Ping.Responders[A(ip)] = ms;
        }
    }
}

public class NetworkPageTests
{
    [AvaloniaFact]
    public async Task Shows_the_adapter_configuration()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Network;

        Assert.Equal(FakeNetwork.EthId, page.SelectedAdapter!.Id);
        Assert.Equal("Connected", page.ConnectionStatus);
        Assert.StartsWith("Enabled", page.DhcpStatus);
        Assert.Contains("192.168.1.50/24  (DHCP)", page.Ipv4Addresses);
        Assert.Equal("192.168.1.1", page.Gateway);
        Assert.Equal(14, page.Profiles.Count);
        Assert.True(page.StartCommand.CanExecute(null));
        Assert.False(page.StopCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Start_adds_the_selected_subnets_and_stop_removes_them()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Network;

        await page.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => page.Profiles.Count(p => p.IsActive) == 2);

        Assert.Equal(["192.168.0.249", "192.168.1.50", "192.168.100.249"], h.Network.Eth.Addresses.Select(a => a.Address).Order().Select(a => a.ToString()));
        Assert.True(page.IsRunning);
        Assert.Contains(page.Profiles, p => p.Status.Contains("Adapter already has 192.168.1.50"));
        await Harness.Until(() => page.Ipv4Addresses.Contains("added by this app"));
        await h.ScreenshotAsync("1-network");

        await page.StopCommand.ExecuteAsync(null);
        await Harness.Until(() => !page.IsRunning);
        Assert.Single(h.Network.Eth.Addresses);
    }

    [AvaloniaFact]
    public async Task A_checkbox_adds_and_removes_the_address_while_running()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Network;
        await page.StartCommand.ExecuteAsync(null);
        var row = page.Profiles.Single(p => p.Subnet == "10.0.0.0/24");

        row.IsEnabled = true;
        await Harness.Until(() => row.IsActive);
        row.IsEnabled = false;
        await Harness.Until(() => h.Network.Eth.Addresses.All(a => a.Address.ToString() != "10.0.0.249"));
        Assert.False(h.Services.Settings.Current.Profiles.Single(p => p.Subnet.ToString() == "10.0.0.0/24").Enabled);
    }

    [AvaloniaFact]
    public async Task Quick_add_validates_input()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Network;

        page.NewNetwork = "172.16.10";
        page.AddProfileCommand.Execute(null);
        Assert.True(page.IsError);

        page.NewNetwork = "172.16.10.0";
        page.AddProfileCommand.Execute(null);
        Assert.False(page.IsError);
        Assert.Contains(page.Profiles, p => p.Subnet == "172.16.10.0/24" && p.PreferredHost == "172.16.10.249");

        page.NewNetwork = "172.16.10.0";
        page.AddProfileCommand.Execute(null);
        Assert.Contains("already", page.Message);
    }

    [AvaloniaFact]
    public async Task Reports_cable_disconnection_and_a_missing_adapter()
    {
        await using var h = await new Harness().ShowAsync();

        h.Network.Update(FakeNetwork.EthId, a => a with { MediaConnected = false });
        await Harness.Until(() => h.Vm.Network.ConnectionStatus == "Cable disconnected");

        h.Network.RemoveAdapter(FakeNetwork.EthId);
        await Harness.Until(() => h.Vm.Network.ConnectionStatus.Contains("Not present"));
        Assert.Equal(FakeNetwork.EthId, h.Vm.Network.SelectedAdapter!.Id);
    }

    [AvaloniaFact]
    public async Task Closing_the_window_removes_added_addresses()
    {
        var h = await new Harness().ShowAsync();
        await h.Vm.Network.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Network.Eth.Addresses.Count == 3);

        h.Window.Close();
        await Harness.Until(() => !h.Window.IsVisible);

        Assert.Single(h.Network.Eth.Addresses);
        Assert.Null(h.Window.ShutdownProblems);
        await h.DisposeAsync();
    }
}

public class ScannerPageTests
{
    private static async Task<Harness> ScannedAsync(string? profile = PortProfile.NetworkId, TempDirectory? directory = null)
    {
        var h = await new Harness(directory).ShowAsync();
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        h.Vm.Scanner.SelectedPortProfile = h.Vm.Scanner.PortProfiles.First(p => p.Id == profile);
        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        return h;
    }

    [AvaloniaFact]
    public async Task Fills_the_grid_with_the_three_states_and_shows_details()
    {
        await using var h = await ScannedAsync();
        var scanner = h.Vm.Scanner;
        TileViewModel Tile(int host) => scanner.Tiles.Single(t => t.Label == host.ToString());

        Assert.Equal(254, scanner.Tiles.Count);
        Assert.True(Tile(1).IsResponded);
        Assert.True(Tile(64).IsArpOnly);
        Assert.Equal("cache", Tile(90).Marker);
        Assert.True(Tile(7).IsNoResponse);
        Assert.True(Tile(50).IsLocal);
        Assert.Equal((4, 2, 248), (scanner.RespondedCount, scanner.ArpOnlyCount, scanner.NoResponseCount));
        Assert.Equal(100, scanner.Progress);
        Assert.Contains("6 device(s)", scanner.ProgressText);

        scanner.SelectCommand.Execute(Tile(1));
        await Harness.SettleAsync();
        var details = scanner.Details!;
        Assert.Equal("192.168.1.1", details.IpText);
        Assert.Contains("Cisco", details.VendorText);
        Assert.Equal("Reply in 1 ms", details.PingText);
        Assert.Equal(["80", "443"], details.Ports.Where(p => p.IsOpen).Select(p => p.Port));
        await h.ScreenshotAsync("2-scanner");
        Assert.True(h.Find<Button>(b => b.Classes.Contains("responded")).IsEffectivelyVisible);

        scanner.SelectedFilter = scanner.Filters.Single(f => f.Value == TileFilter.ArpOnly);
        Assert.Equal(["64", "90"], scanner.Tiles.Where(t => t.IsVisible).Select(t => t.Label));

        // Five hosts other than this computer were recorded.
        Assert.Equal(5, h.Services.Inventory.Records.Count);

        // A rescan reuses the tiles and starts from a clean state.
        var first = scanner.Tiles[0];
        h.Network.ArpResponders.Remove(A("192.168.1.65"));
        h.Ping.Responders.TryRemove(A("192.168.1.65"), out _);
        scanner.SelectedFilter = scanner.Filters[0];
        await scanner.StartCommand.ExecuteAsync(null);
        Assert.Same(first, scanner.Tiles[0]);
        Assert.True(Tile(65).IsNoResponse);
        Assert.Equal(3, scanner.RespondedCount);

        // Scanning the same network again continues the picture: the details stay open and the change is listed.
        Assert.True(Tile(1).IsSelected);
        Assert.NotNull(scanner.Details);
        Assert.True(Tile(65).IsChanged);
        Assert.StartsWith("192.168.1.65 disappeared", scanner.Log[0].Text);
    }

    [AvaloniaFact]
    public async Task Offers_to_add_an_address_for_a_foreign_subnet_and_then_scans_it()
    {
        await using var h = await new Harness().ShowAsync();
        var scanner = h.Vm.Scanner;
        h.Vm.OpenScanner(S("172.16.10.0/24"));

        await scanner.StartCommand.ExecuteAsync(null);
        Assert.True(scanner.IsError);
        Assert.True(scanner.CanAddSubnet);
        Assert.Empty(h.Ping.Calls);
        await h.ScreenshotAsync("2-scanner-no-address");

        await scanner.AddSubnetCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Network.Eth.Addresses.Any(a => a.Address.ToString() == "172.16.10.249"));
        await Harness.Until(() => h.Network.Eth.Addresses.All(a => a.State == DadState.Preferred));
        await scanner.StartCommand.ExecuteAsync(null);

        Assert.False(scanner.IsError, scanner.Message);
        Assert.All(h.Ping.Calls.Where(c => c.Target.ToString().StartsWith("172.")), c => Assert.Equal("172.16.10.249", c.Source.ToString()));
    }

    [AvaloniaFact]
    public async Task Stays_responsive_and_can_be_cancelled()
    {
        await using var h = await new Harness().ShowAsync();
        h.Ping.Delay = TimeSpan.FromMilliseconds(400);
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        var clock = Stopwatch.StartNew();
        long last = 0, worst = 0;
        var heartbeat = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Input, (_, _) =>
        {
            var now = clock.ElapsedMilliseconds;
            worst = Math.Max(worst, now - last);
            last = now;
        });
        heartbeat.Start();

        var scan = h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Vm.Scanner.Progress > 10);
        Assert.False(h.Vm.Scanner.StartCommand.CanExecute(null));
        h.Vm.Scanner.CancelCommand.Execute(null);
        await scan;
        heartbeat.Stop();

        Assert.False(h.Vm.Scanner.IsScanning);
        Assert.Contains("cancelled", h.Vm.Scanner.ProgressText);
        Assert.DoesNotContain(h.Vm.Scanner.Tiles, t => t.IsScanning);
        Assert.True(worst < 1000, $"The interface paused for {worst} ms");
    }

    [AvaloniaFact]
    public async Task Stops_when_the_cable_is_pulled()
    {
        await using var h = await new Harness().ShowAsync();
        h.Ping.Delay = TimeSpan.FromMilliseconds(300);
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        var scan = h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => !h.Ping.Calls.IsEmpty);

        h.Network.Update(FakeNetwork.EthId, a => a with { MediaConnected = false });
        await scan;

        Assert.True(h.Vm.Scanner.IsError);
        Assert.Contains("no link", h.Vm.Scanner.Message);
    }

    [AvaloniaFact]
    public async Task Shows_large_ranges_in_blocks()
    {
        await using var h = await new Harness().ShowAsync();
        h.Vm.OpenScanner(S("10.0.0.0/22"));
        Assert.Equal(4, h.Vm.Scanner.Blocks.Count);
        Assert.Equal(255, h.Vm.Scanner.Tiles.Count);
        h.Vm.Scanner.SelectedBlock = h.Vm.Scanner.Blocks[1];
        Assert.Equal(256, h.Vm.Scanner.Tiles.Count);
        Assert.Equal("10.0.1.0", h.Vm.Scanner.Tiles[0].Address.ToString());
    }

    [AvaloniaFact]
    public async Task Favorites_survive_a_restart_and_can_be_searched()
    {
        using var directory = new TempDirectory();
        await using (var first = await ScannedAsync(PortProfile.VideoId, directory))
        {
            first.Vm.Scanner.SelectCommand.Execute(first.Vm.Scanner.Tiles.Single(t => t.Label == "64"));
            var details = first.Vm.Scanner.Details!;
            details.Description = "Gate camera";
            details.Category = DeviceCategory.Camera;
            details.Notes = "Pole 3";
            details.ToggleFavoriteCommand.Execute(null);
            first.Ui.Typed = "Office";
            Assert.True(await first.Vm.SaveProfileAsync());
        }

        // The program starts as a guest; the data is there once the profile is opened.
        await using var second = await new Harness(directory).ShowAsync();
        Assert.Empty(second.Services.Inventory.Records);
        await second.Vm.OpenProfileAsync(second.Services.Sites.Sites.Single().Id);
        var page = second.Vm.Devices;
        second.Vm.CurrentPage = page;
        Assert.Equal(5, page.Rows.Count);
        page.FavoritesOnly = true;
        var row = Assert.Single(page.Rows);
        Assert.Equal(("192.168.1.64", "Gate camera", "Camera", "554"), (row.Ip, row.Description, row.Category, row.OpenPorts));

        page.SelectedRow = row;
        Assert.Equal("Pole 3", page.Details!.Notes);
        await second.ScreenshotAsync("3-devices-favorite");

        page.FavoritesOnly = false;
        page.Search = "cisco";
        Assert.Equal("192.168.1.1", Assert.Single(page.Rows).Ip);
        page.Search = string.Empty;
        page.SelectedCategory = page.Categories.Single(c => c.Value == DeviceCategory.Camera);
        Assert.Single(page.Rows);
        page.SelectedCategory = page.Categories[0];
        await second.ScreenshotAsync("3-devices");
    }

    [AvaloniaFact]
    public async Task Device_actions_ping_rescan_and_open_the_monitor()
    {
        await using var h = await ScannedAsync(PortProfile.QuickId);
        h.Vm.CurrentPage = h.Vm.Devices;
        h.Vm.Devices.SelectedRow = h.Vm.Devices.Rows.Single(r => r.Ip == "192.168.1.1");
        var details = h.Vm.Devices.Details!;

        await details.PingCommand.ExecuteAsync(null);
        Assert.Contains("4 sent, 4 received", details.ActionResult);

        h.Services.Settings.Update(s => s.Scanner.PortProfileId = PortProfile.NetworkId);
        await details.RescanCommand.ExecuteAsync(null);
        Assert.Equal("Rescan finished.", details.ActionResult);
        Assert.Contains(details.Ports, p => p is { Port: "443", IsOpen: true });

        // UDP ports of the profile are asked too and listed with what they said.
        Assert.Contains(details.Ports, p => p is { Port: "161/udp", IsOpen: false });
        h.Udp.Open.Add((A("192.168.1.1"), 10001));
        await details.RescanCommand.ExecuteAsync(null);
        Assert.Contains(details.Ports, p => p is { Port: "10001/udp", IsOpen: true });
        Assert.Equal([10001], h.Services.Inventory.Find(A("192.168.1.1"), null)!.OpenUdpPorts);

        details.MonitorCommand.Execute(null);
        Assert.Same(h.Vm.Monitor, h.Vm.CurrentPage);
        Assert.Equal("192.168.1.1", Assert.Single(h.Vm.Monitor.Rows).Address);
    }
}

public class MonitorAndSettingsTests
{
    [AvaloniaFact]
    public async Task Monitoring_runs_only_after_start_and_stops()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Monitor;
        h.Vm.CurrentPage = page;
        page.NewAddress = "192.168.1.1";
        page.NewName = "Router";
        page.AddNewCommand.Execute(null);
        page.NewAddress = "192.168.1.200";
        page.NewName = "Missing switch";
        page.AddNewCommand.Execute(null);
        page.NewAddress = "192.168.1.1";
        page.SelectedMethod = page.Methods[1];
        page.NewPort = 80;
        page.AddNewCommand.Execute(null);
        await Harness.SettleAsync(300);
        Assert.Empty(h.Ping.Calls);

        page.IntervalSeconds = 1;
        page.StartCommand.Execute(null);
        await Harness.Until(() => page.Rows.All(r => r.Stats.Sent >= 2), 15000);
        Assert.Equal(["Online", "Online", "Offline"], page.Rows.Select(r => r.State).OrderByDescending(s => s));
        await h.ScreenshotAsync("4-monitor");

        await page.StopCommand.ExecuteAsync(null);
        var calls = h.Ping.Calls.Count;
        await Harness.SettleAsync(1300);
        Assert.Equal(calls, h.Ping.Calls.Count);
        Assert.False(page.IsRunning);
    }

    [AvaloniaFact]
    public async Task Settings_edit_profiles_and_validate()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Settings;
        h.Vm.CurrentPage = page;
        await h.ScreenshotAsync("5-settings");

        page.SelectedProfile = page.Profiles.Single(p => p.Subnet.ToString() == "10.20.0.0/24");
        page.ProfileHost = "300";
        page.SaveProfileCommand.Execute(null);
        Assert.True(page.IsError);
        page.ProfileHost = "100";
        page.ProfileNetwork = "172.16.10.0";
        page.SaveProfileCommand.Execute(null);
        Assert.False(page.IsError, page.Message);
        Assert.Equal(14, h.Services.Settings.Current.Profiles.Count);
        Assert.Contains(h.Services.Settings.Current.Profiles, p => p.PreferredAddress.ToString() == "172.16.10.100");
        Assert.Contains(h.Vm.Network.Profiles, r => r.PreferredHost == "172.16.10.100");

        page.PortProfileName = "Doors";
        page.PortProfilePorts = "4370, 99999";
        page.NewPortProfileCommand.Execute(null);
        page.PortProfileName = "Doors";
        page.PortProfilePorts = "4370, 80";
        page.SavePortProfileCommand.Execute(null);
        Assert.Contains(h.Vm.Scanner.PortProfiles, p => p.Name == "Doors");

        page.Concurrency = 5000;
        page.LaunchAtSignIn = true;
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Equal(128, page.Concurrency);
        Assert.True(h.Startup.Value);
    }
}
