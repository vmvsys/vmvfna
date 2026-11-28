using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using static FieldNetworkAssistant.Core.Tests.FakeNetwork;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public sealed class AutoConfigurationTests : IAsyncDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeNetwork _network = FakeNetwork.WithDhcpLan();
    private readonly MemoryOwnedStore _store = new();
    private readonly SettingsService _settings;
    private readonly AddressBroker _broker;
    private readonly AutoConfigurationService _service;

    public AutoConfigurationTests()
    {
        _settings = new SettingsService(_dir.File("settings.json"));
        _settings.Update(s => s.Profiles = [Profile("192.168.1.0/24"), Profile("172.16.10.0/24")]);
        _broker = new AddressBroker(_network, _network, _store, options: new AddressBrokerOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
        _service = new AutoConfigurationService(
            _network, _broker, _network, _settings,
            options: new AutoConfigurationOptions { Debounce = TimeSpan.FromMilliseconds(10), PollInterval = TimeSpan.FromMilliseconds(50) });
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SubnetProfile Profile(string cidr) => new() { Subnet = S(cidr), Enabled = true };

    private List<string> Addresses => _network.Eth.Addresses.Select(a => a.Address.ToString()).ToList();

    public async ValueTask DisposeAsync()
    {
        await _service.DisposeAsync();
        _dir.Dispose();
    }

    [Fact]
    public async Task Adds_the_missing_subnet_and_removes_it_on_stop()
    {
        Assert.True((await _service.StartAsync(EthId, Ct)).IsSuccess);
        await Until(() => Addresses.Contains("172.16.10.249") && !_service.Status.Busy);
        Assert.Equal(["192.168.1.50", "172.16.10.249"], Addresses);
        Assert.True(_network.Eth.DhcpEnabled);

        await _service.StopAsync(removeAddresses: true, Ct);

        Assert.Equal(["192.168.1.50"], Addresses);
        Assert.False(_service.Status.Running);
    }

    [Fact]
    public async Task Can_stop_and_keep_the_addresses()
    {
        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("172.16.10.249"));
        await _service.StopAsync(removeAddresses: false, Ct);
        Assert.Contains("172.16.10.249", Addresses);
        Assert.Single(_store.Load());
    }

    [Fact]
    public async Task Tries_the_next_address_when_the_preferred_one_is_taken()
    {
        _network.OccupiedOnWire.Add(A("172.16.10.249"));
        _network.Neighbors[A("172.16.10.250")] = new NeighborEntry(A("172.16.10.250"), MacAddress.Parse("00:11:22:33:44:55"), NeighborState.Stale);
        _network.OccupiedOnWire.Add(A("172.16.10.251"));

        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("172.16.10.252"));

        // .250 was skipped because of the ARP cache without ever being configured.
        Assert.Equal([A("172.16.10.249"), A("172.16.10.251"), A("172.16.10.252")], _network.Created);
        Assert.DoesNotContain("172.16.10.249", Addresses);
        Assert.Single(_store.Load());
    }

    [Fact]
    public async Task Gives_up_after_the_candidate_limit_without_looping()
    {
        _settings.Update(s => s.ConflictDetection.MaxCandidates = 3);
        foreach (var host in S("172.16.10.0/24").Hosts())
        {
            _network.OccupiedOnWire.Add(host);
        }

        await _service.StartAsync(EthId, Ct);
        await Until(() => _service.Status.Profiles.Any(p => p.State == ProfileState.Failed));
        await Task.Delay(200, Ct);

        Assert.Equal(3, _network.Created.Count);
        Assert.Contains("3 of 3", _service.Status.Profiles[1].Detail);
        Assert.Equal(["192.168.1.50"], Addresses);

        _network.OccupiedOnWire.Clear();
        _service.Retry();
        await Until(() => Addresses.Contains("172.16.10.249"));
    }

    [Fact]
    public async Task Restores_addresses_after_the_cable_is_reconnected()
    {
        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("172.16.10.249") && !_service.Status.Busy);

        _network.Update(EthId, a => a with { MediaConnected = false });
        await Until(() => !Addresses.Contains("172.16.10.249") && _service.Status.Link == LinkState.Disconnected);

        _network.Update(EthId, a => a with { MediaConnected = true });
        await Until(() => Addresses.Contains("172.16.10.249"));
    }

    [Fact]
    public async Task Restores_an_address_removed_by_an_adapter_reset()
    {
        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("172.16.10.249") && !_service.Status.Busy);

        _network.Delete(100, A("172.16.10.249"));
        await Until(() => Addresses.Contains("172.16.10.249") && _store.Load().Count == 1);
    }

    [Fact]
    public async Task Follows_a_DHCP_lease_that_arrives_late()
    {
        _network.Update(EthId, a => a with { Addresses = [Address("169.254.1.2/16", AddressOrigin.LinkLocal)], Gateways = [], DnsServers = [], DhcpServers = [] });
        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("192.168.1.249") && Addresses.Contains("172.16.10.249") && !_service.Status.Busy);

        _network.Update(EthId, a => a with { Addresses = [Dhcp("192.168.1.77/24"), .. a.Addresses.Where(x => !x.IsLinkLocal)] });

        await Until(() => !Addresses.Contains("192.168.1.249"));
        Assert.Contains("172.16.10.249", Addresses);
    }

    [Fact]
    public async Task Does_not_fall_back_to_waiting_when_Windows_drops_the_APIPA_address()
    {
        _settings.Update(s => s.DhcpWaitSeconds = 60);
        _network.Update(EthId, a => a with { Addresses = [Address("169.254.1.2/16", AddressOrigin.LinkLocal)], Gateways = [], DnsServers = [], DhcpServers = [] });
        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("172.16.10.249") && !_service.Status.Busy);
        await Until(() => _service.Status.Link == LinkState.NoDhcpLease);
        Assert.DoesNotContain(_network.Eth.Addresses, a => a.IsLinkLocal);

        // A subnet selected now must be applied at once, not after another DHCP wait.
        _settings.Update(s => s.Profiles.Add(Profile("10.0.0.0/24")));
        await Until(() => Addresses.Contains("10.0.0.249"));

        // A new link starts a new wait.
        _network.Update(EthId, a => a with { MediaConnected = false });
        await Until(() => _service.Status.Link == LinkState.Disconnected && Addresses.Count == 0);
        _network.Update(EthId, a => a with { MediaConnected = true });
        await Until(() => _service.Status.Link == LinkState.WaitingForDhcp);
        Assert.Empty(Addresses);
    }

    [Fact]
    public async Task Disabling_a_profile_removes_its_address()
    {
        await _service.StartAsync(EthId, Ct);
        await Until(() => Addresses.Contains("172.16.10.249") && !_service.Status.Busy);

        _settings.Update(s => s.Profiles = s.Profiles.Select(p => p with { Enabled = false }).ToList());

        await Until(() => !Addresses.Contains("172.16.10.249"));
    }

    [Fact]
    public async Task Stops_with_an_error_when_access_is_denied()
    {
        _network.CreateError = Win32Error.AccessDenied;
        await _service.StartAsync(EthId, Ct);
        await Until(() => !_service.IsRunning);
        Assert.False(_service.Status.Running);
        Assert.Contains("Administrator", _service.Status.Error);
    }

    [Fact]
    public async Task Stop_during_conflict_detection_leaves_nothing_behind()
    {
        _network.DadNeverCompletes = true;
        await _service.StartAsync(EthId, Ct);
        await Until(() => _network.Created.Count > 0);

        await _service.StopAsync(removeAddresses: true, Ct);

        Assert.Equal(["192.168.1.50"], Addresses);
        Assert.Empty(_store.Load());
    }
}

