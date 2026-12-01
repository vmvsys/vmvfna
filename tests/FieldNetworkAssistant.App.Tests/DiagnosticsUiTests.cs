using FieldNetworkAssistant.App.Services;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

internal static class Loopback
{
    /// <summary>An interface whose address is the loopback address, so that tools can open real sockets to fakes.</summary>
    public static async Task<Harness> StartAsync(Harness harness)
    {
        harness.Network.Put(FakeNetwork.Ethernet(FakeNetwork.Address("127.0.0.1/8", AddressOrigin.Dhcp)) with { Gateways = [A("127.0.0.254")] });
        return await harness.ShowAsync();
    }

    public static FakeRtspServer Camera(string? password = null) => new((line, headers) =>
    {
        var method = line.Split(' ')[0];
        if (password is not null && method != "OPTIONS" && !headers.ContainsKey("Authorization"))
        {
            return FakeRtspServer.Reply(401, "Unauthorized", headers: ["WWW-Authenticate: Digest realm=\"cam\", nonce=\"abc\""]);
        }

        return method switch
        {
            "OPTIONS" => FakeRtspServer.Reply(200, headers: ["Public: OPTIONS, DESCRIBE, SETUP, TEARDOWN", "Server: TestCam/1.0"]),
            "DESCRIBE" => FakeRtspServer.Reply(200, body: Samples.Sdp, headers: ["Content-Type: application/sdp"]),
            "SETUP" => FakeRtspServer.Reply(200, headers: ["Session: 1", "Transport: " + headers["Transport"]]),
            _ => FakeRtspServer.Reply(200),
        };
    });

    public static FakeDiscoveryResponder Onvif(int servicePort) => new((_, id) =>
    [
        Samples.ProbeMatch(id, xaddrs: $"http://127.0.0.1:{servicePort}/onvif/device_service"),
        Samples.ProbeMatch(id, xaddrs: $"http://127.0.0.1:{servicePort}/onvif/device_service"),
    ]);

    public static FakeHttpServer UpnpDevice() => new((_, _, _) => (200, "Content-Type: text/xml\r\n", Samples.UpnpDescription));

    public static FakeSsdpResponder Ssdp(int descriptionPort) => new(_ =>
    [
        Samples.SsdpAnswer($"http://127.0.0.1:{descriptionPort}/desc.xml"),
        Samples.SsdpAnswer($"http://127.0.0.1:{descriptionPort}/desc.xml", "upnp:rootdevice"),
    ]);

    public static FakeHttpServer DeviceService() => new((_, _, body) =>
    {
        static string Soap(string content) => $"""<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Body>{content}</s:Body></s:Envelope>""";
        return body.Contains("GetDeviceInformation") && !body.Contains("UsernameToken")
            ? (401, string.Empty, string.Empty)
            : (200, string.Empty, Soap(body.Contains("GetDeviceInformation")
                ? "<R><Manufacturer>Acme</Manufacturer><Model>Cam 4</Model><FirmwareVersion>5.5</FirmwareVersion></R>"
                : "<R/>"));
    });
}

public class DhcpAndRouteUiTests
{
    private sealed class Renewer : Core.Diagnostics.IDhcpRenewer
    {
        public int Calls;

        public int Renew(AdapterSnapshot adapter)
        {
            Calls++;
            return 0;
        }
    }

    [AvaloniaFact]
    public async Task The_DHCP_page_shows_the_lease_and_changes_nothing_by_itself()
    {
        await using var h = await new Harness().ShowAsync();
        h.Vm.CurrentPage = h.Vm.Dhcp;
        await Harness.Until(() => h.Vm.Dhcp.Report?.Server is not null);

        var values = h.Vm.Dhcp.Fields.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal("192.168.1.50", values["IPv4 address"]);
        Assert.StartsWith("255.255.255.0", values["Subnet mask"]);
        Assert.Equal("192.168.1.1", values["DHCP server"]);
        Assert.Equal("site.example", values["DNS suffix"]);
        Assert.Contains("1 d", values["Lease duration"] + "1 d");
        Assert.True(h.Vm.Dhcp.RenewCommand.CanExecute(null));
        Assert.Empty(h.Network.Created);
        Assert.Empty(h.Network.Deleted);
        await h.ScreenshotAsync("dhcp");

        h.Dhcp.Details = null;
        await h.Vm.Dhcp.RefreshAsync();
        await Harness.Until(() => h.Vm.Dhcp.Fields.Any(f => f.Label == "Lease obtained" && f.Value == "Not reported"));
    }

    [AvaloniaFact]
    public async Task Renewing_asks_first_and_a_refusal_changes_nothing()
    {
        await using var h = await new Harness().ShowAsync();
        h.Vm.CurrentPage = h.Vm.Dhcp;
        await Harness.Until(() => h.Vm.Dhcp.RenewCommand.CanExecute(null));
        h.Ui.Answer = false;
        await h.Vm.Dhcp.RenewCommand.ExecuteAsync(null);
        Assert.Equal(["Renew DHCP lease"], h.Ui.Confirmations);
        Assert.Null(h.Vm.Dhcp.Message);

        // The simulated broker offers no renewal, which must be shown as an error.
        h.Ui.Answer = true;
        await h.Vm.Dhcp.RenewCommand.ExecuteAsync(null);
        Assert.True(h.Vm.Dhcp.IsError);
    }

