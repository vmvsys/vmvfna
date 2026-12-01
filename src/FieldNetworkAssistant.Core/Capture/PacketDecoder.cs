using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>
/// Reads the common protocols of a field network from the bytes of a packet. The bytes come from the network and may
/// be anything: what cannot be read is reported as damaged, never guessed. Passwords and community strings are not
/// put into the readable fields.
/// </summary>
public sealed partial class PacketDecoder
{
    private sealed class Builder
    {
        public string Source = string.Empty;
        public string Destination = string.Empty;
        public string Protocol = "Data";
        public string Info = string.Empty;
        public MacAddress? SourceMac;
        public MacAddress? DestinationMac;
        public string? SourceIp;
        public string? DestinationIp;
        public int? SourcePort;
        public int? DestinationPort;
        public NeighborFrame? Neighbor;
        public readonly List<int> Vlans = [];
        public readonly List<string> Protocols = [];
        public readonly List<PacketLayer> Layers = [];

        public List<(string, string)> Layer(string name, string? protocol = null)
        {
            var fields = new List<(string, string)>();
            Layers.Add(new(name, fields));
            Protocol = protocol ?? name;
            Protocols.Add(Protocol.ToLowerInvariant());
            return fields;
        }
    }

    public static DecodedPacket Decode(CapturedPacket packet, int number)
    {
        var result = new Builder();
        try
        {
            if (packet.LinkType == CaptureFile.Ethernet)
            {
                Ethernet(result, packet.Data, packet.Time);
            }
            else if (packet.LinkType == CaptureFile.Wifi)
            {
                if (WifiFrame.ToEthernet(packet.Data) is { } frame)
                {
                    Ethernet(result, frame, packet.Time);
                }
                else
                {
                    result.Protocol = "802.11";
                    result.Info = "802.11 frame without readable data";
                }
            }
            else if (packet.LinkType is 101 or 228 or 229)
            {
                Network(result, packet.Data);
            }
            else
            {
                result.Info = $"link type {packet.LinkType} is not decoded";
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or ArgumentException)
        {
            if (packet.Data.Length >= packet.OriginalLength)
            {
                result.Info = (result.Info + " [damaged packet]").TrimStart();
            }
        }

        if (packet.Data.Length < packet.OriginalLength)
        {
            result.Info = (result.Info + " [only the start of the packet was kept]").TrimStart();
        }

        return new DecodedPacket
        {
            Number = number,
            Time = packet.Time,
            Length = packet.OriginalLength,
            Data = packet.Data,
            Source = result.Source,
            Destination = result.Destination,
            Protocol = result.Protocol,
            Info = result.Info,
            SourceMac = result.SourceMac,
            DestinationMac = result.DestinationMac,
            SourceIp = result.SourceIp,
            DestinationIp = result.DestinationIp,
            SourcePort = result.SourcePort,
            DestinationPort = result.DestinationPort,
            Neighbor = result.Neighbor,
            Vlans = result.Vlans,
            Protocols = result.Protocols,
            Layers = result.Layers,
        };
    }

    private static void Ethernet(Builder b, ReadOnlySpan<byte> data, DateTimeOffset time)
    {
        var fields = b.Layer("Ethernet");
        b.DestinationMac = MacAddress.FromBytes(data[..6]);
        b.SourceMac = MacAddress.FromBytes(data.Slice(6, 6));
        b.Source = b.SourceMac.ToString()!;
        b.Destination = b.DestinationMac.ToString()!;
        fields.Add(("Destination", b.Destination));
        fields.Add(("Source", b.Source));
        int type = U16(data, 12);
        var offset = 14;
        while (type is 0x8100 or 0x88A8 or 0x9100)
        {
            var tag = U16(data, offset);
            var vlan = tag & 0x0FFF;
            var layer = b.Layer("802.1Q", "VLAN");
            layer.Add(("VLAN", Text(vlan)));
            layer.Add(("Priority", Text(tag >> 13)));
            b.Vlans.Add(vlan);
            type = U16(data, offset + 2);
            offset += 4;
        }

        if (type <= 1500)
        {
            // IEEE 802.3 with a length: LLC, and for CDP a SNAP header of Cisco.
            var frame = data.Slice(offset, Math.Min(type, data.Length - offset));
            if (frame.Length >= 8 && frame[0] == 0xAA && frame[1] == 0xAA && frame[3] == 0 && frame[4] == 0 && frame[5] == 0x0C && U16(frame, 6) == 0x2000)
            {
                Cdp(b, frame[8..], time);
            }
            else
            {
                var llc = b.Layer("LLC");
                if (frame.Length >= 2)
                {
                    llc.Add(("DSAP", Hex(frame[0])));
                    llc.Add(("SSAP", Hex(frame[1])));
                    b.Info = frame[0] == 0x42 ? "Spanning tree (BPDU)" : $"DSAP {Hex(frame[0])}";
                    if (frame[0] == 0x42)
                    {
                        b.Protocol = "STP";
                        b.Protocols.Add("stp");
                    }
                }
            }

            return;
        }

        fields.Add(("Type", "0x" + type.ToString("X4", CultureInfo.InvariantCulture)));
        var payload = data[offset..];
        switch (type)
        {
            case 0x0800 or 0x86DD:
                Network(b, payload);
                break;
            case 0x0806:
                Arp(b, payload);
                break;
            case 0x88CC:
                Lldp(b, payload, time);
                break;
            case 0x888E:
                b.Layer("EAPOL");
                b.Info = "802.1X authentication";
                break;
            default:
                b.Info = "Ethernet type 0x" + type.ToString("X4", CultureInfo.InvariantCulture);
                break;
        }
    }

    private static void Arp(Builder b, ReadOnlySpan<byte> data)
    {
        var fields = b.Layer("ARP");
        var operation = U16(data, 6);
        if (U16(data, 0) != 1 || U16(data, 2) != 0x0800 || data[4] != 6 || data[5] != 4)
        {
            b.Info = "ARP for another kind of address";
            return;
        }

        var senderMac = MacAddress.FromBytes(data.Slice(8, 6)).ToString();
        var senderIp = Ip4(data.Slice(14, 4));
        var targetMac = MacAddress.FromBytes(data.Slice(18, 6)).ToString();
        var targetIp = Ip4(data.Slice(24, 4));
        fields.Add(("Operation", operation == 1 ? "request" : operation == 2 ? "reply" : Text(operation)));
        fields.Add(("Sender", $"{senderIp} {senderMac}"));
        fields.Add(("Target", $"{targetIp} {targetMac}"));
        (b.SourceIp, b.DestinationIp) = (senderIp, targetIp);
        b.Info = operation == 2 ? $"{senderIp} is at {senderMac}"
            : senderIp == targetIp ? $"Announcement of {senderIp}"
            : senderIp == "0.0.0.0" ? $"Probe: is {targetIp} in use?"
            : $"Who has {targetIp}? Tell {senderIp}";
    }

    private static void Network(Builder b, ReadOnlySpan<byte> data)
    {
        var version = data[0] >> 4;
        if (version == 4)
        {
            var headerLength = (data[0] & 0x0F) * 4;
            var total = U16(data, 2);
            if (headerLength < 20 || total < headerLength && total != 0)
            {
                throw new ArgumentException("IPv4 header");
            }

            var fields = b.Layer("IPv4");
            var protocol = data[9];
            var fragment = U16(data, 6);
            (b.SourceIp, b.DestinationIp) = (Ip4(data.Slice(12, 4)), Ip4(data.Slice(16, 4)));
            (b.Source, b.Destination) = (b.SourceIp, b.DestinationIp);
            fields.Add(("Source", b.SourceIp));
            fields.Add(("Destination", b.DestinationIp));
            fields.Add(("TTL", Text(data[8])));
            fields.Add(("DSCP", Text(data[1] >> 2)));
            fields.Add(("Total length", Text(total)));
            fields.Add(("Identification", Text(U16(data, 4))));
            fields.Add(("Protocol", Text(protocol)));

            // A total length of zero appears when the network card splits large packets itself.
            var end = total == 0 ? data.Length : Math.Min(total, data.Length);
            if ((fragment & 0x1FFF) != 0)
            {
                b.Info = $"Fragment of a larger packet (protocol {protocol})";
                return;
            }

            Transport(b, protocol, data[Math.Min(headerLength, end)..end]);
        }
        else if (version == 6)
        {
            var fields = b.Layer("IPv6");
            var next = data[6];
            (b.SourceIp, b.DestinationIp) = (new IPAddress(data.Slice(8, 16)).ToString(), new IPAddress(data.Slice(24, 16)).ToString());
            (b.Source, b.Destination) = (b.SourceIp, b.DestinationIp);
            fields.Add(("Source", b.SourceIp));
            fields.Add(("Destination", b.DestinationIp));
            fields.Add(("Hop limit", Text(data[7])));
            var payload = data.Slice(40, Math.Min(U16(data, 4), data.Length - 40));

            // Extension headers that only have to be stepped over.
            while (next is 0 or 43 or 60)
            {
                next = payload[0];
                payload = payload[((payload[1] + 1) * 8)..];
            }

            Transport(b, next, payload);
        }
        else
        {
            throw new ArgumentException("IP version");
        }
    }

    private static void Transport(Builder b, int protocol, ReadOnlySpan<byte> data)
    {
        switch (protocol)
        {
            case 1:
                Icmp(b, data);
                break;
            case 2:
                b.Layer("IGMP");
                b.Info = data[0] switch { 0x11 => "Membership query", 0x16 => "Membership report v2", 0x22 => "Membership report v3", 0x17 => "Leave group", _ => $"Type {data[0]}" }
                    + (data[0] is 0x16 or 0x17 ? " " + Ip4(data.Slice(4, 4)) : string.Empty);
                break;
            case 6:
                Tcp(b, data);
                break;
            case 17:
                Udp(b, data);
                break;
            case 58:
                var fields = b.Layer("ICMPv6");
                fields.Add(("Type", Text(data[0])));
                b.Info = data[0] switch
                {
                    128 => "Echo request",
                    129 => "Echo reply",
                    133 => "Router solicitation",
                    134 => "Router advertisement",
                    135 => "Neighbor solicitation",
                    136 => "Neighbor advertisement",
                    1 => "Destination unreachable",
                    _ => $"Type {data[0]}",
                };
                break;
            default:
                b.Info = $"IP protocol {protocol}";
                break;
        }
    }

    private static void Icmp(Builder b, ReadOnlySpan<byte> data)
    {
        var fields = b.Layer("ICMP");
        var (type, code) = (data[0], data[1]);
        fields.Add(("Type", Text(type)));
        fields.Add(("Code", Text(code)));
        b.Info = type switch
        {
            0 => "Echo reply",
            8 => "Echo request",
            3 => "Destination unreachable: " + code switch { 0 => "network", 1 => "host", 2 => "protocol", 3 => "port", 4 => "fragmentation needed", 13 => "filtered", _ => $"code {code}" },
            5 => "Redirect",
            11 => "Time to live exceeded",
            _ => $"Type {type}, code {code}",
        };
        if (type is 0 or 8)
        {
            fields.Add(("Identifier", Text(U16(data, 4))));
            fields.Add(("Sequence", Text(U16(data, 6))));
            b.Info += $" id={U16(data, 4)} seq={U16(data, 6)}";
        }
    }

    private static void Tcp(Builder b, ReadOnlySpan<byte> data)
    {
        var fields = b.Layer("TCP");
        var (source, destination) = (U16(data, 0), U16(data, 2));
        var headerLength = (data[12] >> 4) * 4;
        if (headerLength < 20)
        {
            throw new ArgumentException("TCP header");
        }

        var flagBits = data[13];
        string[] names = ["FIN", "SYN", "RST", "PSH", "ACK", "URG", "ECE", "CWR"];
        var flags = string.Join(", ", names.Where((_, i) => (flagBits & (1 << i)) != 0));
        (b.SourcePort, b.DestinationPort) = (source, destination);
        var sequence = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        var acknowledgement = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        fields.Add(("Source port", Text(source)));
        fields.Add(("Destination port", Text(destination)));
        fields.Add(("Flags", flags));
        fields.Add(("Sequence", sequence.ToString(CultureInfo.InvariantCulture)));
        fields.Add(("Acknowledgement", acknowledgement.ToString(CultureInfo.InvariantCulture)));
        fields.Add(("Window", Text(U16(data, 14))));
        var payload = data[headerLength..];
        b.Info = $"{source} -> {destination} [{flags}] len={payload.Length}";
        if (payload.Length > 0)
        {
            Application(b, true, source, destination, payload);
        }
    }

    private static void Udp(Builder b, ReadOnlySpan<byte> data)
    {
        var fields = b.Layer("UDP");
        var (source, destination, length) = (U16(data, 0), U16(data, 2), U16(data, 4));
        (b.SourcePort, b.DestinationPort) = (source, destination);
        fields.Add(("Source port", Text(source)));
        fields.Add(("Destination port", Text(destination)));
        fields.Add(("Length", Text(length)));
        var payload = data[8..Math.Clamp(length == 0 ? data.Length : length, 8, data.Length)];
        b.Info = $"{source} -> {destination} len={payload.Length}";
        if (payload.Length > 0)
        {
            Application(b, false, source, destination, payload);
        }
    }

    private static string Ip4(ReadOnlySpan<byte> bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes[0]}.{bytes[1]}.{bytes[2]}.{bytes[3]}");

    private static int U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Hex(byte value) => "0x" + value.ToString("X2", CultureInfo.InvariantCulture);

    /// <summary>Text from the network: one line, printable, of limited length.</summary>
    private static string Clean(ReadOnlySpan<byte> bytes, int limit = 255)
    {
        var text = Encoding.UTF8.GetString(bytes.Length > limit * 4 ? bytes[..(limit * 4)] : bytes);
        var clean = new string([.. text.Select(c => c is '\r' or '\n' or '\t' ? ' ' : c).Where(c => !char.IsControl(c)).Take(limit)]);
        return RtspUrl.Redact(clean.Trim());
    }
}
