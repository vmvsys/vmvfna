using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>
/// One value of a result. Names are the English texts, translated when shown. A value that differs every time, such
/// as a delay or a counter, is kept but not compared.
/// </summary>
public sealed record ResultField(string Name, string Value, bool Compared = true);

/// <summary>One thing a tool found. The key identifies it from one run to the next.</summary>
public sealed record ResultItem(string Key, string Name, IReadOnlyList<ResultField> Fields);

/// <summary>What one run of a tool found.</summary>
public sealed record ToolResult
{
    public string Tool { get; init; } = string.Empty;

    /// <summary>What was examined: a target, an interface, a switch. Runs on the same subject are compared.</summary>
    public string Subject { get; init; } = string.Empty;

    public DateTimeOffset Taken { get; init; } = DateTimeOffset.Now;

    public List<ResultItem> Items { get; init; } = [];
}

public sealed class ToolResultDocument
{
    public int SchemaVersion { get; set; } = 1;

    public ToolResult? Result { get; set; }
}

/// <summary>The tools whose results are kept, with their names.</summary>
public static class ResultTools
{
    public const string Traceroute = "traceroute";
    public const string Onvif = "onvif";
    public const string Upnp = "upnp";
    public const string Rtsp = "rtsp";
    public const string Snmp = "snmp";
    public const string Switch = "switch";
    public const string PortSearch = "port-search";
    public const string Neighbors = "neighbours";
    public const string Wifi = "wifi";
    public const string Dhcp = "dhcp";
    public const string Routes = "routes";
    public const string Monitor = "monitor";
    public const string Capture = "capture";

    public static string Name(string tool) => L.T(tool switch
    {
        Traceroute => "Traceroute",
        Onvif => "ONVIF discovery",
        Upnp => "UPnP discovery",
        Rtsp => "RTSP tester",
        Snmp => "SNMP",
        Switch => "Switch tables",
        PortSearch => "Switch port search",
        Neighbors => "Cable neighbours",
        Wifi => "Wi-Fi networks",
        Dhcp => "DHCP inspector",
        Routes => "Route table",
        Monitor => "Monitor",
        Capture => "Packet capture",
        _ => tool,
    });
}

public enum ResultStatus
{
    Added,
    Removed,
    Changed,
    Unchanged,
}

/// <summary>A value that differs between two runs.</summary>
public sealed record FieldChange(string Name, string Before, string After);

public sealed record ItemComparison(string Key, string Name, ResultStatus Status, IReadOnlyList<FieldChange> Changes, ResultItem Item);

/// <summary>Compares two runs of a tool item by item.</summary>
public static class ResultComparer
{
    /// <summary>Changed first, then new, gone and unchanged. Without an older run everything is as it was found.</summary>
    public static IReadOnlyList<ItemComparison> Compare(ToolResult? older, ToolResult newer)
    {
        if (older is null)
        {
            return [.. newer.Items.Select(i => new ItemComparison(i.Key, i.Name, ResultStatus.Unchanged, [], i))];
        }

        var before = older.Items.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.First());
        var result = new List<ItemComparison>();
        var seen = new HashSet<string>();
        foreach (var item in newer.Items)
        {
            if (!seen.Add(item.Key))
            {
                continue;
            }

            if (!before.TryGetValue(item.Key, out var old))
            {
                result.Add(new(item.Key, item.Name, ResultStatus.Added, [], item));
                continue;
            }

            var changes = Differences(old, item);
            result.Add(new(item.Key, item.Name, changes.Count > 0 ? ResultStatus.Changed : ResultStatus.Unchanged, changes, item));
        }

        result.AddRange(before.Values.Where(i => !seen.Contains(i.Key)).Select(i => new ItemComparison(i.Key, i.Name, ResultStatus.Removed, [], i)));
        return [.. result.OrderBy(r => r.Status switch { ResultStatus.Changed => 0, ResultStatus.Added => 1, ResultStatus.Removed => 2, _ => 3 })];
    }

    public static bool SameContent(ToolResult a, ToolResult b) =>
        a.Items.Count == b.Items.Count && Compare(a, b).All(i => i.Status == ResultStatus.Unchanged);

    // Only what both runs know is compared: a value that was not read this time is not a change.
    private static List<FieldChange> Differences(ResultItem old, ResultItem now)
    {
        var changes = new List<FieldChange>();
        foreach (var field in now.Fields.Where(f => f.Compared))
        {
            var previous = old.Fields.FirstOrDefault(f => f.Name == field.Name);
            if (previous is not null && previous.Value.Length > 0 && field.Value.Length > 0 && previous.Value != field.Value)
            {
                changes.Add(new(field.Name, previous.Value, field.Value));
            }
        }

        return changes;
    }
}

/// <summary>One kept run, known by its file; read only when it is shown.</summary>
public sealed record ResultRun(string Path, DateTime Time);