    [AvaloniaFact]
    public async Task The_route_page_filters_and_marks_the_preferred_default_route()
    {
        await using var h = await new Harness().ShowAsync();
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")));
        await Harness.SettleAsync();
        h.Network.Put(new AdapterSnapshot { Id = "{loopback}", Index = 1, Name = "Loopback Pseudo-Interface 1", Kind = AdapterKind.Loopback, IsUp = true, MediaConnected = true, Addresses = [FakeNetwork.Address("127.0.0.1/8", AddressOrigin.Other)] });
        await Harness.SettleAsync();
        h.Vm.CurrentPage = h.Vm.Routes;
        var page = h.Vm.Routes;
        await Harness.Until(() => page.Rows.Count == 6);

        Assert.Equal(["Preferred", "Alternative"], page.Rows.Where(r => r.IsDefault).Select(r => r.State));
        page.DefaultOnly = true;
        Assert.Equal(2, page.Rows.Count);
        page.SelectedInterfaceOnly = true;
        Assert.Equal("Ethernet", Assert.Single(page.Rows).Interface);
        page.DefaultOnly = page.SelectedInterfaceOnly = false;
        page.Filter = "10.20";
        Assert.Equal("Static", Assert.Single(page.Rows).Origin);
        page.Filter = string.Empty;
        await h.ScreenshotAsync("routes");
    }

    [AvaloniaFact]
    public async Task The_traceroute_page_shows_each_hop_and_can_be_stopped()
    {
        await using var h = await new Harness().ShowAsync();
        h.Vm.CurrentPage = h.Vm.Traceroute;
        var page = h.Vm.Traceroute;

        page.Target = "not an address!";
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.IsError);

        page.Target = "10.9.9.9";
        page.Rounds = 3;
        page.SinglePause = TimeSpan.Zero;
        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.All(h.Path.Sources, source => Assert.Equal(A("192.168.1.50"), source));

        // The probes leave through whichever interface is selected.
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")) with { Gateways = [A("192.168.1.1")] });
        // The list follows on the next refresh; on a slow machine that takes a while.
        await Harness.Until(() => h.Vm.Network.Adapters.Any(a => a.Id == FakeNetwork.WifiId));
        h.Vm.Network.SelectedAdapter = h.Vm.Network.Adapters.Single(a => a.Id == FakeNetwork.WifiId);
        await Harness.SettleAsync(300);
        h.Path.Sources.Clear();
        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.NotEmpty(h.Path.Sources);
        Assert.All(h.Path.Sources, source => Assert.Equal(A("192.168.1.60"), source));
        Assert.Equal(["192.168.1.1", "*", "10.9.9.9"], page.Hops.Select(r => r.Address));
        Assert.Equal(["3", "0", "1", "1", "1", "1"], Figures(page.Hops[0]));
        Assert.Equal(["3", "100", "*", "*", "*", "*"], Figures(page.Hops[1]));
        Assert.Equal(["3", "0", "12", "12", "12", "12"], Figures(page.Hops[2]));
        Assert.Equal("The destination answered.", page.Summary);
        Assert.Contains("average 12 ms", page.RoundTrip);
        Assert.Equal(3, page.GraphRows.Count);

        // A single trace has no graphs over time; the table and the graph column show it.
        Assert.False(page.ShowTimelines);
        Assert.Empty(page.Timelines);
        Assert.Equal(3, h.Services.LastTrace!.Hops[0].Statistics!.Sent);
        await h.ScreenshotAsync("traceroute");

        // In a narrow window the name and the extremes make room for the graph, and come back in a wide one.
        TextBlock[] Extras() => h.Window.GetVisualDescendants().OfType<TextBlock>().Where(b => b.Classes.Contains("extra") && b.IsEffectivelyVisible).ToArray();
        double GraphWidth() => h.Find<Views.TraceGraph>().Bounds.Width;
        Assert.NotEmpty(Extras());
        h.Window.Width = 880;
        await Harness.SettleAsync(300);
        Assert.Empty(Extras());
        Assert.True(GraphWidth() >= 200, $"The graph is only {GraphWidth():0} wide.");
        h.Window.Width = 1280;
        await Harness.SettleAsync(300);
        Assert.NotEmpty(Extras());
        Assert.True(GraphWidth() >= 200);

        // A loop trace goes on, measuring every hop each round, until it is stopped.
        page.SelectedInterval = page.Intervals[0];
        var looping = page.LoopCommand.ExecuteAsync(null);
        await Harness.Until(() => page.Hops.Count == 3 && page.Session!.Rounds >= 2);
        Assert.True(page.IsRunning && page.IsLooping);
        Assert.False(page.StartCommand.CanExecute(null));
        Assert.StartsWith("Loop trace to", page.Summary);
        page.SelectedFocus = page.FocusChoices.Single(c => c.Value == 10);
        page.Stop();
        await looping;
        Assert.False(page.IsRunning);
        Assert.StartsWith("Trace stopped after", page.Summary);
        Assert.NotEmpty(page.Hops);

