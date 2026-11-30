using CommunityToolkit.Mvvm.ComponentModel;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One thing examined by one tool: its kept runs, with the two latest already read.</summary>
public sealed record ResultEntry(ResultSeries Series, ToolResult Latest, ToolResult? Previous)
{
    public string Tool => Series.Tool;

    public string Subject => Latest.Subject;

    /// <summary>A target is shown as it is; the few fixed subjects of the program are translated.</summary>
    public string SubjectText => L.T(Subject);

    public string Title => $"{ResultTools.Name(Tool)}: {SubjectText}";

    public string Summary
    {
        get
        {
            var last = ReportBuilder.Time(Latest.Taken);
            return Previous is null
                ? L.F("{0}: first time", last)
                : $"{last}: {Counts(ResultComparer.Compare(Previous, Latest))}";
        }
    }

    public bool HasChanges => Previous is not null && ResultComparer.Compare(Previous, Latest).Any(i => i.Status != ResultStatus.Unchanged);

    /// <summary>Reads the newest runs of a series; null when none can be read.</summary>
    public static ResultEntry? Of(ResultHistory history, ResultSeries series)
    {
        var runs = series.Runs.Select(r => history.Read(r.Path)).Where(r => r is not null).Take(2).ToList();
        return runs.Count == 0 ? null : new(series, runs[0]!, runs.Count > 1 ? runs[1] : null);
    }

    public static string Counts(IReadOnlyList<ItemComparison> items)
    {
        var (changed, added, removed) = (Count(ResultStatus.Changed), Count(ResultStatus.Added), Count(ResultStatus.Removed));
        return changed + added + removed == 0 ? L.T("nothing changed") : L.F("changed {0}, new {1}, gone {2}", changed, added, removed);

        int Count(ResultStatus status) => items.Count(i => i.Status == status);
    }
}

public sealed record RunChoice(ResultRun Run)
{
    public override string ToString() => ReportBuilder.Time(new DateTimeOffset(Run.Time));
}

public sealed record ResultRow(ResultStatus Kind, string Status, string Name, string Details)
{
    public bool IsAdded => Kind == ResultStatus.Added;

    public bool IsRemoved => Kind == ResultStatus.Removed;

    public bool IsChanged => Kind == ResultStatus.Changed;
}

/// <summary>What the tools found on a site, and what is different between two visits.</summary>
public sealed partial class ProfileResultsViewModel : ObservableObject
{
    private readonly AppServices _services;
    private string? _profileId;
    private bool _loading;
    private ResultHistory? _history;

    [ObservableProperty]
    private IReadOnlyList<ResultEntry> _entries = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private ResultEntry? _selected;

    [ObservableProperty]
    private IReadOnlyList<RunChoice> _runs = [];

    [ObservableProperty]
    private RunChoice? _older;

    [ObservableProperty]
    private RunChoice? _newer;

    [ObservableProperty]
    private IReadOnlyList<ResultRow> _rows = [];

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private bool _showUnchanged;

    public ProfileResultsViewModel(AppServices services) => _services = services;

    public bool HasSelection => Selected is not null;

    public void Show(string? profileId)
    {
        var other = profileId != _profileId;
        _profileId = profileId;
        var (tool, subject) = (Selected?.Tool, Selected?.Subject);
        _loading = true;
        _history = profileId is null ? null : new ResultHistory(Path.Combine(_services.Sites.SettingsDirectory(profileId), "results"), _services.Log);
        Entries = _history is { } history
            ? history.Series().Select(series => ResultEntry.Of(history, series)).Where(e => e is not null).Select(e => e!).ToList()
            : [];
        _loading = false;
        Selected = other ? Entries.FirstOrDefault() : Entries.FirstOrDefault(e => e.Tool == tool && e.Subject == subject) ?? Entries.FirstOrDefault();
        ShowRuns();
    }

    /// <summary>Shows the latest result of one of these tools.</summary>
    public void Select(IReadOnlyList<string> tools)
    {
        Selected = Entries.FirstOrDefault(e => tools.Contains(e.Tool)) ?? Selected;
    }

    partial void OnSelectedChanged(ResultEntry? value)
    {
        if (!_loading)
        {
            ShowRuns();
        }
    }

    private void ShowRuns()
    {
        _loading = true;
        Runs = Selected?.Series.Runs.Select(r => new RunChoice(r)).ToList() ?? [];
        Newer = Runs.Count > 0 ? Runs[0] : null;
        Older = Runs.Count > 1 ? Runs[1] : null;
        _loading = false;
        ShowRows();
    }

    partial void OnOlderChanged(RunChoice? value) => Compare();

    partial void OnNewerChanged(RunChoice? value) => Compare();

    partial void OnShowUnchangedChanged(bool value) => ShowRows();

    private void Compare()
    {
        if (!_loading)
        {
            ShowRows();
        }
    }

    private void ShowRows()
    {
        if (Newer is not { } chosen || _history?.Read(chosen.Run.Path) is not { } newer)
        {
            Rows = [];
            Summary = L.T("Nothing has been kept yet. What the tools find while this profile is open appears here.");
            return;
        }

        var older = Older is { } earlier && earlier.Run != chosen.Run ? _history.Read(earlier.Run.Path) : null;
        var compared = ResultComparer.Compare(older, newer);
        var everything = older is null || ShowUnchanged;
        Rows = compared
            .Where(i => everything || i.Status != ResultStatus.Unchanged)
            .Select(i => new ResultRow(
                i.Status,
                older is null ? L.T("Found") : StatusName(i.Status),
                i.Name,
                i.Status == ResultStatus.Changed
                    ? string.Join(Environment.NewLine, i.Changes.Select(c => $"{L.T(c.Name)}: {c.Before} -> {c.After}"))
                    : string.Join(" | ", i.Item.Fields.Select(f => $"{L.T(f.Name)}: {f.Value}"))))
            .ToList();
        Summary = older is null
            ? L.T("There is no earlier result to compare with.")
            : L.F("Compared with {0}: {1}.", ReportBuilder.Time(older.Taken), ResultEntry.Counts(compared));
    }

    private static string StatusName(ResultStatus status) => status switch
    {
        ResultStatus.Added => L.T("New"),
        ResultStatus.Removed => L.T("Gone"),
        ResultStatus.Changed => L.T("Changed"),
        _ => L.T("Unchanged"),
    };

    public void Relocalize()
    {
        var id = _profileId;
        _profileId = null;
        Show(id);
    }
}
