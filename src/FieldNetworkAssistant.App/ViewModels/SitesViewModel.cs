using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record SiteRow(string Id, string Name, string ActiveText, string Description)
{
    public bool IsActive => ActiveText.Length > 0;

    public override string ToString() => Name;
}

public sealed record ScanChoice(ScanSnapshot Scan)
{
    public string When => ReportBuilder.Time(Scan.Taken);

    public string Subnet => Scan.Subnet.ToString();

    public string Interface => Scan.InterfaceName;

    public int Devices => Scan.Hosts.Count;

    public string Ports
    {
        get
        {
            var all = Scan.ScannedPorts.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Concat((Scan.ScannedUdpPorts ?? []).Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/udp"))
                .ToList();
            return all.Count <= 6 ? string.Join(", ", all) : $"{string.Join(", ", all.Take(6))}... ({all.Count})";
        }
    }

    public override string ToString() => $"{When}  {Subnet}  ({Devices})";
}

public sealed record ChangeRow(string Address, string Change, string Before, string After, string Mac, uint AddressSort, string Status = "");

public sealed partial class SitesViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly MainViewModel _main;
    private bool _reloading;
    private ScanComparison? _comparison;

    [ObservableProperty]
    private IReadOnlyList<SiteRow> _sites = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(CanOpen))]
    [NotifyPropertyChangedFor(nameof(IsSaved))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveDetailsCommand))]
    [NotifyCanExecuteChangedFor(nameof(DuplicateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private SiteRow? _selectedSite;

    [ObservableProperty]
    private string _currentName = string.Empty;

    [ObservableProperty]
    private string _currentState = string.Empty;

    public const int ResultsTab = 1;

    [ObservableProperty]
    private int _tab;

    /// <summary>The history of the selected profile, newest first.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _history = [];

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Field> _facts = [];

    [ObservableProperty]
    private string _newName = string.Empty;

    [ObservableProperty]
    private bool _copySettings = true;

    [ObservableProperty]
    private IReadOnlyList<ScanChoice> _scans = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteScanCommand))]
    private ScanChoice? _selectedScan;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand))]
    private ScanChoice? _olderScan;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand))]
    private ScanChoice? _newerScan;

    [ObservableProperty]
    private IReadOnlyList<ChangeRow> _changes = [];

    [ObservableProperty]
    private string _comparisonText = string.Empty;

    /// <summary>Also list devices without a change, and those the other scan did not look at.</summary>
    [ObservableProperty]
    private bool _showEveryDevice;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportComparisonCommand))]
    private bool _isCompared;

    public SitesViewModel(AppServices services, IUserInterface ui, MainViewModel main)
    {
        _services = services;
        _ui = ui;
        _main = main;
        Results = new ProfileResultsViewModel(services);
        Chat = new ProfileNotesViewModel(services, ui, Report, ContentChanged);
        Files = new ProfileFilesViewModel(services, ui, Report, ContentChanged);
        services.Sites.Changed += (_, _) => OnUi(Reload);
        services.Sites.Switched += (_, _) => OnUi(() =>
        {
            SelectedSite = null;
            Reload();
        });
        Reload();
    }

    public override string Title => L.T("Site profiles");

    public override string Icon => "M12,2A7,7 0 0 0 5,9C5,14 12,22 12,22C12,22 19,14 19,9A7,7 0 0 0 12,2Z M12,7A2,2 0 1 1 11.99,7Z";

    /// <summary>A profile on disk is selected, not the guest profile.</summary>
    public bool IsSaved => SelectedSite is { } site && site.Id != SiteProfile.GuestId;

    public bool CanOpen => SelectedSite is { IsActive: false } && IsSaved;

    public bool CanDelete => CanOpen;

    public void Report(string? error)
    {
        if (error is not null)
        {
            Fail(error);
        }
    }

    public void Done(string message) => Info(message);

    public ProfileNotesViewModel Chat { get; }

    public ProfileResultsViewModel Results { get; }

    /// <summary>The results of the open profile, at those of the given tools.</summary>
    public void ShowResults(IReadOnlyList<string> tools)
    {
        SelectedSite = Sites.FirstOrDefault(s => s.Id == _services.Sites.Active.Id);
        Tab = ResultsTab;
        Results.Select(tools);
    }

    public ProfileFilesViewModel Files { get; }

    // Notes and files of the guest profile make it worth keeping.
    private void ContentChanged()
    {
        History = Current is { } site ? ProfileLog.Read(_services.Sites.ContentDirectory(site.Id)) : [];
        _main.UpdateProfileSummary();
    }

    private void ShowContent(SiteProfile? site)
    {
        Results.Show(site?.Id);
        Chat.Show(site?.Id);
        Files.Show(site?.Id);
        History = site is null ? [] : ProfileLog.Read(_services.Sites.ContentDirectory(site.Id));
    }

    /// <summary>What is open now and whether it has unsaved changes.</summary>
    public void ShowCurrent()
    {
        var active = _services.Sites.Active;
        CurrentName = SiteManager.DisplayName(active);
        var changed = _main.HasUnsavedChanges;
        CurrentState = active.IsGuest
            ? changed ? L.T("Nothing is saved yet. Save it as a profile to keep it.") : L.T("Empty. Open a profile of a site, or start working and save it.")
            : changed ? L.T("Has changes that are not saved.") : L.F("Saved {0}.", ReportBuilder.Time(active.Modified));
    }

    // Coming back to the page keeps what is being typed and compared; only what other pages may have added is read again.
    public override void Activate()
    {
        ShowCurrent();
        if (Current is { } site)
        {
            ShowFacts(site);
            ShowScans();
            ShowContent(site);
        }
    }

    public override void Relocalize()
    {
        base.Relocalize();
        Chat.Relocalize();
        Results.Relocalize();
        Files.Relocalize();
        Reload();
        if (_comparison is not null)
        {
            ShowComparison(_comparison);
        }
    }

    public void Reload()
    {
        var active = _services.Sites.Active;
        var selected = SelectedSite?.Id ?? active.Id;
        _reloading = true;
        var profiles = _services.Sites.Sites.AsEnumerable();
        if (active.IsGuest)
        {
            profiles = profiles.Prepend(active);
        }

        Sites = profiles
            .Select(s => s.Id == active.Id ? active : s)
            .Select(s => new SiteRow(s.Id, SiteManager.DisplayName(s), s.Id == active.Id ? L.T("open") : string.Empty, s.Description))
            .ToList();
        SelectedSite = Sites.FirstOrDefault(s => s.Id == selected) ?? Sites.FirstOrDefault(s => s.Id == active.Id);
        _reloading = false;
        ShowSite();
        if (_main.Sites is not null)
        {
            ShowCurrent();
        }
    }

    partial void OnSelectedSiteChanged(SiteRow? value)
    {
        if (!_reloading)
        {
            ShowSite();
        }
    }

    private SiteProfile? Current => SelectedSite is { } row ? _services.Sites.Find(row.Id) : null;

    private void ShowSite()
    {
        if (Current is not { } site)
        {
            (Name, Description, Notes) = (string.Empty, string.Empty, string.Empty);
            Facts = [];
            Scans = [];
            ShowContent(null);
            return;
        }

        (Name, Description, Notes) = (site.Name, site.Description, site.Notes);
        ShowFacts(site);
        ForgetComparison();
        ShowScans();
        ShowContent(site);
    }

    private void ShowFacts(SiteProfile site)
    {
        // The open profile is described by what is in use now.
        var active = site.Id == _services.Sites.Active.Id;
        var subnets = active ? _services.Settings.Current.Profiles : site.Settings.Profiles;
        var devices = _services.Sites.DevicesOf(site.Id);
        Facts =
        [
            new(L.T("Created"), ReportBuilder.Time(site.Created)),
            new(L.T("Subnets selected"), string.Join(", ", subnets.Where(p => p.Enabled).Select(p => p.Subnet.ToString())) is { Length: > 0 } list ? list : L.T("None")),
            new(L.T("Preferred interface"), site.Settings.PreferredAdapterName.Length > 0 ? site.Settings.PreferredAdapterName : L.T("Not set")),
            new(L.T("Known devices"), L.F("{0} (favorites: {1})", devices.Count, devices.Count(d => d.IsFavorite))),
            new(L.T("Monitored devices"), (active ? _services.MonitorList?.Invoke().Count ?? 0 : site.Settings.Monitors.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(L.T("Network setup"), DescribeNetwork(site.Settings.Network)),
            new(L.T("Folder"), site.IsGuest ? L.T("Temporary, until the profile is saved") : _services.Sites.ContentDirectory(site.Id)),
        ];
    }

    private static string DescribeNetwork(SiteNetworkState network)
    {
        var parts = new List<string>();
        if (network.Static is { } manual)
        {
            parts.Add(L.F("manual address {0}/{1}", manual.Address, manual.PrefixLength));
        }

        if (network.AutoConfigure)
        {
            parts.Add(L.T("additional addresses for the selected subnets"));
        }

        return parts.Count == 0 ? L.T("Nothing to apply") : $"{network.AdapterName}: {string.Join(", ", parts)}";
    }

    private void ShowScans()
    {
        var scans = Current is { } site ? _services.Sites.Scans(site.Id).LoadAll().Select(s => new ScanChoice(s)).ToList() : [];
        var older = OlderScan?.Scan.Id;
        var newer = NewerScan?.Scan.Id;
        Scans = scans;
        NewerScan = scans.FirstOrDefault(s => s.Scan.Id == newer) ?? scans.FirstOrDefault();

        // By default compare the newest scan with the previous one of the same network.
        OlderScan = scans.FirstOrDefault(s => s.Scan.Id == older)
                    ?? scans.Skip(1).FirstOrDefault(s => NewerScan is not null && s.Scan.Subnet == NewerScan.Scan.Subnet)
                    ?? scans.Skip(1).FirstOrDefault();
    }

    [RelayCommand]
    private void Create()
    {
        var (site, error) = _services.Sites.Create(NewName.Trim(), string.Empty, CopySettings);
        if (error is not null)
        {
            Fail(error);
            return;
        }

        NewName = string.Empty;
        Reload();
        SelectedSite = Sites.FirstOrDefault(s => s.Id == site!.Id);
        Info(L.F("Profile '{0}' created. Press Open to work with it.", site!.Name));
    }

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private Task OpenAsync() => SelectedSite is { } row ? _main.OpenProfileAsync(row.Id) : Task.CompletedTask;

    [RelayCommand]
    private Task NewGuestAsync() => _main.OpenGuestAsync();

    [RelayCommand]
    private Task SaveCurrentAsync() => _main.SaveProfileAsync();

    [RelayCommand]
    private Task SaveAsAsync() => _main.SaveProfileAsAsync();

    /// <summary>Name, description and notes of the selected profile.</summary>
    [RelayCommand(CanExecute = nameof(IsSaved))]
    private void SaveDetails()
    {
        if (SelectedSite is not { } row)
        {
            return;
        }

        var error = _services.Sites.Edit(row.Id, Name.Trim(), Description, Notes);
        _main.UpdateProfileSummary();
        if (error is not null)
        {
            Fail(error);
        }
        else if (row.Id == _services.Sites.Active.Id)
        {
            Info(L.T("Changed in the open profile. It is written to the profile when you save it."));
        }
        else
        {
            Info(L.T("Saved."));
        }
    }

    [RelayCommand(CanExecute = nameof(IsSaved))]
    private void Duplicate()
    {
        if (SelectedSite is not { } row)
        {
            return;
        }

        var (copy, error) = _services.Sites.Duplicate(row.Id);
        error ??= _services.SnmpProfiles.CopySecrets(row.Id, copy!.Id);
        if (copy is null)
        {
            Fail(error);
            return;
        }

        Reload();
        SelectedSite = Sites.FirstOrDefault(s => s.Id == copy.Id);
        if (error is null)
        {
            Info(L.F("Copy '{0}' created.", copy.Name));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (SelectedSite is not { } row
            || !await _ui.ConfirmAsync(L.T("Delete profile"), L.F("Delete the profile '{0}' with its devices, results, notes and files? This cannot be undone.", row.Name), L.T("Delete")))
        {
            return;
        }

        // The secrets of the profile's SNMP access go first: afterwards nobody would know about them.
        var error = _services.SnmpProfiles.ForgetSite(row.Id) ?? _services.Sites.Delete(row.Id);
        SelectedSite = null;
        Reload();
        if (error is null)
        {
            Info(L.F("Profile '{0}' deleted.", row.Name));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand(CanExecute = nameof(IsSaved))]
    private async Task ExportAsync()
    {
        if (SelectedSite is not { } row
            || await _ui.PickSaveFileAsync(L.T("Export profile"), SafeFileName(row.Name) + ".vmvsite.json", L.T("Profile file"), "json") is not { } path)
        {
            return;
        }

        if (row.Id == _services.Sites.Active.Id && _services.SaveActiveSite() is { } saving)
        {
            Fail(saving);
            return;
        }

        var error = _services.Sites.Export(row.Id, path);
        if (error is null)
        {
            Info(L.F("Profile exported to {0}. The file contains notes as typed, but no stored passwords.", path));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (await _ui.PickOpenFileAsync(L.T("Import profile"), L.T("Profile file"), "json") is not { } path)
        {
            return;
        }

        var (site, error) = _services.Sites.Import(path);
        if (error is not null)
        {
            Fail(error);
            return;
        }

        Reload();
        SelectedSite = Sites.FirstOrDefault(s => s.Id == site!.Id);
        Info(L.F("Profile '{0}' imported. Press Open to work with it.", site!.Name));
    }

    private bool HasScan => SelectedScan is not null;

    [RelayCommand(CanExecute = nameof(HasScan))]
    private async Task DeleteScanAsync()
    {
        if (SelectedScan is not { } scan || Current is not { } site
            || !await _ui.ConfirmAsync(L.T("Delete scan"), L.F("Delete the saved scan of {0} from {1}?", scan.Subnet, scan.When), L.T("Delete")))
        {
            return;
        }

        Fail(_services.Sites.Scans(site.Id).Delete(scan.Scan.Id));
        SelectedScan = null;
        ForgetComparison();
        ShowScans();
    }

    private bool HasPair => OlderScan is not null && NewerScan is not null && OlderScan.Scan.Id != NewerScan.Scan.Id;

    [RelayCommand(CanExecute = nameof(HasPair))]
    private void Compare()
    {
        if (OlderScan is { } older && NewerScan is { } newer)
        {
            _comparison = ScanComparer.Compare(older.Scan, newer.Scan);
            ShowComparison(_comparison);
        }
    }

    private void ShowComparison(ScanComparison comparison)
    {
        // Notes are written when comparing, so compare again after a language change.
        comparison = ScanComparer.Compare(comparison.Older, comparison.Newer);
        _comparison = comparison;
        string Value(DeviceChange change, string text) => ComparisonExport.Value(change, text, _services.Fingerprint.CategoryName);

        var statuses = comparison.Devices.GroupBy(d => d.Address).ToDictionary(g => g.Key, g => g.First().Status);
        var rows = comparison.Changes
            .Select(c => new ChangeRow(c.Address.ToString(), ScanComparer.Describe(c.Kind), Value(c, c.Before), Value(c, c.After), c.Mac?.ToString() ?? string.Empty, c.Address.Value,
                ScanComparer.Describe(c.Kind switch
                {
                    ChangeKind.Appeared => DeviceStatus.Added,
                    ChangeKind.Disappeared => DeviceStatus.Removed,
                    _ => statuses.GetValueOrDefault(c.Address, DeviceStatus.Modified),
                })))
            .ToList();
        if (ShowEveryDevice)
        {
            rows.AddRange(comparison.Devices
                .Where(d => d.Status is DeviceStatus.Unchanged or DeviceStatus.NotCollected)
                .Select(d => new ChangeRow(d.Address.ToString(),
                    d.NotCollected.Count > 0 ? L.F("Not collected: {0}", string.Join(", ", d.NotCollected.Select(ScanComparer.Describe))) : string.Empty,
                    string.Empty, string.Empty, d.Mac?.ToString() ?? string.Empty, d.Address.Value, ScanComparer.Describe(d.Status))));
            rows = [.. rows.OrderBy(r => r.AddressSort)];
        }

        rows.AddRange(comparison.Links.Select(l => new ChangeRow(string.Empty, L.T("Links between devices"),
            l.Added ? string.Empty : l.Link.ToString(), l.Added ? l.Link.ToString() : string.Empty, string.Empty, uint.MaxValue,
            ScanComparer.Describe(l.Added ? DeviceStatus.Added : DeviceStatus.Removed))));
        Changes = rows;
        IsCompared = true;

        var summary = L.F("Compared {0} with {1}: {2} change(s), {3} device(s) unchanged.", ReportBuilder.Time(comparison.Older.Taken), ReportBuilder.Time(comparison.Newer.Taken), comparison.Changes.Count, comparison.Unchanged);
        var counts = string.Join(", ", Enum.GetValues<DeviceStatus>().Select(status => $"{ScanComparer.Describe(status)}: {comparison.Count(status)}"));
        var lines = new List<string> { summary, counts };
        lines.AddRange(comparison.Notes);
        if (comparison.NotCompared.Count > 0)
        {
            lines.Add(L.F("Not compared, because one of the scans did not collect it: {0}.", string.Join(", ", comparison.NotCompared.Select(ScanComparer.Describe))));
        }

        ComparisonText = string.Join(Environment.NewLine, lines);
    }

    partial void OnShowEveryDeviceChanged(bool value)
    {
        if (_comparison is not null)
        {
            ShowComparison(_comparison);
        }
    }

    private void ForgetComparison()
    {
        Changes = [];
        ComparisonText = string.Empty;
        _comparison = null;
        IsCompared = false;
    }

    /// <param name="format">"pdf", "csv" or "json".</param>
    [RelayCommand(CanExecute = nameof(IsCompared))]
    private async Task ExportComparisonAsync(string format)
    {
        if (_comparison is not { } comparison || Current is not { } site)
        {
            return;
        }

        var name = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"comparison-{SafeFileName(site.Name)}-{DateTime.Now:yyyyMMdd-HHmm}");
        if (await _ui.PickSaveFileAsync(L.T("Export the comparison"), name, format.ToUpperInvariant(), format) is not { } path)
        {
            return;
        }

        try
        {
            var written = new List<string> { path };
            if (format == "json")
            {
                File.WriteAllText(path, ComparisonExport.Json(comparison, site.Name));
            }
            else
            {
                var document = ComparisonExport.Document(comparison, site.Name, _services.Fingerprint.CategoryName);
                if (format == "pdf")
                {
                    File.WriteAllBytes(path, PdfExport.Write(document));
                }
                else
                {
                    // One file per table; the device table is the main one.
                    written.Clear();
                    foreach (var table in CsvExport.Write(document, ','))
                    {
                        var file = table.Suffix.Length == 0 ? path : Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, $"{Path.GetFileNameWithoutExtension(path)}-{table.Suffix}.csv");
                        File.WriteAllBytes(file, CsvExport.Encode(table.Content));
                        written.Add(file);
                    }
                }
            }

            Info(L.F("Saved to {0}", string.Join(", ", written)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.Log.Error("The comparison could not be saved", ex);
            Fail(L.F("Could not save: {0}", ex.Message));
        }
    }

    public static string SafeFileName(string name)
    {
        var clean = new string(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').ToArray()).Trim();
        return clean.Length == 0 ? "site" : clean.Length <= 60 ? clean : clean[..60];
    }
}