public class ScannerTests
{
    private static readonly MacAddress DeviceMac = MacAddress.Parse("00:11:22:33:44:55");

    private readonly FakeNetwork _network = FakeNetwork.WithDhcpLan();
    private readonly FakePing _ping = new();
    private readonly FakeTcp _tcp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SubnetScanner Scanner() => new(_ping, _network, _tcp, new FakeNames(), _ => "Acme");

    private ScanRequest Request(string subnet = "192.168.1.0/24")
    {
        Assert.True(SubnetScanner.TryCreateRequest(_network.Capture(), FakeNetwork.EthId, S(subnet), out var request, out var error), error);
        return request!;
    }

    [Fact]
    public async Task Classifies_green_yellow_and_gray()
    {
        _ping.Responders[A("192.168.1.1")] = 2;
        _network.ArpResponders[A("192.168.1.1")] = DeviceMac;
        _network.ArpResponders[A("192.168.1.20")] = DeviceMac;
        _network.Neighbors[A("192.168.1.30")] = new NeighborEntry(A("192.168.1.30"), DeviceMac, NeighborState.Stale);
        _network.Neighbors[A("192.168.1.31")] = new NeighborEntry(A("192.168.1.31"), null, NeighborState.Incomplete);
        var results = new Dictionary<Ipv4Address, HostResult>();
        var progress = new List<ScanProgress>();

        var summary = await Scanner().ScanAsync(
            Request(),
            r => { lock (results) { results[r.Address] = r; } },
            p => { lock (progress) { progress.Add(p); } },
            Ct);

        Assert.Equal(254, results.Count);
        Assert.Equal(254, progress.Max(p => p.Completed));
        Assert.Equal(HostState.Responded, results[A("192.168.1.1")].State);
        Assert.Equal(2, results[A("192.168.1.1")].PingMs);
        Assert.Equal("Acme", results[A("192.168.1.1")].Vendor);
        Assert.Equal("ICMP + ARP reply", results[A("192.168.1.1")].DiscoveryMethod);
        Assert.Equal((HostState.ArpOnly, ArpEvidence.Fresh), (results[A("192.168.1.20")].State, results[A("192.168.1.20")].Arp));
        Assert.Equal((HostState.ArpOnly, ArpEvidence.Cached), (results[A("192.168.1.30")].State, results[A("192.168.1.30")].Arp));
        Assert.Null(results[A("192.168.1.30")].LastSeen);
        Assert.Equal(HostState.NoResponse, results[A("192.168.1.31")].State);
        Assert.True(results[A("192.168.1.50")].IsLocal);
        Assert.Equal(new ScanSummary(254, 2, 2, 250, summary.Duration), summary);
    }

