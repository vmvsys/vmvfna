using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Fonts;

namespace FieldNetworkAssistant.Reports;

/// <summary>Fonts built into the program: no dependence on what is installed, and Cyrillic always works.</summary>
internal sealed class EmbeddedFonts : IFontResolver
{
    public const string Family = "Noto Sans";

    private const string Regular = "NotoSans-Regular.ttf";
    private const string Bold = "NotoSans-Bold.ttf";

    private static readonly Lock Gate = new();

    public static void Register()
    {
        lock (Gate)
        {
            if (GlobalFontSettings.FontResolver is not EmbeddedFonts)
            {
                GlobalFontSettings.FontResolver = new EmbeddedFonts();
            }
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic) =>
        new(isBold ? Bold : Regular, mustSimulateBold: false, mustSimulateItalic: isItalic);

    public byte[]? GetFont(string faceName)
    {
        using var stream = typeof(EmbeddedFonts).Assembly.GetManifestResourceStream(faceName);
        if (stream is null)
        {
            return null;
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

/// <summary>A paginated A4 landscape report with repeating table headings and page numbers.</summary>
public static class PdfExport
{
    private const double BodySize = 8;
    private const double PageWidthCm = 29.7;
    private const double MarginCm = 1.5;
    private const double CellPaddingCm = 0.12;

    // One render at a time: the library shares font data between documents.
    private static readonly Lock Gate = new();

    public static byte[] Write(ReportDocument report)
    {
        lock (Gate)
        {
            EmbeddedFonts.Register();
            var renderer = new PdfDocumentRenderer { Document = Compose(report) };
            renderer.RenderDocument();
            renderer.PdfDocument.Info.Title = report.Title;
            renderer.PdfDocument.Info.Creator = Core.BuildInfo.Display;
            using var stream = new MemoryStream();
            renderer.PdfDocument.Save(stream, closeStream: false);
            return stream.ToArray();
        }
    }

    private static Document Compose(ReportDocument report)
    {
        var document = new Document();
        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = EmbeddedFonts.Family;
        normal.Font.Size = BodySize;

        var title = document.Styles.AddStyle("ReportTitle", StyleNames.Normal);
        title.Font.Size = 17;
        title.Font.Bold = true;
        title.ParagraphFormat.SpaceAfter = Unit.FromPoint(8);

        var heading = document.Styles[StyleNames.Heading1]!;
        heading.Font.Name = EmbeddedFonts.Family;
        heading.Font.Size = 12;
        heading.Font.Bold = true;
        heading.Font.Color = new Color(0, 74, 140);
        heading.ParagraphFormat.SpaceBefore = Unit.FromPoint(14);
        heading.ParagraphFormat.SpaceAfter = Unit.FromPoint(5);
        heading.ParagraphFormat.KeepWithNext = true;

        var section = document.AddSection();
        section.PageSetup = document.DefaultPageSetup.Clone();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.Orientation = Orientation.Landscape;
        section.PageSetup.PageWidth = Unit.FromCentimeter(PageWidthCm);
        section.PageSetup.PageHeight = Unit.FromCentimeter(21);
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromCentimeter(MarginCm);
        section.PageSetup.TopMargin = Unit.FromCentimeter(1.4);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(1.8);
        section.PageSetup.FooterDistance = Unit.FromCentimeter(0.8);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 7;
        footer.AddText($"{report.Title}  ·  {report.PageLabel} ");
        footer.AddPageField();
        footer.AddText($" {report.PageOf} ");
        footer.AddNumPagesField();

        using var measure = XGraphics.CreateMeasureContext(new XSize(2000, 2000), XGraphicsUnit.Point, XPageDirection.Downwards);
        var writer = new Wrapper(measure);
        var width = PageWidthCm - (2 * MarginCm);

        writer.Fill(section.AddParagraph(), report.Title, Unit.FromCentimeter(width).Point, 17, bold: true).Style = "ReportTitle";
        Fields(section, writer, report.Header, width);
        foreach (var part in report.Sections)
        {
            section.AddParagraph(part.Title, StyleNames.Heading1);
            foreach (var block in part.Blocks)
            {
                switch (block)
                {
                    case ReportFields fields:
                        Fields(section, writer, fields.Items, width);
                        break;
                    case ReportText text:
                        writer.Fill(section.AddParagraph(), text.Text, Unit.FromCentimeter(width).Point, BodySize);
                        break;
                    case ReportTable table:
                        Table(section, writer, table, width);
                        break;
                }

                section.AddParagraph().Format.Font.Size = 3;
            }
        }

        return document;
    }

    private static void Fields(Section section, Wrapper writer, IReadOnlyList<(string Label, string Value)> items, double width)
    {
        if (items.Count == 0)
        {
            return;
        }

        const double Labels = 5;
        var table = section.AddTable();
        table.AddColumn(Unit.FromCentimeter(Labels));
        table.AddColumn(Unit.FromCentimeter(width - Labels));
        foreach (var (label, value) in items)
        {
            var row = table.AddRow();
            var name = writer.Fill(row.Cells[0].AddParagraph(), label, Points(Labels), BodySize);
            name.Format.Font.Color = new Color(90, 90, 90);
            writer.Fill(row.Cells[1].AddParagraph(), value, Points(width - Labels), BodySize);
        }
    }

    private static void Table(Section section, Wrapper writer, ReportTable data, double width)
    {
        var total = data.Widths.Sum();
        var widths = data.Widths.Select(w => width * w / total).ToList();
        var table = section.AddTable();
        table.Borders.Width = 0.4;
        table.Borders.Color = new Color(190, 190, 190);
        foreach (var column in widths)
        {
            table.AddColumn(Unit.FromCentimeter(column));
        }

        var head = table.AddRow();
        head.HeadingFormat = true;
        head.Shading.Color = new Color(231, 240, 250);
        head.Format.Font.Bold = true;
        for (var i = 0; i < data.Columns.Count; i++)
        {
            writer.Fill(head.Cells[i].AddParagraph(), data.Columns[i], Points(widths[i]), BodySize, bold: true);
        }

        foreach (var values in data.Rows)
        {
            var row = table.AddRow();
            for (var i = 0; i < values.Count && i < widths.Count; i++)
            {
                writer.Fill(row.Cells[i].AddParagraph(), values[i], Points(widths[i]), BodySize);
            }
        }

        if (data.Caption is { } caption)
        {
            var note = writer.Fill(section.AddParagraph(), caption, Points(width), 7);
            note.Format.Font.Size = 7;
            note.Format.Font.Color = new Color(90, 90, 90);
        }
    }

    private static double Points(double cellCm) => Unit.FromCentimeter(cellCm - (2 * CellPaddingCm) - 0.05).Point;

    /// <summary>
    /// The layout engine breaks lines only at spaces, so a long address or URL would run out of its cell. Words wider
    /// than the place are split into pieces that fit.
    /// </summary>
    private sealed class Wrapper(XGraphics measure)
    {
        private readonly Dictionary<(double, bool), XFont> _fonts = [];

        public Paragraph Fill(Paragraph paragraph, string text, double width, double size, bool bold = false)
        {
            if (!_fonts.TryGetValue((size, bold), out var font))
            {
                _fonts[(size, bold)] = font = new XFont(EmbeddedFonts.Family, size, bold ? XFontStyleEx.Bold : XFontStyleEx.Regular);
            }

            var lines = text.Replace("\r", string.Empty).Replace('\t', ' ').Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    paragraph.AddLineBreak();
                }

                var words = lines[i].Split(' ');
                for (var w = 0; w < words.Length; w++)
                {
                    if (w > 0)
                    {
                        paragraph.AddSpace(1);
                    }

                    var pieces = Split(words[w], font, width);
                    for (var p = 0; p < pieces.Count; p++)
                    {
                        if (p > 0)
                        {
                            paragraph.AddLineBreak();
                        }

                        paragraph.AddText(pieces[p]);
                    }
                }
            }

            return paragraph;
        }

        public List<string> Split(string word, XFont font, double width)
        {
            var pieces = new List<string>();
            while (word.Length > 1 && measure.MeasureString(word, font).Width > width)
            {
                var fit = 1;
                while (fit < word.Length - 1 && measure.MeasureString(word[..(fit + 1)], font).Width <= width)
                {
                    fit++;
                }

                // Prefer to break after a separator, if one is near the end of the piece.
                var separator = word.LastIndexOfAny(['/', '.', ':', '-', '_', '&', '?', '=', ','], fit - 1);
                var cut = separator >= fit / 2 ? separator + 1 : fit;
                pieces.Add(word[..cut]);
                word = word[cut..];
            }

            pieces.Add(word);
            return pieces;
        }
    }
}
