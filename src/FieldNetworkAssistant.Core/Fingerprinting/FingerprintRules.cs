using System.Text.Json;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Fingerprinting;

public sealed record FingerprintCategory
{
    public string Id { get; init; } = string.Empty;

    public string En { get; init; } = string.Empty;

    public string Ru { get; init; } = string.Empty;
}

/// <summary>
/// One piece of evidence. All stated conditions must hold; within a condition any listed value is enough.
/// </summary>
public sealed record FingerprintRule
{
    public string Id { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    /// <summary>How strongly the observation alone suggests the category, 0..0.9.</summary>
    public double Weight { get; init; }

    public IReadOnlyList<int>? Ports { get; init; }

    /// <summary>Part of the vendor name from the MAC address.</summary>
    public IReadOnlyList<string>? Vendor { get; init; }

    public IReadOnlyList<string>? HostName { get; init; }

    /// <summary>Text in a web page title, server header or authentication realm.</summary>
    public IReadOnlyList<string>? HttpText { get; init; }

    public IReadOnlyList<string>? Banner { get; init; }

    public IReadOnlyList<string>? OnvifType { get; init; }

    public IReadOnlyList<string>? OnvifScope { get; init; }

    /// <summary>Text in the ONVIF name, model or hardware.</summary>
    public IReadOnlyList<string>? OnvifText { get; init; }

    /// <summary>Text in the SNMP system description or name.</summary>
    public IReadOnlyList<string>? SnmpText { get; init; }

    /// <summary>A UPnP device type, such as "InternetGatewayDevice".</summary>
    public IReadOnlyList<string>? UpnpType { get; init; }

    /// <summary>Text in the UPnP name, maker or model.</summary>
    public IReadOnlyList<string>? UpnpText { get; init; }

    public bool? Rtsp { get; init; }

    public bool? IsGateway { get; init; }

    /// <summary>Text conditions match whole words only.</summary>
    public bool WholeWord { get; init; }

    public string En { get; init; } = string.Empty;

    public string Ru { get; init; } = string.Empty;

    public bool HasCondition =>
        Ports is { Count: > 0 } || Vendor is { Count: > 0 } || HostName is { Count: > 0 } || HttpText is { Count: > 0 }
        || Banner is { Count: > 0 } || OnvifType is { Count: > 0 } || OnvifScope is { Count: > 0 } || OnvifText is { Count: > 0 }
        || SnmpText is { Count: > 0 } || UpnpType is { Count: > 0 } || UpnpText is { Count: > 0 }
        || Rtsp is not null || IsGateway is not null;
}

public sealed record FingerprintRuleDocument
{
    public int Version { get; init; } = 1;

    public List<FingerprintCategory> Categories { get; init; } = [];

    public List<FingerprintRule> Rules { get; init; } = [];
}

/// <summary>
/// The built-in rules, extended or overridden by "fingerprint-rules.json" in the data folder, so that categories and
/// rules can be added without a new version of the program.
/// </summary>
public sealed class FingerprintRuleSet
{
    public const string FileName = "fingerprint-rules.json";

    private const string EmbeddedName = "fingerprint-rules.json";
    private const long MaxUserFileBytes = 1024 * 1024;

    private FingerprintRuleSet(IReadOnlyList<FingerprintCategory> categories, IReadOnlyList<FingerprintRule> rules, string? warning)
    {
        Categories = categories;
        Rules = rules;
        Warning = warning;
    }

    public IReadOnlyList<FingerprintCategory> Categories { get; }

    public IReadOnlyList<FingerprintRule> Rules { get; }

    /// <summary>Why a user rule file was not (fully) used.</summary>
    public string? Warning { get; }

    public FingerprintCategory? Category(string id) => Categories.FirstOrDefault(c => c.Id == id);

    public FingerprintRule? Rule(string id) => Rules.FirstOrDefault(r => r.Id == id);

    public static FingerprintRuleSet BuiltIn { get; } = Load(null);

    /// <summary>Entries of the user file replace built-in ones with the same identifier; new ones are added.</summary>
    public static FingerprintRuleSet Load(string? userFile, IAppLog? log = null)
    {
        using var stream = typeof(FingerprintRuleSet).Assembly.GetManifestResourceStream(EmbeddedName)
                           ?? throw new InvalidOperationException("The built-in rules are missing.");
        var builtIn = JsonSerializer.Deserialize<FingerprintRuleDocument>(stream, JsonDefaults.Options)!;
        var categories = builtIn.Categories.ToList();
        var rules = builtIn.Rules.ToList();
        string? warning = null;
        if (userFile is not null && File.Exists(userFile))
        {
            try
            {
                if (new FileInfo(userFile).Length > MaxUserFileBytes)
                {
                    throw new InvalidDataException("The file is too large.");
                }

                var user = JsonSerializer.Deserialize<FingerprintRuleDocument>(File.ReadAllText(userFile), JsonDefaults.Options)
                           ?? throw new InvalidDataException("The file is empty.");
                foreach (var category in (user.Categories ?? []).Where(c => c is { Id.Length: > 0 }))
                {
                    categories.RemoveAll(c => c.Id == category.Id);
                    categories.Add(category);
                }

                foreach (var rule in (user.Rules ?? []).Where(r => r is { Id.Length: > 0 }))
                {
                    rules.RemoveAll(r => r.Id == rule.Id);
                    rules.Add(rule);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                log?.Error("The user fingerprint rules could not be read", ex, ("path", userFile));
                warning = ex.Message;
            }
        }

        // A rule without a condition would match everything; a weight of 1 would claim certainty.
        var usable = rules
            .Where(r => r.HasCondition && r.Weight > 0 && categories.Any(c => c.Id == r.Category))
            .Select(r => r with { Weight = Math.Min(r.Weight, 0.9) })
            .ToList();
        return new FingerprintRuleSet(categories, usable, warning);
    }
}
