using System.Buffers.Binary;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>One packet of a capture file.</summary>
/// <param name="LinkType">The pcap link type: 1 is Ethernet.</param>
/// <param name="OriginalLength">The length on the wire; the data may be shorter when only the start was kept.</param>
public sealed record CapturedPacket(DateTimeOffset Time, int LinkType, int OriginalLength, byte[] Data);

public sealed class CaptureFormatException(string message) : Exception(message);

/// <param name="Truncated">The file ends in the middle of a packet, or more packets followed than were asked for.</param>
public sealed record CaptureContent(IReadOnlyList<CapturedPacket> Packets, bool Truncated);

/// <summary>
/// Reads capture files in the pcap and pcapng formats, as written by libpcap, Npcap and the Windows packet monitor.
/// The program does not write these formats itself. Files may come from anywhere, so every length is checked.
/// </summary>
public static class CaptureFile
{
    public const int Ethernet = 1;
    public const int Wifi = 105;
    public const int MaxPacketBytes = 256 * 1024;
    private const int MaxBlockBytes = 4 * 1024 * 1024;
    private const int MaxInterfaces = 4096;

    public static CaptureContent Read(string path, int maxPackets = 200_000, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
        return Read(stream, maxPackets, cancellationToken);
    }

    public static CaptureContent Read(Stream stream, int maxPackets = 200_000, CancellationToken cancellationToken = default)
    {
        var magic = new byte[4];
        if (!Fill(stream, magic))
        {
            throw new CaptureFormatException("The file is too short to be a capture file.");
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(magic) switch
        {
            0xA1B2C3D4 => Pcap(stream, false, 1_000, maxPackets, cancellationToken),
            0xD4C3B2A1 => Pcap(stream, true, 1_000, maxPackets, cancellationToken),
            0xA1B23C4D => Pcap(stream, false, 1, maxPackets, cancellationToken),
            0x4D3CB2A1 => Pcap(stream, true, 1, maxPackets, cancellationToken),
            0x0A0D0D0A => PcapNg(stream, maxPackets, cancellationToken),
            _ => throw new CaptureFormatException("This is not a pcap or pcapng file."),
        };
    }

    private static CaptureContent Pcap(Stream stream, bool bigEndian, long nanosecondsPerUnit, int maxPackets, CancellationToken ct)
    {
        var header = new byte[20];
        if (!Fill(stream, header))
        {
            throw new CaptureFormatException("The file header is incomplete.");
        }

        var linkType = (int)(U32(header.AsSpan(16), bigEndian) & 0x0FFF_FFFF);
        var packets = new List<CapturedPacket>();
        var record = new byte[16];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.ReadAtLeast(record, record.Length, throwOnEndOfStream: false);
            if (read == 0)
            {
                return new(packets, false);
            }

            if (read < record.Length || packets.Count >= maxPackets)
            {
                return new(packets, true);
            }

            var seconds = U32(record, bigEndian);
            var fraction = U32(record.AsSpan(4), bigEndian);
            var captured = U32(record.AsSpan(8), bigEndian);
            var original = U32(record.AsSpan(12), bigEndian);
            if (captured > MaxPacketBytes)
            {
                throw new CaptureFormatException("A packet record is longer than any packet.");
            }

            var data = new byte[captured];
            if (!Fill(stream, data))
            {
                return new(packets, true);
            }

            var time = DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(fraction * nanosecondsPerUnit / 100);
            packets.Add(new(time, linkType, (int)Math.Min(original, int.MaxValue), data));
        }
    }

    private sealed record InterfaceDescription(int LinkType, double TicksPerUnit, int SnapLength);

    private static CaptureContent PcapNg(Stream stream, int maxPackets, CancellationToken ct)
    {
        var packets = new List<CapturedPacket>();
        var interfaces = new List<InterfaceDescription>();
        var bigEndian = false;
        var head = new byte[8];

        // The first four bytes, the type of the section header, have been read already.
        BinaryPrimitives.WriteUInt32LittleEndian(head, 0x0A0D0D0A);
        if (!Fill(stream, head.AsSpan(4)))
        {
            throw new CaptureFormatException("The file header is incomplete.");
        }

        var first = true;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!first)
            {
                var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
                if (read == 0)
                {
                    return new(packets, false);
                }

                if (read < head.Length)
                {
                    return new(packets, true);
                }
            }

