using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One line of the hop table.</summary>
public sealed partial class HopRow(int number) : ObservableObject
{
    private HopStatus _status;

    /// <summary>The delay over time of this hop is drawn below the table.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    private bool _isGraphed;

    public int Number => number;

    public string Mark => IsGraphed ? "▮" : string.Empty;

    /// <summary>Everything about the hop, including what a narrow window leaves out of the table.</summary>
    public string Tooltip => string.Join(Environment.NewLine, new[]
    {
        HostName,
        Status,
        L.F("Min {0} ms, max {1} ms", Minimum, Maximum),
    }.Where(t => t.Length > 0));

    public PathStatistics Statistics { get; private set; } = PathStatistics.Empty;

    public string Address { get; private set; } = "*";

    public string HostName { get; private set; } = string.Empty;

    public string Sent => Statistics.Sent.ToString(CultureInfo.InvariantCulture);

    public string Current => Ms(Statistics.Current);

    public string Average => Ms(Statistics.Average);

    public string Minimum => Ms(Statistics.Minimum);

    public string Maximum => Ms(Statistics.Maximum);

    public string Loss => Statistics.LossPercent.ToString("0.#", CultureInfo.InvariantCulture);

    public bool HasLoss => Statistics.Lost > 0;

    public string Status => ReportBuilder.Describe(_status);

    private static string Ms(double? value) => value is { } ms ? Math.Round(ms).ToString(CultureInfo.InvariantCulture) : "*";

    public void Update(PathHop hop, int focus)
    {
        Statistics = hop.Statistics(focus);
        Address = hop.Address?.ToString() ?? "*";
        HostName = hop.HostName ?? string.Empty;
        _status = hop.Status;
        OnPropertyChanged(string.Empty);
    }

    public void Relocalize() => OnPropertyChanged(string.Empty);
}

/// <summary>The graph over time of one chosen hop.</summary>
public sealed partial class TimelineRow(int ttl) : ObservableObject
{
    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<PathSample> _samples = [];

    public int Ttl => ttl;
}

/// <summary>
/// Traceroute and ping in one: each round probes every hop of the path at once, so the route and the delay to each
/// router are followed over time.
/// </summary>
public sealed partial class TracerouteViewModel : PageViewModel
{
    /// <summary>Samples handed to a timeline graph; more than any screen can show.</summary>
    private const int TimelineSamples = 600;

    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private readonly HashSet<int> _graphed = [];
    private readonly HashSet<Ipv4Address> _namesAsked = [];
    private readonly Dictionary<Ipv4Address, string> _names = [];
    private CancellationTokenSource? _stop;
    private PathSession? _session;
    private bool _graphsChosen;
    private Func<string>? _summaryText;

    [ObservableProperty]
    private string _target = string.Empty;

    [ObservableProperty]
    private decimal? _maxHops = 30;

    [ObservableProperty]
    private decimal? _timeoutMs = 1000;

    /// <summary>How many rounds a single trace measures.</summary>
    [ObservableProperty]
    private decimal? _rounds = 5;

    [ObservableProperty]
    private bool _resolveNames = true;

    [ObservableProperty]
    private IReadOnlyList<Choice<double>> _intervals = [];

    [ObservableProperty]
    private Choice<double>? _selectedInterval;

    [ObservableProperty]
    private IReadOnlyList<Choice<int>> _focusChoices = [];

