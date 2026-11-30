using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Vendors;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class VendorTests
{
    [Theory]
    [InlineData("AA:BB:CC:DD:EE:FF")]
    [InlineData("aa-bb-cc-dd-ee-ff")]
    [InlineData("aabb.ccdd.eeff")]
    [InlineData("AABBCCDDEEFF")]
    public void Parses_MAC_formats(string text) => Assert.Equal("AA:BB:CC:DD:EE:FF", MacAddress.Parse(text).ToString());

    [Theory]
    [InlineData("AA:BB:CC:DD:EE")]
    [InlineData("AA:BB:CC:DD:EE:GG")]
    [InlineData("")]
    public void Rejects_bad_MACs(string text) => Assert.False(MacAddress.TryParse(text, out _));

    private const string Csv = """
        Registry,Assignment,Organization Name,Organization Address
        MA-L,001122,"Acme, Inc.",Somewhere
        MA-L,70B3D5,IEEE Registration Authority,"445 Hoes Lane
        Piscataway"
        MA-M,AABBCC1,Medium "Block" Co,x
        MA-S,70B3D5123,Small Block GmbH,x
        """;

    [Fact]
    public void Uses_the_longest_matching_prefix()
    {
        var db = VendorDatabase.FromEntries(VendorDatabase.ParseIeeeCsv(new StringReader(Csv)));

        Assert.Equal("Acme, Inc.", db.Lookup(MacAddress.Parse("00:11:22:99:99:99")).Name);
        var small = db.Lookup(MacAddress.Parse("70:B3:D5:12:30:01"));
        Assert.Equal(("Small Block GmbH", 36), (small.Name, small.PrefixBits));
        Assert.Equal(28, db.Lookup(MacAddress.Parse("AA:BB:CC:10:00:01")).PrefixBits);

        // An unassigned part of a subdivided block must not be attributed to anyone.
        Assert.Equal(VendorMatch.Unknown, db.Lookup(MacAddress.Parse("70:B3:D5:FF:F0:01")).Match);
    }

    [Fact]
    public void Says_when_the_vendor_cannot_be_known()
    {
        var db = VendorDatabase.FromEntries(VendorDatabase.ParseIeeeCsv(new StringReader(Csv)));
        Assert.Equal(VendorMatch.Unknown, db.Lookup(MacAddress.Parse("00:99:99:00:00:01")).Match);
        Assert.Equal(VendorMatch.LocallyAdministered, db.Lookup(MacAddress.Parse("DA:11:22:00:00:01")).Match);
        Assert.Equal(VendorMatch.Multicast, db.Lookup(MacAddress.Parse("01:00:5E:00:00:01")).Match);
        Assert.Equal(VendorMatch.DatabaseUnavailable, VendorDatabase.Empty.Lookup(MacAddress.Parse("00:11:22:00:00:01")).Match);
    }

    [Fact]
    public void Round_trips_the_compact_format()
    {
        var db = VendorDatabase.FromEntries(VendorDatabase.ParseIeeeCsv(new StringReader(Csv)), "2026-01-02");
        using var stream = new MemoryStream();
        db.SaveCompressed(stream);
        stream.Position = 0;
        var loaded = VendorDatabase.LoadCompressed(stream);
        Assert.Equal(db.Count, loaded.Count);
        Assert.Equal("2026-01-02", loaded.Generated);
        Assert.Equal("Small Block GmbH", loaded.Lookup(MacAddress.Parse("70:B3:D5:12:30:01")).Name);
    }

    [Fact]
    public void Rejects_a_file_that_is_not_the_registry() =>
        Assert.Throws<InvalidDataException>(() => VendorDatabase.ParseIeeeCsv(new StringReader("<html></html>")));

    [Fact]
    public void The_built_in_database_loads_and_knows_real_assignments()
    {
        using var dir = new TempDirectory();
        var service = new VendorService(dir.File("oui.tsv.gz"));
        Assert.True(service.Database.Count > 50000, $"{service.Database.Count} entries");
        Assert.Equal("built in", service.Origin);

        // 00:00:0C is the first Cisco assignment.
        Assert.Contains("Cisco", service.Lookup(MacAddress.Parse("00:00:0C:12:34:56")).Name);
    }

    [Fact]
    public void Imported_files_are_merged_and_survive_a_restart()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("extra.csv"), "Registry,Assignment,Organization Name\nMA-L,FCFFF1,Imported Vendor\n", Encoding.UTF8);
        var service = new VendorService(dir.File("oui.tsv.gz"));
        var before = service.Database.Count;

        Assert.Equal(1, service.Import([dir.File("extra.csv")]));

        var restarted = new VendorService(dir.File("oui.tsv.gz"));
        Assert.Equal("Imported Vendor", restarted.Lookup(MacAddress.Parse("FC:FF:F1:00:00:01")).Name);
        Assert.InRange(restarted.Database.Count, before, before + 1);
        restarted.RemoveUserDatabase();
        Assert.Equal("built in", restarted.Origin);
    }

    [Fact]
    public void A_damaged_user_database_falls_back_to_the_built_in_one()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("oui.tsv.gz"), "not gzip");
        Assert.Equal("built in", new VendorService(dir.File("oui.tsv.gz")).Origin);
    }
}

