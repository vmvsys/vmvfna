using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Net;
using static FieldNetworkAssistant.Core.Tests.PacketFixtures;

namespace FieldNetworkAssistant.Core.Tests;

public class CaptureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Field(DecodedPacket packet, string layer, string name) =>
        packet.Layers.Single(l => l.Name == layer).Fields.Single(f => f.Name == name).Value;

    [Fact]
    public void Address_resolution_and_ping_are_decoded()
    {
        var question = Decode(Arp(1, "10.0.0.5", "10.0.0.20"));
        Assert.Equal(("ARP", "Who has 10.0.0.20? Tell 10.0.0.5", "10.0.0.5", "FF:FF:FF:FF:FF:FF"),
            (question.Protocol, question.Info, question.SourceIp, question.Destination));
        Assert.StartsWith("Announcement", Decode(Arp(1, "10.0.0.5", "10.0.0.5")).Info);

        var ping = Decode(Icmp("10.0.0.5", "10.0.0.1", 8));
        Assert.Equal(("ICMP", "Echo request id=5 seq=9", "10.0.0.5", "10.0.0.1"), (ping.Protocol, ping.Info, ping.Source, ping.Destination));
        Assert.Equal("64", Field(ping, "IPv4", "TTL"));
    }

    [Fact]
    public void Ports_flags_and_VLAN_tags_are_decoded()
    {
        var syn = Decode(Tcp("10.0.0.5", 50000, "10.0.0.20", 80, 0x02, string.Empty));
        Assert.Equal(("TCP", 50000, 80), (syn.Protocol, syn.SourcePort!.Value, syn.DestinationPort!.Value));
        Assert.Contains("[SYN]", syn.Info);

        var tagged = Decode(Udp("10.0.0.5", 1000, "10.0.0.20", 2000, [1, 2, 3], vlan: 30));
        Assert.Equal([30], tagged.Vlans);
        Assert.Equal(["ethernet", "vlan", "ipv4", "udp"], tagged.Protocols);
    }

    [Fact]
    public void DHCP_and_DNS_answers_are_readable()
    {
        var offer = Decode(DhcpOffer());
        Assert.Equal(("DHCP", "Offer 10.0.0.50 for 00:11:22:33:44:55"), (offer.Protocol, offer.Info));
        Assert.Equal(("10.0.0.1, 10.0.0.2", "255.255.255.0", "10.0.0.1"),
            (Field(offer, "DHCP", "DNS servers"), Field(offer, "DHCP", "Subnet mask"), Field(offer, "DHCP", "DHCP server")));

        var dns = Decode(DnsResponse());
        Assert.Equal(("DNS", "Response A camera.lan, 10.0.0.20"), (dns.Protocol, dns.Info));
    }

    [Fact]
    public void Video_protocols_are_recognised_and_secrets_are_not_shown()
    {
        var describe = Decode(Tcp("10.0.0.5", 50000, "10.0.0.20", 554, 0x18,
            "DESCRIBE rtsp://admin:Secret1@10.0.0.20:554/stream1 RTSP/1.0\r\nCSeq: 2\r\nAuthorization: Basic YWRtaW46U2VjcmV0MQ==\r\n\r\n"));
        Assert.Equal("RTSP", describe.Protocol);
        Assert.StartsWith("DESCRIBE rtsp://", describe.Info);
        Assert.Equal("2", Field(describe, "RTSP", "CSeq"));
        var shown = describe.Info + string.Join(' ', describe.Layers.SelectMany(l => l.Fields).Select(f => f.Value));
        Assert.DoesNotContain("Secret1", shown);
        Assert.DoesNotContain("YWRtaW46", shown);

        var soap = Decode(Tcp("10.0.0.5", 50001, "10.0.0.20", 80, 0x18,
            "POST /onvif/device_service HTTP/1.1\r\nHost: 10.0.0.20\r\n\r\n<s:Envelope><s:Body><tds:GetDeviceInformation/></s:Body></s:Envelope>"));
        Assert.Equal("ONVIF", soap.Protocol);
        Assert.EndsWith("GetDeviceInformation", soap.Info);

        var probe = Decode(Udp("10.0.0.5", 50002, "239.255.255.250", 3702,
            "<Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</Action><Types>dn:NetworkVideoTransmitter</Types>"u8.ToArray()));
        Assert.Equal(("WS-Discovery", "ONVIF Probe"), (probe.Protocol, probe.Info));

        var ssdp = Decode(Udp("10.0.0.5", 50003, "239.255.255.250", 1900, "M-SEARCH * HTTP/1.1\r\nST: ssdp:all\r\n\r\n"u8.ToArray()));
        Assert.Equal(("SSDP", "M-SEARCH * HTTP/1.1"), (ssdp.Protocol, ssdp.Info));

        // An SNMP community string is a password.
        var snmp = Decode(Udp("10.0.0.5", 50004, "10.0.0.2", 161,
            new Snmp.SnmpCommunityMessage(1, "TopSecret"u8.ToArray(), Snmp.SnmpPdu.Get(1, ["1.3.6.1.2.1.1.1.0"])).Encode()));
        Assert.Equal("SNMP v2c get-request", snmp.Info);
        Assert.DoesNotContain("TopSecret", string.Join(' ', snmp.Layers.SelectMany(l => l.Fields).Select(f => f.Value)));
    }

    [Fact]
    public void LLDP_and_CDP_announcements_describe_the_switch_port()
    {
        var lldp = Decode(Lldp()).Neighbor!;
        Assert.Equal(("LLDP", "sw-lab", "Gi1/0/7", "Floor 2 cameras", "02:AA:00:00:00:01"),
            (lldp.Protocol, lldp.SystemName, lldp.PortId, lldp.PortDescription, lldp.ChassisId));
        Assert.Equal((10, 20, 120), (lldp.Vlan!.Value, lldp.VoiceVlan!.Value, lldp.TimeToLive!.Value));
        Assert.Equal(["bridge"], lldp.Capabilities);
        Assert.Equal(["10.0.0.2"], lldp.Addresses);

        var cdp = Decode(Cdp());
        Assert.Equal("CDP", cdp.Protocol);
        var neighbor = cdp.Neighbor!;
        Assert.Equal(("sw-lab.example", "GigabitEthernet1/0/7", "cisco C9200L", 10, 20),
            (neighbor.SystemName, neighbor.PortId, neighbor.Platform, neighbor.Vlan!.Value, neighbor.VoiceVlan!.Value));
        Assert.Equal(["router", "switch"], neighbor.Capabilities);
        Assert.Equal(["10.0.0.2"], neighbor.Addresses);
    }

    [Fact]
    public void Broken_and_random_packets_never_throw()
    {
        byte[][] samples = [Arp(1, "10.0.0.5", "10.0.0.20"), DhcpOffer(), DnsResponse(), Lldp(), Cdp(), Tcp("10.0.0.5", 1, "10.0.0.2", 554, 0x18, "OPTIONS * RTSP/1.0\r\n\r\n")];
        var random = new Random(20261130);
        foreach (var sample in samples)
        {
            for (var length = 0; length <= sample.Length; length++)
            {
                Assert.NotNull(Decode(sample[..length]));
            }

            for (var round = 0; round < 3000; round++)
            {
                var changed = (byte[])sample.Clone();
                for (var i = 0; i < random.Next(1, 8); i++)
                {
                    changed[random.Next(changed.Length)] = (byte)random.Next(256);
                }

                Assert.NotNull(Decode(changed));
            }
        }

        for (var round = 0; round < 3000; round++)
        {
            var noise = new byte[random.Next(0, 400)];
            random.NextBytes(noise);
            Assert.NotNull(Decode(noise));
        }

        // A compressed DNS name that points at itself.
        var loop = Udp("10.0.0.1", 53, "10.0.0.5", 50000, Join(U16(1), U16(0), U16(1), U16(0), U16(0), U16(0), [0xC0, 12], U16(1), U16(1)));
        Assert.Contains("damaged", Decode(loop).Info);
        Assert.Contains("only the start", PacketDecoder.Decode(new CapturedPacket(DateTimeOffset.UnixEpoch, 1, 500, DhcpOffer()[..60]), 1).Info);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Capture_files_of_both_formats_are_read(bool bigEndian, bool newFormat)
    {
        CapturedPacket[] packets = [Packet(Arp(1, "10.0.0.5", "10.0.0.20"), 5), Packet(Lldp(), 1250)];
        var file = newFormat ? PcapNgFile(packets) : PcapFile(packets, bigEndian);

        var content = CaptureFile.Read(new MemoryStream(file), cancellationToken: Ct);

        Assert.False(content.Truncated);
        Assert.Equal(packets.Select(p => (p.Time, p.OriginalLength)), content.Packets.Select(p => (p.Time, p.OriginalLength)));
        Assert.Equal(packets[1].Data, content.Packets[1].Data);

        // A file that was cut off keeps what is complete.
        var cut = CaptureFile.Read(new MemoryStream(file[..^10]), cancellationToken: Ct);
        Assert.True(cut.Truncated);
        Assert.Single(cut.Packets);

        Assert.True(CaptureFile.Read(new MemoryStream(file), 1, Ct).Truncated);
    }

    [Fact]
    public void Damaged_capture_files_are_refused_without_large_allocations()
    {
        Assert.Throws<CaptureFormatException>(() => CaptureFile.Read(new MemoryStream([1, 2]), cancellationToken: Ct));
        Assert.Throws<CaptureFormatException>(() => CaptureFile.Read(new MemoryStream(new byte[64]), cancellationToken: Ct));

        var huge = PcapFile([Packet(new byte[20])]);
        huge[24 + 8 + 3] = 0x7F;
        Assert.Throws<CaptureFormatException>(() => CaptureFile.Read(new MemoryStream(huge), cancellationToken: Ct));

        var random = new Random(7);
        foreach (var original in new[] { PcapFile([Packet(Lldp())]), PcapNgFile([Packet(Lldp())]) })
        {
            for (var round = 0; round < 5000; round++)
            {
                var changed = (byte[])original.Clone();
                changed[random.Next(changed.Length)] = (byte)random.Next(256);
                changed[random.Next(changed.Length)] = (byte)random.Next(256);
                try
                {
                    CaptureFile.Read(new MemoryStream(changed), cancellationToken: Ct);
                }
                catch (CaptureFormatException)
                {
                }
            }
        }
    }

    [Theory]
    [InlineData("", 3)]
    [InlineData("arp", 1)]
    [InlineData("!arp", 2)]
    [InlineData("udp port=67", 1)]
    [InlineData("10.0.0.50", 1)]
    [InlineData("ip=10.0.0.1", 1)]
    [InlineData("lldp", 1)]
    [InlineData("sw-lab", 1)]
    [InlineData("mac=00:11:22:33:44:55", 3)]
    [InlineData("vlan=10", 0)]
    public void The_display_filter_chooses_packets(string text, int expected)
    {
        DecodedPacket[] packets = [Decode(Arp(1, "10.0.0.5", "10.0.0.20")), Decode(DhcpOffer()), Decode(Lldp())];

        Assert.True(DisplayFilter.TryParse(text, out var filter, out _));

        Assert.Equal(expected, packets.Count(filter.Matches));
    }

    [Fact]
    public void A_wrong_filter_word_is_named()
    {
        Assert.False(DisplayFilter.TryParse("port=abc", out _, out var error));
        Assert.Contains("port=abc", error);
    }

    [Fact]
    public void A_request_is_checked_and_turned_into_a_filter_expression()
    {
        var request = new CaptureRequest { AdapterId = "{0}", OutputPath = "x.pcap" };
        Assert.Null(request.Problem());
        Assert.Equal(string.Empty, request.Expression());
        Assert.Equal("vlan 10 and tcp and host 10.0.0.5 and port 554",
            (request with { Protocol = CaptureProtocol.Tcp, Host = Ipv4Address.Parse("10.0.0.5"), Port = 554, Vlan = 10 }).Expression());
        Assert.Equal("udp port 53", (request with { Protocol = CaptureProtocol.Tcp, Bpf = " udp port 53 " }).Expression());
        Assert.Contains("0x88cc", (request with { Bpf = "tcp", NeighborsOnly = true }).Expression());

        Assert.NotNull((request with { AdapterId = " " }).Problem());
        Assert.NotNull((request with { MaxDuration = TimeSpan.FromHours(2) }).Problem());
        Assert.NotNull((request with { MaxPackets = 0 }).Problem());
        Assert.NotNull((request with { MaxFileMegabytes = 100_000 }).Problem());
        Assert.NotNull((request with { SnapLength = 10 }).Problem());
        Assert.NotNull((request with { Protocol = CaptureProtocol.Arp, Port = 80 }).Problem());
    }

    [Fact]
    public void The_hex_view_shows_offsets_and_characters()
    {
        var dump = Decode(Tcp("10.0.0.5", 1, "10.0.0.2", 80, 0x18, "GET / HTTP/1.1\r\n")).HexDump();

        Assert.StartsWith("0000  02 AA 00 00 00 01 00 11  22 33 44 55 08 00 45 00", dump);
        Assert.Contains("GET / HTTP", dump);
    }
}