/// <summary>All kept runs of one tool on one subject, newest first.</summary>
public sealed record ResultSeries(string Tool, IReadOnlyList<ResultRun> Runs);

/// <summary>
/// The kept results of one profile: a folder per tool, in it a folder per subject, and a readable file per run named
/// after its time. Listing them reads no file content, so a long history costs nothing until it is looked at.
/// </summary>
public sealed class ResultHistory(string directory, IAppLog? log = null)
{
    public const int MaxRunsPerSubject = 100;
    public const int MaxItems = 20000;
    private const string TimeFormat = "yyyy-MM-dd HH-mm-ss.fff";

    /// <summary>An unchanged run so soon after the previous one adds nothing.</summary>
    private static readonly TimeSpan Repeat = TimeSpan.FromHours(4);

    private readonly IAppLog _log = log ?? NullLog.Instance;
    private static readonly Lock Gate = new();

    /// <summary>The subjects examined with the given tools (all when null), the most recently examined first.</summary>
    public IReadOnlyList<ResultSeries> Series(IReadOnlyCollection<string>? tools = null)
    {
        var series = new List<ResultSeries>();
        lock (Gate)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    return series;
                }

                foreach (var tool in Directory.GetDirectories(directory).Where(d => tools is null || tools.Contains(System.IO.Path.GetFileName(d))))
                {
                    foreach (var subject in Directory.GetDirectories(tool))
                    {
                        var runs = Runs(subject);
                        if (runs.Count > 0)
                        {
                            series.Add(new(System.IO.Path.GetFileName(tool), runs));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The folder is being replaced, for example while another profile is opened.
                _log.Warn("The results could not be listed", ("reason", ex.Message));
            }
        }

        return [.. series.OrderByDescending(s => s.Runs[0].Time)];
    }

    /// <summary>Every run, newest first. Damaged files are skipped and left on disk.</summary>
    public IReadOnlyList<ToolResult> Load(string? tool = null) =>
        [.. Series(tool is null ? null : [tool]).SelectMany(s => s.Runs).Select(r => Read(r.Path)).Where(r => r is not null).Select(r => r!).OrderByDescending(r => r.Taken)];

    /// <summary>Keeps a run. Runs that found nothing are not kept: they would make everything look gone.</summary>
    public string? Add(ToolResult result)
    {
        if (result.Items.Count == 0 || result.Tool.Length == 0 || result.Tool != ProfileFolders.SafeName(result.Tool, string.Empty))
        {
            return null;
        }

        result = result with { Items = [.. result.Items.Take(MaxItems)] };
        try
        {
            lock (Gate)
            {
                var folder = System.IO.Path.Combine(directory, result.Tool, SubjectFolder(result.Subject));
                var runs = Directory.Exists(folder) ? Runs(folder) : [];
                var latest = runs.Select(r => Read(r.Path)).FirstOrDefault(r => r is not null);
                if (latest is not null && result.Taken - latest.Taken < Repeat && ResultComparer.SameContent(latest, result))
                {
                    return null;
                }

                Directory.CreateDirectory(folder);
                var name = ProfileFolders.FreeName(folder, result.Taken.LocalDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture) + ".json");
                File.WriteAllText(System.IO.Path.Combine(folder, name), JsonSerializer.Serialize(new ToolResultDocument { Result = result }, JsonDefaults.Options));
                foreach (var old in Runs(folder).Skip(MaxRunsPerSubject))
                {
                    File.Delete(old.Path);
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("A result could not be saved", ex);
            return L.F("Could not save: {0}", ex.Message);
        }
    }

    public ToolResult? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<ToolResultDocument>(File.ReadAllText(path), JsonDefaults.Options)?.Result is { Items: not null, Subject: not null } result
                ? result with { Items = [.. result.Items.Where(i => i is { Key: not null, Name: not null, Fields: not null })] }
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _log.Warn("A saved result could not be read", ("path", path), ("reason", ex.Message));
            return null;
        }
    }

    // A readable start, and a mark that keeps subjects apart whose readable start is the same.
    private static string SubjectFolder(string subject) =>
        $"{ProfileFolders.SafeName(subject, "result", 40)} {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject)))[..8]}";

    private static List<ResultRun> Runs(string folder) =>
        [.. Directory.GetFiles(folder, "*.json")
            .Select(path => (Path: path, Name: System.IO.Path.GetFileNameWithoutExtension(path)))
            .Where(f => f.Name.Length >= TimeFormat.Length)
            .Select(f => DateTime.TryParseExact(f.Name[..TimeFormat.Length], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? new ResultRun(f.Path, time) : null)
            .Where(r => r is not null)
            .Select(r => r!)
            .OrderByDescending(r => r.Time)
            .ThenByDescending(r => r.Path, StringComparer.Ordinal)];
}
