using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

internal sealed class RecordingUi : IUserInterface
{
    public List<string> Opened { get; } = [];

    public List<string> Confirmations { get; } = [];

    /// <summary>The texts of the confirmations, in the same order.</summary>
    public List<string> Messages { get; } = [];

    public bool Answer { get; set; } = true;

    /// <summary>Answers for the next confirmations, one each; afterwards <see cref="Answer"/> applies again.</summary>
    public Queue<bool> Answers { get; } = new();

    public string? SavePath { get; set; }

    public string? OpenPath { get; set; }

    public string? Clipboard { get; private set; }

    /// <summary>The questions with two actions, by title.</summary>
    public List<string> Questions { get; } = [];

    /// <summary>Answers for the next questions, one each; afterwards <see cref="Choice"/> applies.</summary>
    public Queue<DialogAnswer> Choices { get; } = new();

    public DialogAnswer Choice { get; set; } = DialogAnswer.No;

    /// <summary>What the user types into a prompt; null cancels it.</summary>
    public string? Typed { get; set; }

    public List<string> Files { get; } = [];

    public string? FolderPath { get; set; }

    public Task<DialogAnswer> AskAsync(string title, string message, string yesText, string noText)
    {
        Questions.Add(title);
        Messages.Add(message);
        return Task.FromResult(Choices.TryDequeue(out var next) ? next : Choice);
    }

    public Task<string?> PromptAsync(string title, string message, string confirmText, string initial) => Task.FromResult(Typed);

    public Task<IReadOnlyList<string>> PickFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([.. Files]);

    public Task<string?> PickFolderAsync(string title) => Task.FromResult(FolderPath);

    public Task<bool> ConfirmAsync(string title, string message, string confirmText)
    {
        Confirmations.Add(title);
        Messages.Add(message);
        return Task.FromResult(Answers.TryDequeue(out var next) ? next : Answer);
    }

    public Task<string?> PickSaveFileAsync(string title, string suggestedName, string typeName, string extension) => Task.FromResult(SavePath);

    public Task<string?> PickOpenFileAsync(string title, string typeName, string extension) => Task.FromResult(OpenPath);

    public Task SetClipboardAsync(string text)
    {
        Clipboard = text;
        return Task.CompletedTask;
    }

    public bool Closed { get; private set; }

    public void CloseApplication() => Closed = true;

    public Task<IReadOnlyList<string>> PickCsvFilesAsync() => Task.FromResult<IReadOnlyList<string>>([]);

    public string? Open(string target)
    {
        Opened.Add(target);
        return null;
    }
}

public class MultiInterfaceUiTests
{
    /// <summary>A laptop with Ethernet and Wi-Fi on the same router, plus a VPN adapter.</summary>
    private static async Task<Harness> LaptopAsync()
    {
        var h = new Harness();
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")) with { Gateways = [A("192.168.1.1")], DnsServers = [A("192.168.1.1")] });
        h.Network.Put(FakeNetwork.Vpn(FakeNetwork.Address("10.8.0.2/24")));
        await h.ShowAsync();
        return h;
    }

    private static async Task SelectAsync(Harness h, string id)
    {
        h.Vm.Network.SelectedAdapter = h.Vm.Network.Adapters.Single(a => a.Id == id);
        await Harness.SettleAsync(300);
    }

    [AvaloniaFact]
    public async Task Lists_interfaces_by_type_and_filters_unsuitable_ones()
    {
        await using var h = await LaptopAsync();
        var page = h.Vm.Network;

        Assert.Equal([FakeNetwork.EthId, FakeNetwork.WifiId], page.Adapters.Select(a => a.Id));
        Assert.StartsWith("[Wi-Fi]", page.Adapters[1].Display);
        Assert.Equal(FakeNetwork.EthId, page.SelectedAdapter!.Id);
        Assert.Contains("'Wi-Fi' is on the same IP network", page.SharedSubnetNote);

        page.ShowAllAdapters = true;
        await Harness.SettleAsync();
        await SelectAsync(h, FakeNetwork.VpnId);
        Assert.False(page.StartCommand.CanExecute(null));
        Assert.Equal("VPN / tunnel", page.InterfaceType);
        Assert.Contains("never added", page.AdapterWarning);
        Assert.Equal("10.8.0.2/24  (manual)", page.Ipv4Addresses);
    }

