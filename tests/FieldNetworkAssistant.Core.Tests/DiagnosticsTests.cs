using System.Collections.Concurrent;
using System.IO.Pipes;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;
using static FieldNetworkAssistant.Core.Tests.FakeNetwork;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class DhcpInspectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static DhcpLeaseDetails Lease(double expiresInHours = 12) => new()
    {
        Server = A("192.168.1.1"),
        Obtained = Now.AddHours(-12),
        Expires = Now.AddHours(expiresInHours),
        Renewal = Now,
        Rebinding = Now.AddHours(9),
        DomainName = "site.lan",
    };

    [Fact]
    public void Reports_the_lease_of_a_DHCP_interface()
    {
        var report = DhcpInspector.Inspect(WithDhcpLan().Eth, Lease(), Now);
        Assert.Equal(DhcpStatus.Bound, report.Status);
        Assert.True(report.DhcpEnabled);
        Assert.Equal("192.168.1.50", report.Address!.Address.ToString());
        Assert.Equal("255.255.255.0", report.Address.Subnet.Mask.ToString());
        Assert.Equal(A("192.168.1.1"), report.Server);
        Assert.Equal(TimeSpan.FromHours(24), report.LeaseDuration);
        Assert.Equal("site.lan", report.DomainName);
    }

    [Fact]
    public void A_missing_server_and_lease_are_unknown_rather_than_invented()
    {
        var adapter = WithDhcpLan().Eth with { DhcpServers = [] };
        var report = DhcpInspector.Inspect(adapter, null, Now);
        Assert.Equal(DhcpStatus.Bound, report.Status);
        Assert.Null(report.Server);
        Assert.Null(report.LeaseObtained);
        Assert.Null(report.LeaseDuration);
    }

    [Fact]
    public void Static_APIPA_expired_and_disconnected_interfaces_are_told_apart()
    {
        var network = WithDhcpLan();
        var fixedAddress = network.Eth with { DhcpEnabled = false, Addresses = [Address("10.0.0.5/24")] };
        var report = DhcpInspector.Inspect(fixedAddress, Lease(), Now);
        Assert.Equal(DhcpStatus.Disabled, report.Status);
        Assert.Null(report.Server);
        Assert.Null(report.LeaseExpires);

        var apipa = network.Eth with { Addresses = [Address("169.254.7.9/16", AddressOrigin.LinkLocal)], DhcpServers = [] };
        Assert.Equal(DhcpStatus.NoServerApipa, DhcpInspector.Inspect(apipa, null, Now).Status);
        Assert.Equal(DhcpStatus.NoLease, DhcpInspector.Inspect(network.Eth with { Addresses = [] }, null, Now).Status);
        Assert.Equal(DhcpStatus.Expired, DhcpInspector.Inspect(network.Eth, Lease(expiresInHours: -1), Now).Status);
        Assert.Equal(DhcpStatus.NotConnected, DhcpInspector.Inspect(network.Eth with { MediaConnected = false }, Lease(), Now).Status);
    }

    [Fact]
    public void An_unlimited_lease_is_not_reported_as_expired()
    {
        // As Windows records it: the 32-bit end of the lease has wrapped to one second before the start.
        var raw = new DhcpLeaseDetails { Obtained = Now, Expires = Now.AddSeconds(-1), Renewal = Now.AddYears(17), Rebinding = Now.AddYears(17) };
        foreach (var lease in new[] { raw.Normalize(uint.MaxValue), raw.Normalize(null) })
        {
            var report = DhcpInspector.Inspect(WithDhcpLan().Eth, lease, Now.AddHours(1));
            Assert.Equal(DhcpStatus.Bound, report.Status);
            Assert.True(report.LeaseUnlimited);
            Assert.Null(report.LeaseExpires);
            Assert.Null(report.Renewal);
        }
    }

    [Fact]
    public void An_ordinary_lease_is_unchanged_and_an_impossible_end_is_unknown()
    {
        var ordinary = Lease();
        Assert.Same(ordinary, ordinary.Normalize(86400));
        var broken = ordinary with { Expires = ordinary.Obtained!.Value.AddDays(-3) };
        var fixedUp = broken.Normalize(86400);
        Assert.Null(fixedUp.Expires);
        Assert.False(fixedUp.Unlimited);
    }

    [Fact]
    public void Inspection_changes_nothing()
    {
        var network = WithDhcpLan();
        var before = network.Eth;
        DhcpInspector.Inspect(before, Lease(), Now);
        Assert.Same(before, network.Eth);
        Assert.Empty(network.Created);
        Assert.Empty(network.Deleted);
    }
}

