using System.Globalization;
using System.IO.Compression;
using System.Text;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Vendors;

/// <summary>One IEEE assignment: the top <paramref name="Bits"/> bits of a MAC address.</summary>
public sealed record VendorEntry(int Bits, ulong Prefix, string Name);

public enum VendorMatch
{
    Registered,
    LocallyAdministered,
    Multicast,
    Unknown,
    DatabaseUnavailable,
}

public sealed record VendorLookup(VendorMatch Match, string? Name = null, int PrefixBits = 0)
{
    public string Display => Match switch
    {
        VendorMatch.Registered => Name!,
        VendorMatch.LocallyAdministered => "Unknown (locally administered / randomized MAC)",
        VendorMatch.Multicast => "Multicast address",
        VendorMatch.DatabaseUnavailable => "Vendor database not available",
        _ => "Unknown vendor",
    };
}

public sealed class VendorDatabase
{
    // IEEE assigns 24-bit (MA-L), 28-bit (MA-M) and 36-bit (MA-S, IAB) blocks; the longest match wins.
    private static readonly int[] Lengths = [36, 28, 24];
    private const string RegistryPlaceholder = "IEEE Registration Authority";

    public static readonly VendorDatabase Empty = new(new Dictionary<(int, ulong), string>(), null);

    private readonly Dictionary<(int Bits, ulong Prefix), string> _entries;

    private VendorDatabase(Dictionary<(int, ulong), string> entries, string? generated)
    {
        _entries = entries;
        Generated = generated;
    }

    public int Count => _entries.Count;

    /// <summary>Date the data was taken from the IEEE registry.</summary>
    public string? Generated { get; }

    public static VendorDatabase FromEntries(IEnumerable<VendorEntry> entries, string? generated = null)
    {
        var map = new Dictionary<(int, ulong), string>();
        foreach (var entry in entries)
        {
            map[(entry.Bits, entry.Prefix)] = entry.Name;
        }

        return new VendorDatabase(map, generated);
    }

    public IEnumerable<VendorEntry> Entries() => _entries.Select(e => new VendorEntry(e.Key.Bits, e.Key.Prefix, e.Value));

    public VendorLookup Lookup(MacAddress mac)
    {
        if (mac.IsMulticast)
        {
            return new(VendorMatch.Multicast);
        }

        if (_entries.Count == 0)
        {
            return new(VendorMatch.DatabaseUnavailable);
        }

        foreach (var bits in Lengths)
        {
            if (_entries.TryGetValue((bits, mac.Value >> (48 - bits)), out var name))
            {
                // The 24-bit parent of a subdivided block says nothing about the manufacturer.
                return name == RegistryPlaceholder ? new(VendorMatch.Unknown) : new(VendorMatch.Registered, name, bits);
            }
        }

        return new(mac.IsLocallyAdministered ? VendorMatch.LocallyAdministered : VendorMatch.Unknown);
    }

    /// <summary>Reads the compact gzip format: "#generated\tDATE" then "bits\tHEXPREFIX\tname".</summary>
    public static VendorDatabase LoadCompressed(Stream stream)
    {
        using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var map = new Dictionary<(int, ulong), string>(64 * 1024);
        string? generated = null;
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('\t');
            if (parts.Length == 2 && parts[0] == "#generated")
            {
                generated = parts[1];
            }
            else if (parts.Length == 3
                     && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var bits)
                     && bits is 24 or 28 or 36
                     && ulong.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var prefix))
            {
                map[(bits, prefix)] = parts[2];
            }
        }

        return new VendorDatabase(map, generated);
    }

    public void SaveCompressed(Stream stream)
    {
        using var gzip = new GZipStream(stream, CompressionLevel.SmallestSize, leaveOpen: true);
        using var writer = new StreamWriter(gzip, new UTF8Encoding(false)) { NewLine = "\n" };
        if (Generated is not null)
        {
            writer.WriteLine($"#generated\t{Generated}");
        }

        foreach (var ((bits, prefix), name) in _entries.OrderBy(e => e.Key.Bits).ThenBy(e => e.Key.Prefix))
        {
            writer.WriteLine($"{bits}\t{prefix.ToString("X" + (bits / 4), CultureInfo.InvariantCulture)}\t{name}");
        }
    }

    /// <summary>Parses an IEEE registry CSV (columns Registry, Assignment, Organization Name, ...).</summary>
    public static IReadOnlyList<VendorEntry> ParseIeeeCsv(TextReader reader)
    {
        var entries = new List<VendorEntry>();
        var header = ReadCsvRecord(reader);
        if (header is null || header.Count < 3 || header[0] != "Registry" || header[1] != "Assignment")
        {
            throw new InvalidDataException(FieldNetworkAssistant.Core.Localization.L.T("This is not an IEEE MAC registry CSV file."));
        }

        while (ReadCsvRecord(reader) is { } record)
        {
            if (record.Count < 3)
            {
                continue;
            }

            var hex = record[1].Trim();
            var bits = hex.Length * 4;
            var name = string.Join(' ', record[2].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (bits is 24 or 28 or 36
                && name.Length > 0
                && ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var prefix))
            {
                entries.Add(new VendorEntry(bits, prefix, name));
            }
        }

        return entries;
    }

    /// <summary>RFC 4180 record reader (quoted fields may contain commas, quotes and line breaks).</summary>
    private static List<string>? ReadCsvRecord(TextReader reader)
    {
        if (reader.Peek() < 0)
        {
            return null;
        }

        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        int next;
        while ((next = reader.Read()) >= 0)
        {
            var c = (char)next;
            if (quoted)
            {
                if (c != '"')
                {
                    field.Append(c);
                }
                else if (reader.Peek() == '"')
                {
                    reader.Read();
                    field.Append('"');
                }
                else
                {
                    quoted = false;
                }
            }
            else if (c == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (c == ',')
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\n')
            {
                break;
            }
            else if (c != '\r')
            {
                field.Append(c);
            }
        }

        fields.Add(field.ToString());
        return fields;
    }
}
