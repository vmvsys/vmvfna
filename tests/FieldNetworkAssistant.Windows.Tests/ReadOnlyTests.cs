using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Windows.Tests;

public class LayoutTests
{
    [Fact]
    public void Native_structures_have_the_documented_sizes()
    {
        Assert.Equal(80, Unsafe.SizeOf<Native.UnicastRow>());
        Assert.Equal(88, Unsafe.SizeOf<Native.NeighborRow>());
        Assert.Equal(104, Unsafe.SizeOf<Native.ForwardRow>());
        Assert.Equal(1352, Unsafe.SizeOf<Native.InterfaceRow>());
        Assert.Equal(168, Unsafe.SizeOf<Native.IpInterfaceRow>());
    }

    [Fact]
    public void Addresses_are_converted_to_network_byte_order()
    {
        var native = Native.ToNative(Ipv4Address.Parse("192.168.1.2"));
        Assert.Equal(new byte[] { 192, 168, 1, 2 }, BitConverter.GetBytes(native));
        Assert.Equal("192.168.1.2", Native.FromNative(native).ToString());
    }
}

public class ReadOnlyTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (WindowsNetworkEnvironment Environment, AdapterSnapshot Primary) Primary()
    {
        var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var snapshot = environment.Capture();
        foreach (var a in snapshot.Adapters)
        {
            output.WriteLine($"{a.Index} {a.Name} | {a.Description} | {a.Kind} physical={a.IsPhysical} up={a.IsLinkUp} dhcp={a.DhcpEnabled} dad={a.DadTransmits}");
        }

        var primary = snapshot.Adapters.First(a => AdapterPolicy.Default.CanConfigure(a) && a.IsLinkUp && a.Gateways.Count > 0);
        return (environment, primary);
    }

    [Fact]
    public void Adapters_agree_with_Get_NetAdapter()
    {
        Require.Windows();
        var (environment, _) = Primary();
        using (environment)
        {
            var snapshot = environment.Capture();
            var lines = PowerShell.Lines("Get-NetAdapter | ForEach-Object { \"$($_.ifIndex)|$($_.Name)|$($_.HardwareInterface)|$($_.MacAddress)|$($_.Status)\" }");
            Assert.NotEmpty(lines);
            foreach (var line in lines)
            {
                var parts = line.Split('|');
                var ours = snapshot.Adapters.FirstOrDefault(a => a.Index == int.Parse(parts[0]));
                if (ours is null)
                {
                    // Adapters without IPv4 are not listed.
                    continue;
                }

                Assert.Equal(parts[1], ours.Name);
                Assert.Equal(bool.Parse(parts[2]), ours.IsPhysical);
                Assert.Equal(parts[4] == "Up", ours.IsLinkUp);
                if (MacAddress.TryParse(parts[3], out var mac))
                {
                    Assert.Equal(mac, ours.Mac);
                }
            }
        }
    }

    [Fact]
    public void DHCP_configuration_agrees_with_Windows()
    {
        Require.Windows();
        var (environment, primary) = Primary();
        using (environment)
        {
            var witness = WitnessState.Read(primary);
            output.WriteLine(witness.ToString());

            Assert.Equal(witness.Dhcp == "Enabled", primary.DhcpEnabled);
            var addresses = string.Join("; ", primary.Addresses
                .OrderBy(a => a.Address.ToString(), StringComparer.Ordinal)
                .Select(a => $"{a.Address}/{a.PrefixLength} {a.Origin}"));
            output.WriteLine(addresses);
            Assert.Equal(
                witness.Addresses.Replace("WellKnown", "LinkLocal", StringComparison.Ordinal),
                addresses);
            Assert.Equal(witness.Gateways, string.Join(',', primary.Gateways.OrderBy(g => g.ToString(), StringComparer.Ordinal)));
            Assert.Equal(witness.Dns, string.Join(',', primary.DnsServers));
        }
    }

    [Fact]
    public void Routes_are_read()
    {
        Require.Windows();
        var (environment, primary) = Primary();
        using (environment)
        {
            var routes = environment.Capture().Routes;
            Assert.Contains(routes, r => r.Destination.PrefixLength == 0 && r.InterfaceIndex == primary.Index && r.NextHop == primary.Gateways[0]);
            var own = primary.Addresses.First(a => !a.IsLinkLocal);
            Assert.Contains(routes, r => r.Destination == own.Subnet && r.InterfaceIndex == primary.Index && r.NextHop == Ipv4Address.Any);
        }
    }

    [Fact]
    public async Task ICMP_succeeds_for_local_addresses_and_times_out_for_unused_ones()
    {
        Require.Windows();
        var (environment, primary) = Primary();
        using (environment)
        {
            var ping = new WindowsPingService();
            var own = primary.Addresses.First(a => !a.IsLinkLocal).Address;

            Assert.True((await ping.PingAsync(Ipv4Address.Parse("127.0.0.1"), null, 1000, Ct)).Success);
            Assert.True((await ping.PingAsync(own, own, 1000, Ct)).Success);

            // TEST-NET-1 is never reachable.
            var clock = Stopwatch.StartNew();
            var silent = await ping.PingAsync(Ipv4Address.Parse("192.0.2.123"), own, 700, Ct);
            output.WriteLine($"{silent} after {clock.ElapsedMilliseconds} ms");
            Assert.False(silent.Success);
            Assert.NotNull(silent.Error);
        }
    }

    [Fact]
    public async Task Many_concurrent_pings_complete()
    {
        Require.Windows();
        var ping = new WindowsPingService();
        var clock = Stopwatch.StartNew();
        var replies = await Task.WhenAll(Enumerable.Range(1, 500).Select(i =>
            ping.PingAsync(Ipv4Address.Parse(i % 2 == 0 ? "127.0.0.1" : "192.0.2.50"), null, 500, Ct)));
        output.WriteLine($"{clock.ElapsedMilliseconds} ms");
        Assert.Equal(250, replies.Count(r => r.Success));
        Assert.InRange(clock.ElapsedMilliseconds, 0, 10_000);
    }

    [Fact]
    public async Task ARP_resolves_the_gateway_and_refuses_off_link_addresses()
    {
        Require.Windows();
        var (environment, primary) = Primary();
        using (environment)
        {
            using var arp = new WindowsArpService(new OutputLog(output), workers: 8);
            var own = primary.Addresses.First(a => !a.IsLinkLocal).Address;
            var gateway = primary.Gateways[0];

            var mac = await arp.ResolveAsync(gateway, own, Ct);
            var entry = arp.GetNeighbor(primary.Index, gateway);
            output.WriteLine($"gateway {gateway}: SendARP={mac}, neighbor={entry}");

            Assert.NotNull(mac);
            Assert.NotNull(entry);
            Assert.Equal(mac, entry.Mac);
            Assert.True(entry.IndicatesPresence);
            Assert.Contains(arp.GetNeighbors(primary.Index), n => n.Address == gateway && n.Mac == mac);
            var witness = PowerShell.Run($"(Get-NetNeighbor -InterfaceIndex {primary.Index} -IPAddress '{gateway}').LinkLayerAddress");
            Assert.Equal(MacAddress.Parse(witness), mac);

            var clock = Stopwatch.StartNew();
            Assert.Null(await arp.ResolveAsync(Ipv4Address.Parse("192.0.2.123"), own, Ct));
            output.WriteLine($"off-link lookup returned after {clock.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public async Task TCP_refusal_is_reported_as_closed_within_the_default_timeout()
    {
        Require.Windows();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var probe = new TcpPortProbe();
        var open = await probe.ProbeAsync(Ipv4Address.Parse("127.0.0.1"), port, null, 1500, false, Ct);
        listener.Stop();
        var closed = await probe.ProbeAsync(Ipv4Address.Parse("127.0.0.1"), port, null, 1500, false, Ct);

        output.WriteLine($"open {open}; closed {closed}");
        Assert.Equal(PortStatus.Open, open.Status);
        Assert.Equal(PortStatus.Closed, closed.Status);
    }
}
