using System.Globalization;
using System.Text;

namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>A message that is not well-formed SNMP.</summary>
public sealed class SnmpFormatException(string message) : Exception(message);

/// <summary>The few value types of the Basic Encoding Rules that SNMP uses.</summary>
public static class BerTag
{
    public const byte Integer = 0x02;
    public const byte OctetString = 0x04;
    public const byte Null = 0x05;
    public const byte ObjectIdentifier = 0x06;
    public const byte Sequence = 0x30;

    public const byte IpAddress = 0x40;
    public const byte Counter32 = 0x41;
    public const byte Gauge32 = 0x42;
    public const byte TimeTicks = 0x43;
    public const byte Opaque = 0x44;
    public const byte Counter64 = 0x46;

    public const byte NoSuchObject = 0x80;
    public const byte NoSuchInstance = 0x81;
    public const byte EndOfMibView = 0x82;

    public const byte GetRequest = 0xA0;
    public const byte GetNextRequest = 0xA1;
    public const byte Response = 0xA2;
    public const byte GetBulkRequest = 0xA5;
    public const byte Report = 0xA8;
}

/// <summary>Builds encodings from the inside out.</summary>
public static class Ber
{
    public static byte[] Wrap(byte tag, params byte[][] parts)
    {
        var length = parts.Sum(p => p.Length);
        var header = Length(length);
        var result = new byte[1 + header.Length + length];
        result[0] = tag;
        header.CopyTo(result, 1);
        var offset = 1 + header.Length;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }

    public static byte[] Sequence(params byte[][] parts) => Wrap(BerTag.Sequence, parts);

    public static byte[] Integer(long value, byte tag = BerTag.Integer)
    {
        // Two's complement, as short as the value allows.
        var bytes = new List<byte>();
        do
        {
            bytes.Insert(0, (byte)value);
            value >>= 8;
        }
        while (!((value == 0 && (bytes[0] & 0x80) == 0) || (value == -1 && (bytes[0] & 0x80) != 0)));

        return Wrap(tag, [.. bytes]);
    }

    public static byte[] Octets(byte[] value) => Wrap(BerTag.OctetString, value);

    public static byte[] Octets(string value) => Octets(Encoding.UTF8.GetBytes(value));

    public static byte[] Null(byte tag = BerTag.Null) => [tag, 0];

    public static byte[] Oid(string dotted)
    {
        var numbers = dotted.TrimStart('.').Split('.').Select(p => uint.Parse(p, NumberStyles.None, CultureInfo.InvariantCulture)).ToList();
        if (numbers.Count < 2 || numbers[0] > 2 || (numbers[0] < 2 && numbers[1] > 39))
        {
            throw new ArgumentException("Not an object identifier.", nameof(dotted));
        }

        var bytes = new List<byte>();
        Append(bytes, ((ulong)numbers[0] * 40) + numbers[1]);
        foreach (var number in numbers.Skip(2))
        {
            Append(bytes, number);
        }

        return Wrap(BerTag.ObjectIdentifier, [.. bytes]);

        static void Append(List<byte> target, ulong number)
        {
            var start = target.Count;
            target.Add((byte)(number & 0x7F));
            while ((number >>= 7) != 0)
            {
                target.Insert(start, (byte)(0x80 | (number & 0x7F)));
            }
        }
    }

    private static byte[] Length(int length) => length switch
    {
        < 0x80 => [(byte)length],
        <= 0xFF => [0x81, (byte)length],
        <= 0xFFFF => [0x82, (byte)(length >> 8), (byte)length],
        _ => [0x83, (byte)(length >> 16), (byte)(length >> 8), (byte)length],
    };
}