    [Fact]
    public async Task Probes_come_from_the_selected_adapter_and_ports_only_from_present_hosts()
    {
        _network.ArpResponders[A("192.168.1.20")] = DeviceMac;
        _tcp.Open.Add((A("192.168.1.20"), 554));
        HostResult? camera = null;

        await Scanner().ScanAsync(
            Request() with { Ports = [80, 554], Mode = ScanMode.Detailed },
            r => { if (r.Address == A("192.168.1.20")) { camera = r; } },
            cancellationToken: Ct);

        Assert.All(_ping.Calls, c => Assert.Equal(A("192.168.1.50"), c.Source));
        Assert.All(_tcp.Calls.Where(c => c.Target != A("192.168.1.50")), c => Assert.Equal(A("192.168.1.20"), c.Target));
        Assert.Equal([554], camera!.OpenPorts.Select(p => p.Port));
        Assert.Equal("host-20", camera.HostName);
        Assert.True(camera.PortsScanned);

        // Detailed mode retries silent hosts three times.
        Assert.Equal(3, _ping.Calls.Count(c => c.Target == A("192.168.1.99")));
    }

    [Fact]
    public async Task Respects_the_concurrency_limit()
    {
        _ping.Delay = TimeSpan.FromMilliseconds(2);
        await Scanner().ScanAsync(Request() with { Concurrency = 7 }, _ => { }, cancellationToken: Ct);
        Assert.InRange(_ping.MaxActive, 1, 7);
    }