        // The end of the path is graphed over time; clicking other hops adds or removes theirs.
        Assert.Equal(3, Assert.Single(page.Timelines).Ttl);
        Assert.Equal(page.Session!.Rounds, page.Timelines[0].Samples.Count);
        page.ToggleGraphCommand.Execute(page.Hops[0]);
        Assert.Equal([1, 3], page.Timelines.Select(l => l.Ttl));
        page.ToggleGraphCommand.Execute(page.Hops[2]);
        Assert.Equal([1], page.Timelines.Select(l => l.Ttl));
        Assert.Equal([true, false, false], page.Hops.Select(r => r.IsGraphed));
        page.ToggleGraphCommand.Execute(page.Hops[2]);
        await h.ScreenshotAsync("traceroute-loop");

        h.Path.Delay = TimeSpan.FromSeconds(30);
        var running = page.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => page.IsRunning);
        page.Stop();
        await running;
        Assert.False(page.IsRunning);
        Assert.StartsWith("Trace stopped", page.Summary);

        static string[] Figures(HopRow row) => [row.Sent, row.Loss, row.Current, row.Average, row.Minimum, row.Maximum];
    }
}

public class OnvifAndRtspUiTests
{
    private static string AllFiles(string directory) =>
        string.Join('\n', System.IO.Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    [AvaloniaFact]
    public async Task Discovery_lists_a_device_once_reads_details_and_adds_it_to_the_inventory()
    {
        await using var service = Loopback.DeviceService();
        await using var responder = Loopback.Onvif(service.Port);
        await using var h = await Loopback.StartAsync(new Harness(discovery: responder.EndPoint));
        h.Vm.CurrentPage = h.Vm.Onvif;
        var page = h.Vm.Onvif;
        page.Seconds = 1;

        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        var row = Assert.Single(page.Devices);
        Assert.Equal("Gate camera", row.Name);
        Assert.Empty(h.Services.Inventory.Records);
        page.Selected = row;
        await page.ReadDetailsCommand.ExecuteAsync(null);
        Assert.Equal("The device gives its details only with a user name and password.", page.ActionResult);

        page.Credentials.UserName = "admin";
        page.Credentials.Password = "Hidden-77";
        page.Credentials.Remember = true;
        await page.ReadDetailsCommand.ExecuteAsync(null);
        Assert.Equal("Details read.", page.ActionResult);
        Assert.Contains(page.SelectedFields, f => f is { Label: "Manufacturer", Value: "Acme" });
        Assert.Equal("Hidden-77", Assert.Single(h.Credentials.Stored).Value.Password);

        page.FavoriteCommand.Execute(null);
        var record = Assert.Single(h.Services.Inventory.Records);
        Assert.True(record.IsFavorite);
        Assert.Equal("Acme", record.Onvif!.Manufacturer);
        Assert.Equal("camera", record.Fingerprint!.TypeId);
        await h.ScreenshotAsync("onvif");

        // Searching again does not duplicate the record or lose what was read.
        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.Equal("Acme", Assert.Single(h.Services.Inventory.Records).Onvif!.Manufacturer);
        Assert.DoesNotContain("Hidden-77", AllFiles(h.Directory.Path));

        await page.CopyIpCommand.ExecuteAsync(null);
    }

    [AvaloniaFact]
    public async Task A_password_typed_for_one_device_is_not_offered_to_another()
    {
        await using var h = await new Harness().ShowAsync();
        h.Credentials.Stored["rtsp:10.0.0.1:554"] = new("saved", "one");
        var page = h.Vm.Rtsp;
        page.Host = "10.0.0.1";
        Assert.Equal(("saved", "one"), (page.Credentials.UserName, page.Credentials.Password));
        page.Host = "10.0.0.2";
        Assert.Equal((string.Empty, string.Empty), (page.Credentials.UserName, page.Credentials.Password));
    }

    [AvaloniaFact]
    public async Task A_password_typed_before_the_address_stays_while_typing_but_not_after_it_was_used()
    {
        await using var camera = Loopback.Camera("pw");
        await using var h = await Loopback.StartAsync(new Harness());
        var page = h.Vm.Rtsp;
        page.Credentials.UserName = "admin";
        page.Credentials.Password = "pw";

        // As typed key by key: every complete form is another address.
        foreach (var partial in new[] { "127.0.0.1", "127.0.0.12", "127.0.0.1" })
        {
            page.Host = partial;
        }

        page.Port = camera.Port;
        Assert.Equal(("admin", "pw"), (page.Credentials.UserName, page.Credentials.Password));
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.Result!.CredentialsAccepted);

        page.Host = "127.0.0.2";
        Assert.Equal((string.Empty, string.Empty), (page.Credentials.UserName, page.Credentials.Password));
    }

    [AvaloniaFact]
    public async Task Picking_another_discovered_device_removes_a_typed_password()
    {
        await using var service = Loopback.DeviceService();
        await using var responder = new FakeDiscoveryResponder((_, id) =>
        [
            Samples.ProbeMatch(id, xaddrs: $"http://127.0.0.1:{service.Port}/a"),
            Samples.ProbeMatch(id, endpoint: "urn:uuid:other", xaddrs: $"http://127.0.0.1:{service.Port}/b"),
        ]);
        await using var h = await Loopback.StartAsync(new Harness(discovery: responder.EndPoint));
        var page = h.Vm.Onvif;
        page.Seconds = 1;
        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.Equal(2, page.Devices.Count);

        page.Selected = page.Devices[0];
        page.Credentials.Password = "typed";
        page.Selected = null;
        page.Selected = page.Devices[1];

        // Both test devices share the loopback address, so the selection is cleared in between, as it is when it
        // moves to a device at another address.
        Assert.Empty(page.Credentials.Password);
    }

