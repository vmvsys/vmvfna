using System.Globalization;
using System.Text;
using System.Text.Json;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>One named object of a MIB.</summary>
/// <param name="Values">Names of the numbers an enumerated object takes.</param>
/// <param name="Format">"mac" for octet strings that hold an address.</param>
public sealed record MibObject(string Oid, string Name, string Module, IReadOnlyDictionary<string, string>? Values = null, string? Format = null);

/// <summary>A ready-made set of subtrees to read together.</summary>
public sealed record MibProfile(string Id, string En, string Ru, IReadOnlyList<string> Roots);

internal sealed record MibFile(int Version, List<MibObject>? Objects, List<MibProfile>? Profiles);

/// <summary>
/// Names for object identifiers and the way their values are shown. The definitions are data: the built-in set can be
/// extended or overridden with a file of the same shape, without changing the program.
/// </summary>
public sealed class SnmpMib
{
    public const int FileVersion = 1;
    public const int MaxFileBytes = 4 * 1024 * 1024;
    private const string EmbeddedName = "snmp-mibs.json";

    private readonly Dictionary<string, MibObject> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MibObject> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MibProfile> _profiles = [];

    private static readonly Lazy<SnmpMib> Embedded = new(() => Load(null));

    public static SnmpMib BuiltIn => Embedded.Value;

    public IReadOnlyCollection<MibObject> Objects => _objects.Values;

    public IReadOnlyList<MibProfile> Profiles => _profiles;

    /// <summary>What was wrong with the user's file; the built-in definitions stay usable.</summary>
    public string? UserFileProblem { get; private set; }

