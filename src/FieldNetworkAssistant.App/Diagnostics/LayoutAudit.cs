using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace FieldNetworkAssistant.App.Diagnostics;

public sealed record LayoutProblem(string Kind, string Text, double Needed, double Available)
{
    public override string ToString() => $"{Kind}: \"{Text}\" needs {Needed:0} px, has {Available:0} px";
}

/// <summary>
/// Finds texts that do not fit where they are shown. Each visible text is measured with its real font and compared
/// with the space the layout gave it, and with the edges of the containers that would cut it off.
/// </summary>
public static class LayoutAudit
{
    private const double Tolerance = 1.5;

    /// <param name="isData">Texts that come from devices or the user; shortening them with an ellipsis is expected.</param>
    public static IReadOnlyList<LayoutProblem> Find(Visual root, Func<string, bool>? isData = null)
    {
        var problems = new List<LayoutProblem>();
        foreach (var block in root.GetVisualDescendants().OfType<TextBlock>())
        {
            var text = block.Text;
            if (string.IsNullOrWhiteSpace(text) || !block.IsEffectivelyVisible || block.Bounds.Width <= 0 || isData?.Invoke(text) == true)
            {
                continue;
            }

            var available = block.Bounds.Width - block.Padding.Left - block.Padding.Right;
            var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight);
            if (block.TextWrapping == TextWrapping.NoWrap)
            {
                var needed = text.Split('\n').Max(line => Measure(line, typeface, block.FontSize, double.PositiveInfinity).Width);
                if (needed > available + Tolerance)
                {
                    problems.Add(new("Too narrow", text, needed, available));
                    continue;
                }
            }
            else
            {
                // A wrapped text must get its full height, and no single word may be wider than the space.
                var word = text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Max(w => Measure(w, typeface, block.FontSize, double.PositiveInfinity).Width);
                // Selectable values (addresses, names from devices) are broken anywhere by wrapping.
                if (word > available + Tolerance && block is not SelectableTextBlock)
                {
                    problems.Add(new("Word wider than its place", text, word, available));
                    continue;
                }

                var height = Measure(text, typeface, block.FontSize, Math.Max(1, available + Tolerance)).Height;
                var space = block.Bounds.Height - block.Padding.Top - block.Padding.Bottom;
                if (height > space + (block.FontSize * 0.8))
                {
                    problems.Add(new("Too low", text, height, space));
                    continue;
                }
            }

            if (CutOff(block, root) is { } cut)
            {
                problems.Add(new("Cut off at the side", text, cut.Needed, cut.Available));
            }
        }

        return problems;
    }

    private static Size Measure(string text, Typeface typeface, double size, double maxWidth)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.Black);
        if (!double.IsPositiveInfinity(maxWidth))
        {
            formatted.MaxTextWidth = maxWidth;
        }

        return new Size(formatted.Width, formatted.Height);
    }

    /// <summary>Whether a container (or the window) hides the right edge of the control.</summary>
    private static (double Needed, double Available)? CutOff(Control control, Visual root)
    {
        if (InsideHorizontalScroller(control) || control.TranslatePoint(new Point(control.Bounds.Width, 0), root) is not { } right)
        {
            return null;
        }

        if (right.X > root.Bounds.Width + Tolerance)
        {
            return (right.X, root.Bounds.Width);
        }

        foreach (var ancestor in control.GetVisualAncestors().OfType<Control>())
        {
            if (ancestor.ClipToBounds && ancestor.TranslatePoint(new Point(ancestor.Bounds.Width, 0), root) is { } edge && right.X > edge.X + Tolerance)
            {
                return (right.X, edge.X);
            }
        }

        return null;
    }

    private static bool InsideHorizontalScroller(Control control) =>
        control.GetVisualAncestors().Any(a => a is DataGrid || a is ScrollViewer { HorizontalScrollBarVisibility: ScrollBarVisibility.Auto or ScrollBarVisibility.Visible });
}