    [AvaloniaFact]
    public async Task The_RTSP_page_tests_a_stream_without_storing_the_password()
    {
        await using var camera = Loopback.Camera("Hidden-88");
        await using var h = await Loopback.StartAsync(new Harness());
        h.Vm.CurrentPage = h.Vm.Rtsp;
        var page = h.Vm.Rtsp;

        page.Url = $"rtsp://admin:Hidden-88@127.0.0.1:{camera.Port}/stream1";
        Assert.Equal($"rtsp://127.0.0.1:{camera.Port}/stream1", page.Url);
        Assert.Equal(("admin", "Hidden-88", "127.0.0.1"), (page.Credentials.UserName, page.Credentials.Password, page.Host));
        h.Services.Inventory.Update(new Core.Inventory.DeviceRecord { IpAddress = A("127.0.0.1"), Description = "Gate", IsFavorite = true });

        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        Assert.True(page.Result!.DescribeSucceeded);
        Assert.Equal(6, page.Steps.Count);
        Assert.Contains("m=video", page.Sdp);
        var record = h.Services.Inventory.Find(A("127.0.0.1"), null)!;
        Assert.True(record.Rtsp!.DescribeSucceeded);
        Assert.Equal("Gate", record.Description);
        Assert.Empty(h.Credentials.Stored);
        Assert.DoesNotContain("Hidden-88", AllFiles(h.Directory.Path));
        await h.ScreenshotAsync("rtsp");

        page.Url = "http://example";
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
    }

    [AvaloniaFact]
    public async Task Identification_on_request_fills_in_the_type_guess()
    {
        await using var h = await new Harness().ShowAsync();
        h.Tcp.Open.Add((A("192.168.1.23"), 9100));
        h.Services.Inventory.Update(new Core.Inventory.DeviceRecord { IpAddress = A("192.168.1.23"), Description = "Hall", IsFavorite = true });
        h.Vm.CurrentPage = h.Vm.Devices;
        h.Vm.Devices.SelectedRow = h.Vm.Devices.Rows[0];
        var details = h.Vm.Devices.Details!;
        Assert.StartsWith("Unknown device", details.GuessText);

        await details.IdentifyCommand.ExecuteAsync(null);

        Assert.StartsWith("Probably: Printer", details.GuessText);
        Assert.Contains("9100", details.GuessReasons);
        Assert.Equal("Hall", h.Services.Inventory.Records.Single().Description);
        await Harness.Until(() => h.Vm.Devices.Rows[0].Guess.StartsWith("Printer", StringComparison.Ordinal));

        await h.Vm.Devices.IdentifyAllCommand.ExecuteAsync(null);
        Assert.StartsWith("Identification finished", h.Vm.Devices.Message);
    }
}

public class SiteAndReportUiTests
{
    private static async Task ScanAsync(Harness h)
    {
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        h.Vm.Scanner.SelectedPortProfile = h.Vm.Scanner.PortProfiles.First(p => p.Id == "network");
        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
    }

