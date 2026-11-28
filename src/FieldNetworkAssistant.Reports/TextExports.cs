using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Rtsp;

namespace FieldNetworkAssistant.Reports;

/// <summary>One CSV table. <paramref name="Suffix"/> is empty for the main file.</summary>
public sealed record CsvFile(string Suffix, string Content);

public static class CsvExport
{
    /// <summary>
    /// One file per section, because a CSV file holds one table. The device list (or the first table) is the main
    /// file. Text from devices is protected against being run as a spreadsheet formula.
    /// </summary>
    public static IReadOnlyList<CsvFile> Write(ReportDocument document, char separator)
    {
        var files = new List<(string Id, string Content)>();
        foreach (var section in document.Sections)
        {
            var text = new StringBuilder();
            var first = true;
            foreach (var block in section.Blocks)
            {
                if (!first)
                {
                    text.Append("\r\n");
                }

                first = false;
                switch (block)
                {
                    case ReportFields fields:
                        foreach (var (label, value) in fields.Items)
                        {
                            Line(text, [label, value], separator);
                        }

                        break;
                    case ReportTable table:
                        Line(text, table.Columns, separator);
                        foreach (var row in table.Rows)
                        {
                            Line(text, row, separator);
                        }

                        break;
                    case ReportText note:
                        Line(text, [note.Text], separator);
                        break;
                }
            }

            files.Add((section.Id, text.ToString()));
        }

        var main = files.FindIndex(f => f.Id == "devices");
        main = main < 0 ? 0 : main;
        return files.Select((f, i) => new CsvFile(i == main ? string.Empty : f.Id, f.Content)).ToList();
    }

    /// <summary>UTF-8 with a byte order mark, so that spreadsheet programs read Cyrillic correctly.</summary>
    public static byte[] Encode(string content) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(content)];

    public static string Field(string value, char separator)
    {
        // A leading =, +, - or @ makes a spreadsheet treat the cell as a formula. Plain numbers are left alone.
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny([separator, '"', '\r', '\n']) >= 0 || value.StartsWith(' ') || value.EndsWith(' ')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }

    private static void Line(StringBuilder text, IReadOnlyList<string> values, char separator) =>
        text.AppendJoin(separator, values.Select(v => Field(v, separator))).Append("\r\n");
}

public static class JsonExport
{
    public const string FormatName = "vmvfna-report";

    /// <summary>The collected data of the chosen sections, with stable English field names.</summary>
    public static string Write(ReportData data, ReportSections sections)
    {
        var root = new JsonObject
        {
            ["format"] = FormatName,
            ["version"] = 1,
            ["sections"] = new JsonArray(Enum.GetValues<ReportSections>()
                .Where(s => s is not (ReportSections.None or ReportSections.Default) && sections.HasFlag(s))
                .Select(s => (JsonNode)JsonValue.Create(s.ToString())!)
                .ToArray()),
            ["data"] = JsonSerializer.SerializeToNode(data.Filter(sections), JsonDefaults.Options),
        };
        Redact(root);
        return root.ToJsonString(JsonDefaults.Options);
    }

    private static void Redact(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject map:
                foreach (var key in map.Select(p => p.Key).ToList())
                {
                    if (Replacement(map[key]) is { } value)
                    {
                        map[key] = value;
                    }
                    else
                    {
                        Redact(map[key]);
                    }
                }

                break;
            case JsonArray list:
                for (var i = 0; i < list.Count; i++)
                {
                    if (Replacement(list[i]) is { } value)
                    {
                        list[i] = value;
                    }
                    else
                    {
                        Redact(list[i]);
                    }
                }

                break;
        }
    }

    private static JsonValue? Replacement(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            return null;
        }

        var clean = RtspUrl.Redact(text);
        return clean == text ? null : JsonValue.Create(clean);
    }
}

public static class HtmlExport
{
    private const string Style = """
        body { font: 14px/1.45 "Segoe UI", "Noto Sans", Arial, sans-serif; margin: 24px; color: #1b1b1b; }
        h1 { font-size: 22px; margin: 0 0 8px; } h2 { font-size: 17px; margin: 24px 0 8px; border-bottom: 2px solid #0067c0; padding-bottom: 3px; }
        table { border-collapse: collapse; width: 100%; margin: 6px 0; } th, td { border: 1px solid #c8c8c8; padding: 4px 7px; text-align: left; vertical-align: top; overflow-wrap: anywhere; }
        th { background: #eef4fb; } dl { display: grid; grid-template-columns: max-content 1fr; gap: 2px 16px; margin: 6px 0; } dt { color: #555; } dd { margin: 0; overflow-wrap: anywhere; }
        p.caption { color: #555; font-size: 12px; margin: 4px 0; } pre { white-space: pre-wrap; font: inherit; }
        @media print { body { margin: 0; } thead { display: table-header-group; } tr { break-inside: avoid; } }
        """;

    /// <summary>A single self-contained page; it loads nothing and runs no script.</summary>
    public static string Write(ReportDocument document, string language)
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        var html = new StringBuilder("<!doctype html>\n<html lang=\"").Append(language).Append("\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<title>").Append(E(document.Title)).Append("</title>\n<style>\n").Append(Style).Append("\n</style>\n</head>\n<body>\n<h1>")
            .Append(E(document.Title)).Append("</h1>\n");
        Fields(html, document.Header);
        foreach (var section in document.Sections)
        {
            html.Append("<h2>").Append(E(section.Title)).Append("</h2>\n");
            foreach (var block in section.Blocks)
            {
                switch (block)
                {
                    case ReportFields fields:
                        Fields(html, fields.Items);
                        break;
                    case ReportText text:
                        html.Append("<pre>").Append(E(text.Text)).Append("</pre>\n");
                        break;
                    case ReportTable table:
                        html.Append("<table>\n<thead><tr>");
                        foreach (var column in table.Columns)
                        {
                            html.Append("<th>").Append(E(column)).Append("</th>");
                        }

                        html.Append("</tr></thead>\n<tbody>\n");
                        foreach (var row in table.Rows)
                        {
                            html.Append("<tr>");
                            foreach (var cell in row)
                            {
                                html.Append("<td>").Append(E(cell)).Append("</td>");
                            }

                            html.Append("</tr>\n");
                        }

                        html.Append("</tbody>\n</table>\n");
                        if (table.Caption is { } caption)
                        {
                            html.Append("<p class=\"caption\">").Append(E(caption)).Append("</p>\n");
                        }

                        break;
                }
            }
        }

        return html.Append("</body>\n</html>\n").ToString();
    }

    private static void Fields(StringBuilder html, IReadOnlyList<(string Label, string Value)> fields)
    {
        html.Append("<dl>\n");
        foreach (var (label, value) in fields)
        {
            html.Append("<dt>").Append(WebUtility.HtmlEncode(label)).Append("</dt><dd>").Append(WebUtility.HtmlEncode(value)).Append("</dd>\n");
        }

        html.Append("</dl>\n");
    }
}
