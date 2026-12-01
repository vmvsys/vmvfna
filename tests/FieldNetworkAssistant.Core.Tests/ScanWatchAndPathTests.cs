using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class ScanWatchTests
{
    private static readonly MacAddress First = MacAddress.Parse("00:11:22:33:44:55");
    private static readonly MacAddress Second = MacAddress.Parse("66:77:88:99:AA:BB");

    private static HostResult Ping(string ip = "192.168.1.10", long ms = 3, MacAddress? mac = null) =>
        new() { Address = A(ip), State = HostState.Responded, PingMs = ms, Mac = mac ?? First, Arp = ArpEvidence.Fresh };

    private static HostResult Arp(ArpEvidence evidence, string ip = "192.168.1.10") =>
        new() { Address = A(ip), State = HostState.ArpOnly, Arp = evidence, Mac = First };

    private static HostResult Silent(string ip = "192.168.1.10") => new() { Address = A(ip), State = HostState.NoResponse };

    private static ScanWatch Watching(params HostResult[] present)
    {
        var watch = new ScanWatch();
        watch.Baseline(present);
        return watch;
    }

    [Fact]
    public void The_first_scan_is_the_starting_point_and_a_new_device_is_reported_at_once()
    {
        var watch = Watching(Ping(), Silent("192.168.1.11"));

        var (change, show) = watch.Observe(Ping("192.168.1.11"));

        Assert.Equal(ScanChangeKind.Appeared, change!.Kind);
        Assert.Equal(A("192.168.1.11"), change.Address);
        Assert.Equal(HostState.Responded, show.State);
        Assert.Equal(2, watch.Count);
        Assert.Null(watch.Observe(Ping("192.168.1.11")).Change);
    }

    [Fact]
    public void A_device_is_gone_only_after_two_misses_in_a_row()
    {
        var watch = Watching(Ping());

        var first = watch.Observe(Silent());
        Assert.Null(first.Change);
        Assert.Equal(HostState.Responded, first.Show.State);
        Assert.Equal([A("192.168.1.10")], watch.Doubtful);

        // One answer forgives the miss.
        watch.Observe(Ping());
        Assert.Empty(watch.Doubtful);
        Assert.Null(watch.Observe(Silent()).Change);

        var second = watch.Observe(Silent());
        Assert.Equal(ScanChangeKind.Vanished, second.Change!.Kind);
        Assert.Equal(First, second.Change.Result.Mac);
        Assert.Equal(HostState.NoResponse, second.Show.State);
        Assert.Equal(0, watch.Count);
    }

    [Fact]
    public void An_old_ARP_entry_neither_brings_a_device_nor_keeps_one_that_answered_ping()
    {
        var watch = Watching(Ping());

        // Windows still remembers the unplugged device.
        Assert.Null(watch.Observe(Arp(ArpEvidence.Cached)).Change);
        Assert.Equal(ScanChangeKind.Vanished, watch.Observe(Arp(ArpEvidence.Cached)).Change!.Kind);

        var (change, show) = watch.Observe(Arp(ArpEvidence.Cached));
        Assert.Null(change);
        Assert.Equal(HostState.NoResponse, show.State);
        Assert.Equal(ScanChangeKind.Appeared, watch.Observe(Arp(ArpEvidence.Fresh)).Change!.Kind);
    }

    [Fact]
    public void A_device_that_never_answered_ping_is_not_lost_by_a_cached_entry()
    {
        var watch = Watching(Arp(ArpEvidence.Fresh));

        Assert.Null(watch.Observe(Arp(ArpEvidence.Cached)).Change);
        Assert.Null(watch.Observe(Arp(ArpEvidence.Cached)).Change);
        Assert.Empty(watch.Doubtful);
        watch.Observe(Silent());
        Assert.Equal(ScanChangeKind.Vanished, watch.Observe(Silent()).Change!.Kind);
    }

    [Fact]
    public void Another_station_at_the_same_address_is_reported()
    {
        var watch = Watching(Ping());

        var change = watch.Observe(Ping(mac: Second)).Change!;

        Assert.Equal(ScanChangeKind.MacChanged, change.Kind);
        Assert.Equal(First, change.PreviousMac);
        Assert.Equal(Second, change.Result.Mac);
    }

    [Fact]
    public void Names_and_ports_stay_until_found_anew()
    {
        var named = Ping() with { HostName = "camera", Ports = [new PortResult(554, PortStatus.Open, 1)], PortsScanned = true };
        var watch = Watching(named);

        var kept = watch.Observe(Ping()).Show;
        Assert.Equal(("camera", 554), (kept.HostName, kept.OpenPorts.Single().Port));

        var richer = watch.Enrich(Ping() with { Ports = [new PortResult(80, PortStatus.Open, 1)], PortsScanned = true })!;
        Assert.Equal(80, richer.OpenPorts.Single().Port);

        // With no ports checked any more, old ones are not shown as current.
        Assert.Empty(watch.Observe(Ping(), keepPorts: false).Show.OpenPorts);
    }

    [Fact]
    public void Profiles_single_out_devices_by_their_typical_ports()
    {
        IReadOnlyList<int> checkedPorts = [80, 443, 554, 3702, 8000, 8080, 37777];
        var video = ProfileMatch.Ports(PortProfile.VideoId, checkedPorts);
        var camera = Ping() with { Ports = [new PortResult(554, PortStatus.Open, 1)], PortsScanned = true };
        var web = Ping() with { Ports = [new PortResult(80, PortStatus.Open, 1)], PortsScanned = true };

        Assert.Equal([554, 8000, 37777], video);
        Assert.True(ProfileMatch.Matches(camera, video.ToList()));
        Assert.False(ProfileMatch.Matches(web, video.ToList()));
        Assert.Equal([22, 8291], ProfileMatch.Ports(PortProfile.NetworkId, [22, 80, 8291]));
        Assert.Equal([161, 10001], ProfileMatch.UdpPorts(PortProfile.NetworkId, [53, 161, 10001]));
        var recorder = Ping() with { UdpPorts = [new PortResult(37810, PortStatus.Open, 1)], PortsScanned = true };
        Assert.True(ProfileMatch.Matches(recorder, video.ToList(), ProfileMatch.UdpPorts(PortProfile.VideoId, [37810]).ToList()));
        Assert.Equal(checkedPorts, ProfileMatch.Ports(PortProfile.CustomId, checkedPorts));
        Assert.Empty(ProfileMatch.Ports(PortProfile.QuickId, []));
    }
}

