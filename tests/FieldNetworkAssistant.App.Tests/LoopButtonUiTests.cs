using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class LoopButtonUiTests
{
    private static Button Named(Harness h, string name) => h.Find<Button>(b => b.Name == name && b.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task The_scanner_has_no_separate_stop_button()
    {
        await using var h = await new Harness().ShowAsync();
        h.Vm.OpenScanner(S("192.168.1.0/28"));
        var page = h.Vm.Scanner;
        page.LoopPause = TimeSpan.FromMilliseconds(20);
        await Harness.SettleAsync();
        Assert.DoesNotContain(h.Window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Stop");

        page.ToggleLoopCommand.Execute(null);
        await Harness.Until(() => page.Passes >= 2);
        Assert.Equal("Stop loop", Named(h, "LoopButton").Content);
        Assert.False(page.ToggleScanCommand.CanExecute(null));
        page.ToggleLoopCommand.Execute(null);
        await Harness.Until(() => !page.IsScanning);
        Assert.Equal("Loop scan", Named(h, "LoopButton").Content);

        await page.StartCommand.ExecuteAsync(null);
        Assert.Equal("Scan / rescan", page.ScanButtonText);
        Assert.True(page.ToggleLoopCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Graphs_over_time_belong_to_a_loop_trace_only()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Traceroute;
        h.Vm.CurrentPage = page;
        page.SinglePause = TimeSpan.FromMilliseconds(5);
        page.Rounds = 2;
        page.Target = "10.9.9.9";

        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.False(page.ShowTimelines);
        Assert.Empty(page.Timelines);
        Assert.All(page.Hops, hop => Assert.Equal(string.Empty, hop.Mark));
        Assert.False(h.Window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "TimelineScroll").IsVisible);
        page.ToggleGraphCommand.Execute(page.Hops[0]);
        Assert.Empty(page.Timelines);
        await h.ScreenshotAsync("trace-single");

        page.SelectedInterval = page.Intervals[0];
        page.ToggleLoopCommand.Execute(null);
        await Harness.Until(() => page.Timelines.Count == 1);
        await Harness.SettleAsync();
        Assert.True(page.ShowTimelines);
        Assert.Equal("Stop loop", Named(h, "LoopButton").Content);
        Assert.False(page.ToggleTraceCommand.CanExecute(null));
        page.ToggleLoopCommand.Execute(null);
        await Harness.Until(() => !page.IsRunning);

        // What a stopped loop measured stays on screen.
        Assert.True(page.ShowTimelines);
        Assert.Single(page.Timelines);
        Assert.DoesNotContain(h.Window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Stop");
    }
}
