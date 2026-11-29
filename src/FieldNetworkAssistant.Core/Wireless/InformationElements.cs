using System.Buffers.Binary;
using System.Text;

namespace FieldNetworkAssistant.Core.Wireless;

/// <summary>What an access point says about itself in its beacons and probe responses.</summary>
public sealed record BeaconDetails
{
    public static readonly BeaconDetails Empty = new();

    public string? Ssid { get; init; }

    /// <summary>The channel of the primary 20 MHz, when the access point states it.</summary>
    public int? PrimaryChannel { get; init; }

    public int WidthMhz { get; init; } = 20;

    /// <summary>Middle of the occupied block; null when it equals the primary channel or is not stated.</summary>
    public int? CenterMhz { get; init; }

    /// <summary>802.11n (Wi-Fi 4).</summary>
    public bool Ht { get; init; }

    /// <summary>802.11ac (Wi-Fi 5).</summary>
    public bool Vht { get; init; }

    /// <summary>802.11ax (Wi-Fi 6 and 6E).</summary>
    public bool He { get; init; }

    /// <summary>802.11be (Wi-Fi 7).</summary>
    public bool Eht { get; init; }

    /// <summary>Spatial streams the access point can receive; zero when not stated.</summary>
    public int Streams { get; init; }

    /// <summary>Authentication and key management suites, such as PSK or SAE.</summary>
    public IReadOnlyList<string> Authentication { get; init; } = [];

    public IReadOnlyList<string> Ciphers { get; init; } = [];

    public bool Rsn { get; init; }

    public bool Wpa { get; init; }

    /// <summary>Protected management frames (802.11w).</summary>
    public bool PmfCapable { get; init; }

    public bool PmfRequired { get; init; }

    public bool Wps { get; init; }

    public bool WpsSetupLocked { get; init; }

    public string? WpsManufacturer { get; init; }

    public string? WpsModel { get; init; }

    public string? WpsDeviceName { get; init; }

    /// <summary>Two letter country code of the regulatory domain.</summary>
    public string? Country { get; init; }

    /// <summary>Number of connected clients, from the BSS Load element.</summary>
    public int? Stations { get; init; }

    /// <summary>Share of time the access point senses the channel busy, from the BSS Load element.</summary>
    public int? ChannelBusyPercent { get; init; }

    /// <summary>802.11k radio measurement.</summary>
    public bool RadioMeasurement { get; init; }

    /// <summary>802.11v BSS transition management.</summary>
    public bool TransitionManagement { get; init; }

    /// <summary>802.11r fast transition.</summary>
    public bool FastTransition { get; init; }
}

/// <summary>
/// Decoder for the information elements of IEEE 802.11 management frames. The bytes come from the air, so every
/// element is length checked and anything that does not fit is ignored; nothing here throws on bad input.
/// </summary>
public static class InformationElements
{
    private const int MaxText = 64;

    private static readonly byte[] IeeeOui = [0x00, 0x0F, 0xAC];
    private static readonly byte[] MicrosoftOui = [0x00, 0x50, 0xF2];

    /// <param name="primaryMhz">Centre of the primary 20 MHz channel, as reported by the adapter.</param>
    public static BeaconDetails Parse(ReadOnlySpan<byte> data, int primaryMhz)
    {
        var d = new BeaconDetails();
        var width = new Width();
        while (data.Length >= 2)
        {
            var id = data[0];
            var length = data[1];
            if (length > data.Length - 2)
            {
                break;
            }

            var body = data.Slice(2, length);
            data = data[(2 + length)..];
            d = id switch
            {
                0 => d with { Ssid = WlanData.CleanName(body) },
                3 when body.Length >= 1 => d with { PrimaryChannel = body[0] },
                7 when body.Length >= 2 => d with { Country = Country(body) },
                11 when body.Length >= 5 => d with
                {
                    Stations = BinaryPrimitives.ReadUInt16LittleEndian(body),
                    ChannelBusyPercent = (int)Math.Round(body[2] * 100 / 255.0),
                },
                45 when body.Length >= 26 => d with { Ht = true, Streams = Math.Max(d.Streams, HtStreams(body)) },
                48 => Security(d, body, IeeeOui, rsn: true),
                54 when body.Length >= 3 => d with { FastTransition = true },
                61 when body.Length >= 2 => HtOperation(d, body, primaryMhz, width),
                70 when body.Length >= 1 => d with { RadioMeasurement = true },
                127 when body.Length >= 3 => d with { TransitionManagement = (body[2] & 0x08) != 0 },
                191 when body.Length >= 12 => d with { Vht = true, Streams = Math.Max(d.Streams, McsStreams(body[4..])) },
                192 when body.Length >= 3 => VhtOperation(d, body, primaryMhz, width),
                221 => Vendor(d, body),
                255 when body.Length >= 1 => Extension(d, body, primaryMhz, width),
                _ => d,
            };
        }

        return d with
        {
            WidthMhz = width.Mhz,
            CenterMhz = width.Mhz > 20 && width.Center != primaryMhz ? width.Center : null,
        };
    }

