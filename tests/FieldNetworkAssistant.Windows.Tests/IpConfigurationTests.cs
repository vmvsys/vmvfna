using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Windows.Tests;

public class IpConfigurationTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AdapterSnapshot Adapter(bool dhcp) => new() { Id = "{x}", Index = 7, Name = "Ethernet \"1\" & calc", Description = "d", DhcpEnabled = dhcp };

    private static string[] Lines(Ipv4Configuration configuration, bool dhcpNow) =>
        WindowsIpConfigurator.Commands(Adapter(dhcpNow), configuration).Select(c => string.Join(' ', c)).ToArray();

    /// <summary>Pure: the commands name the interface by number only.</summary>
    [Fact]
    public void Netsh_commands_are_built_from_numbers_and_addresses()
    {
        var wanted = new Ipv4Configuration
        {
            Address = Ipv4Address.Parse("192.168.5.10"),
            PrefixLength = 23,
            Gateway = Ipv4Address.Parse("192.168.4.1"),
            DnsServers = [Ipv4Address.Parse("192.168.4.1"), Ipv4Address.Parse("1.1.1.1")],
        };

        Assert.Equal(
            [
                "interface ipv4 set address name=7 source=static address=192.168.5.10 mask=255.255.254.0 gateway=192.168.4.1",
                "interface ipv4 set dnsservers name=7 source=static address=192.168.4.1 validate=no",
                "interface ipv4 add dnsservers name=7 address=1.1.1.1 index=2 validate=no",
            ],
            Lines(wanted, dhcpNow: true));
        Assert.Equal(
            [
                "interface ipv4 set address name=7 source=static address=192.168.5.10 mask=255.255.254.0 gateway=none",
                "interface ipv4 set dnsservers name=7 source=static address=none validate=no",
            ],
            Lines(wanted with { Gateway = null, DnsServers = [] }, dhcpNow: false));
        Assert.Equal(
            ["interface ipv4 set address name=7 source=dhcp", "interface ipv4 set dnsservers name=7 source=dhcp"],
            Lines(Ipv4Configuration.Automatic, dhcpNow: false));
        Assert.Equal(["interface ipv4 set dnsservers name=7 source=dhcp"], Lines(Ipv4Configuration.Automatic, dhcpNow: true));
    }

    /// <summary>On the isolated adapter only: static settings and back, compared with what Windows reports.</summary>
    [Fact]
    public async Task Switches_an_adapter_to_static_settings_and_back_to_DHCP()
    {
        Require.NetworkChanges();
        var name = Environment.GetEnvironmentVariable("FNA_IT_ISOLATED_ADAPTER");
        Assert.SkipWhen(string.IsNullOrEmpty(name), "FNA_IT_ISOLATED_ADAPTER is not set; this environment is not available.");
        var log = new OutputLog(output);
        using var environment = new WindowsNetworkEnvironment(log);
        var adapter = environment.Capture().Adapters.Single(a => a.Name == name);
        Assert.True(adapter.DhcpEnabled, "The isolated adapter is expected to use DHCP.");
        using var store = new TestStore();
        var broker = new AddressBroker(environment, new WindowsUnicastAddressApi(), store, log, new AddressBrokerOptions
        {
            Policy = new Core.Net.AdapterPolicy(AllowVirtual: true),
            Configurator = new WindowsIpConfigurator(log),
            ApplyTimeout = TimeSpan.FromSeconds(30),
        });
        var wanted = new Ipv4Configuration
        {
            Address = Ipv4Address.Parse("172.31.249.10"),
            PrefixLength = 24,
            Gateway = Ipv4Address.Parse("172.31.249.1"),
            DnsServers = [Ipv4Address.Parse("172.31.249.1"), Ipv4Address.Parse("172.31.249.2")],
        };
        string Witness() => PowerShell.Run(
            $"$i = {adapter.Index}; \"$((Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4).Dhcp)|$(((Get-NetIPAddress -InterfaceIndex $i -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object PrefixOrigin -eq 'Manual') | ForEach-Object {{ \"$($_.IPAddress)/$($_.PrefixLength)\" }}) -join ',')|$(((Get-DnsClientServerAddress -InterfaceIndex $i -AddressFamily IPv4).ServerAddresses) -join ',')|$(((Get-NetRoute -InterfaceIndex $i -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue).NextHop) -join ',')\"").Trim();
        try
        {
            var applied = await broker.SetIpv4Async(adapter.Id, wanted, Ct);
            output.WriteLine($"static: {applied}; Windows: {Witness()}");
            Assert.True(applied.IsSuccess, applied.Message);
            Assert.Equal("Disabled|172.31.249.10/24|172.31.249.1,172.31.249.2|172.31.249.1", Witness());

            // Once more, now from static to different static settings without a gateway or DNS.
            var changed = await broker.SetIpv4Async(adapter.Id, wanted with { Address = Ipv4Address.Parse("172.31.249.20"), Gateway = null, DnsServers = [] }, Ct);
            output.WriteLine($"changed: {changed}; Windows: {Witness()}");
            Assert.True(changed.IsSuccess, changed.Message);
            Assert.Equal("Disabled|172.31.249.20/24||", Witness());
        }
        finally
        {
            var back = await broker.SetIpv4Async(adapter.Id, Ipv4Configuration.Automatic, CancellationToken.None);
            output.WriteLine($"dhcp: {back}; Windows: {Witness()}");
            Assert.True(back.IsSuccess, back.Message);
        }

        var after = Witness().Split('|');
        Assert.Equal("Enabled", after[0]);
        Assert.Equal(string.Empty, after[1]);
        Assert.Equal(string.Empty, after[3]);
    }
}
