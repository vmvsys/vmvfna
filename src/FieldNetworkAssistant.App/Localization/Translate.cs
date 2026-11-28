using System.Globalization;
using Avalonia.Data.Converters;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.Localization;

/// <summary>
/// Translates stored texts when they are displayed (built-in profile names and descriptions). Text typed by the user
/// has no translation and is shown unchanged.
/// </summary>
public sealed class Translate : IValueConverter
{
    public static readonly Translate Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text ? L.T(text) : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public static string Category(DeviceCategory category) => L.T(category switch
    {
        DeviceCategory.AccessPoint => "Access point",
        DeviceCategory.AccessControl => "Access control",
        DeviceCategory.Recorder => "Recorder",
        DeviceCategory.Unknown => "Unknown category",
        _ => category.ToString(),
    });
}