    /// <summary>The widest operating width any element announced.</summary>
    private sealed class Width
    {
        public int Mhz { get; private set; } = 20;

        public int? Center { get; private set; }

        /// <summary>Accepts a block only when it contains the primary channel, which rejects nonsense.</summary>
        public void Offer(int mhz, int center, int primaryMhz)
        {
            if (mhz > Mhz && Math.Abs(center - primaryMhz) <= (mhz - 20) / 2)
            {
                Mhz = mhz;
                Center = center;
            }
        }
    }

    private static int Frequency(int channel, int primaryMhz) => primaryMhz switch
    {
        < 2500 => channel == 14 ? 2484 : 2407 + (channel * 5),
        < 5925 => 5000 + (channel * 5),
        _ => 5950 + (channel * 5),
    };

    private static string? Country(ReadOnlySpan<byte> body) =>
        char.IsAsciiLetterUpper((char)body[0]) && char.IsAsciiLetterUpper((char)body[1])
            ? new string([(char)body[0], (char)body[1]])
            : null;

    /// <summary>The first four bytes of the receive MCS bitmask cover one spatial stream each.</summary>
    private static int HtStreams(ReadOnlySpan<byte> body)
    {
        var streams = 0;
        for (var i = 0; i < 4; i++)
        {
            if (body[3 + i] != 0)
            {
                streams = i + 1;
            }
        }

        return streams;
    }

    /// <summary>VHT and HE maps: two bits per spatial stream, 3 meaning "not supported".</summary>
    private static int McsStreams(ReadOnlySpan<byte> map)
    {
        var value = BinaryPrimitives.ReadUInt16LittleEndian(map);
        var streams = 0;
        for (var i = 0; i < 8; i++)
        {
            if (((value >> (i * 2)) & 3) != 3)
            {
                streams = i + 1;
            }
        }

        return streams;
    }

    private static BeaconDetails HtOperation(BeaconDetails d, ReadOnlySpan<byte> body, int primaryMhz, Width width)
    {
        var offset = body[1] & 3;
        if ((body[1] & 4) != 0 && offset is 1 or 3)
        {
            width.Offer(40, primaryMhz + (offset == 1 ? 10 : -10), primaryMhz);
        }

        return d with { Ht = true, PrimaryChannel = d.PrimaryChannel ?? body[0] };
    }

    private static BeaconDetails VhtOperation(BeaconDetails d, ReadOnlySpan<byte> body, int primaryMhz, Width width)
    {
        OfferVht(body, primaryMhz, width);
        return d with { Vht = true };
    }

    private static void OfferVht(ReadOnlySpan<byte> body, int primaryMhz, Width width)
    {
        int mode = body[0], first = body[1], second = body[2];
        if (mode == 1 && second != 0 && Math.Abs(second - first) == 8)
        {
            width.Offer(160, Frequency(second, primaryMhz), primaryMhz);
        }
        else if (mode is 1 or 3 && first != 0)
        {
            // 80 MHz, or the primary segment of 80+80 MHz.
            width.Offer(80, Frequency(first, primaryMhz), primaryMhz);
        }
        else if (mode == 2 && first != 0)
        {
            width.Offer(160, Frequency(first, primaryMhz), primaryMhz);
        }
    }

    private static BeaconDetails Extension(BeaconDetails d, ReadOnlySpan<byte> body, int primaryMhz, Width width)
    {
        var payload = body[1..];
        switch (body[0])
        {
            case 35 when payload.Length >= 19:
                // HE capabilities: 6 bytes MAC, 11 bytes PHY, then the receive map for up to 80 MHz.
                return d with { He = true, Streams = Math.Max(d.Streams, McsStreams(payload[17..])) };

            case 36 when payload.Length >= 6:
                HeOperation(payload, primaryMhz, width);
                return d with { He = true };

            case 106 when payload.Length >= 5:
                // EHT operation: parameters, 4 bytes MCS set, then control and two centre channels.
                if ((payload[0] & 1) != 0 && payload.Length >= 8)
                {
                    var code = payload[5] & 7;
                    var mhz = code <= 4 ? 20 << code : 0;
                    var channel = mhz >= 160 ? payload[7] : payload[6];
                    if (mhz > 20 && channel != 0)
                    {
                        width.Offer(mhz, Frequency(channel, primaryMhz), primaryMhz);
                    }
                }

                return d with { Eht = true };

            case 108:
                return d with { Eht = true };

            default:
                return d;
        }
    }

