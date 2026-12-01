using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Tests;

public class PortTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Ipv4Address Loopback = Ipv4Address.Parse("127.0.0.1");

    [Fact]
    public void A_port_list_holds_TCP_and_UDP_ports()
    {
        Assert.True(PortSpec.TryParse("80, 22/tcp, 161/udp, 5000-5002/UDP, 161/udp", out var tcp, out var udp, out var error), error);
        Assert.Equal([22, 80], tcp);
        Assert.Equal([161, 5000, 5001, 5002], udp);

        // Where only TCP matters, UDP entries are read and left out.
        Assert.True(PortSpec.TryParse("80, 161/udp", out var only, out _));
        Assert.Equal([80], only);
        Assert.False(PortSpec.TryParse("80/sctp", out _, out _));
        Assert.False(PortSpec.TryParse("/udp", out _, out _));
        Assert.False(PortSpec.TryParse("70000/udp", out _, out _));
        Assert.False(PortSpec.TryParse("1-3000, 1-3000/udp", out _, out _));
    }

    [Fact]
    public void The_catalog_names_ports_of_both_protocols_and_fills_the_built_in_profiles()
    {
        Assert.Equal("MikroTik Winbox", PortCatalog.UsualService(8291));
        Assert.Equal("SNMP", PortCatalog.UsualService(161, PortProtocol.Udp));
        Assert.Null(PortCatalog.UsualService(161));
        Assert.Contains(37777, PortCatalog.Ports(PortProtocol.Tcp));
        Assert.Contains(37810, PortCatalog.Ports(PortProtocol.Udp));
        Assert.All(PortCatalog.All, p => Assert.InRange(p.Port, 1, 65535));

        var profiles = PortProfile.CreateDefaults();
        var known = profiles.Single(p => p.Id == PortProfile.KnownId);
        Assert.True(PortSpec.TryParse(known.Ports, out var tcp, out var udp, out var error), error);
        Assert.Equal(PortCatalog.Ports(PortProtocol.Tcp), tcp);
        Assert.Equal(PortCatalog.Ports(PortProtocol.Udp), udp);
        Assert.All(profiles, p => Assert.True(PortSpec.TryParse(p.Ports, out _, out _), p.Name));
    }

    [Fact]
    public void A_built_in_profile_of_an_earlier_version_is_brought_up_to_date_unless_it_was_edited()
    {
        var old = new PortProfile { Id = PortProfile.VideoId, Name = "Video Surveillance", Ports = "80, 443, 554, 3702, 8000, 8080, 37777" };
        var edited = old with { Ports = "554" };

        Assert.Contains("37810/udp", old.Updated().Ports);
        Assert.Equal("554", edited.Updated().Ports);
    }

    [Fact]
    public async Task A_UDP_port_is_open_when_it_answers()
    {
        using var service = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)service.Client.LocalEndPoint!).Port;
        var serving = Task.Run(async () =>
        {
            var question = await service.ReceiveAsync(Ct);
            await service.SendAsync("here"u8.ToArray(), question.RemoteEndPoint, Ct);
        }, Ct);

        var result = await new UdpPortProbe().ProbeAsync(Loopback, port, null, 2000, Ct);
        await serving;

        Assert.Equal(PortStatus.Open, result.Status);
    }

    [Fact]
    public async Task Silence_and_refusal_are_not_reported_as_open()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var quiet = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        int closed;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            closed = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        var nothing = await new UdpPortProbe().ProbeAsync(Loopback, quiet, null, 400, Ct);
        var refused = await new UdpPortProbe().ProbeAsync(Loopback, closed, null, 400, Ct);

        Assert.Equal(PortStatus.TimedOut, nothing.Status);

        // The question is asked a second time.
        Assert.True(silent.Available > 0);
        Assert.Equal(PortStatus.Closed, refused.Status);
    }

    [Fact]
    public async Task An_SNMP_agent_answers_its_port_with_an_engine()
    {
        await using var agent = new FakeSnmpAgent();

        // The agent of the tests listens on another port, so the question is sent to it as it would go to 161.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        await socket.ConnectAsync(IPAddress.Loopback, agent.Port, Ct);
        await socket.SendAsync(UdpPortProbe.Question(161, Loopback), SocketFlags.None, Ct);
        var buffer = new byte[2048];
        var count = await socket.ReceiveAsync(buffer, SocketFlags.None, Ct);

        Assert.True(Core.Snmp.SnmpV3Message.Parse(buffer[..count]).EngineId.Length >= 5);
    }

    [Theory]
    [InlineData(53)]
    [InlineData(69)]
    [InlineData(123)]
    [InlineData(137)]
    [InlineData(1900)]
    [InlineData(3702)]
    [InlineData(5060)]
    [InlineData(10001)]
    [InlineData(47808)]
    public void Known_services_are_asked_their_own_question(int port) => Assert.NotEmpty(UdpPortProbe.Question(port, Loopback));

    [Fact]
    public void No_question_carries_a_credential()
    {
        foreach (var port in PortCatalog.Ports(PortProtocol.Udp))
        {
            var text = Encoding.Latin1.GetString(UdpPortProbe.Question(port, Loopback));
            Assert.DoesNotContain("public", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Authorization", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class AnsweringUdp(params int[] open) : IUdpPortProbe
    {
        public Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PortResult(port, open.Contains(port) ? PortStatus.Open : PortStatus.TimedOut, 1) { EngineId = port == 161 && open.Contains(161) ? "8000000001" : null });
    }

    [Fact]
    public async Task A_scan_lists_UDP_ports_apart_from_TCP_ports_and_finds_SNMP()
    {
        var network = FakeNetwork.WithDhcpLan();
        var ping = new FakePing();
        var target = Ipv4Address.Parse("192.168.1.20");
        ping.Responders[target] = 2;
        var tcp = new FakeTcp();
        tcp.Open.Add((target, 80));
        var scanner = new SubnetScanner(ping, network, tcp, new FakeNames(), udp: new AnsweringUdp(161, 3702));
        Assert.True(SubnetScanner.TryCreateRequest(network.Capture(), FakeNetwork.EthId, Ipv4Subnet.Parse("192.168.1.0/24"), out var request, out _));
        HostResult? seen = null;

        await scanner.ScanAsync(request! with { Targets = [target], Ports = [80], UdpPorts = [123, 3702] }, r => seen = r, cancellationToken: Ct);

        Assert.Equal([80], seen!.OpenPorts.Select(p => p.Port));
        Assert.Equal([161, 3702], seen.OpenUdpPorts.Select(p => p.Port));

        // A chosen port without an answer is listed with that outcome.
        Assert.Equal(PortStatus.TimedOut, seen.UdpPorts.Single(p => p.Port == 123).Status);
        Assert.Equal("8000000001", seen.Snmp!.Id);
    }
}
