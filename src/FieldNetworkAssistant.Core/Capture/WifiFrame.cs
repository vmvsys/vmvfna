namespace FieldNetworkAssistant.Core.Capture;

/// <summary>Reads data frames of IEEE 802.11, as a capture on a Wi-Fi adapter may hold them.</summary>
public static class WifiFrame
{
    /// <summary>
    /// The same data as an Ethernet frame, or null for management and control frames and for contents that cannot be
    /// read.
    /// </summary>
    public static byte[]? ToEthernet(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 24)
        {
            return null;
        }

        var type = (frame[0] >> 2) & 3;
        var subtype = frame[0] >> 4;

        // Only data frames that carry data.
        if (type != 2 || (subtype & 4) != 0)
        {
            return null;
        }

        var toSystem = (frame[1] & 1) != 0;
        var fromSystem = (frame[1] & 2) != 0;
        var quality = (subtype & 8) != 0;
        var header = (toSystem && fromSystem ? 30 : 24) + (quality ? 2 : 0) + (quality && (frame[1] & 0x80) != 0 ? 4 : 0);

        // After decryption by the adapter, the eight bytes of the cipher header may still be there.
        if (!IsSnap(frame, header))
        {
            header += 8;
            if ((frame[1] & 0x40) == 0 || !IsSnap(frame, header))
            {
                return null;
            }
        }

        var destination = toSystem ? 16 : 4;
        var source = !fromSystem ? 10 : toSystem ? 24 : 16;
        var payload = frame[(header + 6)..];
        var result = new byte[12 + payload.Length];
        frame.Slice(destination, 6).CopyTo(result);
        frame.Slice(source, 6).CopyTo(result.AsSpan(6));
        payload.CopyTo(result.AsSpan(12));
        return result;
    }

    private static bool IsSnap(ReadOnlySpan<byte> frame, int at) =>
        frame.Length >= at + 8 && frame[at] == 0xAA && frame[at + 1] == 0xAA && frame[at + 2] == 0x03;
}
