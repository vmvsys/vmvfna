using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using FieldNetworkAssistant.Core.Capture;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Packets and capture files built byte by byte. The addresses are invented.</summary>
public static class PacketFixtures
{
    public static readonly byte[] Pc = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55];
    public static readonly byte[] Switch = [0x02, 0xAA, 0x00, 0x00, 0x00, 0x01];
    public static readonly byte[] Broadcast = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

    public static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    public static byte[] U16(int value) => [(byte)(value >> 8), (byte)value];

    public static byte[] U32(long value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    public static byte[] Ip(string address) => [.. address.Split('.').Select(p => byte.Parse(p, CultureInfo.InvariantCulture))];

    public static byte[] Frame(int type, byte[] payload, byte[]? destination = null, int? vlan = null) => Join(
        destination ?? Switch, Pc, vlan is { } id ? Join(U16(0x8100), U16(id)) : [], U16(type), payload);

    public static byte[] Arp(int operation, string sender, string target) =>
        Frame(0x0806, Join(U16(1), U16(0x0800), [6, 4], U16(operation), Pc, Ip(sender), new byte[6], Ip(target)), Broadcast);

    public static byte[] IPv4(int protocol, string source, string destination, byte[] payload, int? vlan = null) =>
        Frame(0x0800, Join([0x45, 0], U16(20 + payload.Length), U16(7), U16(0x4000), [64, (byte)protocol], U16(0), Ip(source), Ip(destination), payload), vlan: vlan);

    public static byte[] Udp(string source, int sourcePort, string destination, int destinationPort, byte[] payload, int? vlan = null) =>
        IPv4(17, source, destination, Join(U16(sourcePort), U16(destinationPort), U16(8 + payload.Length), U16(0), payload), vlan);

    public static byte[] Tcp(string source, int sourcePort, string destination, int destinationPort, byte flags, string payload) =>
        IPv4(6, source, destination, Join(U16(sourcePort), U16(destinationPort), U32(1000), U32(2000), [0x50, flags], U16(8192), U16(0), U16(0), Encoding.UTF8.GetBytes(payload)));

    public static byte[] Icmp(string source, string destination, byte type) => IPv4(1, source, destination, Join([type, 0], U16(0), U16(5), U16(9)));

    public static byte[] DhcpOffer()
    {
        var body = new byte[236];
        (body[0], body[1], body[2]) = (2, 1, 6);
        U32(0x12345678).CopyTo(body, 4);
        Ip("10.0.0.50").CopyTo(body, 16);
        Pc.CopyTo(body, 28);
        byte[] options = [53, 1, 2, 1, 4, 255, 255, 255, 0, 3, 4, 10, 0, 0, 1, 6, 8, 10, 0, 0, 1, 10, 0, 0, 2, 54, 4, 10, 0, 0, 1, 255];
        return Udp("10.0.0.1", 67, "10.0.0.50", 68, Join(body, U32(0x63825363), options));
    }

    public static byte[] DnsResponse()
    {
        byte[] name = [6, (byte)'c', (byte)'a', (byte)'m', (byte)'e', (byte)'r', (byte)'a', 3, (byte)'l', (byte)'a', (byte)'n', 0];
        var message = Join(U16(0x1111), U16(0x8180), U16(1), U16(1), U16(0), U16(0), name, U16(1), U16(1), [0xC0, 12], U16(1), U16(1), U32(60), U16(4), Ip("10.0.0.20"));
        return Udp("10.0.0.1", 53, "10.0.0.5", 50000, message);
    }

    private static byte[] Tlv(int type, params byte[][] value)
    {
        var content = Join(value);
        return Join(U16((type << 9) | content.Length), content);
    }

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    public static byte[] Lldp() => Frame(0x88CC, Join(
        Tlv(1, [4], Switch),
        Tlv(2, [5], Text("Gi1/0/7")),
        Tlv(3, U16(120)),
        Tlv(4, Text("Floor 2 cameras")),
        Tlv(5, Text("sw-lab")),
        Tlv(6, Text("Lab switch software")),
        Tlv(7, U16(0x0014), U16(0x0004)),
        Tlv(8, [5, 1], Ip("10.0.0.2"), [2], U32(1), [0]),
        Tlv(127, [0x00, 0x80, 0xC2, 1], U16(10)),
        Tlv(127, [0x00, 0x12, 0xBB, 2, 1, 0x40 | 0, 20 << 1, 0]),
        Tlv(0)), [0x01, 0x80, 0xC2, 0x00, 0x00, 0x0E]);

    private static byte[] CdpField(int type, params byte[][] value)
    {
        var content = Join(value);
        return Join(U16(type), U16(content.Length + 4), content);
    }

    public static byte[] Cdp()
    {
        var body = Join([2, 180], U16(0),
            CdpField(1, Text("sw-lab.example")),
            CdpField(2, U32(1), [1, 1, 0xCC], U16(4), Ip("10.0.0.2")),
            CdpField(3, Text("GigabitEthernet1/0/7")),
            CdpField(4, U32(0x09)),
            CdpField(5, Text("Lab software")),
            CdpField(6, Text("cisco C9200L")),
            CdpField(10, U16(10)),
            CdpField(14, [1], U16(20)));
        var snap = Join([0xAA, 0xAA, 0x03, 0x00, 0x00, 0x0C], U16(0x2000), body);
        return Join([0x01, 0x00, 0x0C, 0xCC, 0xCC, 0xCC], Switch, U16(snap.Length), snap);
    }

    public static CapturedPacket Packet(byte[] data, int milliseconds = 0) =>
        new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero).AddMilliseconds(milliseconds), CaptureFile.Ethernet, data.Length, data);

    public static DecodedPacket Decode(byte[] data) => PacketDecoder.Decode(Packet(data), 1);

    /// <summary>A classic pcap file with microsecond times.</summary>
    public static byte[] PcapFile(IEnumerable<CapturedPacket> packets, bool bigEndian = false)
    {
        byte[] Number(uint value)
        {
            var bytes = new byte[4];
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            }

            return bytes;
        }

        var file = new List<byte>();
        file.AddRange(Number(0xA1B2C3D4));
        file.AddRange(bigEndian ? [0, 2, 0, 4] : [2, 0, 4, 0]);
        file.AddRange(Number(0));
        file.AddRange(Number(0));
        file.AddRange(Number(262144));
        file.AddRange(Number(1));
        foreach (var packet in packets)
        {
            file.AddRange(Number((uint)packet.Time.ToUnixTimeSeconds()));
            file.AddRange(Number((uint)(packet.Time.Ticks % TimeSpan.TicksPerSecond / 10)));
            file.AddRange(Number((uint)packet.Data.Length));
            file.AddRange(Number((uint)packet.OriginalLength));
            file.AddRange(packet.Data);
        }

        return [.. file];
    }

    /// <summary>A pcapng file: section header, one interface with nanosecond times, enhanced packet blocks.</summary>
    public static byte[] PcapNgFile(IEnumerable<CapturedPacket> packets)
    {
        static byte[] Le(uint value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            return bytes;
        }

        static byte[] Block(uint type, byte[] body)
        {
            var padded = Join(body, new byte[(4 - (body.Length % 4)) % 4]);
            var total = (uint)(padded.Length + 12);
            return Join(Le(type), Le(total), padded, Le(total));
        }

        var file = new List<byte>();
        file.AddRange(Block(0x0A0D0D0A, Join(Le(0x1A2B3C4D), [1, 0, 0, 0], Le(0xFFFFFFFF), Le(0xFFFFFFFF))));

        // if_tsresol = 9: nanoseconds.
        file.AddRange(Block(1, Join([1, 0, 0, 0], Le(0), [9, 0, 1, 0, 9, 0, 0, 0], [0, 0, 0, 0])));
        file.AddRange(Block(0x0BAD, [1, 2, 3, 4]));
        foreach (var packet in packets)
        {
            var nanoseconds = (ulong)(packet.Time - DateTimeOffset.UnixEpoch).Ticks * 100;
            file.AddRange(Block(6, Join(Le(0), Le((uint)(nanoseconds >> 32)), Le((uint)nanoseconds), Le((uint)packet.Data.Length), Le((uint)packet.OriginalLength), packet.Data)));
        }

        return [.. file];
    }
}
