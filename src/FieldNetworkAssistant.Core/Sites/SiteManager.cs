using System.Text.Json;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Sites;

public sealed class SiteIndex
{
    public int SchemaVersion { get; set; } = 1;

    public string ActiveSiteId { get; set; } = SiteProfile.DefaultId;
}

public sealed class SiteDocument
{
    public int SchemaVersion { get; set; } = 1;

    public SiteProfile? Site { get; set; }
}

public sealed class ScanSnapshotDocument
{
    public int SchemaVersion { get; set; } = 1;

    public ScanSnapshot? Scan { get; set; }
}

/// <summary>The file written by "export site". It never contains credentials.</summary>
public sealed class SiteExportFile
{
    public const string FormatName = "vmvfna-site";

    public string Format { get; set; } = string.Empty;

    public int Version { get; set; } = 1;

    public SiteProfile? Site { get; set; }

    public List<DeviceRecord> Devices { get; set; } = [];

    public List<ScanSnapshot> Scans { get; set; } = [];

    /// <summary>Switches and the tables read from them. Contains no credentials.</summary>
    public List<ManagedSwitch> Switches { get; set; } = [];
}

/// <summary>
/// Site profiles on disk. The default site keeps using the files of earlier versions ("settings.json" and
/// "devices.json"), so an upgrade changes nothing. The live settings always are those of the active site; they are
/// written back to the site when another one is activated, exported or duplicated.
/// </summary>
public sealed class SiteManager
{
    private const long MaxImportBytes = 50 * 1024 * 1024;
    private const int MaxDevices = 20000;
    private const int MaxScans = 500;

    private readonly string _data;
    private readonly SettingsService _settings;
    private readonly IAppLog _log;
    private readonly Lock _gate = new();
    private readonly JsonStore<SiteIndex> _index;
    private readonly List<SiteProfile> _sites = [];
    private readonly List<string> _warnings = [];
    private DeviceInventory? _inventory;
    private string _activeId;

    public SiteManager(string dataDirectory, SettingsService settings, IAppLog? log = null)
    {
        _data = dataDirectory;
        _settings = settings;
        _log = log ?? NullLog.Instance;
        _index = new JsonStore<SiteIndex>(Path.Combine(SitesDirectory, "index.json"), () => new SiteIndex(), _log);
        var index = _index.Load();
        Collect(_index.LoadWarning);
        var defaultWasStored = File.Exists(Path.Combine(Folder(SiteProfile.DefaultId), "site.json"));
        Load();
        _activeId = _sites.Any(s => s.Id == index.ActiveSiteId) ? index.ActiveSiteId : SiteProfile.DefaultId;
        var fallback = _activeId != index.ActiveSiteId;
        if (fallback)
        {
            _warnings.Add(L.T("The active site could not be read; the default site is used."));
        }

        // The live settings still belong to the other site; keeping them would copy them over this one on the next
        // switch or exit.
        if ((fallback || _index.LoadWarning is not null) && (defaultWasStored || !Active.IsDefault))
        {
            Apply(Active.Settings);
        }
    }

    public event EventHandler? Changed;

    private string SitesDirectory => Path.Combine(_data, "sites");

    public IReadOnlyList<string> Warnings => _warnings;

    public IReadOnlyList<SiteProfile> Sites
    {
        get
        {
            lock (_gate)
            {
                return _sites
                    .OrderByDescending(s => s.IsDefault)
                    .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }

    public SiteProfile Active => Find(_activeId) ?? Find(SiteProfile.DefaultId)!;

    public SiteProfile? Find(string id)
    {
        lock (_gate)
        {
            return _sites.FirstOrDefault(s => s.Id == id);
        }
    }

    public static string DisplayName(SiteProfile site) =>
        site.Name.Length > 0 ? site.Name : site.IsDefault ? L.T("Default site") : L.T("Unnamed site");

    public string DevicesPath(string id) =>
        id == SiteProfile.DefaultId ? Path.Combine(_data, "devices.json") : Path.Combine(Folder(id), "devices.json");

    public string InfrastructurePath(string id) =>
        id == SiteProfile.DefaultId ? Path.Combine(_data, "infrastructure.json") : Path.Combine(Folder(id), "infrastructure.json");

    public IReadOnlyList<ManagedSwitch> SwitchesOf(string id) => InfrastructureStore.Clean(
        new JsonStore<InfrastructureDocument>(InfrastructurePath(id), () => new InfrastructureDocument(), _log).Load().Switches);

    public string? SaveSnmpProfiles(IReadOnlyList<SnmpProfile> profiles)
    {
        var active = Active;
        return Write((active with { Settings = active.Settings with { SnmpProfiles = [.. profiles] }, Modified = DateTimeOffset.Now }).Normalize());
    }

    /// <summary>The inventory follows the active site.</summary>
    public void Attach(DeviceInventory inventory) => _inventory = inventory;

    /// <summary>Creates a site with the factory settings, or with a copy of the current ones.</summary>
    public (SiteProfile? Site, string? Error) Create(string name, string description, bool copyCurrentSettings)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, L.T("Enter a name for the site."));
        }

