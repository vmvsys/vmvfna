using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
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

    public string Ports => Scan.ScannedPorts.Count <= 6
        ? string.Join(", ", Scan.ScannedPorts)
        : $"{string.Join(", ", Scan.ScannedPorts.Take(6))}... ({Scan.ScannedPorts.Count})";

    public override string ToString() => $"{When}  {Subnet}  ({Devices})";
}

public sealed record ChangeRow(string Address, string Change, string Before, string After, string Mac, uint AddressSort);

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
    [NotifyPropertyChangedFor(nameof(CanActivate))]
    [NotifyCanExecuteChangedFor(nameof(ActivateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    private SiteRow? _selectedSite;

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

    public SitesViewModel(AppServices services, IUserInterface ui, MainViewModel main)
    {
        _services = services;
        _ui = ui;
        _main = main;
        services.Sites.Changed += (_, _) => OnUi(Reload);
        Reload();
    }

    public override string Title => L.T("Site profiles");

    public override string Icon => "M12,2A7,7 0 0 0 5,9C5,14 12,22 12,22C12,22 19,14 19,9A7,7 0 0 0 12,2Z M12,7A2,2 0 1 1 11.99,7Z";

    public bool CanActivate => SelectedSite is { IsActive: false };

    public bool CanDelete => SelectedSite is { IsActive: false } site && site.Id != SiteProfile.DefaultId;

    public override void Activate() => ShowScans();

    public override void Relocalize()
    {
        base.Relocalize();
        Reload();
        if (_comparison is not null)
        {
            ShowComparison(_comparison);
        }
    }

    private void Reload()
    {
        var active = _services.Sites.Active.Id;
        var selected = SelectedSite?.Id ?? active;
        _reloading = true;
        Sites = _services.Sites.Sites
            .Select(s => new SiteRow(s.Id, SiteManager.DisplayName(s), s.Id == active ? L.T("active") : string.Empty, s.Description))
            .ToList();
        SelectedSite = Sites.FirstOrDefault(s => s.Id == selected) ?? Sites.FirstOrDefault(s => s.Id == active);
        _reloading = false;
        ShowSite();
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
            return;
        }

        var active = site.Id == _services.Sites.Active.Id;
        (Name, Description, Notes) = (site.Name, site.Description, site.Notes);

        // The active site is described by what is in use now.
        var subnets = active ? _services.Settings.Current.Profiles : site.Settings.Profiles;
        var devices = _services.Sites.DevicesOf(site.Id);
        Facts =
        [
            new(L.T("Created"), ReportBuilder.Time(site.Created)),
            new(L.T("Subnets selected"), string.Join(", ", subnets.Where(p => p.Enabled).Select(p => p.Subnet.ToString())) is { Length: > 0 } list ? list : L.T("None")),
            new(L.T("Preferred interface"), site.Settings.PreferredAdapterName.Length > 0 ? site.Settings.PreferredAdapterName : L.T("Not set")),
            new(L.T("Known devices"), L.F("{0} (favorites: {1})", devices.Count, devices.Count(d => d.IsFavorite))),
            new(L.T("Monitored devices"), (active ? _services.MonitorList?.Invoke().Count ?? 0 : site.Settings.Monitors.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ];
        Changes = [];
        ComparisonText = string.Empty;
        _comparison = null;
        ShowScans();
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
        Info(L.F("Site '{0}' created. Press Activate to work with it.", site!.Name));
    }

    [RelayCommand]
    private void Save()
    {
        if (SelectedSite is not { } row)
        {
            return;
        }

        var error = _services.Sites.Edit(row.Id, Name.Trim(), Description, Notes);
        if (error is null)
        {
            Info(L.T("Saved."));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanActivate))]
    private async Task ActivateAsync()
    {
        if (SelectedSite is not { } row)
        {
            return;
        }

        // Switching never changes the network by itself: running activities are stopped only with consent.
        var running = _main.Network.IsRunning || _main.Monitor.IsRunning;
        if (running && !await _ui.ConfirmAsync(
                L.T("Switch site"),
                L.T("Automatic configuration or monitoring is running. Switching stops it and removes the IP addresses the program added. Continue?"),
                L.T("Activate")))
        {
            return;
        }

        if (!await _main.StopActivitiesAsync())
        {
            Fail(L.T("The added addresses could not be removed; the site was not switched."));
            return;
        }

        var error = _services.Sites.Activate(row.Id, _main.Monitor.Entries(), _main.Network.SelectedAdapter?.Name);
        if (error is not null && _services.Sites.Active.Id != row.Id)
        {
            Fail(error);
            return;
        }

        _main.SiteChanged();
        Reload();
        if (error is null)
        {
            Info(L.F("Site '{0}' is active. The network configuration was not changed; press Start on the Network page when needed.", SiteManager.DisplayName(_services.Sites.Active)));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand]
    private void Duplicate()
    {
        if (SelectedSite is not { } row)
        {
            return;
        }

        if (row.Id == _services.Sites.Active.Id && _services.SaveActiveSite() is { } saving)
        {
            Fail(saving);
            return;
        }

        var (copy, error) = _services.Sites.Duplicate(row.Id);
        if (error is not null)
        {
            Fail(error);
            return;
        }

        Reload();
        SelectedSite = Sites.FirstOrDefault(s => s.Id == copy!.Id);
        Info(L.F("Copy '{0}' created.", copy!.Name));
    }

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (SelectedSite is not { } row
            || !await _ui.ConfirmAsync(L.T("Delete site"), L.F("Delete the site '{0}' with its devices, notes and saved scans? This cannot be undone.", row.Name), L.T("Delete")))
        {
            return;
        }

        var error = _services.Sites.Delete(row.Id);
        SelectedSite = null;
        Reload();
        if (error is null)
        {
            Info(L.F("Site '{0}' deleted.", row.Name));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (SelectedSite is not { } row
            || await _ui.PickSaveFileAsync(L.T("Export site"), SafeFileName(row.Name) + ".vmvsite.json", L.T("Site profile"), "json") is not { } path)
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
            Info(L.F("Site exported to {0}. The file contains notes as typed, but no stored passwords.", path));
        }
        else
        {
            Fail(error);
        }
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (await _ui.PickOpenFileAsync(L.T("Import site"), L.T("Site profile"), "json") is not { } path)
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
        Info(L.F("Site '{0}' imported. Press Activate to work with it.", site!.Name));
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
        Changes = [];
        ComparisonText = string.Empty;
        _comparison = null;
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
        string Value(DeviceChange change, string text) => change.Kind switch
        {
            ChangeKind.TypeChanged => _services.Fingerprint.CategoryName(text),
            ChangeKind.AvailabilityChanged => text == nameof(Core.Scanning.HostState.Responded) ? L.T("Answered ping") : L.T("Seen only by ARP"),
            _ => text,
        };
        Changes = comparison.Changes
            .Select(c => new ChangeRow(c.Address.ToString(), ScanComparer.Describe(c.Kind), c.Before.Length == 0 ? string.Empty : Value(c, c.Before), c.After.Length == 0 ? string.Empty : Value(c, c.After), c.Mac?.ToString() ?? string.Empty, c.Address.Value))
            .ToList();
        var summary = L.F("Compared {0} with {1}: {2} change(s), {3} device(s) unchanged.", ReportBuilder.Time(comparison.Older.Taken), ReportBuilder.Time(comparison.Newer.Taken), comparison.Changes.Count, comparison.Unchanged);
        ComparisonText = string.Join(Environment.NewLine, new[] { summary }.Concat(comparison.Notes));
    }

    public static string SafeFileName(string name)
    {
        var clean = new string(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').ToArray()).Trim();
        return clean.Length == 0 ? "site" : clean.Length <= 60 ? clean : clean[..60];
    }
}
