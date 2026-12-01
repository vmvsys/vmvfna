using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>Written by earlier versions; read once to move their sites into profiles.</summary>
public sealed class SiteIndex
{
    public int SchemaVersion { get; set; } = 1;

    public string ActiveSiteId { get; set; } = SiteProfile.DefaultId;
}

/// <summary>Which profile the working copy belongs to, and what it looked like when it was last saved or opened.</summary>
public sealed class SessionDocument
{
    public int SchemaVersion { get; set; } = 1;

    public string ProfileId { get; set; } = string.Empty;

    public string Baseline { get; set; } = string.Empty;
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
/// Profiles on disk. Each saved profile is a folder with readable files under "Profiles". The program always works on
/// a copy in "Session": of the open profile, or of the empty guest profile it starts with. Nothing of the copy
/// reaches the profile until the user saves it. Notes, files and the history belong to the profile folder itself.
/// </summary>
public sealed class SiteManager
{
    private const long MaxImportBytes = 50 * 1024 * 1024;
    private const int MaxDevices = 20000;
    private const int MaxScans = 500;
    private const string MigrationMarker = ".migrated";

    private readonly string _data;
    private readonly SettingsService _settings;
    private readonly IAppLog _log;
    private readonly Lock _gate = new();
    private readonly List<SiteProfile> _sites = [];
    private readonly Dictionary<string, string> _folders = [];
    private readonly List<string> _warnings = [];
    private DeviceInventory? _inventory;
    private SiteProfile _active = new() { Id = SiteProfile.GuestId };
    private string _baseline = string.Empty;

