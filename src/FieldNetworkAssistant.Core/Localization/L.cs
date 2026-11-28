using System.Globalization;

namespace FieldNetworkAssistant.Core.Localization;

/// <summary>The language chosen in the settings.</summary>
public enum UiLanguage
{
    /// <summary>Russian when the Windows display language is Russian, otherwise English.</summary>
    System,
    English,
    Russian,
}

/// <summary>
/// User interface texts. The English text is the key: a text without a translation is shown in English. Texts are
/// translated when they are produced, and the language can change while the application runs. Log event names and
/// diagnostic reports stay in English; reasons quoted inside log entries can be in the interface language.
/// </summary>
public static class L
{
    private static volatile bool _russian;

    /// <summary>Raised after the language changed, on the thread that changed it.</summary>
    public static event EventHandler? Changed;

    public static bool IsRussian => _russian;

    public static bool ResolvesToRussian(UiLanguage choice, bool systemIsRussian) =>
        choice == UiLanguage.Russian || (choice == UiLanguage.System && systemIsRussian);

    public static void Apply(UiLanguage choice, bool systemIsRussian) => Use(ResolvesToRussian(choice, systemIsRussian));

    public static void Use(bool russian)
    {
        if (_russian == russian)
        {
            return;
        }

        _russian = russian;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static string T(string english) =>
        _russian && Russian.Texts.TryGetValue(english, out var translated) ? translated : english;

    /// <summary>Translates a composite format string and fills in the values.</summary>
    public static string F(string english, params object?[] args) => string.Format(CultureInfo.InvariantCulture, T(english), args);
}