    [AvaloniaFact]
    public async Task Switching_profiles_asks_first_swaps_everything_and_applies_the_network_only_with_consent()
    {
        using var directory = new TempDirectory();
        await using (var h = await new Harness(directory).ShowAsync())
        {
            await ScanAsync(h);
            var known = h.Services.Inventory.Records.Count;
            h.Vm.Monitor.AddTarget(A("192.168.1.1"), "gw");
            await h.Vm.Network.StartCommand.ExecuteAsync(null);
            await Harness.Until(() => h.Vm.Network.Profiles.Any(p => p.IsActive));
            var added = h.Network.Created.Count;

            var page = h.Vm.Sites;
            h.Vm.CurrentPage = page;
            h.Ui.Typed = "Office";
            await page.SaveCurrentCommand.ExecuteAsync(null);
            var office = h.Services.Sites.Active;
            Assert.Equal("Office", office.Name);
            Assert.True(office.Settings.Network.AutoConfigure);
            Assert.False(h.Vm.HasUnsavedChanges);
            Assert.Equal("Profile: Office", h.Vm.ProfileSummary);

            // Declining to stop what runs keeps everything as it is.
            h.Ui.Answer = false;
            await page.NewGuestCommand.ExecuteAsync(null);
            Assert.True(h.Vm.Network.IsRunning);
            Assert.Equal(office.Id, h.Services.Sites.Active.Id);

            h.Ui.Answer = true;
            await page.NewGuestCommand.ExecuteAsync(null);
            await Harness.SettleAsync(400);
            Assert.True(h.Services.Sites.IsGuest);
            Assert.False(h.Vm.Network.IsRunning);
            Assert.Equal(added, h.Network.Deleted.Count);
            Assert.Empty(h.Services.Inventory.Records);
            Assert.Empty(h.Vm.Devices.Rows);
            Assert.Empty(h.Vm.Monitor.Rows);
            Assert.DoesNotContain(h.Vm.Scanner.Tiles, t => t.IsResponded);
            Assert.False(h.Vm.HasUnsavedChanges);
            Assert.Empty(h.Ui.Questions);

            // Opening the profile offers its network setup; declining changes nothing.
            h.Ui.Answer = false;
            await h.Vm.OpenProfileAsync(office.Id);
            Assert.Equal(known, h.Services.Inventory.Records.Count);
            Assert.Equal("gw", Assert.Single(h.Vm.Monitor.Rows).Name);
            Assert.False(h.Vm.Monitor.IsRunning);
            Assert.False(h.Vm.Network.IsRunning);
            Assert.Equal(added, h.Network.Created.Count);
            Assert.Contains("Apply the network settings of the profile", h.Ui.Confirmations);
            Assert.False(h.Vm.HasUnsavedChanges);
            await h.ScreenshotAsync("sites");

            // A change is asked about when leaving; cancelling stays.
            h.Vm.Monitor.AddTarget(A("192.168.1.23"), "pc");
            Assert.True(h.Vm.HasUnsavedChanges);
            h.Ui.Choices.Enqueue(DialogAnswer.Cancel);
            await page.NewGuestCommand.ExecuteAsync(null);
            Assert.Equal(office.Id, h.Services.Sites.Active.Id);

            // Not updating keeps the profile as it was saved.
            h.Ui.Choices.Enqueue(DialogAnswer.No);
            await page.NewGuestCommand.ExecuteAsync(null);
            h.Ui.Answer = true;
            await h.Vm.OpenProfileAsync(office.Id);
            await Harness.Until(() => h.Vm.Network.Profiles.Any(p => p.IsActive));
            Assert.True(h.Vm.Network.IsRunning);
            Assert.Single(h.Vm.Monitor.Rows);
            Assert.False(h.Vm.HasUnsavedChanges);

            // Updating writes the change.
            h.Vm.Monitor.AddTarget(A("192.168.1.23"), "pc");
            h.Ui.Choices.Enqueue(DialogAnswer.Yes);
            await page.NewGuestCommand.ExecuteAsync(null);
            Assert.Equal(2, h.Services.Sites.Find(office.Id)!.Settings.Monitors.Count);
        }

        // The next start is a guest again, with the profile in the list.
        await using var again = await new Harness(directory).ShowAsync();
        Assert.True(again.Services.Sites.IsGuest);
        Assert.Same(again.Vm.Sites, again.Vm.CurrentPage);
        Assert.Equal(["Guest profile", "Office"], again.Vm.Sites.Sites.Select(s => s.Name));
        Assert.Empty(again.Vm.Monitor.Rows);
        Assert.False(again.Vm.Network.IsRunning);
    }

    [AvaloniaFact]
    public async Task Closing_asks_about_unsaved_work_and_can_be_cancelled()
    {
        using var directory = new TempDirectory();
        var h = await new Harness(directory).ShowAsync();
        await ScanAsync(h);

        h.Ui.Choices.Enqueue(DialogAnswer.Cancel);
        h.Window.Close();
        await Harness.SettleAsync(300);
        Assert.True(h.Window.IsVisible);
        Assert.Equal(["Close the program"], h.Ui.Questions);

        // Saving asks for a name; cancelling the name keeps the program open too.
        h.Ui.Choices.Enqueue(DialogAnswer.Yes);
        h.Window.Close();
        await Harness.SettleAsync(300);
        Assert.True(h.Window.IsVisible);

        h.Ui.Typed = "Site A";
        h.Ui.Choices.Enqueue(DialogAnswer.Yes);
        h.Window.Close();
        await Harness.Until(() => !h.Window.IsVisible);
        await h.DisposeAsync();

        await using var again = await new Harness(directory).ShowAsync();
        var saved = Assert.Single(again.Services.Sites.Sites);
        Assert.Equal("Site A", saved.Name);
        Assert.NotEmpty(again.Services.Sites.DevicesOf(saved.Id));
        Assert.Empty(again.Ui.Questions);
    }

    [AvaloniaFact]
    public async Task Completed_scans_are_saved_and_compared()
    {
        await using var h = await new Harness().ShowAsync();
        await ScanAsync(h);
        h.AddHost("192.168.1.200", "02:11:22:33:44:55", ping: 3);
        h.Ping.Responders.TryRemove(A("192.168.1.23"), out _);
        h.Network.ArpResponders.Remove(A("192.168.1.23"));
        h.Network.Neighbors.Remove(A("192.168.1.23"));
        h.Tcp.Open.Add((A("192.168.1.1"), 22));
        await Task.Delay(1100);
        await ScanAsync(h);

        var page = h.Vm.Sites;
        h.Vm.CurrentPage = page;
        await Harness.SettleAsync();
        Assert.Equal(2, page.Scans.Count);
        page.CompareCommand.Execute(null);

        Assert.Contains(page.Changes, c => c is { Address: "192.168.1.200", Change: "New device" });
        Assert.Contains(page.Changes, c => c is { Address: "192.168.1.23", Change: "Not found any more" });
        Assert.Contains(page.Changes, c => c is { Address: "192.168.1.1", Change: "Open ports changed", Before: "80, 443", After: "22, 80, 443" });
        await h.ScreenshotAsync("compare");
    }

