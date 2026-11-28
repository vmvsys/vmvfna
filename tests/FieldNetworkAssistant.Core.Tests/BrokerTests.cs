using System.IO.Pipes;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Net;
using static FieldNetworkAssistant.Core.Tests.FakeNetwork;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class AddressBrokerTests
{
    private readonly FakeNetwork _network = FakeNetwork.WithDhcpLan();
    private readonly MemoryOwnedStore _store = new();
    private static readonly TimeSpan Dad = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AddressBroker Broker() => new(_network, _network, _store, options: new AddressBrokerOptions { PollInterval = TimeSpan.FromMilliseconds(5) });

    [Fact]
    public async Task Adds_an_address_and_keeps_DHCP_gateway_and_DNS()
    {
        var before = _network.Eth;
        var result = await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct);

        Assert.True(result.IsSuccess, result.Message);
        var after = _network.Eth;
        Assert.True(after.DhcpEnabled);
        Assert.Contains(before.Addresses[0], after.Addresses);
        Assert.Equal(before.Gateways, after.Gateways);
        Assert.Equal(before.DnsServers, after.DnsServers);
        var owned = Assert.Single(_store.Load());
        Assert.Equal(after.Addresses[1].CreationTimestamp, owned.CreationTimestamp);
    }

    [Fact]
    public async Task A_conflicting_address_is_removed_again()
    {
        _network.OccupiedOnWire.Add(A("172.16.10.249"));
        var result = await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct);
        Assert.Equal(BrokerStatus.Conflict, result.Status);
        Assert.Single(_network.Eth.Addresses);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Detection_that_never_finishes_is_rolled_back()
    {
        _network.DadNeverCompletes = true;
        var result = await Broker().AddAsync(EthId, A("172.16.10.249"), 24, TimeSpan.FromMilliseconds(600), Ct);
        Assert.Equal(BrokerStatus.Failed, result.Status);
        Assert.Single(_network.Eth.Addresses);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Cancellation_rolls_back()
    {
        _network.DadNeverCompletes = true;
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Broker().AddAsync(EthId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(20), cancel.Token));
        Assert.Single(_network.Eth.Addresses);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Rolls_back_if_DHCP_would_be_disabled()
    {
        _network.CreateDisablesDhcp = true;
        var result = await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct);
        Assert.Equal(BrokerStatus.Failed, result.Status);
        Assert.Contains("DHCP", result.Message);
        Assert.Equal([A("172.16.10.249")], _network.Deleted);
    }

    [Theory]
    [InlineData("172.16.10.0", 24)]
    [InlineData("172.16.10.255", 24)]
    [InlineData("127.0.0.5", 24)]
    [InlineData("169.254.1.5", 16)]
    [InlineData("224.0.0.5", 24)]
    [InlineData("172.16.10.5", 0)]
    [InlineData("172.16.10.5", 31)]
    public async Task Rejects_unusable_addresses(string address, int prefix)
    {
        Assert.Equal(BrokerStatus.Rejected, (await Broker().AddAsync(EthId, A(address), prefix, Dad, Ct)).Status);
        Assert.Empty(_network.Created);
    }

    [Theory]
    [InlineData(AdapterKind.Wireless, false)]
    [InlineData(AdapterKind.Tunnel, false)]
    [InlineData(AdapterKind.Ethernet, false)]
    public async Task Refuses_to_touch_software_adapters_by_default(AdapterKind kind, bool physical)
    {
        _network.Update(EthId, a => a with { Kind = kind, IsPhysical = physical });
        Assert.Equal(BrokerStatus.Rejected, (await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct)).Status);
        Assert.Empty(_network.Created);
    }

    [Fact]
    public async Task Reports_missing_adapter_and_missing_link()
    {
        Assert.Equal(BrokerStatus.AdapterUnavailable, (await Broker().AddAsync("{x}", A("172.16.10.249"), 24, Dad, Ct)).Status);
        _network.Update(EthId, a => a with { MediaConnected = false });
        Assert.Equal(BrokerStatus.AdapterUnavailable, (await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct)).Status);
    }

    [Theory]
    [InlineData(Win32Error.AccessDenied, BrokerStatus.AccessDenied)]
    [InlineData(Win32Error.ObjectAlreadyExists, BrokerStatus.AlreadyExists)]
    [InlineData(Win32Error.InvalidParameter, BrokerStatus.Failed)]
    public async Task Maps_Windows_errors_and_records_nothing(int code, BrokerStatus expected)
    {
        _network.CreateError = code;
        Assert.Equal(expected, (await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct)).Status);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Does_not_add_what_it_cannot_record()
    {
        _store.FailWrites = true;
        Assert.Equal(BrokerStatus.Failed, (await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct)).Status);
        Assert.Empty(_network.Created);
    }

    [Fact]
    public async Task Never_claims_or_removes_an_existing_address()
    {
        var broker = Broker();
        Assert.Equal(BrokerStatus.AlreadyExists, (await broker.AddAsync(EthId, A("192.168.1.50"), 24, Dad, Ct)).Status);
        Assert.Equal(BrokerStatus.NotOwned, (await broker.RemoveAsync(EthId, A("192.168.1.50"), Ct)).Status);
        Assert.Empty(_network.Deleted);
    }

    [Fact]
    public async Task Removes_only_owned_addresses()
    {
        var broker = Broker();
        _network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("10.0.0.9/24")] });
        await broker.AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct);
        await broker.AddAsync(EthId, A("192.168.100.249"), 24, Dad, Ct);

        Assert.True((await broker.RemoveAllAsync(Ct)).IsSuccess);

        Assert.Equal(["192.168.1.50", "10.0.0.9"], _network.Eth.Addresses.Select(a => a.Address.ToString()));
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Leaves_an_address_the_user_re_created()
    {
        var broker = Broker();
        await broker.AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct);
        _network.Delete(100, A("172.16.10.249"));
        _network.Create(100, A("172.16.10.249"), 24);
        _network.Deleted.Clear();

        var result = await broker.RemoveAsync(EthId, A("172.16.10.249"), Ct);

        Assert.Equal(BrokerStatus.NotOwned, result.Status);
        Assert.Empty(_network.Deleted);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Recovers_ownership_after_restart()
    {
        await Broker().AddAsync(EthId, A("172.16.10.249"), 24, Dad, Ct);
        var restarted = Broker();
        Assert.Single(await restarted.GetOwnedAsync(Ct));
        Assert.True((await restarted.RemoveAllAsync(Ct)).IsSuccess);
        Assert.Single(_network.Eth.Addresses);
    }

    [Fact]
    public void A_pending_record_matches_only_an_address_created_at_that_moment()
    {
        var now = DateTimeOffset.UtcNow;
        var pending = new OwnedAddress(EthId, A("172.16.10.249"), 24, 0, now);
        Assert.True(OwnershipRules.Matches(pending, EthId, Address("172.16.10.249/24", timestamp: now.AddSeconds(1).ToFileTime())));
        Assert.False(OwnershipRules.Matches(pending, EthId, Address("172.16.10.249/24", timestamp: now.AddHours(1).ToFileTime())));
        Assert.False(OwnershipRules.Matches(pending, EthId, Address("172.16.10.249/24", AddressOrigin.Dhcp, timestamp: now.ToFileTime())));
        Assert.False(OwnershipRules.Matches(pending, EthId, Address("172.16.10.249/24", timestamp: 0)));
    }

    [Fact]
    public void The_registry_file_survives_a_restart()
    {
        using var dir = new TempDirectory();
        var entry = new OwnedAddress(EthId, A("172.16.10.249"), 24, 12345, DateTimeOffset.UtcNow);
        new FileOwnedAddressStore(dir.File("owned.json")).Save([entry]);
        Assert.Equal(entry, Assert.Single(new FileOwnedAddressStore(dir.File("owned.json")).Load()));
    }
}

