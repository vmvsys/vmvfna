using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Core.Topology;

namespace FieldNetworkAssistant.Core.Tests;

public class TopologyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MacAddress Mac(string text) => MacAddress.Parse(text);

    private static async Task<SwitchSnapshot> AccessSnapshot()
    {
        await using var agent = LabNetwork.AccessSwitch();
        return (await new SwitchCollector(new SnmpClient()).CollectAsync(LabNetwork.To(agent), FakeSnmpAgent.CommunityCredential, null, null, Ct)).Snapshot!;
    }

    private static SwitchSnapshot Core(params LldpNeighbor[] neighbors) => new()
    {
        Address = LabNetwork.CoreAddress,
        CollectedAt = DateTimeOffset.UnixEpoch,
        System = new SnmpSystemInfo { Name = "sw-core" },
        BridgeAddress = Mac(LabNetwork.CoreMac),
        Interfaces = [new SwitchInterface { Index = 1, Name = "Te1/0/1" }, new SwitchInterface { Index = 2, Name = "Te1/0/2" }],
        BridgePorts = [new BridgePortMap(1, 1), new BridgePortMap(2, 2)],
        LldpNeighbors = neighbors,
    };

    private static LldpNeighbor Reports(int localIfIndex, string chassis, string port, string name) => new()
    {
        LocalPort = localIfIndex,
        LocalIfIndex = localIfIndex,
        LocalSource = LocalPortSource.Matched,
        ChassisIdSubtype = 4,
        ChassisId = chassis,
        PortIdSubtype = 5,
        PortId = port,
        SystemName = name,
        Capabilities = ["bridge"],
    };

    private static TopologyNode Named(TopologyGraph graph, string label) => Assert.Single(graph.Nodes, n => n.Label == label);

    private static TopologyEdge Between(TopologyGraph graph, string first, string second)
    {
        var (a, b) = (Named(graph, first).Id, Named(graph, second).Id);
        return Assert.Single(graph.Edges, e => e.Touches(a) && e.Touches(b));
    }

    [Fact]
    public async Task One_switch_gives_neighbours_and_devices_with_the_source_of_every_link()
    {
        var snapshot = await AccessSnapshot();
        var camera = new DeviceRecord { IpAddress = Ipv4Address.Parse("10.0.0.51"), Mac = Mac(LabNetwork.Camera1), Description = "Gate camera", Category = DeviceCategory.Camera };

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = [snapshot], Devices = [camera] });

        // LLDP and CDP describe the same uplink: one node, one link.
        var uplink = Between(graph, "sw-access", "sw-core");
        Assert.Equal(LinkClass.Neighbor, uplink.Class);
        Assert.Equal(2, uplink.Sources.Count);
        Assert.Equal(("Gi1/0/24", "Te1/0/1"), (uplink.FromPort, uplink.ToPort));
        Assert.Equal(NodeKind.Switch, Named(graph, "sw-core").Kind);
        Assert.Equal(LabNetwork.CoreAddress, Named(graph, "sw-core").Address);

        var gate = Between(graph, "sw-access", "Gate camera");
        Assert.Equal((LinkClass.Snmp, "Gi1/0/1"), (gate.Class, gate.FromPort));
        Assert.Equal([10], gate.Vlans);
        Assert.Equal(NodeKind.Camera, Named(graph, "Gate camera").Kind);

        Assert.Equal(NodeKind.Phone, Named(graph, "phone-reception").Kind);
        Assert.Equal(LinkClass.Neighbor, Between(graph, "sw-access", "phone-reception").Class);
        var computer = Between(graph, "sw-access", LabNetwork.Computer);
        Assert.Equal(LinkClass.Inferred, computer.Class);

        // The address behind the uplink is not placed anywhere.
        Assert.DoesNotContain(graph.Nodes, n => n.Mac == Mac(LabNetwork.Camera2));
        Assert.Equal(graph.Nodes.Count, graph.Nodes.Select(n => n.Id).Distinct().Count());
        Assert.Equal(graph.Nodes.Where(n => n.Mac is not null).Count(), graph.Nodes.Where(n => n.Mac is not null).Select(n => n.Mac).Distinct().Count());
    }

    [Fact]
    public async Task Reports_from_both_ends_confirm_one_link()
    {
        var access = await AccessSnapshot();
        var core = Core(Reports(1, LabNetwork.AccessMac, "Gi1/0/24", "sw-access"));

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = [access, core] });

        var link = Between(graph, "sw-access", "sw-core");
        Assert.Equal(LinkClass.Confirmed, link.Class);
        Assert.Equal(3, link.Sources.Count);
        Assert.NotNull(Named(graph, "sw-core").SnapshotAddress);
    }

    [Fact]
    public void Parallel_cables_stay_separate()
    {
        var first = Core(Reports(1, "02:BB:00:00:00:00", "Gi0/1", "other"), Reports(2, "02:BB:00:00:00:00", "Gi0/2", "other"));
        var second = new SwitchSnapshot
        {
            Address = "10.0.0.9",
            CollectedAt = DateTimeOffset.UnixEpoch,
            System = new SnmpSystemInfo { Name = "other" },
            BridgeAddress = Mac("02:BB:00:00:00:00"),
            Interfaces = [new SwitchInterface { Index = 1, Name = "Gi0/1" }, new SwitchInterface { Index = 2, Name = "Gi0/2" }],
            LldpNeighbors = [Reports(2, LabNetwork.CoreMac, "Te1/0/2", "sw-core"), Reports(1, LabNetwork.CoreMac, "TenGigabitEthernet1/0/1", "sw-core")],
        };

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = [first, second] });

        Assert.Equal(2, graph.Nodes.Count);
        Assert.Equal(2, graph.Edges.Count);
        Assert.All(graph.Edges, e => Assert.Equal(LinkClass.Confirmed, e.Class));
        Assert.All(graph.Edges, e => Assert.Equal(e.FromPort![^1], e.ToPort![^1]));
    }

    [Fact]
    public void A_switch_seen_only_in_a_forwarding_table_is_linked_as_inferred()
    {
        var core = Core() with { ForwardingTable = [new FdbEntry(Mac("02:BB:00:00:00:00"), 2, 3, FdbSource.BridgeMib)] };
        var far = new SwitchSnapshot { Address = "10.0.0.9", CollectedAt = DateTimeOffset.UnixEpoch, BridgeAddress = Mac("02:BB:00:00:00:00") };

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = [core, far] });

        var link = Assert.Single(graph.Edges);
        Assert.Equal((LinkClass.Inferred, "Te1/0/2"), (link.Class, link.FromPort));
        Assert.Contains("may be in between", link.Sources[0]);
    }

    [Fact]
    public async Task This_computer_the_access_point_and_the_gateway_are_shown_with_honest_classes()
    {
        var computer = new LocalComputer("LAPTOP")
        {
            Address = "10.0.0.77",
            Mac = Mac("00:AB:CD:00:00:01"),
            Gateway = "10.0.0.254",
            AccessPoint = Mac("00:AB:CD:00:00:99"),
            Network = "Office",
        };

        var graph = TopologyBuilder.Build(new TopologyInput { Switches = [await AccessSnapshot()], Computer = computer });

        Assert.Equal(LinkClass.Confirmed, Between(graph, "Office", "LAPTOP").Class);
        Assert.Equal(LinkClass.Inferred, Between(graph, "10.0.0.254", "Office").Class);
        var laptop = Named(graph, "LAPTOP").Id;
        Assert.Single(graph.Edges, e => e.Touches(laptop));
    }

    private static LocalComputer Laptop(string? accessPoint = "00:AB:CD:00:00:99") => new("LAPTOP")
    {
        Address = "192.168.1.77",
        Mac = Mac("00:AB:CD:00:00:01"),
        Gateway = "192.168.1.1",
        AccessPoint = accessPoint is null ? null : Mac(accessPoint),
        Network = accessPoint is null ? null : "Home",
    };

    [Fact]
    public void On_wifi_the_gateway_lies_behind_the_access_point()
    {
        var graph = TopologyBuilder.Build(new TopologyInput { Computer = Laptop() });

        Assert.Equal(2, graph.Edges.Count);
        Assert.Equal(LinkClass.Inferred, Between(graph, "192.168.1.1", "Home").Class);
        Assert.Equal(LinkClass.Confirmed, Between(graph, "Home", "LAPTOP").Class);
        var layout = TopologyLayout.Arrange(graph);
        double Top(string label) => layout.Positions[Named(graph, label).Id].Y;
        Assert.True(Top("192.168.1.1") < Top("Home"));
        Assert.True(Top("Home") < Top("LAPTOP"));
    }

    [Fact]
    public void An_access_point_that_is_the_gateway_is_one_node()
    {
        var router = new DeviceRecord { IpAddress = Ipv4Address.Parse("192.168.1.1"), Mac = Mac("00:AB:CD:00:00:99") };

        var graph = TopologyBuilder.Build(new TopologyInput { Computer = Laptop(), Devices = [router] });

        var link = Assert.Single(graph.Edges);
        Assert.Equal(LinkClass.Confirmed, link.Class);
        Assert.Equal(2, graph.Nodes.Count);
    }

    [Fact]
    public void Without_anything_between_them_the_path_to_the_gateway_stays_unknown()
    {
        var graph = TopologyBuilder.Build(new TopologyInput { Computer = Laptop(accessPoint: null) });

        Assert.Equal(LinkClass.Unknown, Assert.Single(graph.Edges).Class);
    }

    [Fact]
    public void Inventory_devices_without_a_known_place_have_no_links_and_filters_work()
    {
        var devices = new[]
        {
            new DeviceRecord { IpAddress = Ipv4Address.Parse("10.0.0.5"), HostName = "nas" },
            new DeviceRecord { IpAddress = Ipv4Address.Parse("10.0.0.6"), Fingerprint = new FingerprintFacts { TypeId = "printer", Confidence = 0.8 } },
        };
        var graph = TopologyBuilder.Build(new TopologyInput { Devices = devices });

        Assert.Equal(2, graph.Nodes.Count);
        Assert.Empty(graph.Edges);
        Assert.Equal(NodeKind.Printer, Named(graph, "10.0.0.6").Kind);
        Assert.True(Named(graph, "nas").Matches("10.0.0.5"));
        Assert.False(Named(graph, "nas").Matches("printer"));
        var all = new HashSet<LinkClass>(Enum.GetValues<LinkClass>());
        Assert.Empty(graph.Filter(all, endDevices: false, unconnected: true).Nodes);
        Assert.Empty(graph.Filter(all, endDevices: true, unconnected: false).Nodes);
        Assert.Equal(2, graph.Filter(all, true, true).Nodes.Count);
    }

    [Fact]
    public async Task The_layout_places_every_node_without_overlap_and_the_exports_are_well_formed()
    {
        var graph = TopologyBuilder.Build(new TopologyInput
        {
            Switches = [await AccessSnapshot()],
            Devices = [new DeviceRecord { IpAddress = Ipv4Address.Parse("10.0.0.9"), Description = "=HYPERLINK(\"x\") <a&b>" }],
        });

        var layout = TopologyLayout.Arrange(graph);

        Assert.Equal(graph.Nodes.Count, layout.Positions.Count);
        Assert.False(Overlaps(layout));
        var svg = XDocument.Parse(TopologyExport.Svg(graph, layout));
        Assert.Equal(graph.Nodes.Count, svg.Descendants().Count(e => e.Name.LocalName == "g"));
        var csv = TopologyExport.Csv(graph);
        Assert.Equal(graph.Edges.Count + 1, csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        var json = JsonSerializer.Deserialize<TopologyGraph>(TopologyExport.Json(graph), JsonDefaults.Options)!;
        Assert.Equal(graph.Nodes.Count, json.Nodes.Count);
        Assert.DoesNotContain(FakeSnmpAgent.Community, TopologyExport.Json(graph));
    }

    [Fact]
    public void A_large_network_is_built_and_arranged_quickly()
    {
        var switches = Enumerable.Range(0, 20).Select(s => new SwitchSnapshot
        {
            Address = $"10.1.0.{s + 1}",
            CollectedAt = DateTimeOffset.UnixEpoch,
            System = new SnmpSystemInfo { Name = $"sw{s:00}" },
            BridgeAddress = new MacAddress(0x02_0000_000000UL + (ulong)s),
            Interfaces = [.. Enumerable.Range(1, 49).Select(i => new SwitchInterface { Index = i, Name = $"Gi1/0/{i}" })],
            BridgePorts = [.. Enumerable.Range(1, 49).Select(i => new BridgePortMap(i, i))],
            // 48 devices of its own and, on the uplink, those of all the others.
            ForwardingTable = [.. Enumerable.Range(0, 20).SelectMany(other => Enumerable.Range(1, 48).Select(i =>
                new FdbEntry(new MacAddress(0x00_1000_000000UL + (ulong)((other * 100) + i)), other == s ? i : 49, 3, FdbSource.QBridgeMib, 1)))],
        }).ToList();

        var watch = Stopwatch.StartNew();
        var graph = TopologyBuilder.Build(new TopologyInput { Switches = switches });
        var layout = TopologyLayout.Arrange(graph);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
        TestContext.Current.TestOutputHelper?.WriteLine($"{graph.Nodes.Count} nodes in {watch.ElapsedMilliseconds} ms");
        Assert.Equal(20 + (20 * 48), graph.Nodes.Count);
        Assert.False(Overlaps(layout));
    }

    private static bool Overlaps(LayoutResult layout)
    {
        var boxes = layout.Positions.Values.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        for (var i = 0; i < boxes.Count; i++)
        {
            for (var j = i + 1; j < boxes.Count && boxes[j].X < boxes[i].X + TopologyLayout.NodeWidth; j++)
            {
                if (Math.Abs(boxes[j].Y - boxes[i].Y) < TopologyLayout.NodeHeight)
                {
                    return true;
                }
            }
        }

        return false;
    }
}