public class InventoryTests
{
    private static readonly MacAddress Mac1 = MacAddress.Parse("00:11:22:00:00:01");
    private static readonly MacAddress Mac2 = MacAddress.Parse("00:11:22:00:00:02");

    private static HostResult Host(string ip, MacAddress? mac, HostState state = HostState.Responded) => new()
    {
        Address = A(ip),
        Mac = mac,
        State = state,
        Vendor = "Acme",
        LastSeen = DateTimeOffset.Now,
    };

    [Fact]
    public void Devices_and_favorites_persist_across_restarts()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        var record = inventory.Observe(Host("172.16.10.20", Mac1), Guid.NewGuid())!;
        Assert.Null(inventory.Update(record with { IsFavorite = true, Description = "Gate camera", Category = DeviceCategory.Camera, Notes = "pole 3" }));

        var restored = Assert.Single(new DeviceInventory(dir.File("devices.json")).Records);

        Assert.True(restored.IsFavorite);
        Assert.Equal("Gate camera", restored.Description);
        Assert.Equal(DeviceCategory.Camera, restored.Category);
        Assert.Equal("pole 3", restored.Notes);
        Assert.Equal(Mac1, restored.Mac);
        Assert.Equal("Acme", restored.Vendor);
        Assert.NotNull(restored.LastSeen);
    }

    [Fact]
    public void Rescanning_keeps_user_fields_and_updates_technical_ones()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        var record = inventory.Observe(Host("172.16.10.20", Mac1), Guid.NewGuid())!;
        inventory.Update(record with { IsFavorite = true, Notes = "keep me" });

        inventory.Observe(Host("172.16.10.20", Mac1) with { PortsScanned = true, Ports = [new PortResult(80, PortStatus.Open, 1), new PortResult(22, PortStatus.Closed, 1)] }, Guid.NewGuid());
        inventory.Observe(Host("172.16.10.20", null), Guid.NewGuid());

        var updated = Assert.Single(inventory.Records);
        Assert.Equal("keep me", updated.Notes);
        Assert.True(updated.IsFavorite);
        Assert.Equal(Mac1, updated.Mac);
        Assert.Equal([80], updated.OpenPorts);
    }

    [Fact]
    public void Follows_a_device_that_changed_its_address()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        inventory.Observe(Host("172.16.10.20", Mac1), Guid.NewGuid());
        inventory.Observe(Host("172.16.10.99", Mac1), Guid.NewGuid());
        Assert.Equal(A("172.16.10.99"), Assert.Single(inventory.Records).IpAddress);
    }

    [Fact]
    public void One_MAC_answering_for_several_addresses_in_one_scan_stays_several_records()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        var scan = Guid.NewGuid();
        inventory.Observe(Host("10.0.0.1", Mac1), scan);
        inventory.Observe(Host("10.0.0.2", Mac1), scan);
        inventory.Observe(Host("10.0.0.3", Mac1), scan);
        Assert.Equal(3, inventory.Records.Count);
    }

    [Fact]
    public void Different_hardware_on_the_same_address_is_a_different_device()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        inventory.Observe(Host("192.168.1.108", Mac1), Guid.NewGuid());
        inventory.Observe(Host("192.168.1.108", Mac2), Guid.NewGuid());
        Assert.Equal(2, inventory.Records.Count);
    }

    [Fact]
    public void A_whole_scan_is_recorded_with_one_notification()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        var notifications = 0;
        inventory.Changed += (_, _) => notifications++;

        var recorded = inventory.ObserveAll([Host("10.0.0.1", Mac1), Host("10.0.0.2", Mac2), Host("10.0.0.3", null, HostState.NoResponse)], Guid.NewGuid());

        Assert.Equal((2, 1, 2), (recorded, notifications, inventory.Records.Count));
        Assert.Equal(0, inventory.ObserveAll([Host("10.0.0.3", null, HostState.NoResponse)], Guid.NewGuid()));
        Assert.Equal(1, notifications);
    }

    [Fact]
    public void Ignores_silent_addresses_and_this_computer()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        Assert.Null(inventory.Observe(Host("10.0.0.1", null, HostState.NoResponse), Guid.NewGuid()));
        Assert.Null(inventory.Observe(Host("10.0.0.2", Mac1) with { IsLocal = true }, Guid.NewGuid()));
        Assert.Empty(inventory.Records);
    }

    [Fact]
    public void Without_remembering_only_user_records_reach_the_disk()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"), () => false);
        inventory.Observe(Host("10.0.0.1", Mac1), Guid.NewGuid());
        var favorite = inventory.Observe(Host("10.0.0.2", Mac2), Guid.NewGuid())!;
        inventory.Update(favorite with { IsFavorite = true });
        Assert.Equal(A("10.0.0.2"), Assert.Single(new DeviceInventory(dir.File("devices.json")).Records).IpAddress);
    }

    [Fact]
    public void Clearing_keeps_favorites_and_removal_persists()
    {
        using var dir = new TempDirectory();
        var inventory = new DeviceInventory(dir.File("devices.json"));
        inventory.Observe(Host("10.0.0.1", Mac1), Guid.NewGuid());
        var favorite = inventory.Observe(Host("10.0.0.2", Mac2), Guid.NewGuid())!;
        inventory.Update(favorite with { IsFavorite = true });

        inventory.ClearNonFavorites();
        Assert.Single(inventory.Records);
        inventory.Remove(favorite.Id);
        Assert.Empty(new DeviceInventory(dir.File("devices.json")).Records);
    }

    [Theory]
    [InlineData("", null, false, 3)]
    [InlineData("gate", null, false, 1)]
    [InlineData("00-11-22", null, false, 2)]
    [InlineData("10.0.0 acme", null, false, 3)]
    [InlineData("", DeviceCategory.Camera, false, 1)]
    [InlineData("", null, true, 1)]
    [InlineData("nothing", null, false, 0)]
    public void Search_and_filter(string search, DeviceCategory? category, bool favorites, int expected)
    {
        DeviceRecord[] records =
        [
            new() { IpAddress = A("10.0.0.1"), Mac = Mac1, Vendor = "Acme", Description = "Gate", Category = DeviceCategory.Camera },
            new() { IpAddress = A("10.0.0.2"), Mac = Mac2, Vendor = "Acme", IsFavorite = true },
            new() { IpAddress = A("10.0.0.3"), Vendor = "Acme" },
        ];
        Assert.Equal(expected, DeviceInventory.Filter(records, search, category, favorites).Count());
    }
}