    public SiteManager(string dataDirectory, SettingsService settings, IAppLog? log = null)
    {
        _data = dataDirectory;
        _settings = settings;
        _log = log ?? NullLog.Instance;
        Load();
        try
        {
            Migrate();
            if (!Resume())
            {
                SetAside();
                StartGuest();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _warnings.Add(Failure(ex));
        }
    }

    /// <summary>The list of profiles or a profile's description changed.</summary>
    public event EventHandler? Changed;

    /// <summary>The working copy now holds other data: everything that shows it must read it again.</summary>
    public event EventHandler? Switched;

    public string ProfilesDirectory => Path.Combine(_data, "Profiles");

    private string SessionDirectory => Path.Combine(_data, "Session");

    private string GuestDirectory => Path.Combine(_data, "Guest");

    private string SessionSettings => Path.Combine(SessionDirectory, ProfileFolders.Settings);

    private string SessionFile => Path.Combine(SessionDirectory, "session.json");

    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>Changes of the last run that were neither saved nor discarded are in the working copy again.</summary>
    public bool IsResumed { get; private set; }

    /// <summary>The saved profiles, by name.</summary>
    public IReadOnlyList<SiteProfile> Sites
    {
        get
        {
            lock (_gate)
            {
                return _sites.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
    }

    /// <summary>The open profile, as it is in the working copy.</summary>
    public SiteProfile Active => _active;

    public bool IsGuest => _active.IsGuest;

    public SiteProfile? Find(string id)
    {
        if (id == _active.Id)
        {
            return _active;
        }

        lock (_gate)
        {
            return _sites.FirstOrDefault(s => s.Id == id);
        }
    }

    public static string DisplayName(SiteProfile site) =>
        site.IsGuest ? L.T("Guest profile") : site.Name.Length > 0 ? site.Name : L.T("Unnamed profile");

    /// <summary>The folder with the notes, files and history of a profile.</summary>
    public string ContentDirectory(string id)
    {
        if (id == SiteProfile.GuestId)
        {
            return GuestDirectory;
        }

        lock (_gate)
        {
            return _folders.TryGetValue(id, out var folder) ? folder : throw new ArgumentException("Unknown profile.", nameof(id));
        }
    }

    /// <summary>Where the data of a profile is: the working copy for the open one.</summary>
    public string SettingsDirectory(string id) =>
        id == _active.Id ? SessionSettings : Path.Combine(ContentDirectory(id), ProfileFolders.Settings);

    public string DevicesPath(string id) => Path.Combine(SettingsDirectory(id), "devices.json");

    public string InfrastructurePath(string id) => Path.Combine(SettingsDirectory(id), "infrastructure.json");

    public ScanHistory Scans(string id) => new(Path.Combine(SettingsDirectory(id), "scans"), _log);

    public IReadOnlyList<ManagedSwitch> SwitchesOf(string id) => InfrastructureStore.Clean(
        new JsonStore<InfrastructureDocument>(InfrastructurePath(id), () => new InfrastructureDocument(), _log).Load().Switches);

    public IReadOnlyList<DeviceRecord> DevicesOf(string id)
    {
        if (id == _active.Id && _inventory is not null)
        {
            return _inventory.Records;
        }

        return new JsonStore<DeviceDocument>(DevicesPath(id), () => new DeviceDocument(), _log).Load().Devices ?? [];
    }

    /// <summary>The inventory follows the open profile.</summary>
    public void Attach(DeviceInventory inventory) => _inventory = inventory;

    /// <summary>Adds a line to the history of the open profile.</summary>
    public void Record(string text) => ProfileLog.Add(ContentDirectory(_active.Id), text);

    // ---- changes of the open profile ------------------------------------------------------------------------------

    public string? SaveSnmpProfiles(IReadOnlyList<SnmpProfile> profiles) =>
        Keep(_active with { Settings = _active.Settings with { SnmpProfiles = [.. profiles] } });

    public string? SaveExportSettings(SiteExportSettings export) => Keep(_active with { Export = export });

    public string? SaveNetworkState(SiteNetworkState network) =>
        Keep(_active with { Settings = _active.Settings with { Network = network } });

    /// <summary>Writes the live settings (and the monitor list) into the working copy.</summary>
    public string? CaptureActive(IReadOnlyList<MonitorEntry>? monitors = null, string? adapterName = null) =>
        Keep(Captured(monitors, adapterName));

    /// <summary>Whether the working copy differs from what was last saved or opened.</summary>
    public bool HasChanges(IReadOnlyList<MonitorEntry>? monitors = null) =>
        Signature(monitors) != _baseline || (IsGuest && GuestHasContent());

    /// <summary>Takes the present state as the unchanged one; called once the pages have loaded the data.</summary>
    public void MarkClean(IReadOnlyList<MonitorEntry>? monitors = null)
    {
        _baseline = Signature(monitors);
        WriteSession();
    }

    private bool GuestHasContent() =>
        ProfileFolders.HasFiles(Path.Combine(GuestDirectory, ProfileFolders.Chat))
        || ProfileFolders.HasFiles(Path.Combine(GuestDirectory, ProfileFolders.Files));

    private SiteProfile Captured(IReadOnlyList<MonitorEntry>? monitors, string? adapterName)
    {
        var settings = CaptureSettings(_active.Settings);
        if (monitors is not null)
        {
            settings = settings with { Monitors = [.. monitors] };
        }

        if (adapterName is not null)
        {
            settings = settings with { PreferredAdapterName = adapterName };
        }

        return (_active with { Settings = settings }).Normalize();
    }

    private string Signature(IReadOnlyList<MonitorEntry>? monitors)
    {
        var profile = Captured(monitors, null);
        var parts = new StringBuilder();
        parts.Append(JsonSerializer.Serialize(
            new { profile.Name, profile.Description, profile.Notes, Settings = profile.Settings with { PreferredAdapterName = string.Empty }, profile.Export },
            JsonDefaults.Options));
        parts.Append(JsonSerializer.Serialize(DevicesOf(_active.Id).OrderBy(d => d.Id), JsonDefaults.Options));
        try
        {
            if (Directory.Exists(SessionSettings))
            {
                foreach (var path in Directory.EnumerateFiles(SessionSettings, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    var name = Path.GetRelativePath(SessionSettings, path);

                    // The two files written above in their current form, and the copies kept beside them.
                    if (name is ProfileFolders.ProfileFile or "devices.json" || name.EndsWith(".bak", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    parts.Append(name).Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown is treated as changed: the user is asked rather than losing something.
            _log.Warn("The working copy could not be compared", ("reason", ex.Message));
            parts.Append(Guid.NewGuid());
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parts.ToString())));
    }

    private string? Keep(SiteProfile profile)
    {
        var changed = profile.Normalize();
        try
        {
            WriteProfile(SessionSettings, changed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        _active = changed;
        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    // ---- saving and opening ---------------------------------------------------------------------------------------

    /// <summary>Writes the working copy into the open profile.</summary>
    public string? Save(IReadOnlyList<MonitorEntry>? monitors = null, string? adapterName = null)
    {
        if (IsGuest)
        {
            return L.T("Save the guest profile under a name first.");
        }

        if (_inventory?.Save() is { } inventoryError)
        {
            return inventoryError;
        }

        var profile = Captured(monitors, adapterName) with { Modified = DateTimeOffset.Now };
        try
        {
            var folder = Rename(profile.Id, profile.Name);
            WriteProfile(SessionSettings, profile);
            ProfileFolders.Replace(SessionSettings, Path.Combine(folder, ProfileFolders.Settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        _active = profile;
        Remember(profile);
        Record(L.T("Profile saved."));
        MarkClean(monitors);
        IsResumed = false;
        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    /// <summary>
    /// Saves the working copy as a new profile and continues with it. From the guest profile its notes and files move
    /// along; from another profile they are copied.
    /// </summary>
    public (SiteProfile? Site, string? Error) SaveAs(string name, IReadOnlyList<MonitorEntry>? monitors = null, string? adapterName = null)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return (null, L.T("Enter a name for the profile."));
        }

        if (NameTaken(name, null))
        {
            return (null, L.T("A profile with this name already exists."));
        }

        if (_inventory?.Save() is { } inventoryError)
        {
            return (null, inventoryError);
        }

        var profile = (Captured(monitors, adapterName) with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Created = DateTimeOffset.Now,
            Modified = DateTimeOffset.Now,
        }).Normalize();
        var source = ContentDirectory(_active.Id);
        var wasGuest = IsGuest;
        string folder;
        try
        {
            folder = NewFolder(profile.Name);
            foreach (var part in new[] { ProfileFolders.Logs, ProfileFolders.Chat, ProfileFolders.Files })
            {
                var from = Path.Combine(source, part);
                if (Directory.Exists(from))
                {
                    ProfileFolders.Copy(from, Path.Combine(folder, part));
                }
            }

            WriteProfile(SessionSettings, profile);
            ProfileFolders.Replace(SessionSettings, Path.Combine(folder, ProfileFolders.Settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        lock (_gate)
        {
            _folders[profile.Id] = folder;
        }

        _active = profile;
        Remember(profile);
        if (wasGuest)
        {
            TryDelete(GuestDirectory);
        }

        Record(L.T("Profile saved."));
        MarkClean(monitors);
        IsResumed = false;
        Changed?.Invoke(this, EventArgs.Empty);
        return (profile, null);
    }

    /// <summary>
    /// Replaces the working copy with a saved profile. Whatever was not saved is gone, so the caller asks first.
    /// Network configuration is not touched.
    /// </summary>
    public string? Open(string id)
    {
        SiteProfile? saved;
        lock (_gate)
        {
            saved = _sites.FirstOrDefault(s => s.Id == id);
        }

        if (saved is null)
        {
            return L.T("The profile no longer exists.");
        }

        var wasGuest = IsGuest;
        var source = Path.Combine(ContentDirectory(id), ProfileFolders.Settings);
        string? warning;
        try
        {
            var profile = ReadProfile(source, id) ?? saved;
            ProfileFolders.Delete(SessionDirectory);
            Directory.CreateDirectory(SessionSettings);
            if (Directory.Exists(source))
            {
                ProfileFolders.Copy(source, SessionSettings);
            }

            _active = profile;
            warning = _inventory?.LoadFrom(DevicesPath(id));
            warning ??= Apply(profile.Settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        if (wasGuest)
        {
            TryDelete(GuestDirectory);
        }

        IsResumed = false;
        Record(L.T("Profile opened."));
        MarkClean(_active.Settings.Monitors);
        _log.Info("Profile opened", ("id", id));
        Switched?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
        return warning;
    }

    /// <summary>Starts an empty guest profile. Whatever was not saved is gone, so the caller asks first.</summary>
    public string? OpenGuest()
    {
        string? warning;
        try
        {
            warning = StartGuest();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        IsResumed = false;
        Switched?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
        return warning;
    }

    /// <summary>
    /// The program ends and the user has saved or given up the changes: the working copy is removed, and with the
    /// guest profile its notes and files.
    /// </summary>
    public void EndSession()
    {
        if (IsGuest)
        {
            TryDelete(GuestDirectory);
        }

        TryDelete(SessionDirectory);
    }

    private string? StartGuest()
    {
        ProfileFolders.Delete(GuestDirectory);
        ProfileFolders.Delete(SessionDirectory);
        Directory.CreateDirectory(SessionSettings);
        _active = new SiteProfile { Id = SiteProfile.GuestId }.Normalize();
        var warning = _inventory?.LoadFrom(DevicesPath(SiteProfile.GuestId));
        // With "start configuration when the program starts" the interface chosen before is still the one meant.
        var error = Apply(_active.Settings, clearAdapter: !_settings.Current.Startup.StartConfigurationOnLaunch);
        WriteProfile(SessionSettings, _active);
        MarkClean([]);
        return warning ?? error;
    }

    /// <summary>Continues with the working copy of a run that ended without the question about saving.</summary>
    private bool Resume()
    {
        var store = new JsonStore<SessionDocument>(SessionFile, () => new SessionDocument(), _log);
        var session = store.Load();
        if (!SiteProfile.IsValidId(session.ProfileId) || (session.ProfileId != SiteProfile.GuestId && !_folders.ContainsKey(session.ProfileId))
            || ReadProfile(SessionSettings, session.ProfileId) is not { } profile)
        {
            return false;
        }

        _active = profile;
        _baseline = session.Baseline;

        // The live settings were last written by that run and belong to this copy.
        if (!HasChanges(profile.Settings.Monitors))
        {
            return false;
        }

        IsResumed = true;
        return true;
    }

    /// <summary>
    /// Notes and files of a guest profile that cannot be continued are moved out of the way: only the user decides
    /// that they are not needed.
    /// </summary>
    private void SetAside()
    {
        if (!GuestHasContent())
        {
            return;
        }

        var recovered = Path.Combine(_data, "Recovered");
        Directory.CreateDirectory(recovered);
        var name = ProfileFolders.FreeName(recovered, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));
        Directory.Move(GuestDirectory, Path.Combine(recovered, name));
        _warnings.Add(L.F("Notes and files of an earlier guest profile were moved to {0}.", Path.Combine(_data, "Recovered")));
    }

    private void WriteSession()
    {
        try
        {
            new JsonStore<SessionDocument>(SessionFile, () => new SessionDocument(), _log)
                .Save(new SessionDocument { ProfileId = _active.Id, Baseline = _baseline });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("The session could not be recorded", ex);
        }
    }

    // ---- the list of profiles -------------------------------------------------------------------------------------

    /// <summary>Creates a profile with the factory settings, or with a copy of the current ones, without opening it.</summary>
    public (SiteProfile? Site, string? Error) Create(string name, string description, bool copyCurrentSettings)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            return (null, L.T("Enter a name for the profile."));
        }

        if (NameTaken(name, null))
        {
            return (null, L.T("A profile with this name already exists."));
        }

        var settings = copyCurrentSettings
            ? CaptureSettings(_active.Settings) with { Monitors = [], Network = new() }
            : new SiteSettings();
        var site = new SiteProfile { Name = name, Description = description, Settings = settings }.Normalize();
        var error = Add(site);
        return error is null ? (site, null) : (null, error);
    }

    public string? Edit(string id, string name, string description, string notes)
    {
        if (id == SiteProfile.GuestId || Find(id) is not { } site)
        {
            return L.T("The profile no longer exists.");
        }

        name = name.Trim();
        if (name.Length == 0)
        {
            return L.T("Enter a name for the profile.");
        }

        if (NameTaken(name, id))
        {
            return L.T("A profile with this name already exists.");
        }

        var edited = (site with { Name = name, Description = description, Notes = notes, Modified = DateTimeOffset.Now }).Normalize();

        // The open profile changes in the working copy; its folder is renamed when it is saved.
        if (id == _active.Id)
        {
            return Keep(edited);
        }

        try
        {
            var folder = Rename(id, edited.Name);
            WriteProfile(Path.Combine(folder, ProfileFolders.Settings), edited);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        Remember(edited);
        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    /// <summary>A copy with the saved data, notes and files of a profile.</summary>
    public (SiteProfile? Site, string? Error) Duplicate(string id)
    {
        SiteProfile? source;
        lock (_gate)
        {
            source = _sites.FirstOrDefault(s => s.Id == id);
        }

        if (source is null)
        {
            return (null, L.T("The profile no longer exists."));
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
            var folder = NewFolder(copy.Name);
            ProfileFolders.Copy(ContentDirectory(id), folder);
            WriteProfile(Path.Combine(folder, ProfileFolders.Settings), copy.Normalize());
            lock (_gate)
            {
                _folders[copy.Id] = folder;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        Remember(copy.Normalize());
        Changed?.Invoke(this, EventArgs.Empty);
        return (copy, null);
    }

    public string? Delete(string id)
    {
        if (id == _active.Id)
        {
            return L.T("Open another profile before deleting this one.");
        }

        if (id == SiteProfile.GuestId || Find(id) is null)
        {
            return L.T("The profile no longer exists.");
        }

        try
        {
            ProfileFolders.Delete(ContentDirectory(id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        lock (_gate)
        {
            _sites.RemoveAll(s => s.Id == id);
            _folders.Remove(id);
        }

        _log.Info("Profile deleted", ("id", id));
        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    /// <summary>Makes a profile's settings the live ones.</summary>
    private string? Apply(SiteSettings settings, bool clearAdapter = false) => _settings.Update(s =>
    {
        s.Profiles = [.. settings.Profiles];
        s.PortProfiles = [.. settings.PortProfiles];
        s.Scanner = Copy(settings.Scanner);
        s.Monitoring = Copy(settings.Monitoring);
        if (settings.PreferredAdapterId is not null || clearAdapter)
        {
            s.SelectedAdapterId = settings.PreferredAdapterId;
        }
    });

    public string? Export(string id, string path)
    {
        if (id == _active.Id)
        {
            var captured = CaptureActive() ?? _inventory?.Save();
            if (captured is not null)
            {
                return captured;
            }
        }

        if (Find(id) is not { } site)
        {
            return L.T("The profile no longer exists.");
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

    /// <summary>Adds the profile in the file as a new one. Existing profiles are never replaced.</summary>
    public (SiteProfile? Site, string? Error) Import(string path)
    {
        SiteExportFile? file;
        try
        {
            if (new FileInfo(path).Length > MaxImportBytes)
            {
                return (null, L.T("The file is too large to be a profile."));
            }

            file = JsonSerializer.Deserialize<SiteExportFile>(File.ReadAllText(path), JsonDefaults.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or FormatException)
        {
            _log.Warn("A profile file could not be imported", ("reason", ex.Message));
            return (null, L.T("The file is damaged or is not a profile."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        if (file is not { Format: SiteExportFile.FormatName, Site: { } imported })
        {
            return (null, L.T("The file is damaged or is not a profile."));
        }

        if (file.Version > 1)
        {
            return (null, L.T("The file was written by a newer version of the program."));
        }

        var name = imported.Name is { Length: > 0 } ? imported.Name : Path.GetFileNameWithoutExtension(path);
        var site = (imported with { Id = Guid.NewGuid().ToString("N"), Name = UniqueName(name), Modified = DateTimeOffset.Now }).Normalize();
        try
        {
            var folder = NewFolder(site.Name);
            var data = Path.Combine(folder, ProfileFolders.Settings);
            var devices = (file.Devices ?? []).Where(d => d is not null).DistinctBy(d => d.Id).Take(MaxDevices).Select(Sanitize).ToList();
            new JsonStore<DeviceDocument>(Path.Combine(data, "devices.json"), () => new DeviceDocument(), _log).Save(new DeviceDocument { Devices = devices });
            var switches = InfrastructureStore.Clean(file.Switches);
            if (switches.Count > 0)
            {
                new JsonStore<InfrastructureDocument>(Path.Combine(data, "infrastructure.json"), () => new InfrastructureDocument(), _log).Save(new InfrastructureDocument { Switches = switches });
            }

            var scans = new ScanHistory(Path.Combine(data, "scans"), _log);
            foreach (var scan in (file.Scans ?? []).Where(s => s is { Hosts: not null, ScannedPorts: not null }).Take(MaxScans))
            {
                scans.Save(scan with { Hosts = scan.Hosts.Where(h => h is { OpenPorts: not null }).ToList() });
            }

            WriteProfile(data, site);
            lock (_gate)
            {
                _folders[site.Id] = folder;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }

        Remember(site);
        Changed?.Invoke(this, EventArgs.Empty);
        return (site, null);
    }

    private static DeviceRecord Sanitize(DeviceRecord record) => record with
    {
        Description = record.Description ?? string.Empty,
        Notes = record.Notes ?? string.Empty,
        OpenPorts = record.OpenPorts ?? [],
        OpenUdpPorts = record.OpenUdpPorts ?? [],
        SwitchPort = record.SwitchPort is { } port ? port with { SwitchName = port.SwitchName ?? string.Empty, SwitchAddress = port.SwitchAddress ?? string.Empty, Port = port.Port ?? string.Empty, Vlans = port.Vlans ?? [] } : null,
        Http = record.Http ?? [],
        Banners = record.Banners ?? [],

        // An address inside an imported file must not carry a password either.
        Rtsp = record.Rtsp is { } rtsp ? rtsp with { Url = Rtsp.RtspUrl.Redact(rtsp.Url ?? string.Empty), Media = rtsp.Media ?? [], Reception = rtsp.Reception?.Where(r => r is not null).ToList() ?? [] } : null,
        Upnp = record.Upnp is { } upnp ? upnp with { Locations = upnp.Locations?.Select(l => Rtsp.RtspUrl.Redact(l ?? string.Empty)).ToList() ?? [], DeviceTypes = upnp.DeviceTypes ?? [] } : null,
    };

    private void WriteProfile(string settingsDirectory, SiteProfile profile) =>
        new JsonStore<SiteDocument>(Path.Combine(settingsDirectory, ProfileFolders.ProfileFile), () => new SiteDocument(), _log)
            .Save(new SiteDocument { Site = profile });

    private SiteProfile? ReadProfile(string settingsDirectory, string expectedId)
    {
        var path = Path.Combine(settingsDirectory, ProfileFolders.ProfileFile);
        if (!File.Exists(path) && !File.Exists(path + ".bak"))
        {
            return null;
        }

        var store = new JsonStore<SiteDocument>(path, () => new SiteDocument(), _log);
        var site = store.Load().Site;
        Collect(store.LoadWarning);
        return site is null ? null : (site with { Id = expectedId }).Normalize();
    }

    private void Load()
    {
        if (!Directory.Exists(ProfilesDirectory))
        {
            return;
        }

        foreach (var folder in Directory.GetDirectories(ProfilesDirectory).Order(StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.Combine(folder, ProfileFolders.Settings, ProfileFolders.ProfileFile);
            if (!File.Exists(path) && !File.Exists(path + ".bak"))
            {
                continue;
            }

            var store = new JsonStore<SiteDocument>(path, () => new SiteDocument(), _log);
            var site = store.Load().Site;
            Collect(store.LoadWarning);
            if (site is null || !SiteProfile.IsValidId(site.Id) || site.IsGuest)
            {
                _warnings.Add(L.F("The profile in folder {0} could not be read.", Path.GetFileName(folder)));
                continue;
            }

            // A folder copied by hand carries the identifier of its original; it becomes a profile of its own.
            if (_folders.ContainsKey(site.Id))
            {
                site = site with { Id = Guid.NewGuid().ToString("N"), Name = Path.GetFileName(folder) };
                try
                {
                    WriteProfile(Path.GetDirectoryName(path)!, site.Normalize());
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _warnings.Add(Failure(ex));
                    continue;
                }
            }

            _folders[site.Id] = folder;
            _sites.Add(site.Normalize());
        }
    }

    /// <summary>
    /// Copies the sites of earlier versions into profile folders, once. Their files stay where they are. The first
    /// site becomes a profile only if the user had put something into it.
    /// </summary>
    private void Migrate()
    {
        var marker = Path.Combine(ProfilesDirectory, MigrationMarker);
        if (File.Exists(marker))
        {
            return;
        }

        var old = Path.Combine(_data, "sites");
        var index = new JsonStore<SiteIndex>(Path.Combine(old, "index.json"), () => new SiteIndex(), _log).Load();
        var ids = new List<string> { SiteProfile.DefaultId };
        if (Directory.Exists(old))
        {
            ids.AddRange(Directory.GetDirectories(old).Select(d => Path.GetFileName(d))
                .Where(i => i != SiteProfile.DefaultId && i != SiteProfile.GuestId && SiteProfile.IsValidId(i)));
        }

        var moved = 0;
        foreach (var id in ids)
        {
            if (_folders.ContainsKey(id))
            {
                continue;
            }

            var source = Path.Combine(old, id);
            var stored = ReadOldSite(Path.Combine(source, "site.json"), id);
            if (stored is null && id != SiteProfile.DefaultId)
            {
                continue;
            }

            var site = stored ?? new SiteProfile { Id = id };
            if (id == index.ActiveSiteId)
            {
                // The settings of the site that was open are in the settings file of the program.
                site = site with { Settings = CaptureSettings(site.Settings) };
            }

            var devices = id == SiteProfile.DefaultId ? Path.Combine(_data, "devices.json") : Path.Combine(source, "devices.json");
            var switches = id == SiteProfile.DefaultId ? Path.Combine(_data, "infrastructure.json") : Path.Combine(source, "infrastructure.json");
            var scans = Path.Combine(source, "scans");
            if (id == SiteProfile.DefaultId && !WorthKeeping(site, devices, switches, scans))
            {
                continue;
            }

            if (site.Name.Length == 0)
            {
                site = site with { Name = id == SiteProfile.DefaultId ? L.T("Default site") : L.T("Unnamed profile") };
            }

            site = (site with { Name = UniqueName(site.Name) }).Normalize();
            var folder = NewFolder(site.Name);
            var data = Path.Combine(folder, ProfileFolders.Settings);
            Directory.CreateDirectory(data);
            foreach (var (from, name) in new[] { (devices, "devices.json"), (switches, "infrastructure.json") })
            {
                if (File.Exists(from))
                {
                    File.Copy(from, Path.Combine(data, name), overwrite: true);
                }
            }

            if (Directory.Exists(scans))
            {
                ProfileFolders.Copy(scans, Path.Combine(data, "scans"));
            }

            WriteProfile(data, site);
            _folders[site.Id] = folder;
            Remember(site);
            ProfileLog.Add(folder, L.T("Created from the data of an earlier version."));
            moved++;
        }

        Directory.CreateDirectory(ProfilesDirectory);
        File.WriteAllText(marker, string.Empty);
        if (moved > 0)
        {
            _log.Info("Sites of an earlier version were copied into profiles", ("count", moved));
        }
    }

    private SiteProfile? ReadOldSite(string path, string id)
    {
        if (!File.Exists(path) && !File.Exists(path + ".bak"))
        {
            return null;
        }

        var store = new JsonStore<SiteDocument>(path, () => new SiteDocument(), _log);
        var site = store.Load().Site;
        Collect(store.LoadWarning);
        if (site is null)
        {
            _warnings.Add(L.F("The profile in folder {0} could not be read.", id));
            return null;
        }

        return (site with { Id = id }).Normalize();
    }

    private bool WorthKeeping(SiteProfile site, string devices, string switches, string scans)
    {
        if (site.Name.Length > 0 || site.Notes.Length > 0 || site.Description.Length > 0 || File.Exists(switches) || ProfileFolders.HasFiles(scans))
        {
            return true;
        }

        if (File.Exists(devices) && (new JsonStore<DeviceDocument>(devices, () => new DeviceDocument(), _log).Load().Devices?.Count ?? 0) > 0)
        {
            return true;
        }

        // Subnets, port profiles or monitored devices the user set up.
        string Shape(SiteSettings s) => JsonSerializer.Serialize(
            new
            {
                Subnets = s.Profiles.Select(p => new { Network = p.Subnet.ToString(), p.Enabled, p.PreferredHostOffset, p.Description }),
                Ports = s.PortProfiles.Select(p => new { p.Name, p.Ports }),
                s.Monitors,
                s.SnmpProfiles,
            },
            JsonDefaults.Options);
        return Shape(site.Settings) != Shape(new SiteProfile().Normalize().Settings);
    }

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

    private string NewFolder(string name)
    {
        Directory.CreateDirectory(ProfilesDirectory);
        var folder = Path.Combine(ProfilesDirectory, ProfileFolders.FreeName(ProfilesDirectory, ProfileFolders.SafeName(name)));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Gives the folder of a profile the name of the profile. Returns where it is now.</summary>
    private string Rename(string id, string name)
    {
        var current = ContentDirectory(id);
        var wanted = ProfileFolders.SafeName(name);
        if (string.Equals(Path.GetFileName(current), wanted, StringComparison.Ordinal))
        {
            return current;
        }

        // Only a change of letter case: the folder exists under what the file system takes for the same name.
        var caseOnly = string.Equals(Path.GetFileName(current), wanted, StringComparison.OrdinalIgnoreCase);
        var target = Path.Combine(ProfilesDirectory, caseOnly ? wanted : ProfileFolders.FreeName(ProfilesDirectory, wanted));
        try
        {
            if (caseOnly)
            {
                Directory.Move(current, current + ".rename");
                Directory.Move(current + ".rename", target);
            }
            else
            {
                Directory.Move(current, target);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file of the profile is open elsewhere: the folder keeps its name, which does no harm.
            _log.Warn("A profile folder could not be renamed", ("reason", ex.Message));
            return current;
        }

        lock (_gate)
        {
            _folders[id] = target;
        }

        return target;
    }

    private string? Add(SiteProfile site)
    {
        try
        {
            var folder = NewFolder(site.Name);
            WriteProfile(Path.Combine(folder, ProfileFolders.Settings), site);
            lock (_gate)
            {
                _folders[site.Id] = folder;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }

        Remember(site);
        Changed?.Invoke(this, EventArgs.Empty);
        return null;
    }

    private void Remember(SiteProfile site)
    {
        lock (_gate)
        {
            _sites.RemoveAll(s => s.Id == site.Id);
            _sites.Add(site);
        }
    }

    private void TryDelete(string folder)
    {
        try
        {
            ProfileFolders.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn("A working folder could not be removed", ("path", folder), ("reason", ex.Message));
        }
    }

    private bool NameTaken(string name, string? exceptId) =>
        Sites.Any(s => s.Id != exceptId && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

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
        _log.Error("A profile file operation failed", ex);
        return L.F("The profile could not be saved: {0}", ex.Message);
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
