using System.Globalization;
using Avalonia.Data.Converters;

namespace FieldNetworkAssistant.App.Views;

/// <summary>
/// For pages with a table or tile area that takes the remaining height: the page fills the window, but never becomes
/// lower than the given height, so that on a small or strongly scaled screen it scrolls instead of squeezing the
/// content away.
/// </summary>
public sealed class AtLeast : IValueConverter
{
    /// <summary>For the height of a page.</summary>
    public static readonly AtLeast Instance = new(PageMargin);

    /// <summary>For the width of a table that scrolls sideways when the window is narrow.</summary>
    public static readonly AtLeast Width = new(0);

    /// <summary>Top and bottom margin of such a page, which must fit into the window as well.</summary>
    private const double PageMargin = 32;

    private readonly double _margin;

    private AtLeast(double margin) => _margin = margin;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var minimum = parameter is string text && double.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        return value is double available && available - _margin > minimum ? available - _margin : minimum;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// For a page whose upper part grows when the window narrows: the page fills the window, and never becomes lower than
/// the upper part plus the given height for everything below it.
/// </summary>
public sealed class FillBelow : IMultiValueConverter
{
    public static readonly FillBelow Instance = new();

    private const double PageMargin = 32;

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var below = parameter is string text && double.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        var window = values.Count > 0 && values[0] is double height ? height - PageMargin : 0;
        var above = values.Count > 1 && values[1] is double upper ? upper : 0;
        return Math.Max(window, above + below);
    }
}