    private static void HeOperation(ReadOnlySpan<byte> payload, int primaryMhz, Width width)
    {
        var parameters = payload[0] | (payload[1] << 8) | (payload[2] << 16);
        var position = 6;
        if ((parameters & (1 << 14)) != 0)
        {
            if (payload.Length < position + 3)
            {
                return;
            }

            OfferVht(payload.Slice(position, 3), primaryMhz, width);
            position += 3;
        }

        if ((parameters & (1 << 15)) != 0)
        {
            position++;
        }

        // 6 GHz operation information: primary, control, two centre channels, minimum rate.
        if ((parameters & (1 << 17)) == 0 || payload.Length < position + 5)
        {
            return;
        }

        var code = payload[position + 1] & 3;
        var mhz = 20 << code;
        int first = payload[position + 2], second = payload[position + 3];
        var channel = code == 3 && second != 0 ? second : first;
        if (mhz > 20 && channel != 0)
        {
            width.Offer(mhz, Frequency(channel, primaryMhz), primaryMhz);
        }
    }

    private static BeaconDetails Vendor(BeaconDetails d, ReadOnlySpan<byte> body)
    {
        if (body.Length < 4 || !body[..3].SequenceEqual(MicrosoftOui))
        {
            return d;
        }

        return body[3] switch
        {
            1 => Security(d, body[4..], MicrosoftOui, rsn: false),
            4 => Wps(d, body[4..]),
            _ => d,
        };
    }

    /// <summary>The RSN element and the older WPA element share their layout.</summary>
    private static BeaconDetails Security(BeaconDetails d, ReadOnlySpan<byte> body, byte[] oui, bool rsn)
    {
        d = rsn ? d with { Rsn = true } : d with { Wpa = true };
        var authentication = d.Authentication.ToList();
        var ciphers = d.Ciphers.ToList();

        // Version (2), group cipher (4), then a counted list of pairwise ciphers and one of authentication suites.
        if (body.Length < 8)
        {
            return d;
        }

        var position = 6;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(body[position..]);
        position += 2;
        for (var i = 0; i < count && position + 4 <= body.Length; i++, position += 4)
        {
            if (body.Slice(position, 3).SequenceEqual(oui))
            {
                Add(ciphers, Cipher(body[position + 3]));
            }
        }

        if (position + 2 <= body.Length)
        {
            count = BinaryPrimitives.ReadUInt16LittleEndian(body[position..]);
            position += 2;
            for (var i = 0; i < count && position + 4 <= body.Length; i++, position += 4)
            {
                if (body.Slice(position, 3).SequenceEqual(oui))
                {
                    Add(authentication, Suite(body[position + 3]));
                }
            }
        }

        if (rsn && position + 2 <= body.Length)
        {
            var capabilities = BinaryPrimitives.ReadUInt16LittleEndian(body[position..]);
            d = d with { PmfRequired = (capabilities & 0x40) != 0, PmfCapable = (capabilities & 0x80) != 0 };
        }

        return d with { Authentication = authentication, Ciphers = ciphers };
    }

    private static void Add(List<string> list, string? value)
    {
        if (value is not null && !list.Contains(value))
        {
            list.Add(value);
        }
    }

    private static string? Cipher(int type) => type switch
    {
        1 => "WEP-40",
        2 => "TKIP",
        4 => "CCMP-128",
        5 => "WEP-104",
        8 => "GCMP-128",
        9 => "GCMP-256",
        10 => "CCMP-256",
        _ => null,
    };

    private static string? Suite(int type) => type switch
    {
        1 => "802.1X",
        2 => "PSK",
        3 => "FT-802.1X",
        4 => "FT-PSK",
        5 => "802.1X-SHA256",
        6 => "PSK-SHA256",
        8 => "SAE",
        9 => "FT-SAE",
        11 => "802.1X-SuiteB",
        12 => "802.1X-SuiteB-192",
        13 => "FT-802.1X-SHA384",
        18 => "OWE",
        24 => "SAE-EXT",
        25 => "FT-SAE-EXT",
        _ => null,
    };

    /// <summary>Wi-Fi Protected Setup: attributes of a 2 byte type, a 2 byte length and a value, big endian.</summary>
    private static BeaconDetails Wps(BeaconDetails d, ReadOnlySpan<byte> body)
    {
        d = d with { Wps = true };
        while (body.Length >= 4)
        {
            var type = BinaryPrimitives.ReadUInt16BigEndian(body);
            var length = BinaryPrimitives.ReadUInt16BigEndian(body[2..]);
            if (length > body.Length - 4)
            {
                break;
            }

            var value = body.Slice(4, length);
            body = body[(4 + length)..];
            d = type switch
            {
                0x1057 when value.Length >= 1 => d with { WpsSetupLocked = value[0] != 0 },
                0x1021 => d with { WpsManufacturer = Text(value) ?? d.WpsManufacturer },
                0x1023 => d with { WpsModel = Text(value) ?? d.WpsModel },
                0x1011 => d with { WpsDeviceName = Text(value) ?? d.WpsDeviceName },
                _ => d,
            };
        }

        return d;
    }

    private static string? Text(ReadOnlySpan<byte> value)
    {
        var text = Encoding.UTF8.GetString(value[..Math.Min(value.Length, MaxText)]);
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }
}
