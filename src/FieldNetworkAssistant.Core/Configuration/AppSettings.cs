using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Configuration;

public sealed class ConflictDetectionSettings
{
    /// <summary>Skip candidates that already appear in the neighbor cache of the adapter.</summary>
    public bool CheckNeighborCache { get; set; } = true;

    /// <summary>How long to wait for Windows duplicate address detection to finish.</summary>
    public int DadTimeoutSeconds { get; set; } = 10;

    /// <summary>How many host addresses to try in one subnet before giving up.</summary>
    public int MaxCandidates { get; set; } = 10;
}

public sealed class ScannerSettings
{
    public ScanMode Mode { get; set; } = ScanMode.Fast;

    public string PortProfileId { get; set; } = PortProfile.QuickId;

    public int Concurrency { get; set; } = 64;

    public int IcmpTimeoutMs { get; set; } = 1000;

    public int TcpTimeoutMs { get; set; } = 1500;

    public int TcpConcurrency { get; set; } = 100;
}

public sealed class MonitoringSettings
{
    public int IntervalSeconds { get; set; } = 5;

    public int TimeoutMs { get; set; } = 1000;
}

public sealed class StartupSettings
{
    public bool StartConfigurationOnLaunch { get; set; }

    public bool RemoveAddressesOnExit { get; set; } = true;

    public bool LaunchAtSignIn { get; set; }
}

/// <summary>Manual IP settings as typed.</summary>
public sealed record StaticSettings(string Address, string Mask, string Gateway, string Dns1, string Dns2);

public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>User interface language; by default it follows the Windows display language.</summary>
    public UiLanguage Language { get; set; } = UiLanguage.System;

    public string? SelectedAdapterId { get; set; }

    /// <summary>How long to wait for a DHCP lease after the link comes up before adding addresses anyway.</summary>
    public int DhcpWaitSeconds { get; set; } = 20;

    public bool RememberDiscoveredDevices { get; set; } = true;

    /// <summary>Allows adding addresses to virtual (hypervisor) adapters. VPN adapters are never changed.</summary>
    public bool AllowVirtualAdapters { get; set; }

    /// <summary>
    /// Read the Wi-Fi network name and access point address. Windows requires Location access for this and may ask
    /// for it, so nothing of the kind is read until the user requests it.
    /// </summary>
    public bool ReadWirelessNetworkName { get; set; }

    public List<SubnetProfile> Profiles { get; set; } = SubnetProfile.CreateDefaults();

    public List<PortProfile> PortProfiles { get; set; } = PortProfile.CreateDefaults();

    public ConflictDetectionSettings ConflictDetection { get; set; } = new();

    public ScannerSettings Scanner { get; set; } = new();

    public MonitoringSettings Monitoring { get; set; } = new();

    public StartupSettings Startup { get; set; } = new();

    /// <summary>Manual IP settings last used on each interface, offered again when the user switches DHCP off.</summary>
    public Dictionary<string, StaticSettings> LastStatic { get; set; } = [];

    /// <summary>Clamps values and drops invalid entries, so a hand-edited file cannot put the app in a bad state.</summary>
    public AppSettings Normalize()
    {
        Profiles = (Profiles ?? []).Where(p => p is not null && p.Validate() is null).DistinctBy(p => p.Id).ToList();
        PortProfiles = (PortProfiles ?? []).Where(p => p is not null && PortSpec.TryParse(p.Ports, out _, out _)).DistinctBy(p => p.Id).Select(p => p.Updated()).ToList();
        foreach (var builtIn in PortProfile.CreateDefaults())
        {
            if (PortProfiles.All(p => p.Id != builtIn.Id))
            {
                PortProfiles.Add(builtIn);
            }
        }

        if (!Enum.IsDefined(Language))
        {
            Language = UiLanguage.System;
        }

        ConflictDetection ??= new();
        Scanner ??= new();
        Monitoring ??= new();
        Startup ??= new();
        LastStatic = (LastStatic ?? []).Where(p => p.Value is not null).Take(64).ToDictionary(p => p.Key, p => p.Value);

        DhcpWaitSeconds = Math.Clamp(DhcpWaitSeconds, 3, 120);
        ConflictDetection.DadTimeoutSeconds = Math.Clamp(ConflictDetection.DadTimeoutSeconds, 4, 30);
        ConflictDetection.MaxCandidates = Math.Clamp(ConflictDetection.MaxCandidates, 1, 64);
        Scanner.Concurrency = Math.Clamp(Scanner.Concurrency, 1, 128);
        Scanner.IcmpTimeoutMs = Math.Clamp(Scanner.IcmpTimeoutMs, 100, 10000);
        Scanner.TcpTimeoutMs = Math.Clamp(Scanner.TcpTimeoutMs, 200, 15000);
        Scanner.TcpConcurrency = Math.Clamp(Scanner.TcpConcurrency, 1, 256);
        Monitoring.IntervalSeconds = Math.Clamp(Monitoring.IntervalSeconds, 1, 3600);
        Monitoring.TimeoutMs = Math.Clamp(Monitoring.TimeoutMs, 100, 10000);
        return this;
    }
}

/// <summary>Owns the persisted settings. All mutations go through <see cref="Update"/>.</summary>
public sealed class SettingsService
{
    private readonly Lock _gate = new();
    private readonly JsonStore<AppSettings> _store;
    private readonly IAppLog _log;

    public SettingsService(string path, IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _store = new JsonStore<AppSettings>(path, () => new AppSettings(), _log);
        Current = _store.Load().Normalize();
    }

    public event EventHandler? Changed;

    public AppSettings Current { get; private set; }

    public string? LoadWarning => _store.LoadWarning;

    /// <summary>Saves the change. Returns an error message when the file cannot be written.</summary>
    public string? Update(Action<AppSettings> change)
    {
        string? error = null;
        lock (_gate)
        {
            // Copy-on-write: background services keep reading a consistent snapshot.
            var copy = Clone(Current);
            change(copy);
            Current = copy.Normalize();
            error = TrySave();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return error;
    }

    public string? Reset() => Update(s =>
    {
        var defaults = new AppSettings();
        s.Profiles = defaults.Profiles;
        s.PortProfiles = defaults.PortProfiles;
        s.ConflictDetection = defaults.ConflictDetection;
        s.Scanner = defaults.Scanner;
        s.Monitoring = defaults.Monitoring;
        s.Startup = defaults.Startup;
        s.DhcpWaitSeconds = defaults.DhcpWaitSeconds;
        s.RememberDiscoveredDevices = defaults.RememberDiscoveredDevices;
        s.AllowVirtualAdapters = defaults.AllowVirtualAdapters;
        s.ReadWirelessNetworkName = defaults.ReadWirelessNetworkName;
        s.Language = defaults.Language;
    });

    private string? TrySave()
    {
        try
        {
            _store.Save(Current);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Settings could not be saved", ex);
            return L.F("Settings could not be saved: {0}", ex.Message);
        }
    }

    private static AppSettings Clone(AppSettings settings) =>
        System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            System.Text.Json.JsonSerializer.Serialize(settings, JsonDefaults.Options), JsonDefaults.Options)!;
}