    [ObservableProperty]
    private Choice<int>? _selectedFocus;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(LoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleLoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleTraceCommand))]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    [NotifyPropertyChangedFor(nameof(TraceButtonText))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleLoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleTraceCommand))]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    [NotifyPropertyChangedFor(nameof(TraceButtonText))]
    private bool _isLooping;

    /// <summary>Graphs over time are drawn for a loop trace; a single trace has too little to show in them.</summary>
    [ObservableProperty]
    private bool _showTimelines;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _roundTrip = string.Empty;

    [ObservableProperty]
    private string _routeChange = string.Empty;

    /// <summary>The figures drawn by the graph column, in the order of the table.</summary>
    [ObservableProperty]
    private IReadOnlyList<PathStatistics> _graphRows = [];

    public TracerouteViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        BuildChoices();
        SetSummary(Prompt);
    }

    public override string Title => L.T("Traceroute");

    public override string Icon => "M4,4A2,2 0 1 0 4.01,4Z M20,18A2,2 0 1 0 20.01,18Z M5,6H12V19H18V21H10V8H5Z";

    public NetworkViewModel Network => _network;

    public ObservableCollection<HopRow> Hops { get; } = [];

    public ObservableCollection<TimelineRow> Timelines { get; } = [];

    /// <summary>The trace shown, if any.</summary>
    public PathSession? Session => _session;

    /// <summary>Time between the rounds of a single trace.</summary>
    public TimeSpan SinglePause { get; set; } = TimeSpan.FromMilliseconds(500);

    private bool CanStart => !IsRunning;

    private bool CanToggleLoop => !IsRunning || IsLooping;

    private bool CanToggleTrace => !IsRunning || !IsLooping;

    public string LoopButtonText => IsLooping ? L.T("Stop loop") : L.T("Loop trace");

    public string TraceButtonText => IsRunning && !IsLooping ? L.T("Stop") : L.T("Trace / retrace");

    private static Func<string> Prompt => () => L.T("Enter an address or a host name, then press Trace or Loop trace.");

    public override void Relocalize()
    {
        base.Relocalize();
        BuildChoices();
        foreach (var hop in Hops)
        {
            hop.Relocalize();
        }

        Summary = _summaryText?.Invoke() ?? string.Empty;
        OnPropertyChanged(nameof(LoopButtonText));
        OnPropertyChanged(nameof(TraceButtonText));
        Refresh();
    }

    private void BuildChoices()
    {
        var interval = SelectedInterval?.Value ?? 2.5;
        var focus = SelectedFocus?.Value ?? 0;
        Intervals = new[] { 1, 2.5, 5, 10, 30, 60 }.Select(s => new Choice<double>(s, L.F("{0} s", s.ToString(CultureInfo.InvariantCulture)))).ToList();
        FocusChoices =
        [
            new(0, L.T("All samples")),
            new(10, L.F("Last {0}", 10)),
            new(60, L.F("Last {0}", 60)),
            new(300, L.F("Last {0}", 300)),
        ];
        SelectedInterval = Intervals.First(c => c.Value == interval);
        SelectedFocus = FocusChoices.First(c => c.Value == focus);
    }

    partial void OnSelectedFocusChanged(Choice<int>? value) => Refresh();

    /// <summary>Traces the route once, measuring a few rounds.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync() => RunAsync(loop: false);

    /// <summary>Traces the route again and again until stopped.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task LoopAsync() => RunAsync(loop: true);

    private async Task RunAsync(bool loop)
    {
        Fail(null);
        var text = Target.Trim();
        IsLooping = loop;
        IsRunning = true;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        var names = new List<Task>();
        PathSession? session = null;
        try
        {
            SetSummary(() => L.T("Looking up the destination..."));
            var addresses = await TracerouteRunner.ResolveTargetAsync(text, stop.Token);
            if (addresses.Count == 0)
            {
                SetSummary(() => L.T("Not started."));
                Fail(L.F("'{0}' is not an IPv4 address and no address could be found for that name.", text));
                return;
            }

            var destination = addresses[0];
            var (choice, problem) = Interfaces.SourceFor(_services, _network, destination);
            if (problem is not null)
            {
                SetSummary(() => L.T("Not started."));
                Fail(problem);
                return;
            }

            var source = choice.Source;
            var via = choice.InterfaceName;
            session = new PathSession(
                new TraceRequest
                {
                    Target = destination,
                    Source = source,
                    MaxHops = (int)(MaxHops ?? 30),
                    TimeoutMs = (int)(TimeoutMs ?? 1000),
                    ResolveNames = ResolveNames,
                },
                text);
            Reset(session);
            SetSummary(() => L.F("Tracing the route to {0} through '{1}' from {2}...", destination, via, source));

            var total = loop ? int.MaxValue : Math.Clamp((int)(Rounds ?? 5), 1, 100);
            while (session.Rounds < total)
            {
                var clock = Stopwatch.StartNew();
                var current = session;
                var replies = await Task.Run(() => _services.PathMonitor.ProbeRoundAsync(current, stop.Token), stop.Token);
                stop.Token.ThrowIfCancellationRequested();

                // The session is changed only here, on the thread that also reads it.
                session.Apply(replies, DateTimeOffset.Now);
                if (session.Request.ResolveNames)
                {
                    names.Add(ResolveAsync(session, stop.Token));
                }

                Refresh();
                _services.LastTrace = session.ToResult();
                if (session.Hops.All(h => h.Status == HopStatus.Error))
                {
                    SetSummary(() => L.T("The probes could not be sent."));
                    Fail(session.Hops.Select(h => h.Error).FirstOrDefault(e => e is not null));
                    return;
                }

                var done = session.Rounds;
                if (loop)
                {
                    var interval = TimeSpan.FromSeconds(SelectedInterval?.Value ?? 2.5);
                    SetSummary(() => L.F("Loop trace to {0} through '{1}': round {2}. {3}", destination, via, done, ReportBuilder.Describe(current.Outcome)));
                    await Task.Delay(Remaining(interval, clock.Elapsed), stop.Token);
                }
                else if (done < total)
                {
                    SetSummary(() => L.F("Tracing to {0}: round {1} of {2}...", destination, done, total));
                    await Task.Delay(Remaining(SinglePause, clock.Elapsed), stop.Token);
                }
            }

            await Task.WhenAll(names);
            _services.LastTrace = session.ToResult();
            _services.KeepResult(ResultMaps.Traceroute(_services.LastTrace));
            var finished = session;
            SetSummary(() => ReportBuilder.Describe(finished.Outcome));
        }
        catch (OperationCanceledException)
        {
            var done = session?.Rounds ?? 0;
            SetSummary(() => L.F("Trace stopped after {0} round(s). Results are shown.", done));

            // A loop ends this way; what it measured is the result.
            if (done > 0)
            {
                _services.KeepResult(ResultMaps.Traceroute(session!.ToResult()));
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            _services.Log.Error("Traceroute failed", ex);
            SetSummary(() => L.T("The probes could not be sent."));
            Fail(ex.Message);
        }
        finally
        {
            _stop = null;
            IsRunning = false;
            IsLooping = false;
        }
    }

    private static TimeSpan Remaining(TimeSpan interval, TimeSpan used) =>
        interval - used > TimeSpan.FromMilliseconds(50) ? interval - used : TimeSpan.FromMilliseconds(50);

    /// <summary>Asks for the names of routers not asked about before; the trace does not wait for them.</summary>
    private async Task ResolveAsync(PathSession session, CancellationToken cancellationToken)
    {
        var unknown = session.Hops.Where(h => h.Address is { } a && _namesAsked.Add(a)).Select(h => h.Address!.Value).ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        try
        {
            var found = await Task.Run(() => _services.PathMonitor.ResolveNamesAsync(unknown, cancellationToken), cancellationToken);
            foreach (var (address, name) in found)
            {
                _names[address] = name;
            }

            if (_session == session)
            {
                Refresh();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped; names are a convenience.
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _stop?.Cancel();

    /// <summary>The loop button starts the loop and, pressed again, stops it.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleLoop))]
    private void ToggleLoop()
    {
        if (IsRunning)
        {
            Stop();
        }
        else
        {
            LoopCommand.Execute(null);
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggleTrace))]
    private void ToggleTrace()
    {
        if (IsRunning)
        {
            Stop();
        }
        else
        {
            StartCommand.Execute(null);
        }
    }

    /// <summary>Shows or hides the graph over time of a hop.</summary>
    [RelayCommand]
    private void ToggleGraph(HopRow? row)
    {
        if (row is null || !ShowTimelines)
        {
            return;
        }

        if (!_graphsChosen)
        {
            _graphsChosen = true;
            _graphed.Clear();
            _graphed.UnionWith(Hops.Where(h => h.IsGraphed).Select(h => h.Number));
        }

        if (!_graphed.Remove(row.Number))
        {
            _graphed.Add(row.Number);
        }

        Refresh();
    }

    private void Reset(PathSession session)
    {
        _session = session;
        ShowTimelines = IsLooping;
        _namesAsked.Clear();
        _names.Clear();
        _graphed.Clear();
        _graphsChosen = false;
        Hops.Clear();
        Timelines.Clear();
        GraphRows = [];
        RoundTrip = string.Empty;
        RouteChange = string.Empty;
    }

    /// <summary>Writes the state of the session into the table, the graphs and the summary lines.</summary>
    private void Refresh()
    {
        if (_session is not { } session)
        {
            return;
        }

        var focus = SelectedFocus?.Value ?? 0;
        while (Hops.Count > session.Hops.Count)
        {
            Hops.RemoveAt(Hops.Count - 1);
        }

        for (var i = 0; i < session.Hops.Count; i++)
        {
            var hop = session.Hops[i];
            if (hop.HostName is null && hop.Address is { } address && _names.TryGetValue(address, out var name))
            {
                hop.HostName = name;
            }

            if (i == Hops.Count)
            {
                Hops.Add(new HopRow(hop.Ttl));
            }

            Hops[i].Update(hop, focus);
        }

        // Unless the user chose otherwise, the end of the path is graphed.
        IReadOnlyCollection<int> graphed = !ShowTimelines ? [] : _graphsChosen ? _graphed : [session.Hops.Count];
        foreach (var row in Hops)
        {
            row.IsGraphed = graphed.Contains(row.Number);
        }

        GraphRows = Hops.Select(h => h.Statistics).ToList();
        FillTimelines(session);
        ShowSummaryLines(session);
    }

    private void FillTimelines(PathSession session)
    {
        var wanted = Hops.Where(h => h.IsGraphed).Select(h => h.Number).ToList();
        foreach (var old in Timelines.Where(t => !wanted.Contains(t.Ttl)).ToList())
        {
            Timelines.Remove(old);
        }

        foreach (var ttl in wanted)
        {
            var timeline = Timelines.FirstOrDefault(t => t.Ttl == ttl);
            if (timeline is null)
            {
                timeline = new TimelineRow(ttl);
                Timelines.Insert(Timelines.Count(t => t.Ttl < ttl), timeline);
            }

            var hop = session.Hops[ttl - 1];
            timeline.Title = L.F("Hop {0}: {1}", ttl, string.Join("  ", new[] { hop.Address?.ToString() ?? "*", hop.HostName }.Where(t => !string.IsNullOrEmpty(t))));
            timeline.Samples = hop.Samples.TakeLast(TimelineSamples).ToList();
        }
    }

    private void ShowSummaryLines(PathSession session)
    {
        if (session.Outcome == TraceOutcome.Reached && Hops.Count > 0)
        {
            var end = Hops[^1];
            RoundTrip = L.F("Round trip to the destination: now {0} ms, average {1} ms, min {2} ms, max {3} ms, loss {4} %.", end.Current, end.Average, end.Minimum, end.Maximum, end.Loss);
        }
        else
        {
            RoundTrip = string.Empty;
        }

        if (session.RouteChanges.Count == 0)
        {
            RouteChange = string.Empty;
            return;
        }

        var last = session.RouteChanges[^1];
        RouteChange = L.F("Route changes: {0}. The last at {1}, hop {2}: {3} instead of {4}.",
            session.RouteChanges.Count,
            last.Time.LocalDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            last.Ttl,
            last.Current,
            last.Previous);
    }

    /// <summary>The results belong to the site that was active when they were measured.</summary>
    public void Clear()
    {
        _stop?.Cancel();
        _session = null;
        ShowTimelines = false;
        Hops.Clear();
        Timelines.Clear();
        GraphRows = [];
        RoundTrip = string.Empty;
        RouteChange = string.Empty;
        SetSummary(Prompt);
    }

    private void SetSummary(Func<string> text)
    {
        _summaryText = text;
        Summary = text();
    }
}
