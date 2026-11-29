using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.Views;

/// <summary>What the two latency graphs share: the colour bands, the scale and the labels.</summary>
public abstract class LatencyGraph : Control
{
    /// <summary>Delays up to this are good; up to <see cref="BadMs"/> they deserve attention.</summary>
    public const double WarningMs = 100;

    public const double BadMs = 200;

    protected static readonly IBrush Good = new SolidColorBrush(Color.FromArgb(36, 16, 124, 16));
    protected static readonly IBrush Warning = new SolidColorBrush(Color.FromArgb(48, 247, 180, 0));
    protected static readonly IBrush Bad = new SolidColorBrush(Color.FromArgb(44, 196, 43, 28));
    protected static readonly IBrush Loss = new SolidColorBrush(Color.FromArgb(170, 196, 43, 28));
    protected static readonly IBrush Average = new SolidColorBrush(Color.FromRgb(196, 43, 28));
    protected static readonly IBrush Current = new SolidColorBrush(Color.FromRgb(0, 120, 215));
    protected static readonly IBrush Range = new SolidColorBrush(Color.FromRgb(130, 130, 130));

    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<LatencyGraph>();

    static LatencyGraph() => AffectsRender<LatencyGraph>(ForegroundProperty);

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>A round upper end of a scale that shows the value, never less than 10 ms.</summary>
    public static double NiceMaximum(double value)
    {
        for (var decade = 10.0; ; decade *= 10)
        {
            foreach (var step in new[] { 1.0, 2.0, 5.0 })
            {
                if (value <= decade * step || decade > 1e7)
                {
                    return decade * step;
                }
            }
        }
    }

    protected FormattedText Label(string text, double size = 11) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, size, Foreground ?? Brushes.Gray);
}

/// <summary>
/// The latency column beside the hop table: one row per hop on a shared millisecond scale, with the range from the
/// lowest to the highest delay, the average, the latest value, the share of lost packets, and a line joining the
/// averages along the path.
/// </summary>
public sealed class TraceGraph : LatencyGraph
{
    public static readonly StyledProperty<IReadOnlyList<PathStatistics>?> RowsProperty =
        AvaloniaProperty.Register<TraceGraph, IReadOnlyList<PathStatistics>?>(nameof(Rows));

    public static readonly StyledProperty<double> RowHeightProperty = AvaloniaProperty.Register<TraceGraph, double>(nameof(RowHeight), 26);

    public static readonly StyledProperty<double> HeaderHeightProperty = AvaloniaProperty.Register<TraceGraph, double>(nameof(HeaderHeight), 28);

    private const double Inset = 8;

    static TraceGraph()
    {
        AffectsRender<TraceGraph>(RowsProperty, RowHeightProperty, HeaderHeightProperty);
        AffectsMeasure<TraceGraph>(RowsProperty, RowHeightProperty, HeaderHeightProperty);
    }

    public IReadOnlyList<PathStatistics>? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public double RowHeight
    {
        get => GetValue(RowHeightProperty);
        set => SetValue(RowHeightProperty, value);
    }

    public double HeaderHeight
    {
        get => GetValue(HeaderHeightProperty);
        set => SetValue(HeaderHeightProperty, value);
    }

    /// <summary>The upper end of the scale that fits all rows.</summary>
    public static double ScaleFor(IEnumerable<PathStatistics> rows) =>
        NiceMaximum(rows.Select(r => (double)Math.Max(r.Maximum ?? 0, r.Current ?? 0)).DefaultIfEmpty(0).Max());

    protected override Size MeasureOverride(Size availableSize) =>
        new(0, HeaderHeight + ((Rows?.Count ?? 0) * RowHeight));

