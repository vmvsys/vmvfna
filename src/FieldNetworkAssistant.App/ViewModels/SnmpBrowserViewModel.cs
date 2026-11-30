using System.Globalization;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public enum SnmpOperation
{
    /// <summary>The system group, shown as the facts about a device.</summary>
    System,
    Get,
    GetNext,
    GetBulk,
    Walk,
}

public sealed record SnmpValueRow(string Name, string Oid, string Type, string Value);

/// <summary>The reading operation chosen on the SNMP page and the values it returned.</summary>
public sealed partial class SnmpBrowserViewModel : PanelViewModel
{
    public const int MaxRows = 20_000;
    private const string NoSet = "";

    private readonly AppServices _services;
    private readonly IUserInterface _ui;

    [ObservableProperty]
    private IReadOnlyList<Choice<SnmpOperation>> _operations = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsObjects))]
    private Choice<SnmpOperation>? _operation;

    /// <summary>Names or numbers of objects, separated by spaces or commas.</summary>
    [ObservableProperty]
    private string _objects = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _sets = [];

    [ObservableProperty]
    private Choice<string>? _set;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private IReadOnlyList<SnmpValueRow> _rows = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyRowCommand))]
    private SnmpValueRow? _selectedRow;

    public SnmpBrowserViewModel(AppServices services, IUserInterface ui)
    {
        _services = services;
        _ui = ui;
        Localize();
        if (services.Mib.UserFileProblem is { } problem)
        {
            Fail(L.F("Your file with MIB definitions could not be used: {0}", problem));
        }
    }

    public SnmpOperation Current => Operation?.Value ?? SnmpOperation.System;

    public bool NeedsObjects => Current != SnmpOperation.System;

    public override void Relocalize()
    {
        base.Relocalize();
        Localize();
    }

    private void Localize()
    {
        var operation = Current;
        var set = Set?.Value ?? NoSet;
        Operations =
        [
            new(SnmpOperation.System, L.T("System information")),
            new(SnmpOperation.Get, "GET"),
            new(SnmpOperation.GetNext, "GETNEXT"),
            new(SnmpOperation.GetBulk, "GETBULK"),
            new(SnmpOperation.Walk, L.T("Walk (read a subtree)")),
        ];
        Sets = [new(NoSet, L.T("None")), .. _services.Mib.Profiles.Select(p => new Choice<string>(p.Id, L.IsRussian ? p.Ru : p.En))];
        Operation = Operations.First(o => o.Value == operation);
        Set = Sets.FirstOrDefault(s => s.Value == set) ?? Sets[0];
    }

    partial void OnSetChanged(Choice<string>? value)
    {
        if (_services.Mib.Profiles.FirstOrDefault(p => p.Id == value?.Value) is { } profile)
        {
            Objects = string.Join(' ', profile.Roots);
            Operation = Operations.First(o => o.Value == SnmpOperation.Walk);
        }
    }

    /// <summary>The identifiers typed, or a message naming what is not one.</summary>
    public (IReadOnlyList<string> Oids, string? Problem) Parse()
    {
        var parts = Objects.Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var oids = new List<string>();
        foreach (var part in parts)
        {
            if (_services.Mib.Resolve(part) is not { } oid)
            {
                return ([], L.F("'{0}' is not an object identifier or a known name.", part));
            }

            oids.Add(oid);
        }

        return oids.Count == 0 ? ([], L.T("Enter an object identifier or name, for example sysName.0 or 1.3.6.1.2.1.1."))
            : oids.Count > 64 ? ([], L.T("Enter at most 64 objects."))
            : (oids, null);
    }

    public SnmpValueRow Row(SnmpVarBind binding) =>
        new(_services.Mib.Name(binding.Oid), binding.Oid, SnmpMib.TypeName(binding.Tag), _services.Mib.Format(binding));

    /// <summary>Runs the chosen operation. The failure is null when the device answered.</summary>
    public async Task<(SnmpFailure Failure, string Detail, Func<string> Summary)> RunAsync(SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids,
        IProgress<int> progress, CancellationToken cancellationToken)
    {
        var operation = Current;
        Rows = [];
        if (operation != SnmpOperation.Walk)
        {
            var response = await Task.Run(() => operation switch
            {
                SnmpOperation.Get => _services.Snmp.GetAsync(options, credential, oids, cancellationToken),
                SnmpOperation.GetNext => _services.Snmp.GetNextAsync(options, credential, oids, cancellationToken),
                _ => _services.Snmp.GetBulkAsync(options, credential, oids, 20, cancellationToken),
            }, cancellationToken);
            Rows = response.Bindings.Select(Row).ToList();
            var count = Rows.Count;
            return (response.Failure, response.Detail, () => L.F("Values received: {0}", count));
        }

        var rows = new List<SnmpValueRow>();
        var truncated = false;
        var detail = string.Empty;
        foreach (var root in oids)
        {
            var result = await Task.Run(() => _services.Snmp.WalkAsync(options, credential, root,
                new SnmpWalkOptions { MaxRows = Math.Max(1, MaxRows - rows.Count) }, progress, cancellationToken), cancellationToken);
            rows.AddRange(result.Bindings.Select(Row));
            truncated |= result.Truncated;
            detail = result.Detail;
            Rows = [.. rows];
            if (result.Failure != SnmpFailure.None)
            {
                return (result.Failure, result.Detail, () => L.F("Values received: {0}", rows.Count));
            }

            if (rows.Count >= MaxRows)
            {
                truncated = true;
                break;
            }
        }

        var total = rows.Count;
        var reason = detail;
        return (SnmpFailure.None, string.Empty, () => total == 0 ? L.T("The device returned nothing below these identifiers: not supported, not permitted by its view, or empty.")
            : truncated ? L.F("Values received: {0}. The reading ended early: {1}", total, reason)
            : L.F("Values received: {0}", total));
    }

    public void Clear()
    {
        Rows = [];
        SelectedRow = null;
        Fail(null);
    }

    private bool HasRows => Rows.Count > 0;

    private bool HasRow => SelectedRow is not null;

    [RelayCommand(CanExecute = nameof(HasRow))]
    private Task CopyRowAsync() => SelectedRow is { } row ? _ui.SetClipboardAsync($"{row.Name}\t{row.Oid}\t{row.Type}\t{row.Value}") : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(HasRows))]
    private async Task CopyAllAsync()
    {
        await _ui.SetClipboardAsync(string.Join(Environment.NewLine, Rows.Select(r => $"{r.Name}\t{r.Oid}\t{r.Type}\t{r.Value}")));
        Info(L.F("Copied rows: {0}", Rows.Count));
    }

    /// <param name="format">"csv" or "json".</param>
    [RelayCommand(CanExecute = nameof(HasRows))]
    private async Task ExportAsync(string format)
    {
        Fail(null);
        var name = string.Create(CultureInfo.InvariantCulture, $"snmp-{DateTime.Now:yyyyMMdd-HHmm}");
        if (await _ui.PickSaveFileAsync(L.T("Export values"), name, format.ToUpperInvariant(), format) is not { } path)
        {
            return;
        }

        try
        {
            if (format == "json")
            {
                File.WriteAllText(path, JsonSerializer.Serialize(Rows, JsonDefaults.Options));
            }
            else
            {
                var text = new StringBuilder();
                foreach (var row in new[] { new SnmpValueRow(L.T("Name"), "OID", L.T("Type"), L.T("Value")) }.Concat(Rows))
                {
                    text.Append(string.Join(',', new[] { row.Name, row.Oid, row.Type, row.Value }.Select(v => CsvExport.Field(v, ',')))).Append("\r\n");
                }

                File.WriteAllBytes(path, CsvExport.Encode(text.ToString()));
            }

            Info(L.F("Saved to {0}", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(L.F("Could not save: {0}", ex.Message));
        }
    }
}
