using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Sites;

public sealed record MonitorEntry
{
    public Ipv4Address Address { get; init; }

    public string Name { get; init; } = string.Empty;

    public MonitorMethod Method { get; init; }

    public int Port { get; init; }

    /// <summary>Interface the checks were bound to; another computer may not have it.</summary>
    public string? AdapterId { get; init; }

    public string InterfaceName { get; init; } = string.Empty;
}

/// <summary>The settings that belong to a site rather than to the program.</summary>
public sealed record SiteSettings
{
    public List<SubnetProfile> Profiles { get; init; } = SubnetProfile.CreateDefaults();

    public List<PortProfile> PortProfiles { get; init; } = PortProfile.CreateDefaults();

    public ScannerSettings Scanner { get; init; } = new();

    public MonitoringSettings Monitoring { get; init; } = new();

    /// <summary>Selected in the interface list when the site is activated, if present. Nothing is configured.</summary>
    public string? PreferredAdapterId { get; init; }

    public string PreferredAdapterName { get; init; } = string.Empty;

    public List<MonitorEntry> Monitors { get; init; } = [];

    /// <summary>Named SNMP settings without their secrets.</summary>
    public List<SnmpProfile> SnmpProfiles { get; init; } = [];
}

/// <summary>What a report of this site contains by default.</summary>
public sealed record SiteExportSettings
{
    public string Format { get; init; } = "Pdf";

    /// <summary>Names of the included sections; null means all.</summary>
    public List<string>? Sections { get; init; }

    /// <summary>
    /// Which set of sections existed when the choice was saved. Sections added since then are included: the user
    /// never had a chance to leave them out. Files written before this value existed read as 1.
    /// </summary>
    public int SectionSet { get; init; } = 1;

    public const int CurrentSectionSet = 4;
}

public sealed record SiteProfile
{
    public const string DefaultId = "default";
    public const int MaxNameLength = 100;
    public const int MaxTextLength = 4000;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>Empty for the default site until the user names it.</summary>
    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string Notes { get; init; } = string.Empty;

    public DateTimeOffset Created { get; init; } = DateTimeOffset.Now;

    public DateTimeOffset Modified { get; init; } = DateTimeOffset.Now;

    public SiteSettings Settings { get; init; } = new();

    public SiteExportSettings Export { get; init; } = new();

    public bool IsDefault => Id == DefaultId;

    /// <summary>Identifiers name folders, so only plain ones are accepted.</summary>
    public static bool IsValidId(string? id) =>
        id == DefaultId || (id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower));

    /// <summary>Repairs values from a hand-edited or imported file.</summary>
    public SiteProfile Normalize()
    {
        var settings = Settings ?? new SiteSettings();

        // The same limits as for the live settings.
        var checkedSettings = new AppSettings
        {
            Profiles = settings.Profiles ?? [],
            PortProfiles = settings.PortProfiles ?? [],
            Scanner = settings.Scanner ?? new(),
            Monitoring = settings.Monitoring ?? new(),
        }.Normalize();
        return this with
        {
            Name = Limit(Name, MaxNameLength).Trim(),
            Description = Limit(Description, MaxTextLength),
            Notes = Limit(Notes, MaxTextLength),
            Settings = settings with
            {
                Profiles = checkedSettings.Profiles,
                PortProfiles = checkedSettings.PortProfiles,
                Scanner = checkedSettings.Scanner,
                Monitoring = checkedSettings.Monitoring,
                PreferredAdapterName = Limit(settings.PreferredAdapterName, MaxNameLength),
                SnmpProfiles = (settings.SnmpProfiles ?? []).Where(p => p is not null).Select(p => p.Normalize()).DistinctBy(p => p.Id).Take(100).ToList(),
                Monitors = (settings.Monitors ?? [])
                    .Where(m => m is not null && m.Address.IsAssignableUnicast && Enum.IsDefined(m.Method)
                                && (m.Method != MonitorMethod.Tcp || m.Port is >= 1 and <= 65535))
                    .Select(m => m with { Name = Limit(m.Name, MaxNameLength), InterfaceName = Limit(m.InterfaceName, MaxNameLength) })
                    .Take(1000)
                    .ToList(),
            },
            Export = Export ?? new SiteExportSettings(),
        };
    }

    private static string Limit(string? text, int length) =>
        text is null ? string.Empty : text.Length <= length ? text : text[..length];
}