    [Fact]
    public async Task Can_be_cancelled()
    {
        _ping.Delay = TimeSpan.FromSeconds(30);
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Scanner().ScanAsync(Request(), _ => { }, cancellationToken: cancel.Token));
        Assert.True(_ping.Calls.Count < 254);
    }

    [Fact]
    public async Task Can_rescan_a_single_host()
    {
        var seen = new List<HostResult>();
        var summary = await Scanner().ScanAsync(Request() with { Targets = [A("192.168.1.7")] }, seen.Add, cancellationToken: Ct);
        Assert.Equal(1, summary.Total);
        Assert.Equal([HostState.Scanning, HostState.NoResponse], seen.Select(r => r.State));
    }

    [Theory]
    [InlineData("172.16.10.0/24")]
    [InlineData("192.168.0.0/20")]
    [InlineData("8.8.8.0/24")]
    [InlineData("10.0.0.0/8")]
    public void Refuses_ranges_that_are_not_local_to_the_adapter(string subnet)
    {
        Assert.False(SubnetScanner.TryCreateRequest(_network.Capture(), FakeNetwork.EthId, S(subnet), out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Allows_part_of_the_local_network_and_refuses_without_link()
    {
        Assert.True(SubnetScanner.TryCreateRequest(_network.Capture(), FakeNetwork.EthId, S("192.168.1.128/25"), out _, out _));
        _network.Update(FakeNetwork.EthId, a => a with { MediaConnected = false });
        Assert.False(SubnetScanner.TryCreateRequest(_network.Capture(), FakeNetwork.EthId, S("192.168.1.0/24"), out _, out _));
    }
}

public class ScanStateTests
{
    [Theory]
    [InlineData(true, ArpEvidence.None, false, HostState.Responded)]
    [InlineData(true, ArpEvidence.Fresh, false, HostState.Responded)]
    [InlineData(false, ArpEvidence.Fresh, false, HostState.ArpOnly)]
    [InlineData(false, ArpEvidence.Cached, false, HostState.ArpOnly)]
    [InlineData(false, ArpEvidence.None, false, HostState.NoResponse)]
    [InlineData(false, ArpEvidence.None, true, HostState.Responded)]
    public void Classification(bool ping, ArpEvidence arp, bool local, HostState expected) =>
        Assert.Equal(expected, HostStateRules.Classify(ping, arp, local));

    [Theory]
    [InlineData(HostState.Pending, HostState.Scanning, HostState.Scanning)]
    [InlineData(HostState.Scanning, HostState.NoResponse, HostState.NoResponse)]
    [InlineData(HostState.NoResponse, HostState.ArpOnly, HostState.ArpOnly)]
    [InlineData(HostState.ArpOnly, HostState.Responded, HostState.Responded)]
    [InlineData(HostState.Responded, HostState.NoResponse, HostState.Responded)]
    [InlineData(HostState.Responded, HostState.Scanning, HostState.Responded)]
    [InlineData(HostState.ArpOnly, HostState.NoResponse, HostState.ArpOnly)]
    public void Evidence_only_strengthens_within_a_scan(HostState current, HostState next, HostState expected) =>
        Assert.Equal(expected, HostStateRules.Advance(current, next));

    [Theory]
    [InlineData(null, true, NeighborState.Reachable, ArpEvidence.Fresh)]
    [InlineData(null, true, null, ArpEvidence.Fresh)]
    [InlineData(NeighborState.Stale, true, NeighborState.Reachable, ArpEvidence.Fresh)]
    [InlineData(NeighborState.Stale, true, NeighborState.Stale, ArpEvidence.Cached)]
    [InlineData(NeighborState.Incomplete, true, NeighborState.Stale, ArpEvidence.Fresh)]
    [InlineData(NeighborState.Stale, false, NeighborState.Stale, ArpEvidence.Cached)]
    [InlineData(NeighborState.Stale, false, NeighborState.Unreachable, ArpEvidence.None)]
    [InlineData(null, false, null, ArpEvidence.None)]
    [InlineData(null, false, NeighborState.Incomplete, ArpEvidence.None)]
    public void Distinguishes_fresh_replies_from_cache_entries(NeighborState? before, bool resolved, NeighborState? after, ArpEvidence expected)
    {
        var mac = MacAddress.Parse("00:11:22:33:44:55");
        NeighborEntry? Entry(NeighborState? s) => s is { } state ? new NeighborEntry(A("10.0.0.1"), mac, state) : null;
        Assert.Equal(expected, HostStateRules.ClassifyArp(Entry(before), resolved ? mac : null, Entry(after)).Evidence);
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(4, true)]
    public void Warns_about_many_addresses_behind_one_MAC(int count, bool warns)
    {
        var mac = MacAddress.Parse("12:34:56:78:9A:BC");
        var hosts = Enumerable.Range(1, count)
            .Select(i => new HostResult { Address = A($"10.0.0.{i}"), Mac = mac, State = HostState.ArpOnly })
            .Append(new HostResult { Address = A("10.0.0.100"), Mac = MacAddress.Parse("00:11:22:33:44:55"), State = HostState.Responded });
        var warning = ScanAnalysis.DescribeSharedMac(hosts);
        Assert.Equal(warns, warning is not null);
        if (warns)
        {
            Assert.Contains("proxy ARP", warning);
        }
    }

    [Fact]
    public void Banners_from_devices_are_sanitised()
    {
        Assert.Equal("SSH-2.0[31m", TcpPortProbe.Clean("SSH-2.0\u001b[31m\r\n"));
        Assert.Equal(160, TcpPortProbe.Clean(new string('a', 1000))!.Length);
        Assert.Null(TcpPortProbe.Clean("\u0000\u0001"));
    }
}