    [AvaloniaFact]
    public async Task Shows_Wifi_details_separately_and_reads_the_name_only_on_request()
    {
        await using var h = await LaptopAsync();
        await SelectAsync(h, FakeNetwork.WifiId);

        // The details of the Wi-Fi connection are on the Wi-Fi page.
        h.Vm.CurrentPage = h.Vm.Wifi;
        var wifi = h.Vm.Wifi.Connection;
        await Harness.Until(() => wifi.IsAvailable);

        Assert.True(wifi.IsVisible);
        Assert.Equal("Connected", wifi.State);
        Assert.Contains("78 %", wifi.Signal);
        Assert.Contains("-56 dBm", wifi.Signal);
        Assert.Contains("5 GHz", wifi.RadioChannel);
        Assert.Contains("Not read", wifi.Network);
        Assert.Equal(0, h.Wireless.NameRequests);
        Assert.Contains("192.168.1.60/24  (DHCP)", h.Vm.Network.Ipv4Addresses);

        await wifi.ShowNetworkNameCommand.ExecuteAsync(null);
        await Harness.Until(() => wifi.Network == "Site-Office");
        Assert.StartsWith("00:11:22:33:44:01", wifi.AccessPoint);
        Assert.Contains("WPA2-Personal", wifi.Security);
        h.Find<TabControl>().SelectedIndex = 4;
        await h.ScreenshotAsync("6-wifi-connection");

        await wifi.HideNetworkNameCommand.ExecuteAsync(null);
        await Harness.Until(() => wifi.Network.Contains("Not read"));
    }