    public override void Render(DrawingContext context)
    {
        var rows = Rows ?? [];
        var width = Bounds.Width;
        if (width < 3 * Inset)
        {
            return;
        }

        // A transparent background makes the whole area part of the control.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var scale = ScaleFor(rows);
        var span = width - (2 * Inset);
        double X(double ms) => Inset + (Math.Clamp(ms / scale, 0, 1) * span);
        var top = HeaderHeight;
        var height = rows.Count * RowHeight;

        if (height > 0)
        {
            var warn = X(Math.Min(WarningMs, scale));
            var bad = X(Math.Min(BadMs, scale));
            context.FillRectangle(Good, new Rect(0, top, scale <= WarningMs ? width : warn, height));
            if (scale > WarningMs)
            {
                context.FillRectangle(Warning, new Rect(warn, top, (scale <= BadMs ? width : bad) - warn, height));
            }

            if (scale > BadMs)
            {
                context.FillRectangle(Bad, new Rect(bad, top, width - bad, height));
            }
        }

        var axis = new Pen(Range, 1);
        (double Value, double Align)[] marks = width < 150 ? [(0.0, 0.0), (scale, 1.0)] : [(0.0, 0.0), (scale / 2, 0.5), (scale, 1.0)];
        foreach (var (value, align) in marks)
        {
            var number = value.ToString("0", CultureInfo.InvariantCulture);
            var text = Label(align == 1 ? L.F("{0} ms", number) : number);
            var x = X(value);
            context.DrawText(text, new Point(Math.Clamp(x - (text.Width * align), 0, Math.Max(0, width - text.Width)), Math.Max(0, top - text.Height - 4)));
            context.DrawLine(axis, new Point(x, top - 3), new Point(x, top));
        }

        context.DrawLine(axis, new Point(Inset, top - 0.5), new Point(width - Inset, top - 0.5));

        var join = new Pen(Average, 1.2);
        var whisker = new Pen(Range, 1.5);
        var cross = new Pen(Current, 1.8);
        var separator = new Pen(Range, 0.3);
        Point? previous = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var middle = top + ((i + 0.5) * RowHeight);
            context.DrawLine(separator, new Point(0, middle + (RowHeight / 2)), new Point(width, middle + (RowHeight / 2)));
            if (row.Lost > 0)
            {
                context.FillRectangle(Loss, new Rect(0, middle + (RowHeight / 2) - 5, width * row.LossPercent / 100, 4));
            }

            if (row.Average is not { } average)
            {
                continue;
            }

            if (row.Minimum is { } minimum && row.Maximum is { } maximum)
            {
                context.DrawLine(whisker, new Point(X(minimum), middle), new Point(X(maximum), middle));
                context.DrawLine(whisker, new Point(X(minimum), middle - 4), new Point(X(minimum), middle + 4));
                context.DrawLine(whisker, new Point(X(maximum), middle - 4), new Point(X(maximum), middle + 4));
            }

            var point = new Point(X(average), middle);
            if (previous is { } from)
            {
                context.DrawLine(join, from, point);
            }

            previous = point;
            context.DrawEllipse(Average, null, point, 3.5, 3.5);
            if (row.Current is { } current)
            {
                var x = X(current);
                context.DrawLine(cross, new Point(x - 3.5, middle - 3.5), new Point(x + 3.5, middle + 3.5));
                context.DrawLine(cross, new Point(x - 3.5, middle + 3.5), new Point(x + 3.5, middle - 3.5));
            }
        }
    }
}

/// <summary>The delay of one hop over time; a lost packet is a red bar.</summary>
public sealed class TimelineGraph : LatencyGraph
{
    public static readonly StyledProperty<IReadOnlyList<PathSample>?> SamplesProperty =
        AvaloniaProperty.Register<TimelineGraph, IReadOnlyList<PathSample>?>(nameof(Samples));

    /// <summary>Horizontal distance between samples; older samples that do not fit are not drawn.</summary>
    private const double Step = 4;

    private const double Left = 46;
    private const double Bottom = 15;

    static TimelineGraph() => AffectsRender<TimelineGraph>(SamplesProperty);

    public IReadOnlyList<PathSample>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height - Bottom;
        if (width <= Left + Step || height <= 10)
        {
            return;
        }

        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var all = Samples ?? [];
        var fit = Math.Max(1, (int)((width - Left) / Step));
        var shown = all.Skip(Math.Max(0, all.Count - fit)).ToList();
        var scale = NiceMaximum(shown.Select(s => (double)(s.Ms ?? 0)).DefaultIfEmpty(0).Max());
        double Y(double ms) => height - (Math.Clamp(ms / scale, 0, 1) * (height - 2));

        var warn = Y(Math.Min(WarningMs, scale));
        var bad = Y(Math.Min(BadMs, scale));
        var area = width - Left;
        if (scale <= WarningMs)
        {
            context.FillRectangle(Good, new Rect(Left, 0, area, height));
        }
        else
        {
            context.FillRectangle(Good, new Rect(Left, warn, area, height - warn));
            var upperEnd = scale <= BadMs ? 0 : bad;
            context.FillRectangle(Warning, new Rect(Left, upperEnd, area, warn - upperEnd));
            if (scale > BadMs)
            {
                context.FillRectangle(Bad, new Rect(Left, 0, area, bad));
            }
        }

        var axis = new Pen(Range, 1);
        context.DrawLine(axis, new Point(Left, 0), new Point(Left, height));
        context.DrawLine(axis, new Point(Left, height), new Point(width, height));
        var upper = Label(scale.ToString("0", CultureInfo.InvariantCulture));
        context.DrawText(upper, new Point(Left - upper.Width - 4, 0));
        var zero = Label("0");
        context.DrawText(zero, new Point(Left - zero.Width - 4, height - zero.Height));

        var line = new Pen(Current, 1.4);
        Point? previous = null;
        for (var i = 0; i < shown.Count; i++)
        {
            var x = Left + (i * Step) + (Step / 2);
            if (shown[i].Ms is not { } ms)
            {
                context.FillRectangle(Loss, new Rect(x - (Step / 2), 0, Step, height));
                previous = null;
                continue;
            }

            var point = new Point(x, Y(ms));
            if (previous is { } from)
            {
                context.DrawLine(line, from, point);
            }

            context.DrawEllipse(Current, null, point, 1.2, 1.2);
            previous = point;
        }

        if (shown.Count > 0)
        {
            var first = Label(shown[0].Time.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10);
            context.DrawText(first, new Point(Left, height + 1));
            var last = Label(shown[^1].Time.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10);
            var at = Left + (shown.Count * Step) - last.Width;
            if (at > Left + first.Width + 10)
            {
                context.DrawText(last, new Point(Math.Min(at, width - last.Width), height + 1));
            }
        }
    }
}
