namespace FieldNetworkAssistant.Reports;

/// <summary>A report independent of its file format.</summary>
public sealed record ReportDocument(string Title, IReadOnlyList<(string Label, string Value)> Header, IReadOnlyList<ReportSection> Sections, string PageLabel, string PageOf);

public sealed record ReportSection(string Id, string Title, IReadOnlyList<ReportBlock> Blocks);

public abstract record ReportBlock;

public sealed record ReportText(string Text) : ReportBlock;

/// <summary>Names and values, one per line.</summary>
public sealed record ReportFields(IReadOnlyList<(string Label, string Value)> Items) : ReportBlock;

/// <summary>A table; <paramref name="Widths"/> are relative column widths.</summary>
public sealed record ReportTable(IReadOnlyList<string> Columns, IReadOnlyList<double> Widths, IReadOnlyList<IReadOnlyList<string>> Rows, string? Caption = null) : ReportBlock;
