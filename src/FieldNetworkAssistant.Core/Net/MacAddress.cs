using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FieldNetworkAssistant.Core.Net;

/// <summary>48-bit MAC address.</summary>
[JsonConverter(typeof(MacAddressJsonConverter))]
public readonly record struct MacAddress(ulong Value)
{
    public static MacAddress FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 6)
        {
            throw new ArgumentException("A MAC address has 6 bytes.", nameof(bytes));
        }

        ulong value = 0;
        foreach (var b in bytes)
        {
            value = (value << 8) | b;
        }

        return new MacAddress(value);
    }

    /// <summary>Accepts AA:BB:CC:DD:EE:FF, AA-BB-CC-DD-EE-FF, aabb.ccdd.eeff and AABBCCDDEEFF.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out MacAddress mac)
    {
        mac = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var hex = string.Concat(text.Trim().Where(c => c is not (':' or '-' or '.')));
        if (hex.Length != 12
            || !ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        mac = new MacAddress(value);
        return true;
    }

    public static MacAddress Parse(string text) =>
        TryParse(text, out var mac) ? mac : throw new FormatException($"Invalid MAC address: '{text}'.");

    public bool IsZero => Value == 0;

    public bool IsMulticast => (Value & 0x010000000000UL) != 0;

    public bool IsLocallyAdministered => (Value & 0x020000000000UL) != 0;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Value >> 40 & 255:X2}:{Value >> 32 & 255:X2}:{Value >> 24 & 255:X2}:{Value >> 16 & 255:X2}:{Value >> 8 & 255:X2}:{Value & 255:X2}");
}

public sealed class MacAddressJsonConverter : JsonConverter<MacAddress>
{
    public override MacAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        MacAddress.TryParse(reader.GetString(), out var mac) ? mac : throw new JsonException("Invalid MAC address.");

    public override void Write(Utf8JsonWriter writer, MacAddress value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
