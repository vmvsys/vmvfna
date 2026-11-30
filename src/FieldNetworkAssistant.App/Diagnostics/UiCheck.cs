using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.Diagnostics;

/// <summary>
/// <c>--ui-check &lt;folder&gt;</c>: starts the real window, walks through every page, scans the local subnet while
/// measuring how long the interface thread is ever blocked, saves screenshots and closes the application.
/// It changes no network settings. It leaves its window maximized, so that a second run into the same folder can
/// check that the window opens as it was closed.
/// </summary>
public sealed partial class UiCheck(string directory)
{
    private const int MaximumStallMs = 1000;

    private readonly VerificationReport _report = new(Path.Combine(directory, "ui-check.txt"));

    public int ExitCode { get; private set; } = 1;

    public void Abort(Exception ex) => _report.Check("The application ran without crashing", false, ex.ToString());

    public async Task RunAsync(MainWindow window)
    {
        var vm = window.ViewModel!;
        try
        {
            window.Services!.Settings.Update(s => s.Language = UiLanguage.English);
            _report.Line($"UI check of {window.Title}, {DateTimeOffset.Now:O}, {Environment.OSVersion}");
            _report.Check("The main window opens", window.IsVisible, $"{window.Bounds.Width:0}x{window.Bounds.Height:0}, scaling {window.RenderScaling}");
            await Task.Delay(1500);
            await CheckRestoredWindowAsync(window);
            _report.Check("The adapter list is populated", vm.Network.Adapters.Count > 0, string.Join(" | ", vm.Network.Adapters.Select(a => a.Display)));
            var hasWifi = vm.Network.Snapshot.Adapters.Any(a => a.Category == Core.Net.InterfaceCategory.WiFi);
            _report.Check("The Wi-Fi page is listed exactly when there is a Wi-Fi adapter", vm.Pages.Contains(vm.Wifi) == hasWifi, hasWifi ? "listed" : "no Wi-Fi adapter");
            _report.Line($"Status: {vm.Network.ConnectionStatus}; DHCP {vm.Network.DhcpStatus}; gateway {vm.Network.Gateway}");
            Capture(window, "1-network");

            await ScanAsync(window, vm);
            await LoopScanAsync(window, vm);

            vm.CurrentPage = vm.Devices;
            await Task.Delay(700);
            if (vm.Devices.Rows.Count > 0)
            {
                vm.Devices.SelectedRow = vm.Devices.Rows[0];

                // Data from an earlier version may already have this device as a favorite.
                if (!vm.Devices.Details!.IsFavorite)
                {
                    vm.Devices.Details.ToggleFavoriteCommand.Execute(null);
                }
                await Task.Delay(500);
            }

            _report.Check("Discovered devices appear in the device list", vm.Devices.Rows.Count > 0, vm.Devices.CountText);
            Capture(window, "3-devices");

            var target = vm.Network.Snapshot.FindAdapter(vm.Network.SelectedAdapter?.Id)?.Gateways.FirstOrDefault()
                         ?? Ipv4Address.Parse("127.0.0.1");
            vm.AddToMonitor(target, "gateway");
            vm.Monitor.NewAddress = "192.0.2.1";
            vm.Monitor.AddNewCommand.Execute(null);
            vm.Monitor.IntervalSeconds = 1;
            vm.Monitor.StartCommand.Execute(null);
            await Task.Delay(4500);
            _report.Check("Monitoring updates the table", vm.Monitor.Rows.All(r => r.Stats.Sent >= 2), string.Join("; ", vm.Monitor.Rows.Select(r => $"{r.Address} {r.State} {r.Loss}")));
            Capture(window, "4-monitor");

            await DiagnosticsAsync(window, vm);

            vm.CurrentPage = vm.Settings;
            await Task.Delay(700);
            Capture(window, "5-settings");
            _report.Check("Vendor database is available", vm.Settings.VendorInfo.Contains("assignments"), vm.Settings.VendorInfo);

            await CheckLanguagesAsync(window, vm);
            await LeaveWindowAsync(window);

            // The guest profile is kept only when saved; saving here also spares the question at closing.
            var (profile, profileError) = window.Services!.Sites.SaveAs($"UI check saved {DateTime.Now:HHmmssfff}", vm.Monitor.Entries(), vm.Network.SelectedAdapter?.Name);
            _report.Check("The guest profile can be saved as a profile", profile is not null, profileError ?? profile!.Name);

            // Monitoring goes on and adds measurements after the saving, which closing would ask about.
            window.SkipProfileQuestion = true;

            // Closing with monitoring active verifies that background work is stopped.
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            var timer = Stopwatch.StartNew();
            window.Closed += (_, _) =>
            {
                _report.Check("The window closes and monitoring stops", !window.Services!.Monitor.IsRunning, $"{timer.ElapsedMilliseconds} ms {window.ShutdownProblems}");
                var saved = profile is null
                    ? string.Empty
                    : Path.Combine(window.Services.Sites.ContentDirectory(profile.Id), Core.Sites.ProfileFolders.Settings, "devices.json");
                _report.Check("Devices and favorites are saved", File.Exists(saved) && File.ReadAllText(saved).Contains("\"IsFavorite\": true"), saved);
                var placement = Placement(window);
                _report.Check(
                    "The window position is saved, with the size from before it was maximized",
                    placement is { Maximized: true, X: LeftPixels, Y: TopPixels } && Math.Abs(placement.Width - LeftWidth) <= 2 && Math.Abs(placement.Height - LeftHeight) <= 2,
                    $"{placement}");
                ExitCode = _report.Finish();
            };
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(40));
        }
        catch (Exception ex)
        {
            _report.Check("UI check ran to completion", false, ex.ToString());
            ExitCode = _report.Finish();
            window.SkipProfileQuestion = true;
            window.Close();
        }
    }

    private const int LeftPixels = 40;
    private const int TopPixels = 30;
    private const double LeftWidth = 940;
    private const double LeftHeight = 640;

    private WindowPlacement? Placement(MainWindow window) =>
        new WindowPlacementStore(window.Services!.DataDirectory, window.Services.Log).Load();

    /// <summary>On a second run into the same folder, the window must be as the first run left it.</summary>
    private async Task CheckRestoredWindowAsync(MainWindow window)
    {
        if (Placement(window) is not { Maximized: true } saved)
        {
            return;
        }

        var maximized = window.WindowState == WindowState.Maximized;
        var large = $"{window.Bounds.Width:0}x{window.Bounds.Height:0}";
        window.WindowState = WindowState.Normal;
        await Task.Delay(1500);
        _report.Check(
            "The window opens as it was closed",
            maximized && Math.Abs(window.Bounds.Width - saved.Width) <= 2 && Math.Abs(window.Bounds.Height - saved.Height) <= 2
            && Math.Abs(window.Position.X - saved.X!.Value) <= 2 && Math.Abs(window.Position.Y - saved.Y!.Value) <= 2,
            $"maximized {maximized} ({large}), restored {window.Bounds.Width:0}x{window.Bounds.Height:0} at {window.Position}; saved {saved}");
    }

    /// <summary>Gives the window a size and place of its own and maximizes it before closing.</summary>
    private static async Task LeaveWindowAsync(MainWindow window)
    {
        window.WindowState = WindowState.Normal;
        await Task.Delay(500);
        (window.Width, window.Height) = (LeftWidth, LeftHeight);
        window.Position = new PixelPoint(LeftPixels, TopPixels);
        await Task.Delay(1000);
        window.WindowState = WindowState.Maximized;
        await Task.Delay(1500);
    }

    /// <summary>The subnet list and the repeated scan on the real network.</summary>
    private async Task LoopScanAsync(MainWindow window, MainViewModel vm)
    {
        var adapter = vm.Network.Snapshot.FindAdapter(vm.Network.SelectedAdapter?.Id);
        var dhcp = adapter?.Addresses.FirstOrDefault(a => a.Origin == AddressOrigin.Dhcp);
        if (dhcp is null)
        {
            return;
        }

        var offered = (dhcp.PrefixLength < Core.Scanning.SubnetScanner.MinPrefixLength ? new Ipv4Subnet(dhcp.Address, 24) : dhcp.Subnet).ToString();
        _report.Check(
            "The scanner offers the DHCP network first",
            vm.Scanner.Suggestions.Count > 0 && vm.Scanner.Suggestions[0] == offered,
            string.Join(", ", vm.Scanner.Suggestions));

        vm.OpenScanner(new Ipv4Subnet(dhcp.Address, 28));
        vm.Scanner.SelectCommand.Execute(null);
        vm.Scanner.LoopPause = TimeSpan.FromMilliseconds(300);
        var loop = vm.Scanner.LoopCommand.ExecuteAsync(null);
        // The command reads the adapter before it marks itself as scanning, so the task shows whether it still runs.
        for (var i = 0; i < 600 && vm.Scanner.Passes < 3 && !loop.IsCompleted; i++)
        {
            await Task.Delay(100);
        }

        await Task.Delay(300);
        Capture(window, "2b-scanner-loop");
        var passes = vm.Scanner.Passes;
        var answered = vm.Scanner.Tiles.Where(t => t.IsResponded && !t.IsLocal).Select(t => t.Marker).ToList();
        vm.Scanner.CancelCommand.Execute(null);
        await loop.WaitAsync(TimeSpan.FromSeconds(20));
        _report.Check(
            "A loop scan repeats until stopped and keeps a change log",
            passes >= 3 && vm.Scanner.Log.Any(r => r.IsNote) && !vm.Scanner.IsScanning && answered.All(m => m.EndsWith("ms", StringComparison.Ordinal)),
            $"{passes} passes; {vm.Scanner.Log.Count} log line(s); ping tiles: {string.Join(", ", answered)}; {vm.Scanner.ProgressText} {vm.Scanner.Message}");
    }

    /// <summary>Switches the language while running and checks that no text is cut off, at two window sizes.</summary>
    private async Task CheckLanguagesAsync(MainWindow window, MainViewModel vm)
    {
        var original = (window.Width, window.Height);
        foreach (var language in new[] { UiLanguage.Russian, UiLanguage.English })
        {
            window.Services!.Settings.Update(s => s.Language = language);
            await Task.Delay(1200);
            if (language == UiLanguage.Russian)
            {
                // "Setevye interfeisy": the Russian name of the network interfaces page.
                _report.Check("The language changes without a restart", vm.Network.Title == "\u0421\u0435\u0442\u0435\u0432\u044b\u0435 \u0438\u043d\u0442\u0435\u0440\u0444\u0435\u0439\u0441\u044b", vm.Network.Title);
            }

            foreach (var (width, height) in new[] { (window.MinWidth, window.MinHeight), original })
            {
                (window.Width, window.Height) = (width, height);
                var problems = new List<string>();
                foreach (var page in vm.Pages.ToList())
                {
                    vm.CurrentPage = page;
                    await Task.Delay(500);
                    // Host names of this network are values, which tables may shorten.
                    var names = vm.Traceroute.Hops.Select(h => h.HostName).Concat(vm.Devices.Rows.Select(r => r.HostName)).Where(n => n.Length > 0).ToHashSet();
                    problems.AddRange(LayoutAudit.Find(window, text => IsData(text) || names.Contains(text)).Select(p => $"{page.Title}: {p}"));
                    if (language == UiLanguage.Russian && width > window.MinWidth)
                    {
                        Capture(window, $"ru-{vm.Pages.ToList().IndexOf(page) + 1}");
                    }
                }

                _report.Check($"All texts fit ({language}, {width:0}x{height:0})", problems.Count == 0, string.Join(" | ", problems.Take(12)));
            }
        }

        window.Services!.Settings.Update(s => s.Language = UiLanguage.English);
        await Task.Delay(500);
    }

    /// <summary>Adapter names, vendor names and other values that may be shortened.</summary>
    private static bool IsData(string text) =>
        text.StartsWith('[') || text.Contains("Hyper-V", StringComparison.Ordinal) || System.Net.IPAddress.TryParse(text, out _)
        || text.Contains("://", StringComparison.Ordinal) || text.StartsWith('★')
        || text.StartsWith("Unknown (locally", StringComparison.Ordinal) || text.StartsWith("\u041d\u0435\u0438\u0437\u0432\u0435\u0441\u0442\u0435\u043d (", StringComparison.Ordinal);

    private async Task ScanAsync(MainWindow window, MainViewModel vm)
    {
        var adapter = vm.Network.Snapshot.FindAdapter(vm.Network.SelectedAdapter?.Id);
        var primary = adapter?.Addresses.FirstOrDefault(a => !a.IsLinkLocal);
        if (primary is null)
        {
            _report.Check("There is a local subnet to scan", false);
            return;
        }

        vm.OpenScanner(new Ipv4Subnet(primary.Address, Math.Max(24, primary.PrefixLength)));
        vm.Scanner.SelectedPortProfile = vm.Scanner.PortProfiles.First(p => p.Id == Core.Scanning.PortProfile.NetworkId);
        await Task.Delay(500);

        // A timer on the interface thread: the longest gap between ticks is the longest freeze.
        var clock = Stopwatch.StartNew();
        long last = 0, worst = 0, worstAt = 0;
        var heartbeat = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Input, (_, _) =>
        {
            var now = clock.ElapsedMilliseconds;
            if (now - last > worst)
            {
                (worst, worstAt) = (now - last, last);
            }

            last = now;
        });
        heartbeat.Start();
        var scan = vm.Scanner.StartCommand.ExecuteAsync(null);
        await Task.Delay(1200);
        Capture(window, "2-scanner-running");

        // Saving the screenshot blocks the thread; that pause is caused by this check, not by the application.
        last = clock.ElapsedMilliseconds;
        await scan.WaitAsync(TimeSpan.FromMinutes(3));
        await Task.Delay(300);
        heartbeat.Stop();

        _report.Check("The scan finishes and fills the grid", vm.Scanner.Tiles.Count > 0 && vm.Scanner.Tiles.All(t => !t.IsPending && !t.IsScanning), vm.Scanner.ProgressText + " " + vm.Scanner.Message);
        _report.Check("The interface stays responsive during the scan", worst < MaximumStallMs, $"longest pause {worst} ms, starting {worstAt} ms after the scan began");
        _report.Line($"Green {vm.Scanner.RespondedCount}, yellow {vm.Scanner.ArpOnlyCount}, gray {vm.Scanner.NoResponseCount}");
        var tile = vm.Scanner.Tiles.FirstOrDefault(t => (t.IsResponded || t.IsArpOnly) && !t.IsLocal)
                   ?? vm.Scanner.Tiles.FirstOrDefault(t => t.IsResponded);
        if (tile is not null)
        {
            vm.Scanner.SelectCommand.Execute(tile);
            await Task.Delay(500);
        }

        _report.Check("Selecting a tile shows device details", vm.Scanner.Details is not null, vm.Scanner.Details?.IpText ?? "no device detected");
        Capture(window, "2-scanner");

        // Cancellation.
        var second = vm.Scanner.StartCommand.ExecuteAsync(null);
        await Task.Delay(400);
        var cancel = Stopwatch.StartNew();
        vm.Scanner.CancelCommand.Execute(null);
        await second.WaitAsync(TimeSpan.FromSeconds(20));
        _report.Check("A scan can be cancelled promptly", !vm.Scanner.IsScanning && cancel.ElapsedMilliseconds < 3000, $"{cancel.ElapsedMilliseconds} ms");
    }

    private void Capture(MainWindow window, string name)
    {
        var scale = window.RenderScaling;
        var size = new PixelSize((int)(window.Bounds.Width * scale), (int)(window.Bounds.Height * scale));
        using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(directory, name + ".png"), new PngBitmapEncoderOptions());
    }
}
