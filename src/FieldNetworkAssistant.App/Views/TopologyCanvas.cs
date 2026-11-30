using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using FieldNetworkAssistant.Core.Topology;

namespace FieldNetworkAssistant.App.Views;

/// <summary>
/// Draws a topology: relationships as lines whose colour and dashes say how they are known, devices as boxes. The
/// wheel zooms around the pointer, dragging moves the drawing, a click selects a device.
/// </summary>
public sealed class TopologyCanvas : Control
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 3.0;

    public static readonly StyledProperty<TopologyGraph?> GraphProperty = AvaloniaProperty.Register<TopologyCanvas, TopologyGraph?>(nameof(Graph));

    public static readonly StyledProperty<LayoutResult?> ArrangementProperty = AvaloniaProperty.Register<TopologyCanvas, LayoutResult?>(nameof(Arrangement));

    public static readonly StyledProperty<string?> SelectedIdProperty =
        AvaloniaProperty.Register<TopologyCanvas, string?>(nameof(SelectedId), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlySet<string>?> MatchesProperty = AvaloniaProperty.Register<TopologyCanvas, IReadOnlySet<string>?>(nameof(Matches));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<TopologyCanvas, double>(nameof(Zoom), 1.0, defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    /// <summary>Changing the number asks to show the whole drawing.</summary>
    public static readonly StyledProperty<int> FitRequestProperty = AvaloniaProperty.Register<TopologyCanvas, int>(nameof(FitRequest));

    private static readonly Typeface Regular = new("Segoe UI, $Default");
    private static readonly Typeface Bold = new("Segoe UI, $Default", FontStyle.Normal, FontWeight.SemiBold);

    private Vector _offset = new(10, 10);
    private Point? _drag;
    private bool _dragged;
    private bool _fitPending = true;

    static TopologyCanvas()
    {
        AffectsRender<TopologyCanvas>(GraphProperty, ArrangementProperty, SelectedIdProperty, MatchesProperty, ZoomProperty);
        FocusableProperty.OverrideDefaultValue<TopologyCanvas>(true);
        ClipToBoundsProperty.OverrideDefaultValue<TopologyCanvas>(true);
    }

    public TopologyGraph? Graph
    {
        get => GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public LayoutResult? Arrangement
    {
        get => GetValue(ArrangementProperty);
        set => SetValue(ArrangementProperty, value);
    }

    public string? SelectedId
    {
        get => GetValue(SelectedIdProperty);
        set => SetValue(SelectedIdProperty, value);
    }

    public IReadOnlySet<string>? Matches
    {
        get => GetValue(MatchesProperty);
        set => SetValue(MatchesProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public int FitRequest
    {
        get => GetValue(FitRequestProperty);
        set => SetValue(FitRequestProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FitRequestProperty)
        {
            Fit();
        }
        else if (change.Property == ArrangementProperty)
        {
            // The first drawing is shown whole; later refreshes keep where the user is looking.
            if (change.OldValue is null or LayoutResult { Width: 0 })
            {
                _fitPending = true;
            }
        }
        else if (change.Property == MatchesProperty && Matches is { Count: > 0 } found)
        {
            Show(found.First());
        }
    }

    /// <summary>Zoom and position such that everything is visible.</summary>
    public void Fit()
    {
        if (Arrangement is not { Width: > 0, Height: > 0 } layout || Bounds.Width < 50 || Bounds.Height < 50)
        {
            _fitPending = true;
            return;
        }

        _fitPending = false;
        var zoom = Math.Clamp(Math.Min(Bounds.Width / layout.Width, Bounds.Height / layout.Height), MinZoom, 1.0);
        SetCurrentValue(ZoomProperty, zoom);
        _offset = new Vector(Math.Max(0, (Bounds.Width - (layout.Width * zoom)) / 2), 0);
        InvalidateVisual();
    }

    /// <summary>Moves a device into the middle when it is outside the view.</summary>
    private void Show(string id)
    {
        if (Arrangement?.Positions.TryGetValue(id, out var at) != true)
        {
            return;
        }

        var box = new Rect((at.X * Zoom) + _offset.X, (at.Y * Zoom) + _offset.Y, TopologyLayout.NodeWidth * Zoom, TopologyLayout.NodeHeight * Zoom);
        if (!new Rect(Bounds.Size).Contains(box))
        {
            _offset += new Vector((Bounds.Width / 2) - box.Center.X, (Bounds.Height / 2) - box.Center.Y);
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        context.FillRectangle(dark ? new SolidColorBrush(Color.Parse("#262626")) : Brushes.White, new Rect(Bounds.Size));
        if (Graph is not { } graph || Arrangement is not { } layout)
        {
            return;
        }

        if (_fitPending)
        {
            // Changing a property while drawing is not allowed; do it right after.
            Avalonia.Threading.Dispatcher.UIThread.Post(Fit);
        }

        var zoom = Zoom;
        var text = dark ? Brushes.White : Brushes.Black;
        var subtle = new SolidColorBrush(Color.Parse(dark ? "#B8B8B8" : "#505050"));
        var view = new Rect(-_offset.X / zoom, -_offset.Y / zoom, Bounds.Width / zoom, Bounds.Height / zoom);
        using var transform = context.PushTransform(Matrix.CreateScale(zoom, zoom) * Matrix.CreateTranslation(_offset.X, _offset.Y));

        var labels = new List<(Point At, string Text, IBrush Brush)>();
        foreach (var edge in graph.Edges)
        {
            if (!layout.Positions.TryGetValue(edge.From, out var from) || !layout.Positions.TryGetValue(edge.To, out var to))
            {
                continue;
            }

            var a = Centre(from);
            var b = Centre(to);
            if (!view.Intersects(new Rect(a, b).Normalize().Inflate(2)))
            {
                continue;
            }

            var (color, dash) = TopologyExport.Style(edge.Class);
            var selected = SelectedId is { } id && edge.Touches(id);
            var brush = new SolidColorBrush(Color.Parse(color));
            var width = selected ? 3.2 : 1.6;
            var pattern = dash.Length == 0 ? null : new DashStyle(dash.Split(' ').Select(d => double.Parse(d, CultureInfo.InvariantCulture) / width), 0);
            context.DrawLine(new Pen(brush, width, pattern), a, b);

            // Port names are shown for the selected device, near the far end of each line.
            if (selected)
            {
                if (edge.FromPort is { } near)
                {
                    labels.Add((Along(a, b, 0.27), near, brush));
                }

                if (edge.ToPort is { } far)
                {
                    labels.Add((Along(a, b, 0.73), far, brush));
                }
            }
        }

        var accent = new SolidColorBrush(Color.Parse("#0078D4"));
        var found = new SolidColorBrush(Color.Parse("#E8A100"));
        foreach (var node in graph.Nodes)
        {
            if (!layout.Positions.TryGetValue(node.Id, out var at))
            {
                continue;
            }

            var box = new Rect(at.X, at.Y, TopologyLayout.NodeWidth, TopologyLayout.NodeHeight);
            if (!view.Intersects(box))
            {
                continue;
            }

            var fill = new SolidColorBrush(Color.Parse(node.IsInfrastructure ? dark ? "#1F3550" : "#E3EDFA"
                : node.Kind == NodeKind.ThisComputer ? dark ? "#1F4429" : "#E2F3E6"
                : dark ? "#333333" : "#F4F4F4"));
            var matched = Matches?.Contains(node.Id) == true;
            var pen = node.Id == SelectedId ? new Pen(accent, 3) : matched ? new Pen(found, 3) : new Pen(new SolidColorBrush(Color.Parse(dark ? "#5F6B78" : "#8A96A3")), 1);
            context.DrawRectangle(fill, pen, new RoundedRect(box, 6));

            // Text this small cannot be read; leaving it out keeps large drawings quick.
            if (zoom < 0.35)
            {
                continue;
            }

            Draw(context, node.Label, Bold, 12, text, at.X + 8, at.Y + 5);
            Draw(context, TopologyGraph.KindName(node.Kind), Regular, 10, subtle, at.X + 8, at.Y + 22);
            Draw(context, node.Address ?? node.Mac?.ToString() ?? node.Vendor ?? string.Empty, Regular, 10, subtle, at.X + 8, at.Y + 36);
        }

        var background = new SolidColorBrush(Color.Parse(dark ? "#CC202020" : "#E6FFFFFF"));
        foreach (var (at, value, brush) in labels)
        {
            var formatted = Format(value, Regular, 10, brush);
            var origin = new Point(at.X - (formatted.Width / 2), at.Y - (formatted.Height / 2));
            context.FillRectangle(background, new Rect(origin, new Size(formatted.Width, formatted.Height)).Inflate(2), 3);
            context.DrawText(formatted, origin);
        }

        static Point Centre(NodePosition p) => new(p.X + (TopologyLayout.NodeWidth / 2), p.Y + (TopologyLayout.NodeHeight / 2));

        static Point Along(Point a, Point b, double share) => new(a.X + ((b.X - a.X) * share), a.Y + ((b.Y - a.Y) * share));
    }

    private static FormattedText Format(string value, Typeface face, double size, IBrush brush) =>
        new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush);

    private static void Draw(DrawingContext context, string value, Typeface face, double size, IBrush brush, double x, double y)
    {
        if (value.Length == 0)
        {
            return;
        }

        var formatted = Format(value, face, size, brush);
        formatted.MaxTextWidth = TopologyLayout.NodeWidth - 14;
        formatted.MaxLineCount = 1;
        formatted.Trimming = TextTrimming.CharacterEllipsis;
        context.DrawText(formatted, new Point(x, y));
    }

    private string? NodeAt(Point position)
    {
        if (Graph is null || Arrangement is not { } layout)
        {
            return null;
        }

        var point = new Point((position.X - _offset.X) / Zoom, (position.Y - _offset.Y) / Zoom);
        return Graph.Nodes.LastOrDefault(n => layout.Positions.TryGetValue(n.Id, out var at)
            && new Rect(at.X, at.Y, TopologyLayout.NodeWidth, TopologyLayout.NodeHeight).Contains(point))?.Id;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        _drag = e.GetPosition(this);
        _dragged = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is not { } from)
        {
            return;
        }

        var now = e.GetPosition(this);
        var delta = now - from;
        if (_dragged || Math.Abs(delta.X) + Math.Abs(delta.Y) > 3)
        {
            _dragged = true;
            _offset += delta;
            _drag = now;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is not null && !_dragged)
        {
            SetCurrentValue(SelectedIdProperty, NodeAt(e.GetPosition(this)));
        }

        _drag = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ZoomAround(e.GetPosition(this), Math.Pow(1.15, e.Delta.Y));
        e.Handled = true;
    }

    private void ZoomAround(Point centre, double factor)
    {
        var old = Zoom;
        var zoom = Math.Clamp(old * factor, MinZoom, MaxZoom);
        var at = new Vector(centre.X, centre.Y);
        _offset = at - ((at - _offset) * (zoom / old));
        SetCurrentValue(ZoomProperty, zoom);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        const double Step = 60;
        Vector? move = e.Key switch
        {
            Key.Left => new(Step, 0),
            Key.Right => new(-Step, 0),
            Key.Up => new(0, Step),
            Key.Down => new(0, -Step),
            _ => null,
        };
        if (move is { } by)
        {
            _offset += by;
            InvalidateVisual();
            e.Handled = true;
        }
        else if (e.Key is Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus)
        {
            ZoomAround(new Point(Bounds.Width / 2, Bounds.Height / 2), e.Key is Key.Add or Key.OemPlus ? 1.2 : 1 / 1.2);
            e.Handled = true;
        }
    }
}