public class PathSessionTests
{
    private static readonly Ipv4Address Target = A("10.0.0.9");
    private static readonly DateTimeOffset Time = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static PathSession Session(int maxHops = 8) => new(new TraceRequest { Target = Target, MaxHops = maxHops }, "device");

    private static HopReply Router(string ip, long ms = 1) => new(HopStatus.Intermediate, A(ip), ms);

    private static HopReply End(long ms = 5) => new(HopStatus.Destination, Target, ms);

    private static readonly HopReply Lost = new(HopStatus.TimedOut, null, 0);

    [Fact]
    public void Statistics_cover_the_chosen_latest_samples()
    {
        PathSample[] samples = [new(Time, 100), new(Time, null), new(Time, 10), new(Time, 20)];

        var all = PathStatistics.Of(samples);
        Assert.Equal((4, 1, 20L, 10L, 100L), (all.Sent, all.Lost, all.Current, all.Minimum, all.Maximum));
        Assert.Equal(130 / 3.0, all.Average!.Value, 6);
        Assert.Equal(25, all.LossPercent);

        var recent = PathStatistics.Of(samples, 2);
        Assert.Equal((2, 0, 15.0), (recent.Sent, recent.Lost, recent.Average));
        Assert.Equal(PathStatistics.Empty, PathStatistics.Of([]));
        Assert.Null(PathStatistics.Of([new(Time, null)]).Average);
    }

    [Fact]
    public void Rounds_build_the_path_and_count_losses_at_each_hop()
    {
        var session = Session();
        Assert.Equal(8, session.Depth);

        session.Apply([Router("10.0.0.1"), Lost, End(5), End(5), Lost], Time);
        session.Apply([Router("10.0.0.1", 3), Lost, End(9)], Time.AddSeconds(1));

        // The destination answered at the third step, so the next round goes no further.
        Assert.Equal(3, session.Depth);
        Assert.Equal(3, session.Hops.Count);
        Assert.Equal(TraceOutcome.Reached, session.Outcome);
        Assert.Equal((2, 0, 2.0), Figures(session.Hops[0]));
        Assert.Equal(2, session.Hops[1].Statistics().Lost);
        Assert.Equal((2, 0, 7.0), Figures(session.Hops[2]));
        Assert.Empty(session.RouteChanges);

        static (int, int, double?) Figures(PathHop hop) => (hop.Statistics().Sent, hop.Statistics().Lost, hop.Statistics().Average);
    }

