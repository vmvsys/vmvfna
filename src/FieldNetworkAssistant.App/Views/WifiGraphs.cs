using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.App.Views;

/// <summary>What the two Wi-Fi graphs share: the signal scale, the colours and the labels.</summary>
public abstract class SignalScaleGraph : Control
{
    protected const double Strongest = -20;
    protected const double Floor = -100;
    protected const double Left = 58;
    protected const double Bottom = 20;

    private static readonly Color[] Palette =
    [
        Color.FromRgb(0, 120, 215), Color.FromRgb(196, 43, 28), Color.FromRgb(16, 124, 16), Color.FromRgb(135, 100, 184),
        Color.FromRgb(0, 140, 150), Color.FromRgb(219, 109, 0), Color.FromRgb(191, 0, 119), Color.FromRgb(122, 117, 116),
        Color.FromRgb(157, 93, 0), Color.FromRgb(75, 105, 198),
    ];

    protected static readonly Pen Grid = new(new SolidColorBrush(Color.FromArgb(90, 128, 128, 128)), 0.7);
    protected static readonly Pen Axis = new(new SolidColorBrush(Color.FromRgb(130, 130, 130)), 1);

    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<SignalScaleGraph>();

    static SignalScaleGraph() => AffectsRender<SignalScaleGraph>(ForegroundProperty);

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected static Color ColorOf(int index) => Palette[(index & int.MaxValue) % Palette.Length];

    protected static double Y(double dbm, double top, double height) =>
        top + ((Strongest - Math.Clamp(dbm, Floor, Strongest)) / (Strongest - Floor) * height);

    protected FormattedText Label(string text, double size = 11, IBrush? brush = null) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, size, brush ?? Foreground ?? Brushes.Gray);

    protected void DrawScale(DrawingContext context, double top, double width, double height)
    {
        for (var dbm = -30; dbm >= -90; dbm -= 20)
        {
            var y = Y(dbm, top, height);
            context.DrawLine(Grid, new Point(Left, y), new Point(width, y));
            var text = Label(L.F("{0} dBm", dbm), 10);
            context.DrawText(text, new Point(Left - text.Width - 4, y - (text.Height / 2)));
        }

        context.DrawLine(Axis, new Point(Left, top), new Point(Left, top + height));
        context.DrawLine(Axis, new Point(Left, top + height), new Point(width, top + height));
    }
}

/// <summary>Which part of the spectrum each access point of one band occupies, and how strong it is here.</summary>
public sealed class ChannelGraph : SignalScaleGraph
{
    public static readonly StyledProperty<IReadOnlyList<WifiAccessPoint>?> AccessPointsProperty =
        AvaloniaProperty.Register<ChannelGraph, IReadOnlyList<WifiAccessPoint>?>(nameof(AccessPoints));

    public static readonly StyledProperty<WifiBand> BandProperty = AvaloniaProperty.Register<ChannelGraph, WifiBand>(nameof(Band), WifiBand.Band2400);

    public static readonly StyledProperty<MacAddress?> HighlightedProperty = AvaloniaProperty.Register<ChannelGraph, MacAddress?>(nameof(Highlighted));

    static ChannelGraph() => AffectsRender<ChannelGraph>(AccessPointsProperty, BandProperty, HighlightedProperty);

    public IReadOnlyList<WifiAccessPoint>? AccessPoints
    {
        get => GetValue(AccessPointsProperty);
        set => SetValue(AccessPointsProperty, value);
    }

    public WifiBand Band
    {
        get => GetValue(BandProperty);
        set => SetValue(BandProperty, value);
    }

    public MacAddress? Highlighted
    {
        get => GetValue(HighlightedProperty);
        set => SetValue(HighlightedProperty, value);
    }

