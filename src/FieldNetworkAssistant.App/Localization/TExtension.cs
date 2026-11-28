using System.Collections.Concurrent;
using System.ComponentModel;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.Localization;

/// <summary>One translatable text that updates the controls bound to it when the language changes.</summary>
public sealed class LocalizedText : INotifyPropertyChanged
{
    private static readonly ConcurrentDictionary<string, LocalizedText> Cache = new(StringComparer.Ordinal);

    private readonly string _english;

    static LocalizedText() => L.Changed += (_, _) =>
    {
        foreach (var text in Cache.Values)
        {
            text.PropertyChanged?.Invoke(text, new PropertyChangedEventArgs(nameof(Value)));
        }
    };

    private LocalizedText(string english) => _english = english;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Value => L.T(_english);

    public static LocalizedText For(string english) => Cache.GetOrAdd(english, key => new LocalizedText(key));
}

/// <summary>XAML: <c>{l:T 'English text'}</c>.</summary>
public sealed class TExtension(string text) : MarkupExtension
{
    public string Text { get; } = text;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new ReflectionBinding(nameof(LocalizedText.Value)) { Source = LocalizedText.For(Text), Mode = BindingMode.OneWay };
}
