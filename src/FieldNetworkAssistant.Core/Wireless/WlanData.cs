using System.Buffers.Binary;
using System.Text;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Wireless;

public sealed record WlanInterfaceEntry(Guid Id, string Description, WirelessState State);

public sealed record WlanConnection(
    WirelessState State,
    string? Ssid,
    MacAddress Bssid,
    int PhyType,
    int SignalPercent,
    long ReceiveKbps,
    long TransmitKbps,
    bool EnterpriseAuthentication,
    int AuthAlgorithm);

public sealed record WlanBss(MacAddress Bssid, int PhyType, int RssiDbm, int LinkQuality, int FrequencyMhz);

public sealed record WlanQuality(int PhyType, int SignalPercent, long ReceiveKbps, long TransmitKbps, int? FrequencyMhz, int? RssiDbm);

/// <summary>
/// Decoders for the Native Wifi structures (wlanapi.h). They work on bytes so that they can be tested anywhere, and
/// they check lengths because the content comes from adapter drivers.
/// </summary>
public static class WlanData
{
    public const int InterfaceEntrySize = 532;
    public const int ConnectionSize = 604;
    public const int BssEntrySize = 360;
    public const int QualityHeaderSize = 24;
    public const int QualityLinkSize = 272;

    private const int MaxItems = 4096;

    /// <summary>WLAN_INTERFACE_INFO_LIST.</summary>
    public static IReadOnlyList<WlanInterfaceEntry> ParseInterfaces(ReadOnlySpan<byte> data)
    {
        var count = Count(data, 0, 8, InterfaceEntrySize);
        var result = new List<WlanInterfaceEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var item = data.Slice(8 + (i * InterfaceEntrySize), InterfaceEntrySize);
            var description = Encoding.Unicode.GetString(item.Slice(16, 512));
            var end = description.IndexOf('\0');
            result.Add(new WlanInterfaceEntry(
                new Guid(item[..16]),
                end < 0 ? description : description[..end],
                State(Int(item, 528))));
        }

        return result;
    }

    public static WirelessState State(int value) =>
        value is >= 0 and <= 7 ? (WirelessState)(value + 1) : WirelessState.Unknown;

    /// <summary>WLAN_CONNECTION_ATTRIBUTES.</summary>
    public static WlanConnection ParseConnection(ReadOnlySpan<byte> data)
    {
        Require(data, ConnectionSize);
        return new WlanConnection(
            State(Int(data, 0)),
            Ssid(data[520..]),
            MacAddress.FromBytes(data.Slice(560, 6)),
            Int(data, 568),
            Percent(UInt(data, 576)),
            UInt(data, 580),
            UInt(data, 584),
            Int(data, 592) != 0,
            Int(data, 596));
    }

    /// <summary>WLAN_BSS_LIST.</summary>
    public static IReadOnlyList<WlanBss> ParseBssList(ReadOnlySpan<byte> data)
    {
        var count = Count(data, 4, 8, BssEntrySize);
        var result = new List<WlanBss>(count);
        for (var i = 0; i < count; i++)
        {
            var item = data.Slice(8 + (i * BssEntrySize), BssEntrySize);
            result.Add(new WlanBss(
                MacAddress.FromBytes(item.Slice(40, 6)),
                Int(item, 52),
                Int(item, 56),
                Percent(UInt(item, 60)),
                (int)(UInt(item, 92) / 1000)));
        }

        return result;
    }

    /// <summary>WLAN_REALTIME_CONNECTION_QUALITY (Windows 11 24H2 and later); needs no Location access.</summary>
    public static WlanQuality ParseQuality(ReadOnlySpan<byte> data)
    {
        Require(data, QualityHeaderSize);
        int? frequency = null;
        int? rssi = null;
        if (UInt(data, 20) >= 1 && data.Length >= QualityHeaderSize + 16)
        {
            // The documentation gives both MHz and kHz for this field; accept either.
            var raw = UInt(data, QualityHeaderSize + 4);
            var mhz = raw > 100_000 ? raw / 1000 : raw;
            frequency = mhz is > 0 and < 100_000 ? (int)mhz : null;
            var signal = Int(data, QualityHeaderSize + 12);
            rssi = signal is < 0 and > -128 ? signal : null;
        }

        return new WlanQuality(Int(data, 0), Percent(UInt(data, 4)), UInt(data, 8), UInt(data, 12), frequency, rssi);
    }

    /// <summary>WLAN_RADIO_STATE: on when at least one radio is switched on in both software and hardware.</summary>
    public static bool? ParseRadioState(ReadOnlySpan<byte> data)
    {
        Require(data, 4);
        var count = (int)Math.Min(UInt(data, 0), 64);
        bool? on = null;
        for (var i = 0; i < count && 4 + ((i + 1) * 12) <= data.Length; i++)
        {
            var software = Int(data, 4 + (i * 12) + 4);
            var hardware = Int(data, 4 + (i * 12) + 8);
            on = (on ?? false) || (software == 1 && hardware == 1);
        }

        return on;
    }

    /// <summary>DOT11_SSID. Names are arbitrary bytes; control characters are removed before display.</summary>
    private static string? Ssid(ReadOnlySpan<byte> data)
    {
        var length = (int)Math.Min(UInt(data, 0), 32);
        if (length == 0)
        {
            return null;
        }

        var text = Encoding.UTF8.GetString(data.Slice(4, length));
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray());
        return clean.Length == 0 ? null : clean;
    }

    private static int Count(ReadOnlySpan<byte> data, int offset, int header, int itemSize)
    {
        Require(data, header);
        var count = UInt(data, offset);
        if (count > MaxItems || header + ((long)count * itemSize) > data.Length)
        {
            throw new InvalidDataException("Wi-Fi data from the driver is truncated or implausible.");
        }

        return (int)count;
    }

    private static void Require(ReadOnlySpan<byte> data, int length)
    {
        if (data.Length < length)
        {
            throw new InvalidDataException($"Wi-Fi data is too short ({data.Length} of {length} bytes).");
        }
    }

    private static int Percent(uint value) => (int)Math.Min(value, 100);

    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);

    private static uint UInt(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