    [AvaloniaFact]
    public async Task Reports_are_written_in_every_format_without_passwords()
    {
        await using var h = await new Harness().ShowAsync();
        await ScanAsync(h);
        h.Services.Inventory.Update(h.Services.Inventory.Records[0] with { Notes = "password=Hidden-99", Description = "Камера" });
        h.Services.RtspResults.Add(new RtspTestResult { Url = "rtsp://192.168.1.64/live?password=Hidden-99", Target = A("192.168.1.64"), Port = 554 });
        h.Vm.CurrentPage = h.Vm.Reports;
        var page = h.Vm.Reports;
        await Harness.SettleAsync();
        Assert.False(page.Sections.Single(s => s.Section == Reports.ReportSections.Notes).IsSelected);
        Assert.Equal(2, page.Sources.Count);

        foreach (var format in Enum.GetValues<ReportFormat>())
        {
            page.SelectedFormat = page.Formats.Single(f => f.Value == format);
            h.Ui.SavePath = h.Directory.File($"report.{format.ToString().ToLowerInvariant()}");
            await page.ExportCommand.ExecuteAsync(null);
            Assert.False(page.IsError, page.Message);
            Assert.True(new FileInfo(h.Ui.SavePath).Length > 100, format.ToString());
        }

        var json = File.ReadAllText(h.Directory.File("report.json"));
        Assert.DoesNotContain("Hidden-99", json + File.ReadAllText(h.Directory.File("report.html")) + File.ReadAllText(h.Directory.File("report.csv")));
        JsonDocument.Parse(json);
        Assert.True(File.Exists(h.Directory.File("report-routes.csv")));
        Assert.Equal("Json", h.Services.Sites.Active.Export.Format);

        // A saved scan as the source, and notes only after confirmation.
        page.SelectedSource = page.Sources[1];
        page.Sections.Single(s => s.Section == Reports.ReportSections.Notes).IsSelected = true;
        h.Ui.SavePath = h.Directory.File("scan.json");
        h.Ui.Answer = false;
        await page.ExportCommand.ExecuteAsync(null);
        Assert.False(File.Exists(h.Ui.SavePath));
        h.Ui.Answer = true;
        await page.ExportCommand.ExecuteAsync(null);
        Assert.Contains("\"Scan\": {", File.ReadAllText(h.Ui.SavePath));
        Assert.DoesNotContain("Hidden-99", File.ReadAllText(h.Ui.SavePath));
        await h.ScreenshotAsync("reports");
    }

    [AvaloniaFact]
    public async Task The_dashboard_shows_every_interface_the_site_and_the_devices()
    {
        await using var h = await new Harness().ShowAsync();
        await ScanAsync(h);
        h.Network.Put(FakeNetwork.Wifi() with { MediaConnected = false });
        h.Network.Put(FakeNetwork.Vpn(FakeNetwork.Address("10.8.0.2/24")));
        h.Network.Traffic[FakeNetwork.EthId] = new TrafficCounters(1_000_000, 500_000);
        h.Network.Traffic[FakeNetwork.WifiId] = new TrafficCounters(0, 0);
        h.Vm.CurrentPage = h.Vm.Dashboard;
        var page = h.Vm.Dashboard;
        await Harness.Until(() => page.Interfaces.Count == 3 && page.LastScan.Any(f => f.Label == "Subnet"));

        var cable = page.Interfaces[0];
        Assert.Equal(("Ethernet", true, true), (cable.Name, cable.IsUp, cable.IsSelected));
        Assert.Contains(cable.Facts, f => f.Label == "IPv4 addresses" && f.Value.Contains("192.168.1.50/24"));
        Assert.Contains(cable.Facts, f => f.Label == "Lease expires");
        var wireless = page.Interfaces.Single(t => t.Name == "Wi-Fi");
        Assert.Equal("Not connected", wireless.State);
        Assert.Contains(page.Site, f => f.Value == "Guest profile");
        Assert.Contains(page.Inventory, f => f.Label == "Devices" && f.Value != "0");

        await page.SampleTrafficAsync();
        await Task.Delay(100);
        h.Network.Traffic[FakeNetwork.EthId] = new TrafficCounters(1_900_000, 600_000);
        await page.SampleTrafficAsync();
        Assert.True(cable.IsBusy);
        Assert.StartsWith("Now: receiving", cable.Traffic);
        Assert.Equal(string.Empty, wireless.Traffic);
        await Task.Delay(100);
        await page.SampleTrafficAsync();
        Assert.Equal("No traffic right now", cable.Traffic);
        await h.ScreenshotAsync("dashboard");

        // Choosing an interface for the tools changes nothing on the computer.
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")));
        await Harness.Until(() => page.Interfaces.Single(t => t.Name == "Wi-Fi").CanSelect);
        page.UseCommand.Execute(page.Interfaces.Single(t => t.Name == "Wi-Fi"));
        Assert.Equal(FakeNetwork.WifiId, h.Vm.Network.SelectedAdapter!.Id);
        Assert.True(page.Interfaces.Single(t => t.Name == "Wi-Fi").IsSelected);
        Assert.False(page.Interfaces.Single(t => t.Name == "Ethernet").IsSelected);
        Assert.Empty(h.Network.Created);

        h.Network.RemoveAdapter(FakeNetwork.VpnId);
        await Harness.Until(() => page.Interfaces.Count == 2);
    }
}