    [AvaloniaFact]
    public async Task Explains_denied_Location_access_and_missing_Wifi_support()
    {
        await using var h = await LaptopAsync();
        h.Wireless.LocationAllowed = false;
        await SelectAsync(h, FakeNetwork.WifiId);
        h.Vm.CurrentPage = h.Vm.Wifi;
        var wifi = h.Vm.Wifi.Connection;
        await Harness.Until(() => wifi.IsAvailable);
        await wifi.ShowNetworkNameCommand.ExecuteAsync(null);
        await Harness.Until(() => wifi.IsNameDenied);
        Assert.Contains("Location access", wifi.Notice);

        h.Wireless.Available = false;
        await h.Vm.Network.RefreshAsync();
        await Harness.Until(() => !wifi.IsAvailable);
        Assert.Contains("work normally", wifi.Notice);

        h.Wireless.Throw = true;
        await h.Vm.Network.RefreshAsync();
        await Harness.Until(() => wifi.Notice!.Contains("could not be read"));
        await h.Vm.Network.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Network.Capture().FindAdapter(FakeNetwork.WifiId)!.Addresses.Count > 1);
    }

    [AvaloniaFact]
    public async Task Configuration_follows_the_selected_interface_only_after_Start()
    {
        await using var h = await LaptopAsync();
        var page = h.Vm.Network;
        List<string> On(string id) => h.Network.Capture().FindAdapter(id)!.Addresses.Select(a => a.Address.ToString()).Order(StringComparer.Ordinal).ToList();

        await SelectAsync(h, FakeNetwork.WifiId);
        await page.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => On(FakeNetwork.WifiId).Count == 3);
        Assert.Equal(["192.168.1.50"], On(FakeNetwork.EthId));

        await SelectAsync(h, FakeNetwork.EthId);
        await Harness.Until(() => !page.IsRunning && On(FakeNetwork.WifiId).Count == 1);
        await Harness.SettleAsync(400);

        // Nothing is added to the newly selected adapter until Start is pressed again.
        Assert.Equal(["192.168.1.50"], On(FakeNetwork.EthId));
        Assert.Contains("Press Start", page.Message);
    }

    [AvaloniaFact]
    public async Task The_scanner_uses_the_selected_interface_and_stops_if_it_changes()
    {
        await using var h = await LaptopAsync();
        await SelectAsync(h, FakeNetwork.WifiId);
        h.Vm.OpenScanner(S("192.168.1.0/24"));

        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);

        Assert.All(h.Ping.Calls, c => Assert.Equal(A("192.168.1.60"), c.Source));
        Assert.Contains("on 'Wi-Fi' from 192.168.1.60", h.Vm.Scanner.ProgressText);
        Assert.All(h.Services.Inventory.Records, r => Assert.Equal("Wi-Fi", r.Interface));
        await h.ScreenshotAsync("7-scanner-wifi");

        h.Ping.Delay = TimeSpan.FromMilliseconds(300);
        var scan = h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Vm.Scanner.IsScanning);
        h.Vm.Network.SelectedAdapter = h.Vm.Network.Adapters.Single(a => a.Id == FakeNetwork.EthId);
        await scan;
        Assert.Contains("another interface", h.Vm.Scanner.Message);
    }

    [AvaloniaFact]
    public async Task Monitored_devices_stay_on_their_interface()
    {
        await using var h = await LaptopAsync();
        var page = h.Vm.Monitor;
        h.Vm.CurrentPage = page;
        await SelectAsync(h, FakeNetwork.WifiId);
        page.NewAddress = "192.168.1.1";
        page.AddNewCommand.Execute(null);
        await SelectAsync(h, FakeNetwork.EthId);
        page.NewAddress = "192.168.1.1";
        page.AddNewCommand.Execute(null);
        Assert.Equal(["Wi-Fi", "Ethernet"], page.Rows.Select(r => r.Interface));

        page.IntervalSeconds = 1;
        page.StartCommand.Execute(null);
        await Harness.Until(() => page.Rows.All(r => r.State == "Online"), 15000);
        h.Network.Update(FakeNetwork.WifiId, a => a with { MediaConnected = false });
        await Harness.Until(() => page.Rows[0].State == "No interface", 15000);
        Assert.Equal("Online", page.Rows[1].State);
        Assert.Contains("not connected", page.Rows[0].Note);
        await h.ScreenshotAsync("8-monitor-interfaces");
        await page.StopCommand.ExecuteAsync(null);
    }

    [AvaloniaFact]
    public async Task Warns_when_a_browser_would_use_another_interface()
    {
        await using var h = await LaptopAsync();
        await SelectAsync(h, FakeNetwork.WifiId);
        var ui = new RecordingUi();
        var actions = new DeviceActions(h.Services, ui, h.Vm);

        h.Network.RouteInterface = 10;
        var warning = actions.OpenWeb(A("192.168.1.1"), secure: false);
        Assert.Contains("through 'Ethernet'", warning);

        h.Network.RouteInterface = 20;
        Assert.Null(actions.OpenWeb(A("192.168.1.1"), secure: true));
        Assert.Equal(["http://192.168.1.1/", "https://192.168.1.1/"], ui.Opened);
        Assert.Contains("via 'Wi-Fi'", await actions.PingAsync(A("192.168.1.1"), TestContext.Current.CancellationToken));
    }

    [AvaloniaFact]
    public async Task Virtual_adapters_become_selectable_through_the_setting()
    {
        await using var h = new Harness();
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Address("172.20.0.1/24")) with { Kind = AdapterKind.Ethernet, IsPhysical = false, Name = "vEthernet", Description = "Hyper-V Virtual Ethernet Adapter" });
        await h.ShowAsync();
        Assert.Single(h.Vm.Network.Adapters);

        h.Vm.Settings.AllowVirtualAdapters = true;
        await h.Vm.Settings.SaveCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Vm.Network.Adapters.Count == 2);
        Assert.True(h.Vm.Network.Adapters[1].Eligible);
    }
}
