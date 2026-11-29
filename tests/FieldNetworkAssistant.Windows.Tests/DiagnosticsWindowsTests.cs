using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Core.Ssdp;

namespace FieldNetworkAssistant.Windows.Tests;

/// <summary>The diagnostic tools compared with what Windows itself reports.</summary>
public class DiagnosticsWindowsTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AdapterSnapshot DhcpAdapter(WindowsNetworkEnvironment environment)
    {
        var adapter = environment.Capture().Adapters.FirstOrDefault(a => AdapterPolicy.Default.CanConfigure(a) && a.IsLinkUp && a.DhcpEnabled && a.Gateways.Count > 0
            && a.Addresses.Any(x => x.Origin == AddressOrigin.Dhcp));
        Assert.SkipUnless(adapter is not null, "No connected interface with a DHCP lease.");
        output.WriteLine($"{adapter!.Name} index {adapter.Index} {string.Join(',', adapter.Addresses.Select(a => a.Address))}");
        return adapter;
    }

    [Fact]
    public void Lease_details_agree_with_the_Windows_configuration()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var adapter = DhcpAdapter(environment);
        var witness = PowerShell.Run(
            $"$c = Get-CimInstance Win32_NetworkAdapterConfiguration -Filter 'InterfaceIndex={adapter.Index}'; \"$($c.DHCPServer)|$(([DateTimeOffset]$c.DHCPLeaseObtained).ToUnixTimeSeconds())|$(([DateTimeOffset]$c.DHCPLeaseExpires).ToUnixTimeSeconds())\"").Split('|');
        output.WriteLine("Windows: " + string.Join('|', witness));
        var provider = new WindowsDhcpInfoProvider(new OutputLog(output));

        // The structure offsets of GetAdaptersInfo are checked on their own, without the registry filling gaps.
        var api = provider.ReadApi(adapter.Id);
        output.WriteLine($"GetAdaptersInfo: {api}");
        Assert.NotNull(api);
        Assert.Equal(witness[0], api.Server!.Value.ToString());
        Assert.InRange(api.Obtained!.Value.ToUnixTimeSeconds() - long.Parse(witness[1]), -5, 5);

        var full = provider.Read(adapter)!;
        output.WriteLine($"combined: {full}");

        // An unlimited lease ends "before" it starts in Windows' 32-bit time (the witness then shows nonsense too).
        if (long.Parse(witness[2]) <= long.Parse(witness[1]))
        {
            Assert.True(full.Unlimited);
            Assert.Null(full.Expires);
            Assert.Null(full.Renewal);
            return;
        }

        Assert.False(full.Unlimited);
        Assert.InRange(api.Expires!.Value.ToUnixTimeSeconds() - long.Parse(witness[2]), -5, 5);
        Assert.NotNull(full.Renewal);
        Assert.NotNull(full.Rebinding);
        Assert.True(full.Obtained <= full.Renewal && full.Renewal <= full.Expires);
    }

    [Fact]
    public void The_route_table_agrees_with_Get_NetRoute()
    {
        Require.Windows();
        var ours = new WindowsRouteTable().Read()
            .Select(r => $"{r.Destination}|{r.NextHop}|{r.InterfaceIndex}|{r.RouteMetric}|{r.InterfaceMetric}")
            .ToHashSet();
        var witness = PowerShell.Lines(
            "$m = @{}; Get-NetIPInterface -AddressFamily IPv4 | ForEach-Object { $m[$_.InterfaceIndex] = $_.InterfaceMetric }; Get-NetRoute -AddressFamily IPv4 | ForEach-Object { \"$($_.DestinationPrefix)|$($_.NextHop)|$($_.InterfaceIndex)|$($_.RouteMetric)|$($m[$_.InterfaceIndex])\" }");
        output.WriteLine(string.Join(Environment.NewLine, witness));
        Assert.NotEmpty(witness);
        Assert.All(witness, w => Assert.Contains(w, ours));
        Assert.Equal(witness.Count, ours.Count);
    }

    [Fact]
    public async Task Probes_with_a_hop_limit_report_who_answered()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var adapter = DhcpAdapter(environment);
        var own = adapter.Addresses.First(a => a.Origin == AddressOrigin.Dhcp).Address;
        var ping = new WindowsPingService();

        var self = await ping.ProbeAsync(own, own, 1, 2000, Ct);
        output.WriteLine($"own address: {self}");
        Assert.Equal(HopStatus.Destination, self.Status);
        Assert.Equal(own, self.Responder);

        // What routers answer depends on the network; the call itself must give a defined result.
        foreach (var ttl in new[] { 1, 2, 3 })
        {
            var reply = await ping.ProbeAsync(Ipv4Address.Parse("1.1.1.1"), own, ttl, 1500, Ct);
            output.WriteLine($"1.1.1.1 ttl {ttl}: {reply}");
            Assert.NotEqual(HopStatus.Error, reply.Status);
        }
    }

    [Fact]
    public async Task ONVIF_discovery_exchanges_multicast_through_the_real_stack()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var adapter = DhcpAdapter(environment);
        var own = adapter.Addresses.First(a => a.Origin == AddressOrigin.Dhcp).Address;
        var group = IPAddress.Parse(WsDiscovery.MulticastAddress);

        // Not port 3702, which a Windows service may use.
        const int Port = 37020;
        using var responder = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        responder.Bind(new IPEndPoint(IPAddress.Any, Port));
        responder.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, own.ToIPAddress()));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var received = 0;
        var answering = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    var request = await responder.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                    received++;
                    var probe = Encoding.UTF8.GetString(buffer, 0, request.ReceivedBytes);
                    var id = System.Text.RegularExpressions.Regex.Match(probe, "MessageID>([^<]+)<").Groups[1].Value;
                    var answer = $"""
                        <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery">
                        <s:Header><a:RelatesTo>{id}</a:RelatesTo></s:Header><s:Body><d:ProbeMatches><d:ProbeMatch><a:EndpointReference><a:Address>urn:uuid:it</a:Address></a:EndpointReference>
                        <d:Types>dn:NetworkVideoTransmitter</d:Types><d:XAddrs>http://{own}/onvif/device_service</d:XAddrs></d:ProbeMatch></d:ProbeMatches></s:Body></s:Envelope>
                        """;
                    await responder.SendToAsync(Encoding.UTF8.GetBytes(answer), SocketFlags.None, request.RemoteEndPoint, stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }, Ct);

        var summary = await new OnvifDiscovery(new OutputLog(output)).DiscoverAsync(
            new DiscoveryOptions { Source = own, Destination = new IPEndPoint(group, Port), Duration = TimeSpan.FromSeconds(3) }, cancellationToken: Ct);
        await stop.CancelAsync();
        await answering;
        output.WriteLine($"responder received {received}; discovery: {summary.Devices.Count} device(s), {summary.Datagrams} datagram(s)");

        Assert.True(received > 0, "The probe did not arrive through multicast.");
        var device = Assert.Single(summary.Devices);
        Assert.Equal($"http://{own}/onvif/device_service", device.ServiceUrl);
    }

    [Fact]
    public async Task SSDP_discovery_exchanges_multicast_through_the_real_stack()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var adapter = DhcpAdapter(environment);
        var own = adapter.Addresses.First(a => a.Origin == AddressOrigin.Dhcp).Address;
        var group = IPAddress.Parse(SsdpOptions.MulticastAddress);

        // Not port 1900, which the Windows SSDP service may use.
        const int Port = 37021;
        using var responder = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        responder.Bind(new IPEndPoint(IPAddress.Any, Port));
        responder.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, own.ToIPAddress()));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var received = 0;
        var answering = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    var request = await responder.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop.Token);
                    received++;
                    var answer = $"HTTP/1.1 200 OK\r\nLOCATION: http://{own}/desc.xml\r\nST: upnp:rootdevice\r\nUSN: uuid:it::upnp:rootdevice\r\n\r\n";
                    await responder.SendToAsync(Encoding.UTF8.GetBytes(answer), SocketFlags.None, request.RemoteEndPoint, stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }, Ct);

        var summary = await new SsdpDiscovery(new OutputLog(output)).SearchAsync(
            new SsdpOptions { Source = own, Destination = new IPEndPoint(group, Port), Duration = TimeSpan.FromSeconds(3) }, cancellationToken: Ct);
        await stop.CancelAsync();
        await answering;
        output.WriteLine($"responder received {received}; discovery: {summary.Devices.Count} entr(ies), {summary.Datagrams} datagram(s)");

        Assert.True(received > 0, "The search did not arrive through multicast.");
        var device = Assert.Single(summary.Devices);
        Assert.Equal($"http://{own}/desc.xml", device.DescriptionUrl);
    }

    /// <summary>Against the SNMP agent that Windows Server offers as a feature; it speaks version 2c.</summary>
    [Fact]
    public async Task SNMP_reads_the_Windows_SNMP_service()
    {
        Require.Windows();
        var community = Environment.GetEnvironmentVariable("FNA_IT_SNMP_COMMUNITY");
        Assert.SkipWhen(string.IsNullOrEmpty(community), "FNA_IT_SNMP_COMMUNITY is not set; this environment is not available.");
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var adapter = DhcpAdapter(environment);
        var own = adapter.Addresses.First(a => a.Origin == AddressOrigin.Dhcp).Address;
        var witness = PowerShell.Run("$env:COMPUTERNAME").Trim();
        var options = new SnmpRequestOptions { Target = own, Source = own, Timeout = TimeSpan.FromSeconds(3) };
        var client = new SnmpClient(new OutputLog(output));

        var result = await client.ReadSystemAsync(options, new SnmpCredential { Community = community! }, Ct);
        output.WriteLine($"{result.Failure} {result.Detail}: {result.System}");
        var refused = await client.ReadSystemAsync(options with { Timeout = TimeSpan.FromSeconds(1) }, new SnmpCredential { Community = community + "-wrong" }, Ct);

        Assert.Equal(SnmpFailure.None, result.Failure);
        Assert.Contains("Windows", result.System!.Description);
        Assert.StartsWith(witness, result.System.Name, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.System.UpTime > TimeSpan.Zero);
        Assert.True(result.System.Interfaces > 0);
        Assert.NotNull(result.System.ObjectId);
        Assert.Equal(SnmpFailure.NoAnswer, refused.Failure);
    }

    [Fact]
    public void Passwords_go_to_the_Windows_Credential_Manager()
    {
        Require.Windows();
        var store = new WindowsCredentialStore(new OutputLog(output));
        var key = "it:" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Null(store.Read(key));
            Assert.True(store.Save(key, new DeviceCredential("оператор", "S3cret пароль !")));
            var read = store.Read(key)!;
            Assert.Equal(("оператор", "S3cret пароль !"), (read.UserName, read.Password));
            Assert.Contains(WindowsCredentialStore.TargetName(key), PowerShell.Run("cmdkey /list | Out-String"));
            store.Delete(key);
            Assert.Null(store.Read(key));
            store.Delete(key);
        }
        finally
        {
            store.Delete(key);
        }
    }

    [Fact]
    public async Task Renewing_the_lease_keeps_DHCP_and_the_added_address()
    {
        Require.NetworkChanges();
        var log = new OutputLog(output);
        using var environment = new WindowsNetworkEnvironment(log);
        var adapter = DhcpAdapter(environment);
        using var store = new TestStore();
        var broker = new AddressBroker(environment, new WindowsUnicastAddressApi(), store, log, new AddressBrokerOptions { Dhcp = new WindowsDhcpRenewer() });
        var added = Ipv4Address.Parse("172.31.250.249");
        var before = WitnessState.Read(adapter);
        try
        {
            Assert.True((await broker.AddAsync(adapter.Id, added, 24, TimeSpan.FromSeconds(10), Ct)).IsSuccess);

            var renewed = await broker.RenewDhcpAsync(adapter.Id, Ct);
            output.WriteLine($"renew: {renewed}");
            Assert.True(renewed.IsSuccess, renewed.Message);
            await Task.Delay(3000, Ct);

            Assert.Equal(before, WitnessState.Read(adapter, added));
            Assert.NotNull(new WindowsUnicastAddressApi().Get(adapter.Luid, added));
            Assert.True((await broker.RemoveAsync(adapter.Id, added, Ct)).IsSuccess);
        }
        finally
        {
            new WindowsUnicastAddressApi().Delete(adapter.Luid, added);
        }
    }
}