            first = false;
            var isSection = BinaryPrimitives.ReadUInt32LittleEndian(head) == 0x0A0D0D0A;
            byte[] start = [];
            if (isSection)
            {
                // The byte order is stated after the length, and holds for the whole section.
                start = new byte[4];
                if (!Fill(stream, start))
                {
                    return new(packets, true);
                }

                bigEndian = BinaryPrimitives.ReadUInt32LittleEndian(start) switch
                {
                    0x1A2B3C4D => false,
                    0x4D3C2B1A => true,
                    _ => throw new CaptureFormatException("A section header is damaged."),
                };
                interfaces.Clear();
            }

            var type = U32(head, bigEndian);
            var total = U32(head.AsSpan(4), bigEndian);
            if (total < 12 || total % 4 != 0 || total > MaxBlockBytes)
            {
                throw new CaptureFormatException("A block has an impossible length.");
            }

            // The block ends with its length once more.
            var rest = new byte[total - 8 - start.Length];
            if (!Fill(stream, rest))
            {
                return new(packets, true);
            }

            var body = rest.AsSpan(0, rest.Length - 4);
            if (isSection)
            {
                continue;
            }

            switch (type)
            {
                case 1 when body.Length >= 8 && interfaces.Count < MaxInterfaces:
                    interfaces.Add(new(U16(body, bigEndian), Resolution(body[8..], bigEndian), (int)Math.Min(U32(body[4..], bigEndian), MaxPacketBytes)));
                    break;

                // Enhanced packet block.
                case 6 when body.Length >= 20:
                    var id = U32(body, bigEndian);
                    var length = U32(body[12..], bigEndian);
                    if (id >= interfaces.Count || length > body.Length - 20 || length > MaxPacketBytes)
                    {
                        throw new CaptureFormatException("A packet block is damaged.");
                    }

                    var face = interfaces[(int)id];
                    var stamp = ((ulong)U32(body[4..], bigEndian) << 32) | U32(body[8..], bigEndian);
                    var ticks = stamp * face.TicksPerUnit;
                    var time = ticks >= 0 && ticks < (DateTimeOffset.MaxValue - DateTimeOffset.UnixEpoch).Ticks ? DateTimeOffset.UnixEpoch.AddTicks((long)ticks) : DateTimeOffset.UnixEpoch;
                    packets.Add(new(time, face.LinkType, (int)Math.Min(U32(body[16..], bigEndian), int.MaxValue), body.Slice(20, (int)length).ToArray()));
                    break;

                // Simple packet block: no time and no interface number.
                case 3 when body.Length >= 4 && interfaces.Count > 0:
                    var original = U32(body, bigEndian);
                    var snap = interfaces[0].SnapLength is > 0 and var s ? s : MaxPacketBytes;
                    var kept = (int)Math.Min(Math.Min(original, (uint)snap), (uint)(body.Length - 4));
                    packets.Add(new(DateTimeOffset.UnixEpoch, interfaces[0].LinkType, (int)Math.Min(original, int.MaxValue), body.Slice(4, kept).ToArray()));
                    break;
            }

            if (packets.Count >= maxPackets)
            {
                return new(packets, stream.Position < stream.Length);
            }
        }
    }

    /// <summary>How many 100 ns ticks one time stamp unit is; microseconds unless the interface says otherwise.</summary>
    private static double Resolution(ReadOnlySpan<byte> options, bool bigEndian)
    {
        while (options.Length >= 4)
        {
            var code = U16(options, bigEndian);
            var length = U16(options[2..], bigEndian);
            if (code == 0 || length > options.Length - 4)
            {
                break;
            }

            if (code == 9 && length >= 1)
            {
                var value = options[4];
                return TimeSpan.TicksPerSecond / Math.Pow((value & 0x80) != 0 ? 2 : 10, value & 0x7F);
            }

            var step = 4 + ((length + 3) & ~3);
            options = step >= options.Length ? [] : options[step..];
        }

        return 10;
    }

    private static bool Fill(Stream stream, Span<byte> target) => stream.ReadAtLeast(target, target.Length, throwOnEndOfStream: false) == target.Length;

    private static uint U32(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data) : BinaryPrimitives.ReadUInt32LittleEndian(data);

    private static ushort U16(ReadOnlySpan<byte> data, bool bigEndian) =>
        bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data);
}