        var settings = copyCurrentSettings
            ? CaptureSettings(Active.Settings) with { Monitors = [] }
            : new SiteSettings();
        var site = new SiteProfile { Name = name, Description = description, Settings = settings }.Normalize();
        var error = Write(site);
        return error is null ? (site, null) : (null, error);
    }

    public string? Edit(string id, string name, string description, string notes)
    {
        if (Find(id) is not { } site)
        {
            return L.T("The site no longer exists.");
        }

        if (string.IsNullOrWhiteSpace(name) && !site.IsDefault)
        {
            return L.T("Enter a name for the site.");
        }

        return Write((site with { Name = name, Description = description, Notes = notes, Modified = DateTimeOffset.Now }).Normalize());
    }

    public string? SaveExportSettings(SiteExportSettings export) =>
        Write(Active with { Export = export });

    /// <summary>Writes the live settings (and the monitor list) into the active site.</summary>
    public string? CaptureActive(IReadOnlyList<MonitorEntry>? monitors = null, string? adapterName = null)
    {
        var active = Active;
        var settings = CaptureSettings(active.Settings);
        if (monitors is not null)
        {
            settings = settings with { Monitors = [.. monitors] };
        }

        if (adapterName is not null)
        {
            settings = settings with { PreferredAdapterName = adapterName };
        }

        return Write((active with { Settings = settings, Modified = DateTimeOffset.Now }).Normalize());
    }

    /// <summary>A copy including devices and notes; scan history stays with the original.</summary>
    public (SiteProfile? Site, string? Error) Duplicate(string id)
    {
        if (id == _activeId)
        {
            var captured = CaptureActive();
            if (captured is not null || _inventory?.Save() is not null)
            {
                return (null, captured ?? L.T("The device list could not be saved."));
            }
        }

        if (Find(id) is not { } source)
        {
            return (null, L.T("The site no longer exists."));
        }

        var copy = source with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = UniqueName(L.F("{0} (copy)", DisplayName(source))),
            Created = DateTimeOffset.Now,
            Modified = DateTimeOffset.Now,
        };
        try
        {
            var devices = DevicesPath(source.Id);
            Directory.CreateDirectory(Folder(copy.Id));
            if (File.Exists(devices))
            {
                File.Copy(devices, DevicesPath(copy.Id));
            }

            var switches = InfrastructurePath(source.Id);
            if (File.Exists(switches))
            {
                File.Copy(switches, InfrastructurePath(copy.Id));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        var error = Write(copy.Normalize());
        return error is null ? (copy, null) : (null, error);
    }

    public string? Delete(string id)
    {
        if (id == SiteProfile.DefaultId)
        {
            return L.T("The default site cannot be deleted.");
        }

        if (id == _activeId)
        {
            return L.T("Activate another site before deleting this one.");
        }

        if (!SiteProfile.IsValidId(id) || Find(id) is null)
        {
            return L.T("The site no longer exists.");
        }

        try
        {
            Directory.Delete(Folder(id), recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        lock (_gate)
        {
            _sites.RemoveAll(s => s.Id == id);
        }

        _log.Info("Site deleted", ("id", id));
        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    /// <summary>
    /// Makes another site current: its settings, device list and monitored devices. Network configuration is not
    /// touched; the caller stops automatic configuration and monitoring first.
    /// </summary>
    public string? Activate(string id, IReadOnlyList<MonitorEntry> currentMonitors, string? currentAdapterName = null)
    {
        if (Find(id) is not { } target)
        {
            return L.T("The site no longer exists.");
        }

        if (id == _activeId)
        {
            return null;
        }

        if (CaptureActive(currentMonitors, currentAdapterName) is { } captureError)
        {
            return captureError;
        }

        if (_inventory?.SwitchTo(DevicesPath(id)) is { } inventoryError && _inventory.FilePath != DevicesPath(id))
        {
            return inventoryError;
        }

        var previous = _activeId;
        _activeId = id;
        try
        {
            _index.Save(new SiteIndex { ActiveSiteId = id });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _activeId = previous;
            _inventory?.SwitchTo(DevicesPath(previous));
            return Failure(ex);
        }

        var saveError = Apply(target.Settings);
        _log.Info("Site activated", ("id", id));
        Changed?.Invoke(this, EventArgs.Empty);
        return saveError;
    }

    /// <summary>Makes a site's settings the live ones.</summary>
    private string? Apply(SiteSettings settings) => _settings.Update(s =>
    {
        s.Profiles = [.. settings.Profiles];
        s.PortProfiles = [.. settings.PortProfiles];
        s.Scanner = Copy(settings.Scanner);
        s.Monitoring = Copy(settings.Monitoring);
        if (settings.PreferredAdapterId is not null)
        {
            s.SelectedAdapterId = settings.PreferredAdapterId;
        }
    });

    public string? Export(string id, string path)
    {
        if (id == _activeId)
        {
            var captured = CaptureActive() ?? _inventory?.Save();
            if (captured is not null)
            {
                return captured;
            }
        }

        if (Find(id) is not { } site)
        {
            return L.T("The site no longer exists.");
        }

        var file = new SiteExportFile
        {
            Format = SiteExportFile.FormatName,
            // User names belong to the credentials, which are never exported.
            Site = site with { Settings = site.Settings with { SnmpProfiles = [.. site.Settings.SnmpProfiles.Select(p => p with { UserName = string.Empty })] } },
            Switches = [.. SwitchesOf(id)],
            Devices = [.. DevicesOf(id)],
            Scans = [.. Scans(id).LoadAll()],
        };
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(file, JsonDefaults.Options));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }
    }

    /// <summary>Adds the site in the file as a new one. Existing sites are never replaced.</summary>
    public (SiteProfile? Site, string? Error) Import(string path)
    {
        SiteExportFile? file;
        try
        {
            if (new FileInfo(path).Length > MaxImportBytes)
            {
                return (null, L.T("The file is too large to be a site profile."));
            }

            file = JsonSerializer.Deserialize<SiteExportFile>(File.ReadAllText(path), JsonDefaults.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or FormatException)
        {
            _log.Warn("A site file could not be imported", ("reason", ex.Message));
            return (null, L.T("The file is damaged or is not a site profile."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        if (file is not { Format: SiteExportFile.FormatName, Site: { } imported })
        {
            return (null, L.T("The file is damaged or is not a site profile."));
        }

        if (file.Version > 1)
        {
            return (null, L.T("The file was written by a newer version of the program."));
        }

        var name = imported.Name is { Length: > 0 } ? imported.Name : Path.GetFileNameWithoutExtension(path);
        var site = (imported with { Id = Guid.NewGuid().ToString("N"), Name = UniqueName(name), Modified = DateTimeOffset.Now }).Normalize();
        try
        {
            Directory.CreateDirectory(Folder(site.Id));
            var devices = (file.Devices ?? []).Where(d => d is not null).DistinctBy(d => d.Id).Take(MaxDevices).Select(Sanitize).ToList();
            new JsonStore<DeviceDocument>(DevicesPath(site.Id), () => new DeviceDocument(), _log).Save(new DeviceDocument { Devices = devices });
            var switches = InfrastructureStore.Clean(file.Switches);
            if (switches.Count > 0)
            {
                new JsonStore<InfrastructureDocument>(InfrastructurePath(site.Id), () => new InfrastructureDocument(), _log).Save(new InfrastructureDocument { Switches = switches });
            }

            var scans = Scans(site.Id);
            foreach (var scan in (file.Scans ?? []).Where(s => s is { Hosts: not null, ScannedPorts: not null }).Take(MaxScans))
            {
                scans.Save(scan with { Hosts = scan.Hosts.Where(h => h is { OpenPorts: not null }).ToList() });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        var error = Write(site);
        return error is null ? (site, null) : (null, error);
    }

    public IReadOnlyList<DeviceRecord> DevicesOf(string id)
    {
        if (id == _activeId && _inventory is not null)
        {
            return _inventory.Records;
        }

        return new JsonStore<DeviceDocument>(DevicesPath(id), () => new DeviceDocument(), _log).Load().Devices ?? [];
    }

    public ScanHistory Scans(string id) => new(Path.Combine(Folder(id), "scans"), _log);

    private static DeviceRecord Sanitize(DeviceRecord record) => record with
    {
        Description = record.Description ?? string.Empty,
        Notes = record.Notes ?? string.Empty,
        OpenPorts = record.OpenPorts ?? [],
        SwitchPort = record.SwitchPort is { } port ? port with { SwitchName = port.SwitchName ?? string.Empty, SwitchAddress = port.SwitchAddress ?? string.Empty, Port = port.Port ?? string.Empty, Vlans = port.Vlans ?? [] } : null,
        Http = record.Http ?? [],
        Banners = record.Banners ?? [],

        // An address inside an imported file must not carry a password either.
        Rtsp = record.Rtsp is { } rtsp ? rtsp with { Url = Rtsp.RtspUrl.Redact(rtsp.Url ?? string.Empty), Media = rtsp.Media ?? [], Reception = rtsp.Reception?.Where(r => r is not null).ToList() ?? [] } : null,
        Upnp = record.Upnp is { } upnp ? upnp with { Locations = upnp.Locations?.Select(l => Rtsp.RtspUrl.Redact(l ?? string.Empty)).ToList() ?? [], DeviceTypes = upnp.DeviceTypes ?? [] } : null,
    };

    private SiteSettings CaptureSettings(SiteSettings previous)
    {
        var live = _settings.Current;
        return previous with
        {
            Profiles = [.. live.Profiles],
            PortProfiles = [.. live.PortProfiles],
            Scanner = Copy(live.Scanner),
            Monitoring = Copy(live.Monitoring),
            PreferredAdapterId = live.SelectedAdapterId ?? previous.PreferredAdapterId,
        };
    }

    private static T Copy<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;

    private string Folder(string id) => SiteProfile.IsValidId(id)
        ? Path.Combine(SitesDirectory, id)
        : throw new ArgumentException("Invalid site identifier.", nameof(id));

    private void Load()
    {
        if (Directory.Exists(SitesDirectory))
        {
            foreach (var folder in Directory.GetDirectories(SitesDirectory))
            {
                var id = Path.GetFileName(folder);
                var path = Path.Combine(folder, "site.json");
                if (!SiteProfile.IsValidId(id) || (!File.Exists(path) && !File.Exists(path + ".bak")))
                {
                    continue;
                }

                var store = new JsonStore<SiteDocument>(path, () => new SiteDocument(), _log);
                var site = store.Load().Site;
                Collect(store.LoadWarning);
                if (site is null)
                {
                    _warnings.Add(L.F("The site in folder {0} could not be read.", id));
                    continue;
                }

                _sites.Add((site with { Id = id }).Normalize());
            }
        }

        if (_sites.All(s => !s.IsDefault))
        {
            // First start of this version: the existing settings become the default site.
            _sites.Add(new SiteProfile { Id = SiteProfile.DefaultId, Settings = CaptureSettings(new SiteSettings()) }.Normalize());
        }
    }

    private string? Write(SiteProfile site)
    {
        try
        {
            new JsonStore<SiteDocument>(Path.Combine(Folder(site.Id), "site.json"), () => new SiteDocument(), _log).Save(new SiteDocument { Site = site });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        lock (_gate)
        {
            _sites.RemoveAll(s => s.Id == site.Id);
            _sites.Add(site);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    private string UniqueName(string name)
    {
        var existing = Sites.Select(DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var i = 2; existing.Contains(candidate); i++)
        {
            candidate = $"{name} ({i})";
        }

        return candidate;
    }

    private string Failure(Exception ex)
    {
        _log.Error("A site file operation failed", ex);
        return L.F("The site could not be saved: {0}", ex.Message);
    }

    private void Collect(string? warning)
    {
        if (warning is not null)
        {
            _warnings.Add(warning);
        }
    }
}

/// <summary>The saved scans of one site, one file each.</summary>
public sealed class ScanHistory(string directory, IAppLog? log = null)
{
    private readonly IAppLog _log = log ?? NullLog.Instance;

    public string? Save(ScanSnapshot scan)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var name = FormattableString.Invariant($"{scan.Taken.UtcDateTime:yyyyMMdd-HHmmss}-{scan.Id:N}.json");
            File.WriteAllText(Path.Combine(directory, name), JsonSerializer.Serialize(new ScanSnapshotDocument { Scan = scan }, JsonDefaults.Options));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("A scan could not be saved", ex);
            return L.F("The scan could not be saved: {0}", ex.Message);
        }
    }

    /// <summary>Newest first. Damaged files are skipped and left on disk.</summary>
    public IReadOnlyList<ScanSnapshot> LoadAll()
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var scans = new List<ScanSnapshot>();
        foreach (var path in Directory.GetFiles(directory, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<ScanSnapshotDocument>(File.ReadAllText(path), JsonDefaults.Options)?.Scan is { Hosts: not null, ScannedPorts: not null } scan)
                {
                    scans.Add(scan with { Hosts = scan.Hosts.Where(h => h is { OpenPorts: not null }).ToList() });
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                _log.Warn("A saved scan could not be read", ("path", path), ("reason", ex.Message));
            }
        }

        return scans.OrderByDescending(s => s.Taken).ToList();
    }

    public string? Delete(Guid id)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.GetFiles(directory, FormattableString.Invariant($"*-{id:N}.json")))
                {
                    File.Delete(path);
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("A saved scan could not be deleted", ex);
            return L.F("The scan could not be deleted: {0}", ex.Message);
        }
    }
}
