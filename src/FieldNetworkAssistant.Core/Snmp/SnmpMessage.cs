using System.Security.Cryptography;
using System.Text;

namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>One object and its value, still in encoded form.</summary>
public sealed record SnmpVarBind(string Oid, byte Tag, byte[] Content)
{
    public bool HasValue => Tag is not (BerTag.Null or BerTag.NoSuchObject or BerTag.NoSuchInstance or BerTag.EndOfMibView);

    /// <summary>The value as a whole number, when it is one.</summary>
    public long? Number => Tag switch
    {
        BerTag.Integer when Content.Length is > 0 and <= 8 => BerReader.ToSigned(Content),
        BerTag.Counter32 or BerTag.Gauge32 or BerTag.TimeTicks when Content.Length is > 0 and <= 5 => (long)BerReader.ToUnsigned(Content),
        _ => null,
    };

    /// <summary>
    /// The value as text from an unknown device: one line, no control characters, limited length. Null when there is
    /// no text.
    /// </summary>
    public string? Text
    {
        get
        {
            string text;
            if (Tag == BerTag.OctetString)
            {
                text = Encoding.UTF8.GetString(Content);
            }
            else if (Tag == BerTag.ObjectIdentifier)
            {
                try
                {
                    text = BerReader.DecodeOid(Content);
                }
                catch (SnmpFormatException)
                {
                    return null;
                }
            }
            else
            {
                return null;
            }

            var clean = new StringBuilder();
            foreach (var c in text.TakeWhile(_ => clean.Length < 1024))
            {
                if (!char.IsControl(c))
                {
                    clean.Append(c);
                }
                else if (c is '\r' or '\n' or '\t' && clean.Length > 0 && clean[^1] != ' ')
                {
                    clean.Append(' ');
                }
            }

            var result = clean.ToString().Trim();
            return result.Length == 0 ? null : result;
        }
    }
}

public sealed record SnmpPdu(byte Type, int RequestId, int ErrorStatus, int ErrorIndex, IReadOnlyList<SnmpVarBind> Bindings)
{
    // A bulk answer holds many rows; the datagram size limits it long before this.
    private const int MaxBindings = 4096;

    public static SnmpPdu Get(int requestId, IEnumerable<string> oids) => Request(BerTag.GetRequest, requestId, 0, 0, oids);

    /// <summary>Asks for the object that follows each of the given ones.</summary>
    public static SnmpPdu GetNext(int requestId, IEnumerable<string> oids) => Request(BerTag.GetNextRequest, requestId, 0, 0, oids);

    /// <summary>
    /// Asks for up to <paramref name="maxRepetitions"/> following objects of each repeated one (SNMPv2c and v3). The
    /// two numbers travel where other requests carry the error status and index.
    /// </summary>
    public static SnmpPdu GetBulk(int requestId, int nonRepeaters, int maxRepetitions, IEnumerable<string> oids) =>
        Request(BerTag.GetBulkRequest, requestId, nonRepeaters, maxRepetitions, oids);

    private static SnmpPdu Request(byte type, int requestId, int first, int second, IEnumerable<string> oids) =>
        new(type, requestId, first, second, oids.Select(o => new SnmpVarBind(o, BerTag.Null, [])).ToList());

    public byte[] Encode() => Ber.Wrap(
        Type,
        Ber.Integer(RequestId),
        Ber.Integer(ErrorStatus),
        Ber.Integer(ErrorIndex),
        Ber.Sequence([.. Bindings.Select(b => Ber.Sequence(Ber.Oid(b.Oid), Ber.Wrap(b.Tag, b.Content)))]));

    public static SnmpPdu Read(BerReader reader, byte[] data)
    {
        var type = reader.PeekTag();
        if ((type & 0xE0) != 0xA0)
        {
            throw new SnmpFormatException("The message carries no protocol data unit.");
        }

        var pdu = reader.Enter(type);
        var requestId = (int)pdu.Integer();
        var status = (int)pdu.Integer();
        var index = (int)pdu.Integer();
        var list = pdu.Enter();
        var bindings = new List<SnmpVarBind>();
        while (list.HasMore && bindings.Count < MaxBindings)
        {
            var binding = list.Enter();
            var oid = binding.Oid();
            var (tag, offset, length) = binding.Next();
            bindings.Add(new(oid, tag, data.AsSpan(offset, length).ToArray()));
        }

        return new(type, requestId, status, index, bindings);
    }
}

/// <summary>An SNMPv1/v2c message: a community string in readable form and the data.</summary>
public sealed record SnmpCommunityMessage(int Version, byte[] Community, SnmpPdu Pdu)
{
    public const int Version1 = 0;
    public const int Version2c = 1;

    public byte[] Encode() => Ber.Sequence(Ber.Integer(Version), Ber.Octets(Community), Pdu.Encode());

    public static SnmpCommunityMessage Parse(byte[] data)
    {
        var message = new BerReader(data).Enter();
        var version = (int)message.Integer();
        if (version is not (Version1 or Version2c))
        {
            throw new SnmpFormatException("Not an SNMP version 1 or 2c message.");
        }

        var community = message.Octets();
        return new(version, community, SnmpPdu.Read(message, data));
    }
}