public class DiscoveryAndSnmpUiTests
{
    private static string AllText(string directory) => string.Join('\n', Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    [AvaloniaFact]
    public async Task The_SNMP_page_reads_a_device_and_keeps_no_secret_unless_asked()
    {
        await using var agent = new FakeSnmpAgent();
        await using var h = await Loopback.StartAsync(new Harness());
        h.Vm.CurrentPage = h.Vm.Snmp;
        var page = h.Vm.Snmp;
        Assert.Equal(string.Empty, page.Input.Community);
        page.Host = "127.0.0.1";
        page.Port = agent.Port;

        // Nothing is sent without a community: none is guessed.
        await page.QueryCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        Assert.Empty(agent.Requests);

        page.Input.Community = FakeSnmpAgent.Community;
        h.Services.Inventory.Update(new Core.Inventory.DeviceRecord { IpAddress = A("127.0.0.1"), Description = "Rack", IsFavorite = true });
        await page.QueryCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        Assert.False(page.IsError, page.Message);
        Assert.Equal("The device answered.", page.Summary);
        Assert.Contains(page.Facts, f => f.Value == "sw-lab-1");
        var record = h.Services.Inventory.Find(A("127.0.0.1"), null)!;
        Assert.Equal(("sw-lab-1", "2c", "Rack"), (record.Snmp!.Name, record.Snmp.Version, record.Description));
        Assert.Equal("switch", record.Fingerprint!.TypeId);
        Assert.Empty(h.Credentials.Stored);
        Assert.DoesNotContain(FakeSnmpAgent.Community, AllText(h.Directory.Path));
        await h.ScreenshotAsync("snmp");

        // Remembered on request, filled in again for this device only.
        page.Input.Remember = true;
        await page.QueryCommand.ExecuteAsync(null);
        Assert.Equal([$"snmp:127.0.0.1:{agent.Port}"], h.Credentials.Stored.Keys);
        page.Host = "127.0.0.2";
        Assert.Equal((string.Empty, false), (page.Input.Community, page.Input.Remember));
        page.Host = "127.0.0.1";
        Assert.Equal((FakeSnmpAgent.Community, true), (page.Input.Community, page.Input.Remember));
        page.Port = 162;
        Assert.Equal(string.Empty, page.Input.Community);
        Assert.DoesNotContain(FakeSnmpAgent.Community, AllText(h.Directory.Path));
    }

    [AvaloniaFact]
    public async Task SNMPv3_works_through_the_page_and_a_wrong_password_is_not_stored()
    {
        await using var agent = new FakeSnmpAgent();
        await using var h = await Loopback.StartAsync(new Harness());
        h.Vm.CurrentPage = h.Vm.Snmp;
        var page = h.Vm.Snmp;
        page.Host = "127.0.0.1";
        page.Port = agent.Port;
        page.Input.Version = page.Input.Versions.Single(v => v.Value == Core.Snmp.SnmpVersion.V3);
        page.Input.UserName = FakeSnmpAgent.UserName;
        page.Input.Auth = page.Input.AuthChoices.Single(c => c.Value == agent.Auth);
        page.Input.Priv = page.Input.PrivChoices.Single(c => c.Value == agent.Priv);
        page.Input.AuthPassword = "not-the-password";
        page.Input.PrivPassword = FakeSnmpAgent.PrivPassword;
        page.Input.Remember = true;

        await page.QueryCommand.ExecuteAsync(null);

        Assert.StartsWith("Authentication failed", page.Summary);
        Assert.Empty(h.Credentials.Stored);

        page.Input.AuthPassword = FakeSnmpAgent.AuthPassword;
        await page.QueryCommand.ExecuteAsync(null);

        Assert.Equal("The device answered.", page.Summary);
        Assert.Single(h.Credentials.Stored);
        Assert.Empty(h.Services.Inventory.Records);
        page.AddToInventoryCommand.Execute(null);
        Assert.Equal("3", Assert.Single(h.Services.Inventory.Records).Snmp!.Version);
        var files = AllText(h.Directory.Path);
        Assert.DoesNotContain(FakeSnmpAgent.AuthPassword, files);
        Assert.DoesNotContain(FakeSnmpAgent.PrivPassword, files);

        // Switching the site forgets what was typed.
        h.Vm.SiteChanged();
        Assert.Equal((string.Empty, string.Empty, string.Empty), (page.Host, page.Input.AuthPassword, page.Input.PrivPassword));
    }

    [AvaloniaFact]
    public async Task The_SNMP_page_finds_the_algorithms_of_a_user_and_reads_the_device()
    {
        await using var agent = new FakeSnmpAgent();
        await using var h = await Loopback.StartAsync(new Harness());
        h.Vm.CurrentPage = h.Vm.Snmp;
        var page = h.Vm.Snmp;
        page.Host = "127.0.0.1";
        page.Port = agent.Port;
        page.TimeoutMilliseconds = 500;
        page.Retries = 0;
        page.Input.Version = page.Input.Versions.Single(v => v.Value == Core.Snmp.SnmpVersion.V3);
        page.Input.UserName = FakeSnmpAgent.UserName;
        page.Input.AuthPassword = "not-the-password";
        page.Input.PrivPassword = FakeSnmpAgent.PrivPassword;

        await page.DetectCommand.ExecuteAsync(null);

        Assert.StartsWith("No authentication variant was accepted", page.Summary);

        page.Input.AuthPassword = FakeSnmpAgent.AuthPassword;
        await page.DetectCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        Assert.False(page.IsError, page.Message);
        Assert.Equal((agent.Auth, agent.Priv), (page.Input.Auth!.Value, page.Input.Priv!.Value));
        Assert.Equal("The device answered.", page.Summary);
        Assert.Contains("SHA-256", page.Message);
        Assert.Contains(page.Facts, f => f.Value == "sw-lab-1");
        Assert.Empty(h.Credentials.Stored);
        var files = AllText(h.Directory.Path);
        Assert.DoesNotContain(FakeSnmpAgent.AuthPassword, files);
        Assert.DoesNotContain(FakeSnmpAgent.PrivPassword, files);
    }

    [AvaloniaFact]
    public async Task UPnP_discovery_lists_a_device_and_reads_its_description_on_request()
    {
        await using var web = Loopback.UpnpDevice();
        await using var responder = Loopback.Ssdp(web.Port);
        await using var h = await Loopback.StartAsync(new Harness(ssdp: responder.EndPoint));
        h.Vm.CurrentPage = h.Vm.Upnp;
        var page = h.Vm.Upnp;
        page.Seconds = 1;

        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        var row = Assert.Single(page.Devices);
        Assert.Equal(("127.0.0.1", "InternetGatewayDevice", string.Empty), (row.Address, row.Types, row.Name));
        Assert.Empty(web.Requests);
        Assert.Empty(h.Services.Inventory.Records);

        page.Selected = row;
        await page.ReadDescriptionCommand.ExecuteAsync(null);
        Assert.Equal(("Lab Gateway", "Example Networks"), (row.Name, row.Manufacturer));
        page.AddToInventoryCommand.Execute(null);

        var record = Assert.Single(h.Services.Inventory.Records);
        Assert.Equal(("Lab Gateway", "GW-100"), (record.Upnp!.FriendlyName, record.Upnp.ModelName));
        Assert.Equal("router", record.Fingerprint!.TypeId);
        await h.ScreenshotAsync("upnp");

        // A later search keeps what the description told.
        await page.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
        Assert.Equal("Lab Gateway", Assert.Single(h.Services.Inventory.Records).Upnp!.FriendlyName);
    }

    [AvaloniaFact]
    public async Task The_RTSP_page_checks_that_video_arrives()
    {
        await using var camera = new FakeStreamingCamera();
        await using var h = await Loopback.StartAsync(new Harness());
        h.Vm.CurrentPage = h.Vm.Rtsp;
        var page = h.Vm.Rtsp;
        page.Url = $"rtsp://127.0.0.1:{camera.Port}/stream1";
        page.SelectedTransport = page.TransportChoices.Single(c => c.Value == RtspTransports.Tcp);
        page.VideoSeconds = 1;
        h.Services.Inventory.Update(new Core.Inventory.DeviceRecord { IpAddress = A("127.0.0.1"), IsFavorite = true });

        await page.CheckVideoCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        Assert.StartsWith("Video packets arrive.", page.Summary);
        Assert.Equal("Video over TCP", page.Steps.Last().Stage);
        Assert.Contains("28 packets", page.Steps.Last().Explanation);
        Assert.Contains(page.Facts, f => f.Value.StartsWith("TCP: H265, 28 packets", StringComparison.Ordinal));
        Assert.Equal(28, Assert.Single(h.Services.Inventory.Records.Single().Rtsp!.Reception).Packets);
        await h.ScreenshotAsync("rtsp-video");

        // An ordinary test afterwards requests no video and keeps what the check found.
        var played = camera.Server.Requests.Count(r => r.Line.StartsWith("PLAY ", StringComparison.Ordinal));
        await page.StartCommand.ExecuteAsync(null);
        Assert.Equal(played, camera.Server.Requests.Count(r => r.Line.StartsWith("PLAY ", StringComparison.Ordinal)));
        Assert.Single(h.Services.Inventory.Records.Single().Rtsp!.Reception);
    }

    [AvaloniaFact]
    public async Task Report_choices_saved_by_the_previous_version_include_the_new_sections()
    {
        await using var h = await new Harness().ShowAsync();
        h.Services.Sites.SaveExportSettings(new SiteExportSettings { Format = "Html", Sections = ["Site", "Devices"] });

        h.Vm.Reports.Load();

        Assert.Equal(
            [Reports.ReportSections.Site, Reports.ReportSections.Devices, Reports.ReportSections.Snmp, Reports.ReportSections.Upnp, Reports.ReportSections.Wifi, Reports.ReportSections.Infrastructure, Reports.ReportSections.Topology],
            h.Vm.Reports.Sections.Where(s => s.IsSelected).Select(s => s.Section).OrderBy(s => (int)s));

        h.Services.Sites.SaveExportSettings(new SiteExportSettings { Sections = ["Site"], SectionSet = SiteExportSettings.CurrentSectionSet });
        h.Vm.Reports.Load();
        Assert.Equal([Reports.ReportSections.Site], h.Vm.Reports.Sections.Where(s => s.IsSelected).Select(s => s.Section));
    }
}
