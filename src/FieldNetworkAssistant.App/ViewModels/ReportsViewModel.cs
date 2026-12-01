using FieldNetworkAssistant.Core.Logging;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Localization;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public enum ReportFormat
{
    Pdf,
    Html,
    Csv,
    Json,
}

public sealed partial class SectionChoice(ReportSections section, string name, bool selected) : ObservableObject
{
    public ReportSections Section => section;

    public string Name { get; } = name;

    [ObservableProperty]
    private bool _isSelected = selected;
}

public sealed record DataChoice(ScanSnapshot? Scan, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class ReportsViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly NetworkViewModel _network;
    private readonly MainViewModel _main;

    [ObservableProperty]
    private IReadOnlyList<SectionChoice> _sections = [];

    [ObservableProperty]
    private IReadOnlyList<DataChoice> _sources = [];

    [ObservableProperty]
    private DataChoice? _selectedSource;

    [ObservableProperty]
    private IReadOnlyList<Choice<ReportFormat>> _formats = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCsv))]
    private Choice<ReportFormat>? _selectedFormat;

    [ObservableProperty]
    private IReadOnlyList<Choice<char>> _separators = [];

    [ObservableProperty]
    private Choice<char>? _selectedSeparator;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private bool _isWorking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFile))]
    private string? _lastFile;

    [ObservableProperty]
    private string _siteText = string.Empty;

    public ReportsViewModel(AppServices services, IUserInterface ui, NetworkViewModel network, MainViewModel main)
    {
        _services = services;
        _ui = ui;
        _network = network;
        _main = main;
        Load();
        Separators = [];
        BuildChoices();
    }

    public override string Title => L.T("Reports");

    public override string Icon => "M6,2H14L19,7V22H6Z M13,3.5V8H17.5Z M8,12H16V13.5H8Z M8,15H16V16.5H8Z M8,18H13V19.5H8Z";

    public NetworkViewModel Network => _network;

    public bool IsCsv => SelectedFormat?.Value == ReportFormat.Csv;

    public bool HasFile => LastFile is not null;

    public override void Activate() => BuildSources();

    public override void Relocalize()
    {
        base.Relocalize();
        BuildChoices();
    }

    /// <summary>Takes over the export choices saved with the active site.</summary>
    public void Load()
    {
        var export = _services.Sites.Active.Export;
        var chosen = export.Sections is null
            ? ReportSections.Default
            : export.Sections.Aggregate(ReportSections.None, (all, name) => Enum.TryParse<ReportSections>(name, out var s) ? all | s : all);
        // Sections that did not exist when the choice was saved are offered selected.
        if (export.Sections is not null && export.SectionSet < 2)
        {
            chosen |= ReportSections.Snmp | ReportSections.Upnp;
        }

        if (export.Sections is not null && export.SectionSet < 3)
        {
            chosen |= ReportSections.Wifi;
        }

        if (export.Sections is not null && export.SectionSet < 4)
        {
            chosen |= ReportSections.Infrastructure | ReportSections.Topology;
        }

        Sections = Flags().Select(f => new SectionChoice(f.Section, f.Name, chosen.HasFlag(f.Section))).ToList();
        if (Formats.Count > 0 && Enum.TryParse<ReportFormat>(export.Format, out var format))
        {
            SelectedFormat = Formats.FirstOrDefault(c => c.Value == format) ?? Formats[0];
        }

        LastFile = null;
    }

    private static IEnumerable<(ReportSections Section, string Name)> Flags() =>
    [
        (ReportSections.Site, L.T("Site")),
        (ReportSections.Interface, L.T("Network interface")),
        (ReportSections.Dhcp, "DHCP"),
        (ReportSections.Routes, L.T("Route table")),
        (ReportSections.Traceroute, L.T("Last traceroute")),
        (ReportSections.ScanSummary, L.T("Scan summary")),
        (ReportSections.Devices, L.T("Devices")),
        (ReportSections.Ports, L.T("Open ports")),
        (ReportSections.Onvif, "ONVIF"),
        (ReportSections.Rtsp, "RTSP"),
        (ReportSections.Snmp, "SNMP"),
        (ReportSections.Upnp, "UPnP"),
        (ReportSections.Wifi, L.T("Wi-Fi networks")),
        (ReportSections.Infrastructure, L.T("Infrastructure")),
        (ReportSections.Topology, L.T("Topology")),
        (ReportSections.Fingerprint, L.T("Device type guesses")),
        (ReportSections.Monitoring, L.T("Availability")),
        (ReportSections.Notes, L.T("Notes")),
    ];

    private void BuildChoices()
    {
        var selected = Sections.Where(s => s.IsSelected).Aggregate(ReportSections.None, (all, s) => all | s.Section);
        Sections = Flags().Select(f => new SectionChoice(f.Section, f.Name, selected.HasFlag(f.Section))).ToList();

        var format = SelectedFormat?.Value
                     ?? (Enum.TryParse<ReportFormat>(_services.Sites.Active.Export.Format, out var saved) ? saved : ReportFormat.Pdf);
        Formats =
        [
            new(ReportFormat.Pdf, L.T("PDF - printable report")),
            new(ReportFormat.Html, L.T("HTML - web page")),
            new(ReportFormat.Csv, L.T("CSV - tables for spreadsheets")),
            new(ReportFormat.Json, L.T("JSON - data for programs")),
        ];
        SelectedFormat = Formats.First(c => c.Value == format);

        // Russian versions of spreadsheet programs expect a semicolon.
        var separator = SelectedSeparator?.Value ?? (L.IsRussian ? ';' : ',');
        Separators = [new(';', L.T("Semicolon (;)")), new(',', L.T("Comma (,)"))];
        SelectedSeparator = Separators.First(c => c.Value == separator);
        BuildSources();
    }

    private void BuildSources()
    {
        var site = _services.Sites.Active;
        SiteText = L.F("Report for the open profile: {0}", SiteManager.DisplayName(site));
        var selected = SelectedSource?.Scan?.Id;
        var scans = _services.Sites.Scans(site.Id).LoadAll()
            .Take(100)
            .Select(s => new DataChoice(s, L.F("Scan of {0}, {1} ({2} devices)", s.Subnet, ReportBuilder.Time(s.Taken), s.Hosts.Count)));
        Sources = [new DataChoice(null, L.T("Whole device list, as it is now")), .. scans];
        SelectedSource = Sources.FirstOrDefault(s => s.Scan?.Id == selected) ?? Sources[0];
    }

    public ReportSections Chosen => Sections.Where(s => s.IsSelected).Aggregate(ReportSections.None, (all, s) => all | s.Section);

    /// <summary>Everything a report may show, as it is now. Reads only.</summary>
    public async Task<ReportData> CollectAsync(ScanSnapshot? scan)
    {
        var site = _services.Sites.Active;
        var adapterId = _network.SelectedAdapter?.Id;
        var owned = await _services.Platform.Broker.GetOwnedAsync();
        var records = _services.Inventory.Records;
        var monitoring = _services.Monitor.Stats;
        var rtsp = _services.RtspResults.ToList();
        var trace = _services.LastTrace;
        var switches = _services.Infrastructure.Snapshots;
        var wifi = _services.WifiSurvey.Entries
            .Select(e => new WifiHeard(e.Latest, e.LastSeen, e.HeardNow, _services.VendorName(e.Latest.Bssid), e.Latest.Bssid == _services.WifiSurvey.Last?.ConnectedBssid))
            .ToList();
        return await Task.Run(() =>
        {
            var snapshot = _services.Platform.Environment.Capture();
            var adapter = snapshot.FindAdapter(adapterId);
            var lease = adapter is { DhcpEnabled: true } ? _services.Platform.DhcpInfo.Read(adapter) : null;
            return new ReportData
            {
                SiteName = SiteManager.DisplayName(site),
                SiteDescription = site.Description,
                SiteCreated = site.Created,
                SiteNotes = site.Notes,
                Interface = adapter,
                Dhcp = adapter is null ? null : DhcpInspector.Inspect(adapter, lease, DateTimeOffset.Now, owned),
                Routes = RouteAnalysis.Build(_services.Platform.Routes.Read(), snapshot),
                Traceroute = trace,
                Scan = scan,
                Devices = scan is null ? records : DevicesOfScan(scan, records),
                RtspTests = rtsp,
                Monitoring = monitoring,
                Wifi = wifi,
                Switches = switches,
            };
        });
    }

    /// <summary>
    /// The devices as that scan saw them, completed with what the user has written about them. Facts collected later
    /// by other tools are included only when the device is still the same one.
    /// </summary>
    private List<DeviceRecord> DevicesOfScan(ScanSnapshot scan, IReadOnlyList<DeviceRecord> records) => scan.Hosts
        .Where(h => !h.IsLocal)
        .Select(host =>
        {
            var known = records.FirstOrDefault(r => r.IpAddress == host.Address && (host.Mac is null || r.Mac is null || r.Mac == host.Mac))
                        ?? new DeviceRecord { IpAddress = host.Address };
            return known with
            {
                Mac = host.Mac,
                Vendor = host.Vendor,
                HostName = host.HostName,
                OpenPorts = host.OpenPorts,
                OpenUdpPorts = host.OpenUdpPorts ?? [],
                Availability = new AvailabilityFacts(host.State, host.PingMs, scan.Taken),

                // The port as it was recorded with that scan, not as it is known now.
                SwitchPort = host.SwitchPort is null ? null : new SwitchPortFacts
                {
                    SwitchName = host.SwitchName ?? string.Empty,
                    SwitchAddress = host.SwitchAddress ?? string.Empty,
                    Port = host.SwitchPort,
                    Vlans = host.Vlans ?? [],
                    Confidence = host.PortConfidence ?? Core.Infrastructure.PortConfidence.Medium,
                    Checked = scan.SwitchDataTaken ?? scan.Taken,
                },
                LastSeen = scan.Taken,
                Fingerprint = host.TypeId is null ? null
                    : known.Fingerprint?.TypeId == host.TypeId ? known.Fingerprint
                    : new FingerprintFacts { TypeId = host.TypeId, Confidence = host.Confidence, Determined = scan.Taken },
            };
        })
        .ToList();

    private bool CanExport => !IsWorking;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync()
    {
        Fail(null);
        var sections = Chosen;
        if (sections == ReportSections.None || SelectedFormat is not { } format)
        {
            Fail(L.T("Choose at least one section."));
            return;
        }

        if (sections.HasFlag(ReportSections.Notes)
            && !await _ui.ConfirmAsync(L.T("Notes in the report"), L.T("Notes are included as you typed them. The program hides values such as password=..., but cannot recognise every secret. Include the notes?"), L.T("Include")))
        {
            return;
        }

        var extension = format.Value.ToString().ToLowerInvariant();
        var name = $"{SitesViewModel.SafeFileName(SiteManager.DisplayName(_services.Sites.Active))}-{DateTime.Now:yyyyMMdd-HHmm}.{extension}";
        if (await _ui.PickSaveFileAsync(L.T("Save report"), name, extension.ToUpperInvariant(), extension) is not { } path)
        {
            return;
        }

        var separator = SelectedSeparator?.Value ?? ';';
        var scan = SelectedSource?.Scan;
        IsWorking = true;
        Info(L.T("Preparing the report..."));
        try
        {
            var data = await CollectAsync(scan);
            var builder = new ReportBuilder(_services.Fingerprint, Translate.Category);
            var language = L.IsRussian ? "ru" : "en";
            var written = await Task.Run(() => Write(path, format.Value, builder, data, sections, separator, language));
            LastFile = path;
            Info(written.Count == 1 ? L.F("Report saved: {0}", path) : L.F("Report saved as {0} files, one per section: {1}", written.Count, path));
            _services.Sites.SaveExportSettings(new SiteExportSettings
            {
                SectionSet = SiteExportSettings.CurrentSectionSet,
                Format = format.Value.ToString(),
                Sections = Sections.Where(s => s.IsSelected).Select(s => s.Section.ToString()).ToList(),
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            _services.Log.Error("The report could not be written", ex);
            Fail(L.F("The report could not be written: {0}", ex.Message));
        }
        finally
        {
            IsWorking = false;
        }
    }

    private static List<string> Write(string path, ReportFormat format, ReportBuilder builder, ReportData data, ReportSections sections, char separator, string language)
    {
        var files = new List<string>();
        switch (format)
        {
            case ReportFormat.Json:
                File.WriteAllText(path, JsonExport.Write(data, sections), new UTF8Encoding(false));
                files.Add(path);
                break;
            case ReportFormat.Csv:
                var tables = CsvExport.Write(builder.Build(data, sections), separator);
                if (tables.Count == 0)
                {
                    throw new InvalidOperationException(L.T("There is nothing to put into the chosen sections."));
                }

                foreach (var table in tables)
                {
                    var file = table.Suffix.Length == 0
                        ? path
                        : Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, $"{Path.GetFileNameWithoutExtension(path)}-{table.Suffix}.csv");
                    File.WriteAllBytes(file, CsvExport.Encode(table.Content));
                    files.Add(file);
                }

                break;
            case ReportFormat.Html:
                File.WriteAllText(path, HtmlExport.Write(builder.Build(data, sections), language), new UTF8Encoding(false));
                files.Add(path);
                break;
            default:
                File.WriteAllBytes(path, PdfExport.Write(builder.Build(data, sections)));
                files.Add(path);
                break;
        }

        return files;
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (LastFile is { } file && Path.GetDirectoryName(file) is { Length: > 0 } folder)
        {
            Fail(_ui.Open(folder));
        }
    }
}