public class DhcpRenewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Renewer : IDhcpRenewer
    {
        public List<string> Renewed { get; } = [];

        public int Result { get; set; }

        public int Renew(AdapterSnapshot adapter)
        {
            Renewed.Add(adapter.Id);
            return Result;
        }
    }

    [Fact]
    public async Task Renews_only_a_connected_DHCP_interface_that_may_be_configured()
    {
        var network = WithDhcpLan();
        network.Put(Vpn(Address("10.8.0.2/24")) with { DhcpEnabled = true });
        var renewer = new Renewer();
        var broker = new AddressBroker(network, network, new MemoryOwnedStore(), options: new AddressBrokerOptions { Dhcp = renewer });

        Assert.Equal(BrokerStatus.Rejected, (await broker.RenewDhcpAsync(VpnId, Ct)).Status);
        Assert.Equal(BrokerStatus.AdapterUnavailable, (await broker.RenewDhcpAsync("{missing}", Ct)).Status);
        Assert.True((await broker.RenewDhcpAsync(EthId, Ct)).IsSuccess);

        network.Update(EthId, a => a with { DhcpEnabled = false });
        Assert.Equal(BrokerStatus.Rejected, (await broker.RenewDhcpAsync(EthId, Ct)).Status);
        network.Update(EthId, a => a with { DhcpEnabled = true, MediaConnected = false });
        Assert.Equal(BrokerStatus.AdapterUnavailable, (await broker.RenewDhcpAsync(EthId, Ct)).Status);
        Assert.Equal([EthId], renewer.Renewed);
    }

    [Fact]
    public async Task A_Windows_error_is_reported()
    {
        var network = WithDhcpLan();
        var broker = new AddressBroker(network, network, new MemoryOwnedStore(), options: new AddressBrokerOptions { Dhcp = new Renewer { Result = 1722 } });
        var result = await broker.RenewDhcpAsync(EthId, Ct);
        Assert.Equal(BrokerStatus.Failed, result.Status);
        Assert.Contains("1722", result.Message);
    }

    [Fact]
    public async Task The_request_travels_through_the_helper_protocol()
    {
        var network = WithDhcpLan();
        var renewer = new Renewer();
        var broker = new AddressBroker(network, network, new MemoryOwnedStore(), options: new AddressBrokerOptions { Dhcp = renewer });
        var name = "fna-t-" + Guid.NewGuid().ToString("N")[..12];
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(Ct), client.ConnectAsync(5000, Ct));
        var serving = new BrokerServer(broker).RunAsync(server, Ct);
        await using (var remote = new RemoteAddressBroker(client))
        {
            Assert.True((await remote.RenewDhcpAsync(EthId, Ct)).IsSuccess);
            await remote.ShutdownAsync(cleanup: false, Ct);
        }

        await serving.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal([EthId], renewer.Renewed);
    }
}

public class RouteTests
{
    private static RouteRecord Route(string destination, string nextHop, int index, long metric, long interfaceMetric = 25, int protocol = 3) => new()
    {
        Destination = S(destination),
        NextHop = A(nextHop),
        InterfaceIndex = index,
        RouteMetric = metric,
        InterfaceMetric = interfaceMetric,
        Protocol = protocol,
    };

