using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Rtsp;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One documented path, with how far it can be relied on.</summary>
public sealed partial class RtspPathRow(RtspCandidate candidate) : ObservableObject
{
    private Func<string>? _outcome;

    public RtspCandidate Candidate => candidate;

    public string Title => candidate.Title;

    public string Source => L.F("{0}; confidence: {1}", candidate.Profile.Title, RtspProfile.ConfidenceName(candidate.Profile.Confidence));

    /// <summary>What happened when the path was tried.</summary>
    public string Outcome => _outcome?.Invoke() ?? string.Empty;

    [ObservableProperty]
    private bool _works;

    public void Report(Func<string> outcome, bool works)
    {
        _outcome = outcome;
        Works = works;
        OnPropertyChanged(nameof(Outcome));
    }
}

/// <summary>
/// The documented paths of a maker, from a data file with sources. Nothing is sent by choosing; the address field
/// stays free for any other path.
/// </summary>
public sealed partial class RtspPathsViewModel : PanelViewModel
{
    private const string Any = "";

    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private bool _building;

    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _manufacturers = [];

    [ObservableProperty]
    private Choice<string>? _manufacturer;

    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _models = [];

    [ObservableProperty]
    private Choice<string>? _model;

    [ObservableProperty]
    private decimal? _channel = 1;

    [ObservableProperty]
    private bool _hasChannels;

    [ObservableProperty]
    private IReadOnlyList<RtspPathRow> _rows = [];

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<RtspSource> _sources = [];

    [ObservableProperty]
    private string _status = string.Empty;

    private Func<string>? _statusText;

    public RtspPathsViewModel(AppServices services, IUserInterface ui)
    {
        _services = services;
        _ui = ui;
        Build(Any, Any);
        if (services.RtspPaths.UserFileProblem is { } problem)
        {
            Fail(L.F("Your file with RTSP paths could not be used: {0}", problem));
        }
    }

    /// <summary>The user wants this address in the address field.</summary>
    public event EventHandler<RtspCandidate>? Chosen;

    private RtspManufacturer? Maker => _services.RtspPaths.Manufacturers.FirstOrDefault(m => m.Id == Manufacturer?.Value);

    public override void Relocalize()
    {
        base.Relocalize();
        Build(Manufacturer?.Value ?? Any, Model?.Value ?? Any);
        Status = _statusText?.Invoke() ?? string.Empty;
    }

    /// <summary>Selects the maker a device names itself after, if the library knows it.</summary>
    public void Preselect(DeviceRecord? device)
    {
        // What the device says about itself comes before the maker of its network interface.
        var maker = device is null ? null
            : _services.RtspPaths.Find(device.Onvif?.Manufacturer, device.Upnp?.Manufacturer, device.Onvif?.Name, device.Vendor);
        if (maker is not null && maker.Id != Manufacturer?.Value)
        {
            Build(maker.Id, Any);
            SetStatus(() => L.F("{0} was chosen from what is known about the device; change it if it is wrong.", maker.Name));
        }
    }

    private void Build(string maker, string model)
    {
        _building = true;
        Manufacturers = [new(Any, L.T("Not chosen")), .. _services.RtspPaths.Manufacturers.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Select(m => new Choice<string>(m.Id, m.Name))];
        Manufacturer = Manufacturers.FirstOrDefault(c => c.Value == maker) ?? Manufacturers[0];
        Models = [new(Any, L.T("All")), .. Maker?.Profiles.Select(p => new Choice<string>(p.Id, p.Title)) ?? []];
        Model = Models.FirstOrDefault(c => c.Value == model) ?? Models[0];
        _building = false;
        Show();
    }

    partial void OnManufacturerChanged(Choice<string>? value)
    {
        if (!_building && value is not null)
        {
            SetStatus(() => string.Empty);
            Build(value.Value, Any);
        }
    }

    partial void OnModelChanged(Choice<string>? value)
    {
        if (!_building && value is not null)
        {
            Show();
        }
    }

    partial void OnChannelChanged(decimal? value) => Show();

    private void Show()
    {
        if (Maker is not { } maker)
        {
            (Rows, Sources, Notes, HasChannels) = ([], [], string.Empty, false);
            return;
        }

        var profile = maker.Profiles.FirstOrDefault(p => p.Id == Model?.Value);
        var shown = profile is null ? maker.Profiles : [profile];
        HasChannels = shown.Any(p => p.HasChannels);
        Rows = RtspLibrary.Candidates(maker, (int)(Channel ?? 1), profile).Select(c => new RtspPathRow(c)).ToList();
        Notes = string.Join(Environment.NewLine, shown.Where(p => p.Notes.Length > 0).Select(p => profile is null ? $"{p.Family}: {p.Notes}" : p.Notes));
        Sources = shown.SelectMany(p => p.Sources).DistinctBy(s => s.Url).ToList();
    }

    public void SetStatus(Func<string> text)
    {
        _statusText = text;
        Status = text();
    }

    [RelayCommand]
    private void Use(RtspPathRow row) => Chosen?.Invoke(this, row.Candidate);

    [RelayCommand]
    private void OpenSource(RtspSource source) => Fail(_ui.Open(source.Url));
}
