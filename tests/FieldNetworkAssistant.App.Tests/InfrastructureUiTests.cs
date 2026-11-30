using System.Text.Json;
using Avalonia.Headless.XUnit;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Core.Tests;
using FieldNetworkAssistant.Core.Topology;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class InfrastructureUiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A harness whose selected interface has the loopback address, where the simulated devices listen.</summary>
    private static async Task<Harness> OnLoopbackAsync()
    {
        var h = new Harness();
        h.Network.Put(FakeNetwork.Ethernet(FakeNetwork.Address("127.0.0.1/8", Core.Net.AddressOrigin.Dhcp)) with { Gateways = [A("127.0.0.254")] });
        return await h.ShowAsync();
    }

    private static void SaveProfile(Harness h, int port, string community = FakeSnmpAgent.Community)
    {
        var profiles = h.Vm.Infrastructure.Profiles;
        profiles.New();
        profiles.Name = "Lab switches";
        profiles.Version = profiles.Versions.Single(v => v.Value == SnmpVersion.V2c);
        profiles.Community = community;
        profiles.Port = port;
        profiles.SaveCommand.Execute(null);
        Assert.False(profiles.IsError, profiles.Message);
    }

    private static async Task ReadSwitchAsync(Harness h)
    {
        var switches = h.Vm.Infrastructure.Switches;
        switches.NewAddress = "127.0.0.1";
        switches.AddCommand.Execute(null);
        Assert.False(switches.IsError, switches.Message);
        await switches.ReadCommand.ExecuteAsync(null);
    }

    private static DeviceRecord Camera => new()
    {
        IpAddress = A("127.0.0.51"),
        Mac = MacAddress.Parse(LabNetwork.Camera1),
        Description = "Gate camera",
        Category = DeviceCategory.Camera,
    };

    [AvaloniaFact]
    public async Task A_profile_keeps_secrets_in_the_protected_store_and_never_shows_them_again()
    {
        await using var h = await OnLoopbackAsync();

        SaveProfile(h, 161);

        var profiles = h.Vm.Infrastructure.Profiles;
        Assert.Equal(string.Empty, profiles.Community);
        Assert.Equal("Stored in Windows", Assert.Single(profiles.Rows).Secrets);
        Assert.Contains(h.Credentials.Stored.Values, c => c.Password.Contains(FakeSnmpAgent.Community, StringComparison.Ordinal));
        h.Services.SaveActiveSite();
        foreach (var file in Directory.GetFiles(h.Directory.Path, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(FakeSnmpAgent.Community, File.ReadAllText(file));
        }

        // Saving again without typing the secret keeps it.
        profiles.SelectedRow = profiles.Rows[0];
        profiles.Name = "Renamed";
        profiles.SaveCommand.Execute(null);
        Assert.Equal(FakeSnmpAgent.Community, h.Services.SnmpProfiles.Credential(h.Services.SnmpProfiles.All.Single())!.Community);

        // Not stored: held only while the program runs.
        profiles.Keep = false;
        profiles.SaveCommand.Execute(null);
        Assert.Empty(h.Credentials.Stored);
        Assert.Equal("Until the program closes", profiles.Rows[0].Secrets);

        h.Ui.Answer = true;
        await profiles.DeleteCommand.ExecuteAsync(null);
        Assert.Empty(profiles.Rows);
    }

    [AvaloniaFact]
    public async Task Reading_a_switch_fills_tables_ports_power_and_the_device_list()
    {
        await using var agent = LabNetwork.AccessSwitch();
        await using var h = await OnLoopbackAsync();
        h.Services.Inventory.Update(Camera);
        SaveProfile(h, agent.Port);

        await ReadSwitchAsync(h);

        var page = h.Vm.Infrastructure;
        var row = Assert.Single(page.Switches.Rows);
        Assert.Equal(("sw-access", "Read completely", "7", "3"), (row.Name, row.State, row.Interfaces, row.Poe));
        Assert.Equal(7, page.Switches.Interfaces.Count);
        Assert.Contains(page.Switches.Addresses, a => a.Device == "Gate camera" && a.Port == "Gi1/0/1" && a.Vlan == "10");
        page.Switches.AddressFilter = "Gate";
        Assert.Single(page.Switches.Addresses);

        // The camera now carries its port; what the user wrote is untouched.
        var camera = h.Services.Inventory.Find(A("127.0.0.51"), null)!;
        Assert.Equal(("Gi1/0/1", "sw-access", "Gate camera"), (camera.SwitchPort!.Port, camera.SwitchPort.SwitchName, camera.Description));

        // From the device to the port, and from the port to the switch.
        h.Vm.CurrentPage = h.Vm.Devices;
        h.Vm.Devices.SelectedRow = h.Vm.Devices.Rows.Single(r => r.Ip == "127.0.0.51");
        var details = h.Vm.Devices.Details!;
        Assert.True(details.HasSwitchPort);
        details.FindSwitchPortCommand.Execute(null);
        Assert.Same(page, h.Vm.CurrentPage);
        Assert.Equal(InfrastructureViewModel.FindTab, page.Tab);
        var card = Assert.Single(page.Finder.Cards);
        Assert.True(card.IsBest);
        Assert.Contains("port Gi1/0/1 of sw-access", page.Finder.Result);
        page.Finder.ShowSwitchCommand.Execute(card.SwitchAddress);
        Assert.Equal(InfrastructureViewModel.SwitchesTab, page.Tab);

        Assert.Equal(3, page.Poe.Ports.Count);
        h.Ui.SavePath = h.Directory.File("poe.csv");
        await page.Poe.ExportCommand.ExecuteAsync(null);
        Assert.Contains("Gi1/0/1", File.ReadAllText(h.Ui.SavePath));
    }

    [AvaloniaFact]
    public async Task A_wrong_community_keeps_the_earlier_tables_and_says_why()
    {
        await using var agent = LabNetwork.AccessSwitch();
        await using var h = await OnLoopbackAsync();
        SaveProfile(h, agent.Port);
        await ReadSwitchAsync(h);
        var before = h.Services.Infrastructure.Snapshots.Single().CollectedAt;
        var profiles = h.Vm.Infrastructure.Profiles;
        profiles.SelectedRow = profiles.Rows[0];
        profiles.Community = "wrong-community";
        profiles.TimeoutMilliseconds = 200;
        profiles.Retries = 0;
        profiles.SaveCommand.Execute(null);

        await h.Vm.Infrastructure.Switches.ReadCommand.ExecuteAsync(null);

        Assert.True(h.Vm.Infrastructure.Switches.IsError);
        Assert.Contains("No answer", h.Vm.Infrastructure.Switches.Rows[0].State);
        Assert.Equal(before, h.Services.Infrastructure.Snapshots.Single().CollectedAt);
        Assert.Contains("SNMP is enabled", h.Vm.Infrastructure.Switches.Guidance);
    }

    [AvaloniaFact]
    public async Task The_topology_is_drawn_searched_filtered_and_exported()
    {
        await using var agent = LabNetwork.AccessSwitch();
        await using var h = await OnLoopbackAsync();
        h.Services.Inventory.Update(Camera);
        SaveProfile(h, agent.Port);
        await ReadSwitchAsync(h);
        var page = h.Vm.Topology;

        h.Vm.CurrentPage = page;
        await Harness.Until(() => page.Graph is { Edges.Count: > 0 });

        page.Search = "Gate";
        Assert.Equal("Gate camera", page.Selected!.Label);
        var link = Assert.Single(page.SelectedLinks);
        Assert.Equal(("sw-access", "Forwarding table (SNMP)"), (link.Neighbor, link.Class));
        page.SelectCommand.Execute(link.NodeId);
        Assert.True(page.CanShowSwitch);

        var all = page.Graph!.Edges.Count;
        page.ShowSnmp = false;
        await Harness.Until(() => page.Graph!.Edges.Count < all);

        foreach (var format in new[] { "svg", "json", "csv" })
        {
            h.Ui.SavePath = h.Directory.File("topology." + format);
            await page.ExportCommand.ExecuteAsync(format);
            var text = File.ReadAllText(h.Ui.SavePath);
            Assert.Contains("sw-access", text);
            Assert.DoesNotContain(FakeSnmpAgent.Community, text);
        }

        page.ShowSwitchCommand.Execute(null);
        Assert.Same(h.Vm.Infrastructure, h.Vm.CurrentPage);
    }

    [AvaloniaFact]
    public async Task A_capture_starts_only_on_request_shows_packets_and_can_be_filtered_and_reopened()
    {
        await using var h = await OnLoopbackAsync();
        var page = h.Vm.Capture;
        h.Vm.CurrentPage = page;
        await Harness.SettleAsync();
        Assert.Empty(h.LiveCapture.Started);
        Assert.Empty(h.MonitorCapture.Started);

        // An installed Npcap is preferred until the user chooses.
        await Harness.Until(() => page.Method.Backend == h.LiveCapture && page.Method.IsAvailable);

        page.Protocol = page.Protocols.Single(p => p.Value == CaptureProtocol.Udp);
        page.Host = "127.0.0.9";
        page.PortText = "67";
        page.Seconds = 30;
        var capturing = page.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => page.Rows.Count == 4);
        Assert.True(page.IsRunning);
        page.StopCommand.Execute(null);
        await capturing;

        var request = Assert.Single(h.LiveCapture.Started);
        Assert.Equal("udp and host 127.0.0.9 and port 67", request.Expression());
        Assert.Equal(TimeSpan.FromSeconds(30), request.MaxDuration);
        Assert.StartsWith(h.Directory.Path, request.OutputPath);
        Assert.False(page.IsRunning);

        page.DisplayText = "lldp";
        Assert.Equal("LLDP", Assert.Single(page.Rows).Protocol);
        page.SelectedPacket = page.Rows[0];
        Assert.Contains(page.Details, s => s.Name == "LLDP");
        Assert.NotEmpty(page.Hex);
        page.DisplayText = "port=zz";
        Assert.True(page.IsError);
        page.DisplayText = string.Empty;

        h.Ui.OpenPath = request.OutputPath;
        await page.OpenCommand.ExecuteAsync(null);
        Assert.Equal(4, page.Rows.Count);

        h.Ui.OpenPath = h.Directory.File("not-a-capture.pcap");
        File.WriteAllText(h.Ui.OpenPath, "this is text");
        await page.OpenCommand.ExecuteAsync(null);
        Assert.True(page.IsError);

        // A wrong filter expression is refused before anything starts.
        page.Expression = "wrong";
        await page.StartCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        Assert.Single(h.LiveCapture.Started);
    }

    [AvaloniaFact]
    public async Task A_method_without_a_live_view_shows_the_packets_after_the_end()
    {
        await using var h = await OnLoopbackAsync();
        h.LiveCapture.Availability = new(false, "Npcap is not installed.");
        var page = h.Vm.Capture;
        h.Vm.CurrentPage = page;
        await page.Method.CheckAsync();
        Assert.Same(h.MonitorCapture, page.Method.Backend);
        page.Seconds = 1;

        await page.StartCommand.ExecuteAsync(null);

        Assert.Equal(4, page.Rows.Count);
        Assert.EndsWith(".pcapng", page.File);
        Assert.Contains("duration limit", page.Status);
    }

    [AvaloniaFact]
    public async Task Neighbours_on_the_cable_are_listed_and_the_temporary_file_removed()
    {
        await using var h = await OnLoopbackAsync();
        var page = h.Vm.Infrastructure.Neighbors;
        page.Seconds = 30;

        var listening = page.ListenCommand.ExecuteAsync(null);
        await Harness.Until(() => page.Cards.Count == 2);
        page.StopCommand.Execute(null);
        await listening;

        Assert.All(h.LiveCapture.Started.Concat(h.MonitorCapture.Started), r => Assert.True(r.NeighborsOnly));
        Assert.Contains(page.Cards, c => c.Title.StartsWith("LLDP: sw-lab", StringComparison.Ordinal));
        Assert.Contains(page.Cards, c => c.Title.StartsWith("CDP: sw-lab.example", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(Path.Combine(h.Directory.Path, "captures")));
    }

    [AvaloniaFact]
    public async Task The_SNMP_page_walks_with_a_profile_and_exports_the_values()
    {
        await using var agent = LabNetwork.AccessSwitch();
        await using var h = await OnLoopbackAsync();
        SaveProfile(h, agent.Port);
        var page = h.Vm.Snmp;
        h.Vm.CurrentPage = page;
        page.Host = "127.0.0.1";
        page.Profile = page.Profiles.Single(p => p.Value.Length > 0);
        Assert.False(page.IsTyped);
        Assert.Equal(agent.Port, page.Port);

        page.Browser.Set = page.Browser.Sets.Single(s => s.Value == "interfaces");
        await page.QueryCommand.ExecuteAsync(null);

        Assert.True(page.Browser.Rows.Count > 50, page.Summary);
        Assert.Contains(page.Browser.Rows, r => r.Name == "ifName.1" && r.Value == "Gi1/0/1");
        Assert.Contains(page.Browser.Rows, r => r.Name == "ifOperStatus.3" && r.Value == "down (2)");

        page.Browser.Operation = page.Browser.Operations.Single(o => o.Value == SnmpOperation.Get);
        page.Browser.Objects = "sysName.0";
        await page.QueryCommand.ExecuteAsync(null);
        Assert.Equal("sw-access", Assert.Single(page.Browser.Rows).Value);

        h.Ui.SavePath = h.Directory.File("values.json");
        await page.Browser.ExportCommand.ExecuteAsync("json");
        using var json = JsonDocument.Parse(File.ReadAllText(h.Ui.SavePath));
        Assert.Equal(1, json.RootElement.GetArrayLength());
        await page.Browser.CopyAllCommand.ExecuteAsync(null);
        Assert.Contains("sw-access", h.Ui.Clipboard);

        page.Browser.Objects = "nonsense";
        await page.QueryCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
    }

    [AvaloniaFact]
    public async Task The_RTSP_page_chooses_the_maker_of_a_known_device_and_finds_a_working_path()
    {
        await using var camera = new FakeRtspServer((line, _) => line.Split(' ')[0] switch
        {
            "OPTIONS" => FakeRtspServer.Reply(200),
            "DESCRIBE" when line.Contains("subtype=1", StringComparison.Ordinal) => FakeRtspServer.Reply(200, body: Samples.Sdp, headers: ["Content-Type: application/sdp"]),
            _ => FakeRtspServer.Reply(404, "Not Found"),
        });
        await using var h = await OnLoopbackAsync();
        h.Services.Inventory.Update(new DeviceRecord { IpAddress = A("127.0.0.1"), Vendor = "Zhejiang Dahua Technology Co., Ltd." });
        h.Vm.OpenRtsp(A("127.0.0.1"), null);
        var page = h.Vm.Rtsp;
        Assert.Equal("dahua", page.Paths.Manufacturer!.Value);

        page.Port = camera.Port;
        page.Paths.UseCommand.Execute(page.Paths.Rows[0]);
        Assert.Equal($"rtsp://127.0.0.1:{camera.Port}/cam/realmonitor?channel=1&subtype=0", page.Url);

        await page.TryPathsCommand.ExecuteAsync(null);

        Assert.EndsWith("subtype=1", page.Url);
        Assert.Contains("A stream was described", page.Paths.Status);
        Assert.Contains(page.Paths.Rows, r => r.Works);
        Assert.Contains(page.Paths.Rows, r => r.Outcome.Contains("404", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task A_comparison_lists_statuses_and_is_exported()
    {
        await using var h = await OnLoopbackAsync();
        var scans = h.Services.Sites.Scans(h.Services.Sites.Active.Id);
        var host = new Core.Sites.SnapshotHost { Address = A("10.0.0.5"), SwitchName = "sw", SwitchPort = "Gi1/0/1" };
        var older = new Core.Sites.ScanSnapshot { Taken = DateTimeOffset.Now.AddDays(-1), Subnet = S("10.0.0.0/24"), Hosts = [host, host with { Address = A("10.0.0.6") }] };
        Assert.Null(scans.Save(older));
        Assert.Null(scans.Save(older with { Id = Guid.NewGuid(), Taken = DateTimeOffset.Now, Hosts = [host with { SwitchPort = "Gi1/0/2" }, host with { Address = A("10.0.0.7") }] }));
        var page = h.Vm.Sites;
        h.Vm.CurrentPage = h.Vm.Dashboard;
        h.Vm.CurrentPage = page;
        Assert.False(page.ExportComparisonCommand.CanExecute("pdf"));
        page.OlderScan = page.Scans[1];
        page.NewerScan = page.Scans[0];

        page.CompareCommand.Execute(null);

        Assert.Equal(["Modified", "Removed", "Added"], page.Changes.Select(c => c.Status));
        Assert.Contains("Added: 1", page.ComparisonText);
        foreach (var format in new[] { "pdf", "csv", "json" })
        {
            h.Ui.SavePath = h.Directory.File("comparison." + format);
            await page.ExportComparisonCommand.ExecuteAsync(format);
            Assert.False(page.IsError, page.Message);
            Assert.True(new FileInfo(h.Ui.SavePath).Length > 100);
        }
    }

    [AvaloniaFact]
    public async Task Changing_the_site_replaces_the_switches()
    {
        await using var agent = LabNetwork.AccessSwitch();
        await using var h = await OnLoopbackAsync();
        SaveProfile(h, agent.Port);
        await ReadSwitchAsync(h);
        var sites = h.Vm.Sites;
        sites.NewName = "Second";
        sites.CopySettings = false;
        sites.CreateCommand.Execute(null);
        sites.SelectedSite = sites.Sites.Single(s => s.Name == "Second");

        await sites.OpenCommand.ExecuteAsync(null);

        Assert.Equal("Second", h.Services.Sites.Active.Name);
        Assert.Empty(h.Vm.Infrastructure.Switches.Rows);
        Assert.Empty(h.Vm.Infrastructure.Profiles.Rows);
        Assert.Empty(h.Vm.Infrastructure.Poe.Ports);
    }
}