public class BrokerProtocolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Session : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _serverStream;

        private Session(NamedPipeServerStream serverStream, BrokerServer server, RemoteAddressBroker client, Task serving)
        {
            _serverStream = serverStream;
            Server = server;
            Client = client;
            Serving = serving;
        }

        public BrokerServer Server { get; }

        public RemoteAddressBroker Client { get; }

        public Task Serving { get; }

        public static async Task<Session> StartAsync(IAddressBroker broker)
        {
            var name = "fna-t-" + Guid.NewGuid().ToString("N")[..12];
            var serverStream = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var clientStream = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Task.WhenAll(serverStream.WaitForConnectionAsync(), clientStream.ConnectAsync(5000));
            var server = new BrokerServer(broker);
            var serving = server.RunAsync(serverStream);
            return new Session(serverStream, server, new RemoteAddressBroker(clientStream), serving);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Serving.WaitAsync(TimeSpan.FromSeconds(5));
            await _serverStream.DisposeAsync();
        }
    }

    private static AddressBroker Broker(FakeNetwork network, MemoryOwnedStore? store = null) =>
        new(network, network, store ?? new MemoryOwnedStore(), options: new AddressBrokerOptions { PollInterval = TimeSpan.FromMilliseconds(5) });

    [Fact]
    public async Task Carries_add_query_and_remove()
    {
        var network = FakeNetwork.WithDhcpLan();
        await using var session = await Session.StartAsync(Broker(network));

        Assert.True((await session.Client.PrepareAsync(Ct)).IsSuccess);
        var results = await Task.WhenAll(
            session.Client.AddAsync(EthId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(2), Ct),
            session.Client.AddAsync(EthId, A("192.168.100.249"), 24, TimeSpan.FromSeconds(2), Ct),
            session.Client.AddAsync(EthId, A("192.168.1.50"), 24, TimeSpan.FromSeconds(2), Ct));
        Assert.Equal([BrokerStatus.Success, BrokerStatus.Success, BrokerStatus.AlreadyExists], results.Select(r => r.Status));
        Assert.Equal(2, (await session.Client.GetOwnedAsync(Ct)).Count);
        Assert.Equal(BrokerStatus.NotOwned, (await session.Client.RemoveAsync(EthId, A("192.168.1.50"), Ct)).Status);
        Assert.True((await session.Client.RemoveAllAsync(Ct)).IsSuccess);
        Assert.Single(network.Eth.Addresses);
    }

    [Fact]
    public async Task Cancellation_reaches_the_server_which_rolls_back()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.DadNeverCompletes = true;
        var store = new MemoryOwnedStore();
        await using var session = await Session.StartAsync(Broker(network, store));

        using var cancel = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Client.AddAsync(EthId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(20), cancel.Token));

        Assert.Single(network.Eth.Addresses);
        Assert.Empty(store.Load());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shutdown_cleans_up_only_when_asked(bool cleanup)
    {
        var network = FakeNetwork.WithDhcpLan();
        await using var session = await Session.StartAsync(Broker(network));
        await session.Client.AddAsync(EthId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(2), Ct);

        Assert.True((await session.Client.ShutdownAsync(cleanup, Ct)).IsSuccess);
        await session.Serving.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(cleanup ? 1 : 2, network.Eth.Addresses.Count);
        Assert.Equal(cleanup, session.Server.CleanupOnExit);
    }

    [Fact]
    public async Task A_lost_connection_is_reported_not_thrown()
    {
        var network = FakeNetwork.WithDhcpLan();
        var session = await Session.StartAsync(Broker(network));
        await session.Client.ShutdownAsync(false, Ct);
        await session.Serving;

        await session.DisposeAsync();
        var result = await session.Client.AddAsync(EthId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(1), Ct);
        Assert.Equal(BrokerStatus.Failed, result.Status);
    }
}