    [Fact]
    public void Classifies_routes_and_names_their_interfaces()
    {
        var views = RouteAnalysis.Build(
            [
                Route("0.0.0.0/0", "192.168.1.1", 10, 0),
                Route("192.168.1.0/24", "0.0.0.0", 10, 256),
                Route("192.168.1.50/32", "0.0.0.0", 10, 256),
                Route("192.168.1.255/32", "0.0.0.0", 10, 256),
                Route("224.0.0.0/4", "0.0.0.0", 10, 256),
                Route("10.20.0.0/16", "192.168.1.254", 10, 1),
                Route("8.8.4.4/32", "192.168.1.1", 10, 1),
                Route("172.16.0.0/24", "0.0.0.0", 99, 1),
            ],
            WithDhcpLan().Capture());

        RouteKind Kind(string destination) => views.Single(v => v.Route.Destination.ToString() == destination).Kind;
        Assert.Equal(RouteKind.Default, Kind("0.0.0.0/0"));
        Assert.Equal(RouteKind.OnLink, Kind("192.168.1.0/24"));
        Assert.Equal(RouteKind.LocalAddress, Kind("192.168.1.50/32"));
        Assert.Equal(RouteKind.Broadcast, Kind("192.168.1.255/32"));
        Assert.Equal(RouteKind.Multicast, Kind("224.0.0.0/4"));
        Assert.Equal(RouteKind.ViaGateway, Kind("10.20.0.0/16"));
        Assert.Equal(RouteKind.Host, Kind("8.8.4.4/32"));
        var first = views.Single(v => v.Kind == RouteKind.Default);
        Assert.Equal("Ethernet", first.InterfaceName);
        Assert.Equal(A("192.168.1.50"), first.InterfaceAddress);
        Assert.Equal(25, first.EffectiveMetric);
        Assert.Contains("99", views.Single(v => v.Route.InterfaceIndex == 99).InterfaceName);
    }

    [Fact]
    public void Among_several_routes_to_one_network_the_lowest_total_metric_on_a_connected_interface_is_preferred()
    {
        var network = WithEthernetAndWifi();
        var routes = new[]
        {
            Route("0.0.0.0/0", "192.168.1.1", 10, 0, interfaceMetric: 25),
            Route("0.0.0.0/0", "192.168.1.1", 20, 0, interfaceMetric: 50),
        };
        var both = RouteAnalysis.Build(routes, network.Capture());
        Assert.All(both, v => Assert.True(v.HasAlternatives));
        Assert.Equal(10, both.Single(v => v.Preferred).Route.InterfaceIndex);

        network.Update(EthId, a => a with { MediaConnected = false });
        var unplugged = RouteAnalysis.Build(routes, network.Capture());
        Assert.Equal(20, unplugged.Single(v => v.Preferred).Route.InterfaceIndex);
        Assert.False(unplugged.Single(v => v.Route.InterfaceIndex == 10).InterfaceConnected);
    }
}