public class MonitoringTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MonitorStats Feed(string pattern)
    {
        var stats = new MonitorStats { Target = new MonitorTarget(A("10.0.0.1")) };
        var time = DateTimeOffset.UnixEpoch;
        foreach (var c in pattern)
        {
            stats = stats.Apply(c == '+' ? new PingReply(true, 10) : new PingReply(false, 0), time = time.AddSeconds(1));
        }

        return stats;
    }

    [Fact]
    public void Computes_latency_loss_and_timestamps()
    {
        var stats = Feed("++-+");
        Assert.Equal(MonitorState.Online, stats.State);
        Assert.Equal(10, stats.CurrentMs);
        Assert.Equal(10, stats.AverageMs);
        Assert.Equal(25, stats.LossPercent);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(4), stats.LastSuccess);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(3), stats.LastFailure);
    }

    [Theory]
    [InlineData("-", MonitorState.Unknown)]
    [InlineData("--", MonitorState.Offline)]
    [InlineData("+-", MonitorState.Online)]
    [InlineData("+--", MonitorState.Offline)]
    [InlineData("+--+", MonitorState.Online)]
    public void State_needs_two_failures_to_go_offline(string pattern, MonitorState expected) => Assert.Equal(expected, Feed(pattern).State);

    [Fact]
    public void Uptime_appears_only_with_enough_data()
    {
        Assert.Null(Feed("+++++++++").UptimePercent);
        Assert.Equal(100, Feed("++++++++++").UptimePercent);
        // 8 successes, one tolerated loss (still online), then offline for two samples.
        Assert.Equal(100.0 * 9 / 11, Feed("++++++++---").UptimePercent!.Value, 0.001);
    }

    [Fact]
    public async Task Runs_only_when_started_and_stops_immediately()
    {
        var ping = new FakePing();
        ping.Responders[A("10.0.0.1")] = 3;
        await using var monitor = new DeviceMonitor(ping, new FakeTcp());
        monitor.Add(new MonitorTarget(A("10.0.0.1")));
        monitor.Add(new MonitorTarget(A("10.0.0.2")));
        await Task.Delay(80, Ct);
        Assert.Empty(ping.Calls);

        monitor.Start(new MonitorOptions(TimeSpan.FromMilliseconds(20), 100));
        await Until(() => monitor.Stats.All(s => s.Sent >= 3));
        await monitor.StopAsync();

        var calls = ping.Calls.Count;
        await Task.Delay(100, Ct);
        Assert.Equal(calls, ping.Calls.Count);
        Assert.False(monitor.IsRunning);
        Assert.Equal(MonitorState.Online, monitor.Stats[0].State);
        Assert.Equal(MonitorState.Offline, monitor.Stats[1].State);
    }

    [Fact]
    public async Task Stopping_cancels_probes_in_flight()
    {
        var ping = new FakePing { Delay = TimeSpan.FromSeconds(30) };
        await using var monitor = new DeviceMonitor(ping, new FakeTcp());
        monitor.Add(new MonitorTarget(A("10.0.0.1")));
        monitor.Start(new MonitorOptions(TimeSpan.FromSeconds(1), 100));
        await Until(() => !ping.Calls.IsEmpty);

        await monitor.StopAsync().WaitAsync(TimeSpan.FromSeconds(2), Ct);

        Assert.Equal(0, monitor.Stats[0].Sent);
    }

    [Fact]
    public async Task Bounds_concurrency_and_supports_TCP_checks()
    {
        var ping = new FakePing { Delay = TimeSpan.FromMilliseconds(5) };
        var tcp = new FakeTcp();
        tcp.Open.Add((A("10.0.1.1"), 554));
        await using var monitor = new DeviceMonitor(ping, tcp);
        for (var i = 1; i <= 40; i++)
        {
            monitor.Add(new MonitorTarget(new Ipv4Address(A("10.0.0.0").Value + (uint)i)));
        }

        Assert.True(monitor.Add(new MonitorTarget(A("10.0.1.1"), "cam", MonitorMethod.Tcp, 554)));
        Assert.False(monitor.Add(new MonitorTarget(A("10.0.1.1"), "again", MonitorMethod.Tcp, 554)));
        Assert.Throws<ArgumentOutOfRangeException>(() => monitor.Add(new MonitorTarget(A("10.0.1.2"), "", MonitorMethod.Tcp)));

        monitor.Start(new MonitorOptions(TimeSpan.FromMilliseconds(10), 100, Concurrency: 4));
        await Until(() => monitor.Stats.All(s => s.Sent >= 1));
        await monitor.StopAsync();

        Assert.InRange(ping.MaxActive, 1, 4);
        Assert.Equal(MonitorState.Online, monitor.Stats.Single(s => s.Target.Port == 554).State);
        monitor.ResetStatistics();
        Assert.All(monitor.Stats, s => Assert.Equal(0, s.Sent));
    }
}