/// <summary>An SNMPv3 message with the user-based security model.</summary>
public sealed record SnmpV3Message
{
    public const byte AuthFlag = 0x01;
    public const byte PrivFlag = 0x02;
    public const byte ReportableFlag = 0x04;

    private const int SecurityModel = 3;
    private const int MaxMessageSize = 65507;

    public int MessageId { get; init; }

    public byte Flags { get; init; }

    public byte[] EngineId { get; init; } = [];

    public int Boots { get; init; }

    public int Time { get; init; }

    public byte[] UserName { get; init; } = [];

    public byte[] AuthParameters { get; init; } = [];

    /// <summary>Where the authentication code lies in the encoded message; it is computed with these bytes zeroed.</summary>
    public int AuthOffset { get; init; }

    public byte[] PrivParameters { get; init; } = [];

    /// <summary>The scoped data: readable, or encrypted when <see cref="PrivFlag"/> is set.</summary>
    public byte[] Data { get; init; } = [];

    public bool IsAuthenticated => (Flags & AuthFlag) != 0;

    public bool IsEncrypted => (Flags & PrivFlag) != 0;

    public static byte[] ScopedData(byte[] contextEngineId, byte[] contextName, SnmpPdu pdu) =>
        Ber.Sequence(Ber.Octets(contextEngineId), Ber.Octets(contextName), pdu.Encode());

    public static SnmpPdu ReadScopedData(byte[] data)
    {
        var scoped = new BerReader(data).Enter();
        scoped.Octets();
        scoped.Octets();
        return SnmpPdu.Read(scoped, data);
    }

    /// <summary>Encodes the message and signs it when a key is given.</summary>
    public byte[] Encode(SnmpAuthProtocol auth = SnmpAuthProtocol.None, byte[]? authKey = null)
    {
        var signed = IsAuthenticated && authKey is not null;
        var parameters = Ber.Octets(Ber.Sequence(
            Ber.Octets(EngineId),
            Ber.Integer(Boots),
            Ber.Integer(Time),
            Ber.Octets(UserName),
            Ber.Octets(signed ? new byte[SnmpSecurity.MacLength(auth)] : AuthParameters),
            Ber.Octets(PrivParameters)));
        var message = Ber.Sequence(
            Ber.Integer(3),
            Ber.Sequence(Ber.Integer(MessageId), Ber.Integer(MaxMessageSize), Ber.Octets([Flags]), Ber.Integer(SecurityModel)),
            parameters,
            IsEncrypted ? Ber.Octets(Data) : Data);
        if (signed)
        {
            var offset = Parse(message).AuthOffset;
            SnmpSecurity.Mac(auth, authKey!, message).CopyTo(message, offset);
        }

        return message;
    }

    /// <summary>True when the authentication code of a received message fits the key. Compared in constant time.</summary>
    public bool Verify(byte[] raw, SnmpAuthProtocol auth, byte[] authKey)
    {
        if (!IsAuthenticated || AuthParameters.Length != SnmpSecurity.MacLength(auth))
        {
            return false;
        }

        var copy = raw.ToArray();
        Array.Clear(copy, AuthOffset, AuthParameters.Length);
        return CryptographicOperations.FixedTimeEquals(SnmpSecurity.Mac(auth, authKey, copy), AuthParameters);
    }

    public static SnmpV3Message Parse(byte[] raw)
    {
        var message = new BerReader(raw).Enter();
        if (message.Integer() != 3)
        {
            throw new SnmpFormatException("Not an SNMP version 3 message.");
        }

        var header = message.Enter();
        var id = (int)header.Integer();
        header.Integer();
        var flags = header.Octets();
        if (flags.Length != 1 || header.Integer() != SecurityModel)
        {
            throw new SnmpFormatException("The security model is not supported.");
        }

        var (tag, offset, length) = message.Next();
        if (tag != BerTag.OctetString)
        {
            throw new SnmpFormatException("The security parameters are missing.");
        }

        // The parameters are a sequence wrapped in an octet string; read them where they lie to learn the offsets.
        var inner = new BerReader(raw.AsSpan(offset, length).ToArray()).Enter();
        var engine = inner.Octets();
        var boots = (int)inner.Integer();
        var time = (int)inner.Integer();
        var user = inner.Octets();
        var (authTag, authStart, authLength) = inner.Next();
        var privacy = inner.Octets();
        if (authTag != BerTag.OctetString)
        {
            throw new SnmpFormatException("The security parameters are invalid.");
        }

        var authOffset = offset + authStart;
        var (dataTag, dataOffset, dataLength) = message.Next();
        var encrypted = (flags[0] & PrivFlag) != 0;
        if (dataTag != (encrypted ? BerTag.OctetString : BerTag.Sequence))
        {
            throw new SnmpFormatException("The data part is invalid.");
        }

        // Readable data keeps its own header so that it can be decoded like decrypted data.
        var data = encrypted
            ? raw.AsSpan(dataOffset, dataLength).ToArray()
            : Ber.Sequence(raw.AsSpan(dataOffset, dataLength).ToArray());

        return new SnmpV3Message
        {
            MessageId = id,
            Flags = flags[0],
            EngineId = engine,
            Boots = boots,
            Time = time,
            UserName = user,
            AuthParameters = raw.AsSpan(authOffset, authLength).ToArray(),
            AuthOffset = authOffset,
            PrivParameters = privacy,
            Data = data,
        };
    }
}
