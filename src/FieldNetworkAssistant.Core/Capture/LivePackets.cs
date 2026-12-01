using System.Buffers.Binary;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>Packets as they arrive while a capture runs. The capture file stays the complete record.</summary>
public interface ILivePacketFeed : IDisposable
{
    /// <summary>The packets that arrived since the last call, oldest first, within both limits.</summary>
    IReadOnlyList<CapturedPacket> Take(int maxPackets, int maxBytes);
}

/// <summary>
/// The packets waiting to be shown. Bounded: when they arrive faster than they are taken, the oldest are dropped from
/// the view.
/// </summary>
public sealed class LivePacketQueue
{
    /// <summary>The most kept of one packet for the view; the largest usual frames fit.</summary>
    public const int MaxPacketBytes = 9216;

    private const int MaxWaiting = 4000;
    private const int RememberedGroups = 4096;

    private readonly Lock _gate = new();
    private readonly Queue<CapturedPacket> _waiting = new();
    private readonly HashSet<(ulong, int)> _seen = [];
    private readonly Queue<(ulong, int)> _order = new();

    public void Add(CapturedPacket packet)
    {
        if (packet.Data.Length > MaxPacketBytes)
        {
            packet = packet with { Data = packet.Data[..MaxPacketBytes] };
        }

        lock (_gate)
        {
            if (_waiting.Count >= MaxWaiting)
            {
                _waiting.Dequeue();
            }

            _waiting.Enqueue(packet);
        }
    }

    /// <summary>Adds what one event of the packet monitor of Windows carries, once for every packet.</summary>
    public void AddEvent(ReadOnlySpan<byte> data, DateTimeOffset time)
    {
        if (PacketMonitorEvent.Read(data, time) is not var (group, packet))
        {
            return;
        }

        // A packet is reported at each point it passes in the network stack.
        if (group != 0)
        {
            lock (_gate)
            {
                var key = (group, packet.OriginalLength);
                if (!_seen.Add(key))
                {
                    return;
                }

                _order.Enqueue(key);
                if (_order.Count > RememberedGroups)
                {
                    _seen.Remove(_order.Dequeue());
                }
            }
        }

        Add(packet);
    }

    public IReadOnlyList<CapturedPacket> Take(int maxPackets, int maxBytes)
    {
        var taken = new List<CapturedPacket>();
        lock (_gate)
        {
            var bytes = 0;
            while (taken.Count < maxPackets && _waiting.TryPeek(out var next) && (taken.Count == 0 || bytes + next.Data.Length <= maxBytes))
            {
                bytes += next.Data.Length;
                taken.Add(_waiting.Dequeue());
            }
        }

        return taken;
    }
}

/// <summary>
/// The packet event (number 160) of the provider "Microsoft-Windows-PktMon": the number of the packet, a few numbers
/// about where it was seen, the length on the wire, the length logged and the bytes. Versions of Windows differ in the
/// fields between, so the bytes are found by the length that precedes them.
/// </summary>
public static class PacketMonitorEvent
{
    public const int Id = 160;

    private const int TypeOffset = 14;
    private const int WifiType = 2;
    private const int MobileType = 3;
    private const int RawIp = 101;

    // Where the bytes start: with and without the two fields about dropping, then anything near.
    private static readonly int[] Offsets = [34, 26, 28, 30, 32, 36, 38, 40, 42, 44];

    public static (ulong Group, CapturedPacket Packet)? Read(ReadOnlySpan<byte> data, DateTimeOffset time)
    {
        foreach (var offset in Offsets)
        {
            if (data.Length <= offset)
            {
                continue;
            }

            var logged = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset - 2)..]);
            var original = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset - 4)..]);
            if (logged != data.Length - offset || original < logged)
            {
                continue;
            }

            var link = BinaryPrimitives.ReadUInt16LittleEndian(data[TypeOffset..]) switch
            {
                WifiType => CaptureFile.Wifi,
                MobileType => RawIp,
                _ => CaptureFile.Ethernet,
            };
            return (BinaryPrimitives.ReadUInt64LittleEndian(data), new CapturedPacket(time, link, original, data[offset..].ToArray()));
        }

        return null;
    }
}
