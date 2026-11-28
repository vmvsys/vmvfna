using FieldNetworkAssistant.Core.Logging;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class HopRow(TraceHop hop) : ObservableObject
{
    public TraceHop Hop { get; private set; } = hop;

    public int Number => Hop.Ttl;

    public string Address => Hop.Addresses.Count == 0 ? "*" : string.Join(", ", Hop.Addresses);

    public string HostName => Hop.HostName ?? string.Empty;

    public string Times => string.Join(" / ", Hop.Times.Select(t => t is { } ms ? ms.ToString(CultureInfo.InvariantCulture) : "*"));

    public string Loss => Hop.Times.Count == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"{Hop.Lost}/{Hop.Times.Count}");

    public string Status => ReportBuilder.Describe(Hop.Status);

    public void Update(TraceHop value)
    {
        Hop = value;
        OnPropertyChanged(string.Empty);
    }

    public void Relocalize() => OnPropertyChanged(string.Empty);
}

public sealed partial class TracerouteViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private CancellationTokenSource? _stop;
    private Func<string>? _summaryText;

    [ObservableProperty]
    private string _target = string.Empty;

    [ObservableProperty]
    private decimal? _maxHops = 30;

    [ObservableProperty]
    private decimal? _timeoutMs = 1000;

    [ObservableProperty]
    private decimal? _probes = 3;

    [ObservableProperty]
    private bool _resolveNames = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private string _summary = string.Empty;

    public TracerouteViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        SetSummary(() => L.T("Enter an address or a host name and press Start."));
    }

    public override string Title => L.T("Traceroute");

    public override string Icon => "M4,4A2,2 0 1 0 4.01,4Z M20,18A2,2 0 1 0 20.01,18Z M5,6H12V19H18V21H10V8H5Z";

    public NetworkViewModel Network => _network;

    public ObservableCollection<HopRow> Hops { get; } = [];

    private bool CanStart => !IsRunning;

    public override void Relocalize()
    {
        base.Relocalize();
        foreach (var hop in Hops)
        {
            hop.Relocalize();
        }

        Summary = _summaryText?.Invoke() ?? string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        Fail(null);
        var text = Target.Trim();
        IsRunning = true;
        using var stop = new CancellationTokenSource();
        _stop = stop;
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

            Hops.Clear();
            var source = choice.Source;
            var via = choice.InterfaceName;
            SetSummary(() => L.F("Tracing the route to {0} through '{1}' from {2}...", destination, via, source));
            var request = new TraceRequest
            {
                Target = destination,
                Source = source,
                MaxHops = (int)(MaxHops ?? 30),
                TimeoutMs = (int)(TimeoutMs ?? 1000),
                ProbesPerHop = (int)(Probes ?? 3),
                ResolveNames = ResolveNames,
            };
            var result = await Task.Run(() => _services.Traceroute.RunAsync(request, hop => OnUi(() => Show(hop)), stop.Token), stop.Token);
            _services.LastTrace = result with { Destination = text };
            foreach (var hop in result.Hops)
            {
                Show(hop);
            }

            SetSummary(() => ReportBuilder.Describe(result.Outcome));
        }
        catch (OperationCanceledException)
        {
            SetSummary(() => L.T("Trace stopped. Results so far are shown."));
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
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _stop?.Cancel();

    private void Show(TraceHop hop)
    {
        var row = Hops.FirstOrDefault(h => h.Number == hop.Ttl);
        if (row is null)
        {
            Hops.Add(new HopRow(hop));
        }
        else if (hop.HostName is not null || row.Hop.HostName is null)
        {
            row.Update(hop);
        }
    }

    private void SetSummary(Func<string> text)
    {
        _summaryText = text;
        Summary = text();
    }
}