    /// <summary>The frequencies shown for a band, and the channels labelled on the axis.</summary>
    public static (int From, int To, int Base, IReadOnlyList<int> Marks) Range(WifiBand band) => band switch
    {
        WifiBand.Band5 => (5150, 5895, 5000, [36, 44, 52, 60, 100, 108, 116, 124, 132, 140, 149, 157, 165]),
        WifiBand.Band6 => (5925, 7125, 5950, [5, 37, 69, 101, 133, 165, 197, 229]),
        _ => (2397, 2487, 2407, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13]),
    };

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        const double top = 18;
        var height = Bounds.Height - top - Bottom;
        if (width <= Left + 20 || height <= 20)
        {
            return;
        }

        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var (from, to, baseMhz, marks) = Range(Band);
        double X(double mhz) => Left + ((mhz - from) / (to - from) * (width - Left));
        DrawScale(context, top, width, height);

        var used = double.MinValue;
        foreach (var channel in marks)
        {
            var x = X(baseMhz + (channel * 5));
            context.DrawLine(Axis, new Point(x, top + height), new Point(x, top + height + 3));
            var text = Label(channel.ToString(CultureInfo.InvariantCulture), 10);
            if (x - (text.Width / 2) > used + 4)
            {
                context.DrawText(text, new Point(x - (text.Width / 2), top + height + 4));
                used = x + (text.Width / 2);
            }
        }

        var shown = (AccessPoints ?? []).Where(a => a.Band == Band).ToList();
        using (context.PushClip(new Rect(Left, 0, width - Left, top + height)))
        {
            // The strongest are drawn first so that weaker ones stay visible; the chosen one goes on top.
            foreach (var accessPoint in shown.OrderBy(a => a.Bssid == Highlighted).ThenByDescending(a => a.RssiDbm))
            {
                var half = accessPoint.WidthMhz / 2.0;
                var peak = Y(accessPoint.RssiDbm, top, height);
                var low = top + height;
                var shape = new StreamGeometry();
                using (var path = shape.Open())
                {
                    path.BeginFigure(new Point(X(accessPoint.CenterMhz - half), low), isFilled: true);
                    path.LineTo(new Point(X(accessPoint.CenterMhz - (half * 0.8)), peak));
                    path.LineTo(new Point(X(accessPoint.CenterMhz + (half * 0.8)), peak));
                    path.LineTo(new Point(X(accessPoint.CenterMhz + half), low));
                    path.EndFigure(isClosed: false);
                }

                var chosen = accessPoint.Bssid == Highlighted;
                var color = ColorOf(accessPoint.Bssid.GetHashCode());
                context.DrawGeometry(
                    new SolidColorBrush(Color.FromArgb(chosen ? (byte)110 : (byte)30, color.R, color.G, color.B)),
                    new Pen(new SolidColorBrush(color), chosen ? 3 : 1.4),
                    shape);
            }
        }

        // Names above the shapes; the chosen one first, then by strength, leaving out those that would overlap.
        var placed = new List<Rect>();
        foreach (var accessPoint in shown.OrderByDescending(a => a.Bssid == Highlighted).ThenByDescending(a => a.RssiDbm))
        {
            var name = accessPoint.Ssid ?? L.T("(hidden network)");
            var text = Label(name.Length > 20 ? name[..19] + "..." : name, 11, new SolidColorBrush(ColorOf(accessPoint.Bssid.GetHashCode())));
            var x = Math.Clamp(X(accessPoint.CenterMhz) - (text.Width / 2), Left + 2, Math.Max(Left + 2, width - text.Width - 2));
            var box = new Rect(x, Math.Max(0, Y(accessPoint.RssiDbm, top, height) - text.Height - 1), text.Width, text.Height);
            if (!placed.Any(p => p.Intersects(box)))
            {
                placed.Add(box);
                context.DrawText(text, box.Position);
            }
        }
    }
}

/// <summary>The signal of some access points over the scans of this session. A gap means it was not heard.</summary>
public sealed class SignalGraph : SignalScaleGraph
{
    public static readonly StyledProperty<IReadOnlyList<SignalSeries>?> SeriesProperty =
        AvaloniaProperty.Register<SignalGraph, IReadOnlyList<SignalSeries>?>(nameof(Series));

    private const double LegendLine = 16;

    static SignalGraph() => AffectsRender<SignalGraph>(SeriesProperty);

    public IReadOnlyList<SignalSeries>? Series
    {
        get => GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var series = Series ?? [];
        var top = (series.Count * LegendLine) + 10;
        var height = Bounds.Height - top - Bottom;
        if (width <= Left + 20 || height <= 20)
        {
            return;
        }

        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        for (var i = 0; i < series.Count; i++)
        {
            var brush = new SolidColorBrush(ColorOf(series[i].Color));
            context.FillRectangle(brush, new Rect(Left, (i * LegendLine) + 4, 18, i == 0 ? 5 : 3));
            context.DrawText(Label(series[i].Name), new Point(Left + 26, i * LegendLine));
        }

        DrawScale(context, top, width, height);
        var times = series.SelectMany(s => s.Samples).Select(s => s.Time).ToList();
        if (times.Count == 0)
        {
            return;
        }

        var start = times.Min();
        var end = times.Max();

        // At least a minute, so that the first samples do not fill the whole width.
        var span = Math.Max(60, (end - start).TotalSeconds);
        double X(DateTimeOffset time) => Left + 4 + ((time - start).TotalSeconds / span * (width - Left - 10));

        // The first series, the chosen network, is drawn last and thicker.
        for (var i = series.Count - 1; i >= 0; i--)
        {
            var color = new SolidColorBrush(ColorOf(series[i].Color));
            var pen = new Pen(color, i == 0 ? 2.6 : 1.4);
            Point? previous = null;
            foreach (var sample in series[i].Samples)
            {
                if (sample.RssiDbm is not { } dbm)
                {
                    previous = null;
                    continue;
                }

                var point = new Point(X(sample.Time), Y(dbm, top, height));
                if (previous is { } from)
                {
                    context.DrawLine(pen, from, point);
                }

                context.DrawEllipse(color, null, point, 2, 2);
                previous = point;
            }
        }

        var first = Label(start.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10);
        context.DrawText(first, new Point(Left, top + height + 4));
        if (end > start)
        {
            var last = Label(end.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture), 10);
            var at = Math.Min(X(end) - (last.Width / 2), width - last.Width);
            if (at > Left + first.Width + 10)
            {
                context.DrawText(last, new Point(at, top + height + 4));
            }
        }
    }
}
