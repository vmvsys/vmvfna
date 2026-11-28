using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FieldNetworkAssistant.Core.Net;

/// <summary>An IPv4 network in CIDR form. <see cref="Network"/> is always masked to the prefix.</summary>
[JsonConverter(typeof(Ipv4SubnetJsonConverter))]
public readonly record struct Ipv4Subnet
{
    public Ipv4Subnet(Ipv4Address address, int prefixLength)
    {
        if (prefixLength is < 0 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "Prefix length must be 0..32.");
        }

        PrefixLength = prefixLength;
        Network = new Ipv4Address(address.Value & MaskFor(prefixLength));
    }

    public Ipv4Address Network { get; }

    public int PrefixLength { get; }

    public Ipv4Address Mask => new(MaskFor(PrefixLength));

    public Ipv4Address Broadcast => new(Network.Value | ~MaskFor(PrefixLength));

    /// <summary>Total number of addresses in the block.</summary>
    public long Size => 1L << (32 - PrefixLength);

    /// <summary>Number of assignable host addresses (/31 and /32 are treated as point-to-point / host).</summary>
    public long HostCount => PrefixLength >= 31 ? Size : Size - 2;

    public Ipv4Address FirstHost => PrefixLength >= 31 ? Network : new Ipv4Address(Network.Value + 1);

    public Ipv4Address LastHost => PrefixLength >= 31 ? Broadcast : new Ipv4Address(Broadcast.Value - 1);

    public static uint MaskFor(int prefixLength) => prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);

    public static bool TryPrefixFromMask(Ipv4Address mask, out int prefixLength)
    {
        prefixLength = System.Numerics.BitOperations.PopCount(mask.Value);
        return MaskFor(prefixLength) == mask.Value;
    }

    public bool Contains(Ipv4Address address) => (address.Value & MaskFor(PrefixLength)) == Network.Value;

    /// <summary>True when the address is a usable host address inside this subnet.</summary>
    public bool ContainsHost(Ipv4Address address) =>
        address.Value >= FirstHost.Value && address.Value <= LastHost.Value;

    public bool Overlaps(Ipv4Subnet other)
    {
        var mask = MaskFor(Math.Min(PrefixLength, other.PrefixLength));
        return (Network.Value & mask) == (other.Network.Value & mask);
    }

    public IEnumerable<Ipv4Address> Hosts()
    {
        var last = LastHost.Value;
        for (var value = FirstHost.Value; ; value++)
        {
            yield return new Ipv4Address(value);
            if (value == last)
            {
                yield break;
            }
        }
    }

    /// <summary>Parses "a.b.c.d/n". Host bits are masked off.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, out Ipv4Subnet subnet)
    {
        subnet = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = text.Trim().Split('/');
        if (parts.Length != 2
            || !Ipv4Address.TryParse(parts[0], out var address)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix > 32)
        {
            return false;
        }

        subnet = new Ipv4Subnet(address, prefix);
        return true;
    }

    public static Ipv4Subnet Parse(string text) =>
        TryParse(text, out var subnet) ? subnet : throw new FormatException($"Invalid subnet: '{text}'.");

    public override string ToString() => $"{Network}/{PrefixLength}";
}

public sealed class Ipv4SubnetJsonConverter : JsonConverter<Ipv4Subnet>
{
    public override Ipv4Subnet Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Ipv4Subnet.TryParse(reader.GetString(), out var subnet)
            ? subnet
            : throw new JsonException("Invalid IPv4 subnet.");

    public override void Write(Utf8JsonWriter writer, Ipv4Subnet value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
