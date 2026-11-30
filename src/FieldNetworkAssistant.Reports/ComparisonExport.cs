using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.Reports;

/// <summary>The comparison of two saved scans as a report (for PDF, HTML and CSV) and as data (JSON).</summary>
public static class ComparisonExport
{
    public const string FormatName = "vmvfna-comparison";

    /// <param name="categoryName">The name of a device type guess in the interface language.</param>
    public static ReportDocument Document(ScanComparison comparison, string siteName, Func<string, string> categoryName)
    {
        var (older, newer) = (comparison.Older, comparison.Newer);
        var header = new List<(string, string)>
        {
            (L.T("Site"), siteName),
            (L.T("Baseline scan"), Scan(older)),
            (L.T("Current scan"), Scan(newer)),
            (L.T("Created"), ReportBuilder.Time(DateTimeOffset.Now)),
            (L.T("Program"), BuildInfo.Display),
        };

        var summary = new List<ReportBlock>
        {
            new ReportFields(Enum.GetValues<DeviceStatus>()
                .Select(s => (ScanComparer.Describe(s), comparison.Count(s).ToString(CultureInfo.InvariantCulture)))
                .ToList()),
        };
        summary.AddRange(comparison.Notes.Select(n => new ReportText(n)));
        if (comparison.NotCompared.Count > 0)
        {
            summary.Add(new ReportText(L.F("Not compared, because one of the scans did not collect it: {0}.", string.Join(", ", comparison.NotCompared.Select(ScanComparer.Describe)))));
        }

        var sections = new List<ReportSection> { new("summary", L.T("Summary"), summary) };

        // Every device of either scan, the changed ones first; one row per change.
        var rows = comparison.Devices
            .OrderBy(d => d.Status == DeviceStatus.Unchanged)
            .ThenBy(d => d.Address)
            .SelectMany(device =>
            {
                IReadOnlyList<string> Row(string change, string before, string after) =>
                    [device.Address.ToString(), device.Mac?.ToString() ?? string.Empty, device.Name, ScanComparer.Describe(device.Status), change, before, after];
                var changes = device.Changes
                    .Select(c => Row(ScanComparer.Describe(c.Kind), Value(c, c.Before, categoryName), Value(c, c.After, categoryName)))
                    .ToList();
                if (device.NotCollected.Count > 0)
                {
                    changes.Add(Row(L.F("Not collected: {0}", string.Join(", ", device.NotCollected.Select(ScanComparer.Describe))), string.Empty, string.Empty));
                }

                return changes.Count > 0 ? changes : [Row(string.Empty, string.Empty, string.Empty)];
            })
            .ToList();
        if (rows.Count > 0)
        {
            sections.Add(new("devices", L.T("Devices"),
            [
                new ReportTable([L.T("IP address"), "MAC", L.T("Name"), L.T("Status"), L.T("Change"), L.T("Before"), L.T("After")],
                    [12, 14, 14, 10, 18, 16, 16], rows),
            ]));
        }

        if (comparison.Links.Count > 0)
        {
            sections.Add(new("links", L.T("Links between devices"),
            [
                new ReportTable([L.T("Status"), L.T("Link")], [15, 85],
                    [.. comparison.Links.Select(l => (IReadOnlyList<string>)[L.T(l.Added ? "Added" : "Removed"), l.Link.ToString()])]),
            ]));
        }

        return ReportBuilder.Redacted(new ReportDocument(L.T("Scan comparison"), header, sections, L.T("Page"), L.T("of")));
    }

    /// <summary>Stable English names, whatever the interface language.</summary>
    public static string Json(ScanComparison comparison, string siteName)
    {
        static JsonNode? Node<T>(T value) => JsonSerializer.SerializeToNode(value, JsonDefaults.Options);

        static JsonObject Scan(ScanSnapshot scan) => new()
        {
            ["taken"] = Node(scan.Taken),
            ["range"] = scan.Subnet.ToString(),
            ["interface"] = scan.InterfaceName,
            ["devices"] = scan.Hosts.Count,
            ["switchDataTaken"] = Node(scan.SwitchDataTaken),
        };

        var root = new JsonObject
        {
            ["format"] = FormatName,
            ["version"] = 1,
            ["site"] = siteName,
            ["baseline"] = Scan(comparison.Older),
            ["current"] = Scan(comparison.Newer),
            ["summary"] = new JsonObject(Enum.GetValues<DeviceStatus>().Select(s => KeyValuePair.Create(s.ToString(), (JsonNode?)comparison.Count(s)))),
            ["notCompared"] = Node(comparison.NotCompared),
            ["notes"] = Node(comparison.Notes),
            ["devices"] = Node(comparison.Devices),
            ["links"] = Node(comparison.Links),
        };
        return root.ToJsonString(JsonDefaults.Options);
    }

    private static string Scan(ScanSnapshot scan) =>
        string.Create(CultureInfo.InvariantCulture, $"{ReportBuilder.Time(scan.Taken)}, {scan.Subnet}, {scan.InterfaceName}");

    /// <summary>A recorded value as the user reads it.</summary>
    public static string Value(DeviceChange change, string text, Func<string, string> categoryName) => text.Length == 0 ? string.Empty : change.Kind switch
    {
        ChangeKind.TypeChanged => categoryName(text),
        ChangeKind.AvailabilityChanged => text == nameof(Core.Scanning.HostState.Responded) ? L.T("Answered ping") : L.T("Seen only by ARP"),
        _ => text,
    };
}