    /// <summary>The built-in definitions, followed by those of the user's file when it exists.</summary>
    public static SnmpMib Load(string? userFile)
    {
        var mib = new SnmpMib();
        using (var stream = typeof(SnmpMib).Assembly.GetManifestResourceStream(EmbeddedName)
            ?? throw new InvalidOperationException("The built-in MIB definitions are missing."))
        {
            mib.Merge(stream);
        }

        if (userFile is not null && File.Exists(userFile))
        {
            try
            {
                using var stream = File.OpenRead(userFile);
                if (stream.Length > MaxFileBytes)
                {
                    throw new InvalidDataException("the file is too large");
                }

                mib.Merge(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                mib.UserFileProblem = ex.Message;
            }
        }

        return mib;
    }

    /// <summary>Adds definitions; an object or profile with a known identifier replaces the earlier one.</summary>
    /// <exception cref="InvalidDataException">Nothing of the file is used.</exception>
    public void Merge(Stream json)
    {
        var file = JsonSerializer.Deserialize<MibFile>(json, JsonDefaults.Options);
        if (file is null || file.Version != FileVersion)
        {
            throw new InvalidDataException($"expected \"version\": {FileVersion}");
        }

        var objects = file.Objects ?? [];
        var profiles = file.Profiles ?? [];
        foreach (var item in objects)
        {
            if (item is null || Oid.Parse(item.Oid) is null || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 128)
            {
                throw new InvalidDataException($"an object needs an identifier and a name: {item?.Oid} {item?.Name}");
            }
        }

        foreach (var profile in profiles)
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.En)
                || profile.Roots is not { Count: > 0 and <= 64 } || profile.Roots.Any(r => Oid.Parse(r) is null))
            {
                throw new InvalidDataException($"a profile needs an id, an English name and identifiers: {profile?.Id}");
            }
        }

        foreach (var item in objects)
        {
            var clean = item with { Oid = item.Oid.TrimStart('.'), Module = item.Module ?? string.Empty };
            _objects[clean.Oid] = clean;
            _names[clean.Name] = clean;
        }

        foreach (var profile in profiles)
        {
            var clean = profile with { Ru = string.IsNullOrWhiteSpace(profile.Ru) ? profile.En : profile.Ru, Roots = profile.Roots.Select(r => r.TrimStart('.')).ToList() };
            var known = _profiles.FindIndex(p => p.Id == clean.Id);
            if (known >= 0)
            {
                _profiles[known] = clean;
            }
            else
            {
                _profiles.Add(clean);
            }
        }
    }

    /// <summary>The identifier of a name ("ifDescr" or "ifDescr.3"), or the text itself when it is a number.</summary>
    public string? Resolve(string? text)
    {
        text = text?.Trim().TrimStart('.');
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (char.IsAsciiDigit(text[0]))
        {
            return Oid.Parse(text) is null ? null : text;
        }

        var dot = text.IndexOf('.');
        var name = dot < 0 ? text : text[..dot];
        if (!_names.TryGetValue(name, out var item))
        {
            return null;
        }

        var full = dot < 0 ? item.Oid : item.Oid + text[dot..];
        return Oid.Parse(full) is null ? null : full;
    }

    /// <summary>The definition that covers an identifier and the numbers that follow it.</summary>
    public (MibObject? Object, string Instance) Find(string oid)
    {
        var candidate = oid;
        while (true)
        {
            if (_objects.TryGetValue(candidate, out var item))
            {
                return (item, candidate.Length == oid.Length ? string.Empty : oid[(candidate.Length + 1)..]);
            }

            var dot = candidate.LastIndexOf('.');
            if (dot <= 0)
            {
                return (null, string.Empty);
            }

            candidate = candidate[..dot];
        }
    }

    /// <summary>"ifDescr.3" for a known object, otherwise the numbers.</summary>
    public string Name(string oid)
    {
        var (item, instance) = Find(oid);
        return item is null ? oid : instance.Length == 0 ? item.Name : $"{item.Name}.{instance}";
    }

    /// <summary>The type of a value, as the protocol names it.</summary>
    public static string TypeName(byte tag) => tag switch
    {
        BerTag.Integer => "INTEGER",
        BerTag.OctetString => "OCTET STRING",
        BerTag.Null => "NULL",
        BerTag.ObjectIdentifier => "OBJECT IDENTIFIER",
        BerTag.IpAddress => "IpAddress",
        BerTag.Counter32 => "Counter32",
        BerTag.Gauge32 => "Gauge32",
        BerTag.TimeTicks => "TimeTicks",
        BerTag.Opaque => "Opaque",
        BerTag.Counter64 => "Counter64",
        BerTag.NoSuchObject => "noSuchObject",
        BerTag.NoSuchInstance => "noSuchInstance",
        BerTag.EndOfMibView => "endOfMibView",
        _ => string.Create(CultureInfo.InvariantCulture, $"0x{tag:X2}"),
    };

    /// <summary>A value as text: names of enumerated numbers, addresses, durations, and hexadecimal for binary data.</summary>
    public string Format(SnmpVarBind binding)
    {
        var (item, _) = Find(binding.Oid);
        var content = binding.Content;
        switch (binding.Tag)
        {
            case BerTag.Integer or BerTag.Counter32 or BerTag.Gauge32 when binding.Number is { } number:
                var text = number.ToString(CultureInfo.InvariantCulture);
                return item?.Values is { } values && values.TryGetValue(text, out var label) ? $"{label} ({text})" : text;

            case BerTag.Counter64 when content.Length is > 0 and <= 9:
                return Unsigned(content);

            case BerTag.TimeTicks when binding.Number is { } ticks and >= 0:
                var time = TimeSpan.FromMilliseconds(ticks * 10d);
                return string.Create(CultureInfo.InvariantCulture, $"{time.Days}d {time.Hours:00}:{time.Minutes:00}:{time.Seconds:00} ({ticks})");

            case BerTag.IpAddress when content.Length == 4:
                return string.Join('.', content);

            case BerTag.ObjectIdentifier:
                return binding.Text is { } oid ? Name(oid) is var name && name != oid ? $"{name} ({oid})" : oid : Hex(content);

            case BerTag.OctetString:
                if (content.Length == 0)
                {
                    return string.Empty;
                }

                if (item?.Format == "mac" && content.Length == 6)
                {
                    return MacAddress.FromBytes(content).ToString();
                }

                return IsPrintable(content) ? binding.Text ?? Hex(content) : Hex(content);

            default:
                return binding.HasValue ? Hex(content) : TypeName(binding.Tag);
        }
    }

    private static string Unsigned(byte[] content)
    {
        try
        {
            return BerReader.ToUnsigned(content).ToString(CultureInfo.InvariantCulture);
        }
        catch (SnmpFormatException)
        {
            return Hex(content);
        }
    }

    /// <summary>Text in UTF-8 without control characters other than line breaks and tabs; a final zero is allowed.</summary>
    internal static bool IsPrintable(ReadOnlySpan<byte> content)
    {
        if (content.Length > 0 && content[^1] == 0)
        {
            content = content[..^1];
        }

        if (content.Length == 0)
        {
            return false;
        }

        try
        {
            var text = new UTF8Encoding(false, true).GetString(content);
            return text.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t');
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>At most 256 bytes, as "AA:BB:CC".</summary>
    internal static string Hex(ReadOnlySpan<byte> content)
    {
        var shown = content.Length > 256 ? content[..256] : content;
        var text = string.Join(':', Convert.ToHexString(shown).Chunk(2).Select(c => new string(c)));
        return content.Length > 256 ? text + "..." : text;
    }
}
