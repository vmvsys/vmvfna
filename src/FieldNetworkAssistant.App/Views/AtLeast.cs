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
    public static readonly AtLeast Instance = new();

    /// <summary>Top and bottom margin of such a page, which must fit into the window as well.</summary>
    private const double PageMargin = 32;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var minimum = parameter is string text && double.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        return value is double available && available - PageMargin > minimum ? available - PageMargin : minimum;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
