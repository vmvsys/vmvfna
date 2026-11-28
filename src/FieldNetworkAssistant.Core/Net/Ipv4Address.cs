using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FieldNetworkAssistant.Core.Net;

/// <summary>IPv4 address stored in host order so that arithmetic and sorting are natural.</summary>
[JsonConverter(typeof(Ipv4AddressJsonConverter))]
public readonly record struct Ipv4Address(uint Value) : IComparable<Ipv4Address>
{
    public static readonly Ipv4Address Any = new(0);

    public static Ipv4Address FromBytes(ReadOnlySpan<byte> bytes) => new(BinaryPrimitives.ReadUInt32BigEndian(bytes));

    public static Ipv4Address FromIPAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("Not an IPv4 address.", nameof(address));
        }

        return FromBytes(address.GetAddressBytes());
    }

    /// <summary>
    /// Strict dotted-quad parser. <see cref="IPAddress.TryParse(string, out IPAddress)"/> is not used because it
    /// silently accepts forms such as "10.1" or octal-looking octets.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv4Address address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Trim().Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        uint value = 0;
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3 || (part.Length > 1 && part[0] == '0'))
            {
                return false;
            }

            var octet = 0;
            foreach (var c in part)
            {
                if (!char.IsAsciiDigit(c))
                {
                    return false;
                }

                octet = (octet * 10) + (c - '0');
            }

            if (octet > 255)
            {
                return false;
            }

            value = (value << 8) | (uint)octet;
        }

        address = new Ipv4Address(value);
        return true;
    }

    public static Ipv4Address Parse(string text) =>
        TryParse(text, out var address) ? address : throw new FormatException($"Invalid IPv4 address: '{text}'.");

    public byte[] GetBytes()
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, Value);
        return bytes;
    }

    public IPAddress ToIPAddress() => new(GetBytes());

    /// <summary>169.254.0.0/16 (APIPA / IPv4 link-local).</summary>
    public bool IsLinkLocal => (Value & 0xFFFF0000u) == 0xA9FE0000u;

    public bool IsLoopback => (Value >> 24) == 127;

    public bool IsMulticast => (Value >> 28) == 0xE;

    /// <summary>True for RFC 1918 private ranges.</summary>
    public bool IsPrivate =>
        (Value >> 24) == 10 || (Value & 0xFFF00000u) == 0xAC100000u || (Value & 0xFFFF0000u) == 0xC0A80000u;

    /// <summary>True when the address may be assigned to a host (not 0/8, loopback, multicast, reserved, link-local).</summary>
    public bool IsAssignableUnicast => (Value >> 24) != 0 && (Value >> 28) < 0xE && !IsLoopback && !IsLinkLocal;

    public int CompareTo(Ipv4Address other) => Value.CompareTo(other.Value);

    public override string ToString() =>
        $"{Value >> 24}.{(Value >> 16) & 255}.{(Value >> 8) & 255}.{Value & 255}";
}

public sealed class Ipv4AddressJsonConverter : JsonConverter<Ipv4Address>
{
    public override Ipv4Address Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Ipv4Address.TryParse(reader.GetString(), out var address)
            ? address
            : throw new JsonException("Invalid IPv4 address.");

    public override void Write(Utf8JsonWriter writer, Ipv4Address value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