public class TcpProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (TcpListener Listener, int Port) Listen(Func<NetworkStream, Task> serve)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await serve(stream);
            await Task.Delay(200);
        });
        return (listener, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    [Fact]
    public async Task Reports_a_listening_port_as_open()
    {
        var (listener, port) = Listen(_ => Task.CompletedTask);
        var result = await new TcpPortProbe().ProbeAsync(A("127.0.0.1"), port, A("127.0.0.1"), 2000, identify: false, Ct);
        listener.Stop();
        Assert.Equal(PortStatus.Open, result.Status);
        Assert.Null(result.Banner);
    }

    [Fact]
    public async Task Reports_a_refused_port_as_closed()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var result = await new TcpPortProbe().ProbeAsync(A("127.0.0.1"), port, null, 5000, identify: true, Ct);

        Assert.Equal(PortStatus.Closed, result.Status);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Is_cancellable()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new TcpPortProbe().ProbeAsync(A("127.0.0.1"), 9, null, 1000, false, cancel.Token));
    }
}

public class BuildInfoTests
{
    [Fact]
    public void The_version_is_the_build_time_and_matches_the_numeric_file_version()
    {
        Assert.Equal("VMVFNA", BuildInfo.ProductName);
        Assert.Matches(@"^(dev|\d{10})$", BuildInfo.Version);
        Assert.Equal($"Field Network Assistant (VMVFNA) {BuildInfo.Version}", BuildInfo.Display);
        Assert.Equal(("VMV Systems", "https://vmvsys.net", "max@vmvsys.net"), (BuildInfo.Publisher, BuildInfo.Website, BuildInfo.Contact));

        var numeric = typeof(BuildInfo).Assembly.GetName().Version!;
        var expected = BuildInfo.Version == BuildInfo.DevelopmentBuild
            ? new Version(0, 0, 0, 0)
            : ParseBuild(BuildInfo.Version);
        Assert.Equal(expected, numeric);

        static Version ParseBuild(string v) => new(int.Parse(v[4..6]), int.Parse(v[2..4] + v[..2]), int.Parse(v[6..]), 0);
    }
}
