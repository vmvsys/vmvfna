using System.Globalization;

namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>Comparison of object identifiers by their numbers, as the protocol orders them.</summary>
public static class Oid
{
    /// <summary>The numbers of a dotted identifier, or null when it is not one.</summary>
    public static uint[]? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 1024)
        {
            return null;
        }

        var parts = text.TrimStart('.').Split('.');
        if (parts.Length is < 2 or > 128)
        {
            return null;
        }

        var numbers = new uint[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!uint.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        // The first two numbers share one encoded value.
        return numbers[0] > 2 || (numbers[0] < 2 && numbers[1] > 39) ? null : numbers;
    }

    public static int Compare(string left, string right)
    {
        var a = Parse(left) ?? [];
        var b = Parse(right) ?? [];
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] != b[i])
            {
                return a[i].CompareTo(b[i]);
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    /// <summary>Whether an identifier lies below a root (and is not the root itself).</summary>
    public static bool IsUnder(string oid, string root) =>
        oid.Length > root.Length + 1 && oid[root.Length] == '.' && oid.StartsWith(root, StringComparison.Ordinal);

    /// <summary>The numbers after the root: the index of a table row.</summary>
    public static uint[] Suffix(string oid, string root) =>
        IsUnder(oid, root)
            ? oid[(root.Length + 1)..].Split('.').Select(p => uint.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray()
            : [];
}
