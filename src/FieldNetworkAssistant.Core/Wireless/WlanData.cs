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
    public const int NetworkEntrySize = 628;
    public const int ProfileEntrySize = 516;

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

    /// <summary>
    /// WLAN_BSS_LIST with everything a scanner shows. Each entry points to the information elements of the beacon,
    /// which follow the entries in the same buffer.
    /// </summary>
    public static IReadOnlyList<WifiAccessPoint> ParseAccessPoints(ReadOnlySpan<byte> data)
    {
        var count = Count(data, 4, 8, BssEntrySize);
        var result = new List<WifiAccessPoint>(count);
        for (var i = 0; i < count; i++)
        {
            var start = 8 + (i * BssEntrySize);
            var item = data.Slice(start, BssEntrySize);
            var frequency = (int)(UInt(item, 92) / 1000);
            var offset = UInt(item, 352);
            var size = UInt(item, 356);
            var details = (long)start + offset + size <= data.Length
                ? InformationElements.Parse(data.Slice(start + (int)offset, (int)size), frequency)
                : BeaconDetails.Empty;

            var rates = (int)Math.Min(UInt(item, 96), 126);
            var fastest = 0;
            for (var r = 0; r < rates; r++)
            {
                // Units of 500 kbit/s; the top bit marks a basic rate. Values above 54 Mbit/s are not rates.
                var rate = BinaryPrimitives.ReadUInt16LittleEndian(item[(100 + (r * 2))..]) & 0x7FFF;
                if (rate <= 108)
                {
                    fastest = Math.Max(fastest, rate / 2);
                }
            }

            result.Add(new WifiAccessPoint
            {
                Bssid = MacAddress.FromBytes(item.Slice(40, 6)),
                IsAdHoc = Int(item, 48) == 2,
                RssiDbm = Int(item, 56),
                Quality = Percent(UInt(item, 60)),
                BeaconInterval = BinaryPrimitives.ReadUInt16LittleEndian(item[66..]),
                Privacy = (BinaryPrimitives.ReadUInt16LittleEndian(item[88..]) & 0x10) != 0,
                FrequencyMhz = frequency,
                LegacyMaxMbps = fastest,
                // The name in the entry is used when the elements carry none.
                Details = details with { Ssid = details.Ssid ?? Ssid(item) },
                SsidHex = Ssid(item) is null ? null : Convert.ToHexString(item.Slice(4, (int)Math.Min(UInt(item, 0), 32))),
            });
        }

        return result;
    }

    /// <summary>WLAN_AVAILABLE_NETWORK_LIST.</summary>
    public static IReadOnlyList<WifiNetwork> ParseNetworks(ReadOnlySpan<byte> data)
    {
        var count = Count(data, 0, 8, NetworkEntrySize);
        var result = new List<WifiNetwork>(count);
        for (var i = 0; i < count; i++)
        {
            var item = data.Slice(8 + (i * NetworkEntrySize), NetworkEntrySize);
            var profile = Encoding.Unicode.GetString(item[..512]);
            var end = profile.IndexOf('\0');
            profile = end < 0 ? profile : profile[..end];
            var flags = UInt(item, 620);
            result.Add(new WifiNetwork
            {
                Ssid = Ssid(item[512..]),
                ProfileName = (flags & 2) != 0 && profile.Length > 0 ? profile : null,
                IsConnected = (flags & 1) != 0,
                Connectable = Int(item, 556) != 0,
                SignalPercent = Percent(UInt(item, 604)),
            });
        }

        return result;
    }

    /// <summary>WLAN_PROFILE_INFO_LIST: the names of the saved profiles and who they belong to.</summary>
    public static IReadOnlyList<(string Name, WifiProfileScope Scope)> ParseProfileList(ReadOnlySpan<byte> data)
    {
        var count = Count(data, 0, 8, ProfileEntrySize);
        var result = new List<(string, WifiProfileScope)>(count);
        for (var i = 0; i < count; i++)
        {
            var item = data.Slice(8 + (i * ProfileEntrySize), ProfileEntrySize);
            var name = Encoding.Unicode.GetString(item[..512]);
            var end = name.IndexOf('\0');
            name = end < 0 ? name : name[..end];
            if (name.Length > 0)
            {
                result.Add((name, ProfileScope(UInt(item, 512))));
            }
        }

        return result;
    }

    /// <summary>WLAN_PROFILE_GROUP_POLICY and WLAN_PROFILE_USER.</summary>
    public static WifiProfileScope ProfileScope(uint flags) =>
        (flags & 1) != 0 ? WifiProfileScope.GroupPolicy : (flags & 2) != 0 ? WifiProfileScope.CurrentUser : WifiProfileScope.AllUsers;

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
        return CleanName(data.Slice(4, length));
    }

    /// <summary>A network name as it may be shown; null when it is empty or only zero bytes (a hidden network).</summary>
    internal static string? CleanName(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.UTF8.GetString(bytes[..Math.Min(bytes.Length, 32)]);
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