    [Fact]
    public void A_lost_answer_of_the_destination_does_not_change_the_path()
    {
        var session = Session();
        session.Apply([Router("10.0.0.1"), End()], Time);

        session.Apply([Router("10.0.0.1"), Lost], Time);

        Assert.Equal(2, session.Hops.Count);
        Assert.Equal(2, session.Depth);
        Assert.Equal(1, session.Hops[1].Statistics().Lost);
        Assert.Equal(HopStatus.Destination, session.Hops[1].Status);
        Assert.Equal(TraceOutcome.Reached, session.Outcome);
    }

    [Fact]
    public void A_changed_route_is_noticed_and_a_longer_one_is_followed()
    {
        var session = Session();
        session.Apply([Router("10.0.0.1"), End()], Time);

        // The destination moved one router further away.
        session.Apply([Router("10.0.0.1"), Router("10.0.0.2")], Time.AddSeconds(1));
        Assert.Equal(8, session.Depth);
        session.Apply([Router("10.0.0.1"), Router("10.0.0.2"), End()], Time.AddSeconds(2));

        Assert.Equal(3, session.Hops.Count);
        var change = Assert.Single(session.RouteChanges);
        Assert.Equal((2, Target, A("10.0.0.2")), (change.Ttl, change.Previous, change.Current));
        Assert.Equal([Target, A("10.0.0.2")], session.Hops[1].Seen);

        // And shorter again: steps behind the destination are dropped.
        session.Apply([Router("10.0.0.1"), End()], Time.AddSeconds(3));
        Assert.Equal(2, session.Hops.Count);
        Assert.Equal(2, session.Depth);
    }

    [Fact]
    public void Without_an_answer_from_the_destination_one_silent_step_follows_the_last_router()
    {
        var session = Session();

        session.Apply([Router("10.0.0.1"), Router("10.0.0.2"), Lost, Lost, Lost, Lost, Lost, Lost], Time);

        Assert.Equal(3, session.Hops.Count);
        Assert.Equal(8, session.Depth);
        Assert.Equal(TraceOutcome.HopLimit, session.Outcome);

        // A quiet round does not shorten the picture.
        session.Apply(Enumerable.Repeat(Lost, 8).ToList(), Time);
        Assert.Equal(3, session.Hops.Count);
    }

    [Fact]
    public void The_result_carries_the_figures_into_reports()
    {
        var session = Session();
        for (var i = 0; i < 8; i++)
        {
            session.Apply([Router("10.0.0.1", i), End(10 + i)], Time.AddSeconds(i));
        }

        var result = session.ToResult();

        Assert.Equal("device", result.Destination);
        Assert.Equal(TimeSpan.FromSeconds(7), result.Duration);
        Assert.Equal((8, 10L, 17L), (result.Hops[1].Statistics!.Sent, result.Hops[1].Statistics!.Minimum, result.Hops[1].Statistics!.Maximum));
        Assert.Equal(5, result.Hops[1].Times.Count);
    }

    private sealed class Probe : ITtlProbe
    {
        public List<int> Ttls { get; } = [];

        public Task<HopReply> ProbeAsync(Ipv4Address target, Ipv4Address? source, int ttl, int timeoutMs, CancellationToken cancellationToken = default)
        {
            lock (Ttls)
            {
                Ttls.Add(ttl);
            }

            return Task.FromResult(ttl < 3 ? Router($"10.0.0.{ttl}") : End());
        }
    }

    [Fact]
    public async Task A_round_probes_each_step_once_and_stops_behind_the_destination()
    {
        var probe = new Probe();
        var monitor = new PathMonitor(probe, new FakeNames());
        var session = Session(maxHops: 30);

        var replies = await monitor.ProbeRoundAsync(session, TestContext.Current.CancellationToken);
        session.Apply(replies, Time);

        Assert.Equal([1, 2, 3], probe.Ttls);
        Assert.Equal(3, session.Hops.Count);
        probe.Ttls.Clear();
        await monitor.ProbeRoundAsync(session, TestContext.Current.CancellationToken);
        Assert.Equal([1, 2, 3], probe.Ttls);
        var names = await monitor.ResolveNamesAsync([A("10.0.0.1"), A("10.0.0.1")], TestContext.Current.CancellationToken);
        Assert.Equal("host-1", Assert.Single(names).Value);
    }
}
