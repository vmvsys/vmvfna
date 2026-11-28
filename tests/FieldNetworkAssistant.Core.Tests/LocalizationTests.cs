using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Tests;

[CollectionDefinition(nameof(LanguageCollection), DisableParallelization = true)]
public sealed class LanguageCollection;

/// <summary>Changes the process-wide language, so it does not run next to other tests.</summary>
[Collection(nameof(LanguageCollection))]
public sealed class LocalizationTests : IDisposable
{
    public void Dispose() => L.Use(false);

    private static string SourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FieldNetworkAssistant.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found."), "src");
    }

    /// <summary>Every text passed to L.T / L.F in code, or written as {l:T '...'} in a view.</summary>
    private static List<(string File, string Key)> KeysInSource()
    {
        var keys = new List<(string, string)>();
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            if (file.EndsWith(".cs", StringComparison.Ordinal))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(file), """\bL\.[TF]\("((?:[^"\\]|\\.)*)" """.TrimEnd()))
                {
                    keys.Add((Path.GetFileName(file), Regex.Unescape(m.Groups[1].Value)));
                }
            }
            else if (file.EndsWith(".axaml", StringComparison.Ordinal))
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\{l:T '((?:[^'\\]|\\.)*)'\}"))
                {
                    keys.Add((Path.GetFileName(file), m.Groups[1].Value.Replace("\\'", "'").Replace("\\\\", "\\")));
                }
            }
        }

        return keys;
    }

    [Fact]
    public void Every_text_in_the_source_has_a_Russian_translation()
    {
        var keys = KeysInSource();
        Assert.True(keys.Count > 400, $"only {keys.Count} keys found");
        var missing = keys.Where(k => !Russian.Texts.ContainsKey(k.Key)).Select(k => $"{k.File}: {k.Key}").Distinct().ToList();
        Assert.True(missing.Count == 0, "Missing translations:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void Texts_built_from_data_are_translated_too()
    {
        var keys = new List<string>();
        keys.AddRange(SubnetProfile.CreateDefaults().Select(p => p.Description));
        keys.AddRange(PortProfile.CreateDefaults().Select(p => p.Name));
        keys.AddRange(["Online", "Offline", "tentative", "duplicate", "deprecated", "preferred", "added by this app", "built in", "updated by user"]);
        keys.AddRange(["Timed out", "Network unreachable", "Host unreachable", "No answer within the timeout", "Unknown vendor", "Open (no encryption)", "2.4 GHz"]);
        keys.AddRange(Enum.GetNames<DeviceCategory>().Select(n => n switch { "AccessPoint" => "Access point", "AccessControl" => "Access control", "Unknown" => "Unknown category", _ => n }));
        var missing = keys.Where(k => !Russian.Texts.ContainsKey(k)).Distinct().ToList();
        Assert.True(missing.Count == 0, string.Join('|', missing));
    }

    [Fact]
    public void Translations_use_the_same_values_as_the_original()
    {
        static string Placeholders(string text) =>
            string.Join(' ', Regex.Matches(text, @"\{\d+(:[^}]*)?\}").Select(m => m.Value).Distinct().Order(StringComparer.Ordinal));

        foreach (var (english, russian) in Russian.Texts)
        {
            Assert.True(Placeholders(english) == Placeholders(russian), $"{english} -> {russian}");
            Assert.False(string.IsNullOrWhiteSpace(russian), english);
            var values = Enumerable.Range(0, 8).Select(i => (object)i).ToArray();
            _ = string.Format(russian, values);
        }
    }

    [Theory]
    [InlineData(UiLanguage.System, true, true)]
    [InlineData(UiLanguage.System, false, false)]
    [InlineData(UiLanguage.English, true, false)]
    [InlineData(UiLanguage.Russian, false, true)]
    public void Resolves_the_language(UiLanguage choice, bool systemIsRussian, bool russian) =>
        Assert.Equal(russian, L.ResolvesToRussian(choice, systemIsRussian));

    [Fact]
    public void Switches_at_run_time_and_reports_it_once()
    {
        var changes = 0;
        EventHandler handler = (_, _) => changes++;
        L.Changed += handler;
        L.Use(false);
        L.Use(true);
        L.Use(true);
        Assert.Equal("Сеть", L.T("Network"));
        Assert.Equal("Устройств: 5", L.F("{0} device(s)", 5));
        Assert.Equal("Text without translation", L.T("Text without translation"));
        L.Use(false);
        L.Changed -= handler;
        Assert.Equal(2, changes);
        Assert.Equal("Network", L.T("Network"));
    }

    [Fact]
    public void Core_messages_come_in_the_selected_language()
    {
        L.Use(true);
        Assert.False(SubnetProfile.TryCreate("1.2", "24", "", null, true, out _, out var error));
        Assert.StartsWith("Введите адрес подсети", error);
        Assert.False(PortSpec.TryParse("abc", out _, out var portError));
        Assert.Contains("не порт", portError);
        Assert.Equal("Ожидание DHCP", DhcpStateEvaluator.Describe(LinkState.WaitingForDhcp));
    }

    [Fact]
    public void Search_ignores_the_case_of_Cyrillic_text()
    {
        var record = new DeviceRecord { Description = "Камера у ВОРОТ" };
        Assert.Single(DeviceInventory.Filter([record], "камера ворот"));
    }
}