public class TracerouteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakePath(Func<int, HopReply> answer) : ITtlProbe
    {
        public ConcurrentQueue<(Ipv4Address Target, Ipv4Address? Source, int Ttl)> Calls { get; } = new();

        public TimeSpan Delay { get; set; }

        public async Task<HopReply> ProbeAsync(Ipv4Address target, Ipv4Address? source, int ttl, int timeoutMs, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue((target, source, ttl));
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            return answer(ttl);
        }
    }

    private static TraceRequest Request(int maxHops = 30) => new() { Target = A("10.9.9.9"), Source = A("192.168.1.50"), MaxHops = maxHops };

    [Fact]
    public async Task Follows_the_path_to_the_destination_from_the_chosen_source()
    {
        var path = new FakePath(ttl => ttl switch
        {
            1 => new(HopStatus.Intermediate, A("192.168.1.1"), 1),
            2 => new(HopStatus.TimedOut, null, 0),
            _ => new(HopStatus.Destination, A("10.9.9.9"), 7),
        });
        var seen = new List<TraceHop>();
        var result = await new TracerouteRunner(path, new FakeNames()).RunAsync(Request(), seen.Add, Ct);

        Assert.Equal(TraceOutcome.Reached, result.Outcome);
        Assert.Equal(3, result.Hops.Count);
        Assert.Equal(HopStatus.TimedOut, result.Hops[1].Status);
        Assert.Equal(3, result.Hops[1].Lost);
        Assert.Equal("host-1", result.Hops[0].HostName);
        Assert.All(path.Calls, c => Assert.Equal(A("192.168.1.50"), c.Source));
        Assert.Equal(9, path.Calls.Count);
        Assert.Contains(seen, h => h is { Ttl: 1, HostName: null });
    }

    [Fact]
    public async Task Silence_up_to_the_hop_limit_is_not_reported_as_unreachable()
    {
        var result = await new TracerouteRunner(new FakePath(_ => new(HopStatus.TimedOut, null, 0)), new FakeNames()).RunAsync(Request(maxHops: 5), cancellationToken: Ct);
        Assert.Equal(TraceOutcome.HopLimit, result.Outcome);
        Assert.Equal(5, result.Hops.Count);
        Assert.All(result.Hops, h => Assert.Empty(h.Addresses));
    }

    [Fact]
    public async Task Stops_when_a_router_reports_the_destination_unreachable()
    {
        var path = new FakePath(ttl => ttl == 1
            ? new(HopStatus.Intermediate, A("192.168.1.1"), 1)
            : new(HopStatus.Unreachable, A("172.16.0.1"), 3, "Host unreachable"));
        var result = await new TracerouteRunner(path, new FakeNames()).RunAsync(Request() with { ResolveNames = false }, cancellationToken: Ct);
        Assert.Equal(TraceOutcome.Unreachable, result.Outcome);
        Assert.Equal(2, result.Hops.Count);
        Assert.Equal("Host unreachable", result.Hops[1].Error);
    }

    [Fact]
    public async Task Probes_that_cannot_be_sent_end_the_trace()
    {
        var result = await new TracerouteRunner(new FakePath(_ => new(HopStatus.Error, null, 0, "General failure")), new FakeNames()).RunAsync(Request(), cancellationToken: Ct);
        Assert.Equal(TraceOutcome.Failed, result.Outcome);
        Assert.Single(result.Hops);
    }

    [Fact]
    public async Task Can_be_cancelled()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var path = new FakePath(_ => new(HopStatus.TimedOut, null, 0)) { Delay = TimeSpan.FromSeconds(30) };
        var running = new TracerouteRunner(path, new FakeNames()).RunAsync(Request(), cancellationToken: cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task Different_routers_on_one_hop_are_all_listed_and_limits_are_applied()
    {
        var count = 0;
        var path = new FakePath(_ => new(HopStatus.Intermediate, A($"10.0.0.{1 + (Interlocked.Increment(ref count) % 2)}"), 2));
        var result = await new TracerouteRunner(path, new FakeNames()).RunAsync(Request() with { MaxHops = 1, ProbesPerHop = 100 }, cancellationToken: Ct);
        Assert.Equal(2, result.Hops[0].Addresses.Count);
        Assert.Equal(5, result.Hops[0].Times.Count);
    }

    [Theory]
    [InlineData("192.168.1.1", "192.168.1.1")]
    [InlineData("  10.0.0.1 ", "10.0.0.1")]
    [InlineData("localhost", "127.0.0.1")]
    public async Task Resolves_the_destination(string text, string expected) =>
        Assert.Contains(A(expected), await TracerouteRunner.ResolveTargetAsync(text, Ct));

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.300")]
    [InlineData("10.1")]
    [InlineData("bad host name")]
    [InlineData("no-such-host.invalid")]
    public async Task Rejects_what_is_not_a_destination(string text) =>
        Assert.Empty(await TracerouteRunner.ResolveTargetAsync(text, Ct));
}