/// <summary>
/// Reads values one after another. The data comes from an unknown device, so every length is checked against what
/// is actually there.
/// </summary>
public sealed class BerReader
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _position;

    public BerReader(byte[] data)
        : this(data, 0, data.Length)
    {
    }

    private BerReader(byte[] data, int start, int end)
    {
        _data = data;
        _position = start;
        _end = end;
    }

    public bool HasMore => _position < _end;

    public byte PeekTag() => HasMore ? _data[_position] : throw new SnmpFormatException("The message ends too early.");

    /// <summary>Reads one value and returns where its content lies in the message.</summary>
    public (byte Tag, int Offset, int Length) Next()
    {
        var tag = PeekTag();
        _position++;
        if (!HasMore)
        {
            throw new SnmpFormatException("The message ends too early.");
        }

        int length = _data[_position++];
        if (length >= 0x80)
        {
            var count = length & 0x7F;
            if (count is 0 or > 3 || _position + count > _end)
            {
                throw new SnmpFormatException("A length is invalid.");
            }

            length = 0;
            for (var i = 0; i < count; i++)
            {
                length = (length << 8) | _data[_position++];
            }
        }

        if (length > _end - _position)
        {
            throw new SnmpFormatException("A value is longer than the message.");
        }

        var offset = _position;
        _position += length;
        return (tag, offset, length);
    }

    public BerReader Enter(byte expected = BerTag.Sequence)
    {
        var (tag, offset, length) = Next();
        return tag == expected ? new BerReader(_data, offset, offset + length) : throw Unexpected(tag, expected);
    }

    public long Integer()
    {
        var (tag, offset, length) = Next();
        return tag == BerTag.Integer ? ToSigned(_data.AsSpan(offset, length)) : throw Unexpected(tag, BerTag.Integer);
    }

    public byte[] Octets()
    {
        var (tag, offset, length) = Next();
        return tag == BerTag.OctetString ? _data.AsSpan(offset, length).ToArray() : throw Unexpected(tag, BerTag.OctetString);
    }

    public string Oid()
    {
        var (tag, offset, length) = Next();
        return tag == BerTag.ObjectIdentifier ? DecodeOid(_data.AsSpan(offset, length)) : throw Unexpected(tag, BerTag.ObjectIdentifier);
    }

    public static long ToSigned(ReadOnlySpan<byte> content)
    {
        if (content.Length is 0 or > 8)
        {
            throw new SnmpFormatException("A number is invalid.");
        }

        long value = (sbyte)content[0];
        foreach (var b in content[1..])
        {
            value = (value << 8) | b;
        }

        return value;
    }

    /// <summary>Counters and ticks, which devices may send with or without a leading zero.</summary>
    public static ulong ToUnsigned(ReadOnlySpan<byte> content)
    {
        if (content.Length is 0 or > 9 || (content.Length == 9 && content[0] != 0))
        {
            throw new SnmpFormatException("A number is invalid.");
        }

        ulong value = 0;
        foreach (var b in content)
        {
            value = (value << 8) | b;
        }

        return value;
    }

    public static string DecodeOid(ReadOnlySpan<byte> content)
    {
        if (content.Length is 0 or > 512)
        {
            throw new SnmpFormatException("An object identifier is invalid.");
        }

        var text = new StringBuilder();
        ulong number = 0;
        var first = true;
        for (var i = 0; i < content.Length; i++)
        {
            if (number > uint.MaxValue)
            {
                throw new SnmpFormatException("An object identifier is invalid.");
            }

            number = (number << 7) | (uint)(content[i] & 0x7F);
            if ((content[i] & 0x80) != 0)
            {
                if (i == content.Length - 1)
                {
                    throw new SnmpFormatException("An object identifier is incomplete.");
                }

                continue;
            }

            if (first)
            {
                var arc = Math.Min(number / 40, 2);
                text.Append(CultureInfo.InvariantCulture, $"{arc}.{number - (arc * 40)}");
                first = false;
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture, $".{number}");
            }

            number = 0;
        }

        return text.ToString();
    }

    private static SnmpFormatException Unexpected(byte actual, byte expected) =>
        new(string.Create(CultureInfo.InvariantCulture, $"Expected value type 0x{expected:X2}, found 0x{actual:X2}."));
}
