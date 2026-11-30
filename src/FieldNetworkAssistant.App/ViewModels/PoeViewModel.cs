using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record PoeRow(
    string Port, int Group, int Number, string State, string Class, string ClassLimit, string Allocated, string Consumption, string Maximum,
    string Findings, bool IsFault, bool IsWarning);

public sealed record PoeSupplyCard(string Title, IReadOnlyList<Field> Facts, string Findings);

/// <summary>What a switch reports about powering devices over the cable. Nothing can be switched from here.</summary>
public sealed partial class PoeViewModel : PanelViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;

    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _switches = [];

    [ObservableProperty]
    private Choice<string>? _switch;

    [ObservableProperty]
    private IReadOnlyList<PoeSupplyCard> _supplies = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private IReadOnlyList<PoeRow> _ports = [];

    [ObservableProperty]
    private bool _problemsOnly;

    [ObservableProperty]
    private string _summary = string.Empty;

    public PoeViewModel(AppServices services, IUserInterface ui)
    {
        _services = services;
        _ui = ui;
        Reload();
    }

    public override void Relocalize()
    {
        base.Relocalize();
        Reload();
    }

    public void Reload()
    {
        var chosen = Switch?.Value;
        Switches = [.. _services.Infrastructure.Snapshots.Select(s => new Choice<string>(s.Address, $"{s.DisplayName} ({s.Address})"))];
        Switch = Switches.FirstOrDefault(s => s.Value == chosen)
            ?? Switches.FirstOrDefault(s => _services.Infrastructure.Find(s.Value)?.Snapshot?.PoePorts.Count > 0)
            ?? Switches.FirstOrDefault();
        Show();
    }

    partial void OnSwitchChanged(Choice<string>? value) => Show();

    partial void OnProblemsOnlyChanged(bool value) => Show();

    private SwitchSnapshot? Selected => Switch is null ? null : _services.Infrastructure.Find(Switch.Value)?.Snapshot;

    private void Show()
    {
        if (Selected is not { } snapshot)
        {
            (Supplies, Ports) = ([], []);
            Summary = L.T("No switch tables have been read yet. Add switches on the first tab and read them.");
            return;
        }

        var report = PoeDiagnostics.Analyze(snapshot);
        if (!report.IsAvailable)
        {
            (Supplies, Ports) = ([], []);
            Summary = report.Unavailable!;
            return;
        }

        var none = L.T("Not available");
        Supplies = report.Supplies.Select(s =>
        {
            var facts = new List<Field>
            {
                new(L.T("Power budget"), s.Budget.ToString()),
                new(L.T("Consumption"), s.UsedPercent is { } used ? string.Create(CultureInfo.InvariantCulture, $"{s.Consumption} ({used:0.#} %)") : s.Consumption.ToString()),
                new(L.T("Remaining"), s.Remaining.ToString()),
                new(L.T("Allocated to ports"), s.Allocated.ToString()),
                new(L.T("Warning threshold"), s.ThresholdPercent is { } t ? string.Create(CultureInfo.InvariantCulture, $"{t} %") : none),
                new(L.T("Supply status"), s.Status switch { 1 => L.T("On"), 2 => L.T("Off"), 3 => L.T("Fault"), _ => none }),
            };
            return new PoeSupplyCard(L.F("Power group {0}", s.Group), facts, string.Join(Environment.NewLine, s.Findings));
        }).ToList();

        Ports = report.Ports
            .Where(p => !ProblemsOnly || p.Severity != PoeSeverity.Normal)
            .Select(p => new PoeRow(
                p.InterfaceInferred ? $"{p.PortName} ({p.Group}.{p.Port})" : p.PortName,
                p.Group,
                p.Port,
                PoeDiagnostics.StateName(p.State),
                p.Class?.ToString(CultureInfo.InvariantCulture) ?? "-",
                p.ClassLimitWatts is { } limit ? L.F("{0} W", limit.ToString("0.#", CultureInfo.InvariantCulture)) : "-",
                p.Allocated.ToString(),
                p.Consumption.ToString(),
                p.Maximum.ToString(),
                string.Join(" ", p.Findings),
                p.Severity == PoeSeverity.Fault,
                p.Severity == PoeSeverity.Warning))
            .ToList();
        Summary = L.F("{0} ports, {1} delivering power, {2} with faults or warnings. Read {3}.",
            report.Ports.Count, report.Ports.Count(p => p.State == PoePortState.Delivering), report.Ports.Count(p => p.Severity != PoeSeverity.Normal),
            ReportBuilder.Time(snapshot.CollectedAt));
    }

    private bool HasPorts => Ports.Count > 0;

    [RelayCommand(CanExecute = nameof(HasPorts))]
    private async Task ExportAsync()
    {
        Fail(null);
        if (Selected is not { } snapshot
            || await _ui.PickSaveFileAsync(L.T("Export PoE ports"), $"poe-{SitesViewModel.SafeFileName(snapshot.DisplayName)}", "CSV", "csv") is not { } path)
        {
            return;
        }

        var table = new ReportTable(
            [L.T("Port"), L.T("State"), L.T("Class"), L.T("Class limit"), L.T("Allocated"), L.T("Consumption"), L.T("Maximum"), L.T("Findings")],
            [1, 1, 1, 1, 1, 1, 1, 3],
            [.. Ports.Select(p => (IReadOnlyList<string>)[p.Port, p.State, p.Class, p.ClassLimit, p.Allocated, p.Consumption, p.Maximum, p.Findings])]);
        var document = new ReportDocument("PoE", [], [new ReportSection("devices", "PoE", [table])], L.T("Page"), L.T("of"));
        try
        {
            File.WriteAllBytes(path, CsvExport.Encode(CsvExport.Write(document, ',')[0].Content));
            Info(L.F("Saved to {0}", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(L.F("Could not save: {0}", ex.Message));
        }
    }
}
