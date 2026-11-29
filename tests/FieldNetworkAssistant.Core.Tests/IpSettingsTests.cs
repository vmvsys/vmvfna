using System.IO.Pipes;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Net;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class IpSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Ipv4Configuration Static(string address = "192.168.5.10", int prefix = 24, string? gateway = "192.168.5.1", params string[] dns) => new()
    {
        Address = A(address),
        PrefixLength = prefix,
        Gateway = gateway is null ? null : A(gateway),
        DnsServers = dns.Select(A).ToList(),
    };

    private static (FakeNetwork Network, FakeConfigurator Configurator, AddressBroker Broker) Setup()
    {
        var network = FakeNetwork.WithDhcpLan();
        var configurator = new FakeConfigurator(network);
        var broker = new AddressBroker(network, network, new MemoryOwnedStore(), options: new AddressBrokerOptions
        {
            Configurator = configurator,
            PollInterval = TimeSpan.FromMilliseconds(5),
            ApplyTimeout = TimeSpan.FromMilliseconds(300),
        });
        return (network, configurator, broker);
    }

    [Theory]
    [InlineData("192.168.5.10", 24, "192.168.5.1", true)]
    [InlineData("192.168.5.10", 24, null, true)]
    [InlineData("10.0.0.2", 8, "10.255.0.1", true)]
    [InlineData("192.168.5.0", 24, null, false)]
    [InlineData("192.168.5.255", 24, null, false)]
    [InlineData("224.0.0.1", 24, null, false)]
    [InlineData("127.0.0.5", 24, null, false)]
    [InlineData("192.168.5.10", 31, null, false)]
    [InlineData("192.168.5.10", 4, null, false)]
    [InlineData("192.168.5.10", 24, "192.168.6.1", false)]
    [InlineData("192.168.5.10", 24, "192.168.5.10", false)]
    public void Settings_are_checked(string address, int prefix, string? gateway, bool valid) =>
        Assert.Equal(valid, Static(address, prefix, gateway).Validate() is null);

    [Fact]
    public void DNS_servers_are_checked_and_DHCP_needs_nothing()
    {
        Assert.Null(Static(dns: ["192.168.5.1", "8.8.8.8", "127.0.0.1"]).Validate());
        Assert.NotNull(Static(dns: ["1.1.1.1", "2.2.2.2", "3.3.3.3", "4.4.4.4"]).Validate());
        Assert.NotNull(Static(dns: ["0.0.0.0"]).Validate());
        Assert.NotNull(Static(dns: ["224.0.0.251"]).Validate());
        Assert.Null(Ipv4Configuration.Automatic.Validate());
    }

    [Fact]
    public async Task Switching_to_static_removes_own_addresses_first_and_confirms_the_result()
    {
        var (network, configurator, broker) = Setup();
        Assert.True((await broker.AddAsync(FakeNetwork.EthId, A("10.9.0.249"), 24, TimeSpan.FromSeconds(1), Ct)).IsSuccess);

        var result = await broker.SetIpv4Async(FakeNetwork.EthId, Static(dns: ["192.168.5.1"]), Ct);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(A("10.9.0.249"), Assert.Single(network.Deleted));
        Assert.Empty(await broker.GetOwnedAsync(Ct));
        Assert.False(network.Eth.DhcpEnabled);
        Assert.Single(configurator.Applied);

        var back = await broker.SetIpv4Async(FakeNetwork.EthId, Ipv4Configuration.Automatic, Ct);
        Assert.True(back.IsSuccess, back.Message);
        Assert.True(network.Eth.DhcpEnabled);
    }

    [Fact]
    public async Task Forbidden_adapters_bad_values_and_taken_addresses_change_nothing()
    {
        var (network, configurator, broker) = Setup();
        network.Put(FakeNetwork.Vpn(FakeNetwork.Address("10.8.0.2/24", AddressOrigin.Manual)));
        network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.5.10/24")));

        Assert.Equal(BrokerStatus.Rejected, (await broker.SetIpv4Async(FakeNetwork.VpnId, Static("10.1.0.2", 24, null), Ct)).Status);
        Assert.Equal(BrokerStatus.AdapterUnavailable, (await broker.SetIpv4Async("{missing}", Static(), Ct)).Status);
        Assert.Equal(BrokerStatus.Rejected, (await broker.SetIpv4Async(FakeNetwork.EthId, Static(gateway: "10.0.0.1"), Ct)).Status);
        Assert.Equal(BrokerStatus.AlreadyExists, (await broker.SetIpv4Async(FakeNetwork.EthId, Static(), Ct)).Status);
        Assert.Empty(configurator.Applied);

        var without = new AddressBroker(network, network, new MemoryOwnedStore());
        Assert.Equal(BrokerStatus.Rejected, (await without.SetIpv4Async(FakeNetwork.EthId, Ipv4Configuration.Automatic, Ct)).Status);
    }

    [Fact]
    public async Task A_refusal_by_Windows_a_duplicate_and_an_unchanged_state_are_reported()
    {
        var (_, configurator, broker) = Setup();
        configurator.Result = (1, "The parameter is incorrect.");
        var refused = await broker.SetIpv4Async(FakeNetwork.EthId, Static(), Ct);
        Assert.Equal(BrokerStatus.Failed, refused.Status);
        Assert.Contains("The parameter is incorrect.", refused.Message);

        configurator.Result = (Win32Error.AccessDenied, string.Empty);
        Assert.Equal(BrokerStatus.AccessDenied, (await broker.SetIpv4Async(FakeNetwork.EthId, Static(), Ct)).Status);

        configurator.Result = default;
        configurator.NewAddressState = DadState.Duplicate;
        Assert.Equal(BrokerStatus.Conflict, (await broker.SetIpv4Async(FakeNetwork.EthId, Static(), Ct)).Status);

        configurator.NewAddressState = DadState.Tentative;
        Assert.Equal(BrokerStatus.Failed, (await broker.SetIpv4Async(FakeNetwork.EthId, Static("192.168.5.20"), Ct)).Status);
    }

    [Fact]
    public async Task The_settings_travel_to_the_helper_as_addresses()
    {
        var (network, configurator, broker) = Setup();
        var name = "fna-t-" + Guid.NewGuid().ToString("N")[..12];
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(Ct), client.ConnectAsync(5000, Ct));
        var serving = new BrokerServer(broker).RunAsync(server, Ct);
        await using (var remote = new RemoteAddressBroker(client))
        {
            var result = await remote.SetIpv4Async(FakeNetwork.EthId, Static(dns: ["192.168.5.1", "1.1.1.1"]), Ct);

            Assert.True(result.IsSuccess, result.Message);
            var applied = Assert.Single(configurator.Applied).Configuration;
            Assert.Equal((A("192.168.5.10"), 24, (Ipv4Address?)A("192.168.5.1")), (applied.Address, applied.PrefixLength, applied.Gateway));
            Assert.Equal([A("192.168.5.1"), A("1.1.1.1")], applied.DnsServers);
            Assert.True((await remote.SetIpv4Async(FakeNetwork.EthId, Ipv4Configuration.Automatic, Ct)).IsSuccess);
            Assert.True(network.Eth.DhcpEnabled);
            await remote.ShutdownAsync(cleanup: false, Ct);
        }

        await serving;
    }
}
