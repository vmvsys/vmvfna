using System.Buffers.Binary;

namespace FieldNetworkAssistant.Core.Rtsp;

/// <summary>
/// Counts RTP packets (RFC 3550) from their headers: how many, how large, how many are missing. The content is not
/// read, decoded or kept.
/// </summary>
public sealed class RtpCounter
{
    private const int HeaderBytes = 12;

    private uint _source;
    private ushort _highest;
    private long _first;
    private long _cycles;
    private long _expectedBefore;

    public long Packets { get; private set; }

    public long Bytes { get; private set; }

    /// <summary>Packets with the marker bit, which in video ends a picture.</summary>
    public long Frames { get; private set; }

    public int? PayloadType { get; private set; }

    public long Expected => Packets == 0 ? 0 : _expectedBefore + _cycles + _highest - _first + 1;

    /// <summary>Missing by sequence number; duplicates can hide as many losses.</summary>
    public long Lost => Math.Max(0, Expected - Packets);

    /// <summary>Counts the packet if it is RTP.</summary>
    public bool Add(ReadOnlySpan<byte> packet)
    {
        // Version 2; payload types 72..76 are the control packets (RTCP) sharing the channel.
        if (packet.Length < HeaderBytes || packet[0] >> 6 != 2 || (packet[1] & 0x7F) is >= 72 and <= 76)
        {
            return false;
        }

        var sequence = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        var source = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        if (Packets == 0 || source != _source)
        {
            // A new stream numbers its packets from a new start.
            _expectedBefore = Expected;
            (_source, _highest, _first, _cycles) = (source, sequence, sequence, 0);
        }
        else if ((ushort)(sequence - _highest) < 0x8000)
        {
            if (sequence < _highest)
            {
                _cycles += 0x10000;
            }

            _highest = sequence;
        }

        Packets++;
        Bytes += packet.Length;
        PayloadType = packet[1] & 0x7F;
        if ((packet[1] & 0x80) != 0)
        {
            Frames++;
        }

        return true;
    }
}
