using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Topology;

/// <summary>The graph as files: JSON for programs, CSV of the links for spreadsheets, SVG as a drawing.</summary>
public static class TopologyExport
{
    public static string Json(TopologyGraph graph) => JsonSerializer.Serialize(graph, JsonDefaults.Options);

    public static string Csv(TopologyGraph graph)
    {
        var text = new StringBuilder();
        Line(L.T("From"), L.T("From port"), L.T("To"), L.T("To port"), L.T("Relationship"), "VLAN", L.T("Source"));
        foreach (var edge in graph.Edges)
        {
            Line(graph.Node(edge.From)?.Label, edge.FromPort, graph.Node(edge.To)?.Label, edge.ToPort, TopologyGraph.ClassName(edge.Class),
                string.Join(' ', edge.Vlans), string.Join("; ", edge.Sources));
        }

        return text.ToString();

        void Line(params string?[] fields) => text.Append(string.Join(',', fields.Select(Field))).Append("\r\n");

        static string Field(string? value)
        {
            value ??= string.Empty;

            // Names come from devices on the network: a spreadsheet must not read them as formulas.
            if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            {
                value = "'" + value;
            }

            return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
        }
    }

    public static string Svg(TopologyGraph graph, LayoutResult layout)
    {
        const double legend = 30;
        var svg = new StringBuilder();
        var width = Math.Max(760, layout.Width);
        Add($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width:0}\" height=\"{layout.Height + legend:0}\" viewBox=\"0 0 {width:0} {layout.Height + legend:0}\" font-family=\"Segoe UI, Arial, sans-serif\">");
        Add($"<rect width=\"100%\" height=\"100%\" fill=\"#ffffff\"/>");
        foreach (var edge in graph.Edges)
        {
            if (!layout.Positions.TryGetValue(edge.From, out var from) || !layout.Positions.TryGetValue(edge.To, out var to))
            {
                continue;
            }

            var (color, dash) = Style(edge.Class);
            var x1 = from.X + (TopologyLayout.NodeWidth / 2);
            var y1 = from.Y + (TopologyLayout.NodeHeight / 2);
            var x2 = to.X + (TopologyLayout.NodeWidth / 2);
            var y2 = to.Y + (TopologyLayout.NodeHeight / 2);
            var title = Escape(string.Join(" | ", new[] { edge.FromPort, edge.ToPort, TopologyGraph.ClassName(edge.Class) }.Concat(edge.Sources).Where(v => !string.IsNullOrEmpty(v))));
            Add($"<line x1=\"{x1:0.#}\" y1=\"{y1:0.#}\" x2=\"{x2:0.#}\" y2=\"{y2:0.#}\" stroke=\"{color}\" stroke-width=\"1.6\" stroke-dasharray=\"{dash}\"><title>{title}</title></line>");
        }

        foreach (var node in graph.Nodes)
        {
            if (!layout.Positions.TryGetValue(node.Id, out var at))
            {
                continue;
            }

            var fill = node.IsInfrastructure ? "#e8f0fb" : "#f5f5f5";
            Add($"<g><rect x=\"{at.X:0.#}\" y=\"{at.Y:0.#}\" width=\"{TopologyLayout.NodeWidth:0}\" height=\"{TopologyLayout.NodeHeight:0}\" rx=\"6\" fill=\"{fill}\" stroke=\"#6b7785\"/>");
            Add($"<text x=\"{at.X + 8:0.#}\" y=\"{at.Y + 20:0.#}\" font-size=\"12\" font-weight=\"600\" fill=\"#111111\">{Escape(Short(node.Label, 24))}</text>");
            Add($"<text x=\"{at.X + 8:0.#}\" y=\"{at.Y + 34:0.#}\" font-size=\"10\" fill=\"#444444\">{Escape(Short(TopologyGraph.KindName(node.Kind), 28))}</text>");
            Add($"<text x=\"{at.X + 8:0.#}\" y=\"{at.Y + 47:0.#}\" font-size=\"10\" fill=\"#444444\">{Escape(Short(node.Address ?? node.Mac?.ToString() ?? string.Empty, 28))}</text></g>");
        }

        var x = 20.0;
        foreach (var value in Enum.GetValues<LinkClass>())
        {
            var (color, dash) = Style(value);
            Add($"<line x1=\"{x:0}\" y1=\"{layout.Height + 14:0}\" x2=\"{x + 24:0}\" y2=\"{layout.Height + 14:0}\" stroke=\"{color}\" stroke-width=\"2\" stroke-dasharray=\"{dash}\"/>");
            Add($"<text x=\"{x + 30:0}\" y=\"{layout.Height + 18:0}\" font-size=\"10\" fill=\"#111111\">{Escape(TopologyGraph.ClassName(value))}</text>");
            x += 150;
        }

        Add($"</svg>");
        return svg.ToString();

        void Add(FormattableString line) => svg.Append(FormattableString.Invariant(line)).Append('\n');
    }

    /// <summary>Line colour and dash pattern of a relationship class, shared by the drawing and the screen.</summary>
    public static (string Color, string Dash) Style(LinkClass value) => value switch
    {
        LinkClass.Confirmed => ("#1b7f3b", ""),
        LinkClass.Neighbor => ("#1f5fbf", ""),
        LinkClass.Snmp => ("#6a4fb3", "8 3"),
        LinkClass.Inferred => ("#b26a00", "4 3"),
        _ => ("#808890", "2 4"),
    };

    private static string Short(string text, int length) => text.Length <= length ? text : string.Create(CultureInfo.InvariantCulture, $"{text.AsSpan(0, length - 1)}...");

    private static string Escape(string text) =>
        SecurityElement.Escape(new string([.. text.Where(c => !char.IsControl(c) && c is not ('￾' or '￿'))])) ?? string.Empty;
}
