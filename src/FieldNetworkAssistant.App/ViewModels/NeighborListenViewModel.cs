using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record NeighborCard(string Title, IReadOnlyList<Field> Facts);

/// <summary>
/// Listens on the chosen interface for the LLDP and CDP announcements a switch sends by itself, and shows to which
/// switch and port the cable leads. Only on request, and only those two kinds of frames are recorded.
/// </summary>
public sealed partial class NeighborListenViewModel : PanelViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private TaskCompletionSource? _stopRequested;
    private ICaptureRun? _run;
    private IReadOnlyList<NeighborFrame> _heard = [];
    private Func<string>? _statusText;

    /// <summary>LLDP is usually sent every 30 seconds, CDP every 60.</summary>
    [ObservableProperty]
    private decimal? _seconds = 65;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ListenCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<NeighborCard> _cards = [];

    public NeighborListenViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        Method = new CaptureMethodChoice(services);
    }

    public NetworkViewModel Network => _network;

    public CaptureMethodChoice Method { get; }

    private bool Idle => !IsRunning;

    public override void Relocalize()
    {
        base.Relocalize();
        Method.Localize();
        Status = _statusText?.Invoke() ?? string.Empty;
        Show(_heard);
    }

    private void SetStatus(Func<string> text)
    {
        _statusText = text;
        Status = text();
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task ListenAsync()
    {
        Fail(null);
        if (_network.SelectedAdapter is not { } choice || _services.Platform.Environment.Capture().FindAdapter(choice.Id) is not { } adapter)
        {
            Fail(L.T("Select a network adapter that is present and enabled."));
            return;
        }

        if (Method.Backend is not { } backend)
        {
            return;
        }

        // The file is only a means to read the frames; it is removed afterwards.
        var path = Path.Combine(_services.DataDirectory, "captures", $"neighbors-{Guid.NewGuid():N}{backend.FileExtension}");
        var request = new CaptureRequest
        {
            AdapterId = adapter.Id,
            AdapterName = adapter.Name,
            OutputPath = path,
            NeighborsOnly = true,
            MaxDuration = TimeSpan.FromSeconds((double)(Seconds ?? 65)),
            MaxPackets = 1000,
            MaxFileMegabytes = 4,
        };
        if (request.Problem() is { } problem)
        {
            Fail(problem);
            return;
        }

        IsRunning = true;
        var stop = _stopRequested = new TaskCompletionSource();
        _heard = [];
        Cards = [];
        var frames = new List<NeighborFrame>();

        void Take(IEnumerable<CapturedPacket> packets)
        {
            var found = packets.Select(p => PacketDecoder.Decode(p, 0).Neighbor).Where(n => n is not null).Select(n => n!).ToList();
            if (found.Count > 0)
            {
                frames.AddRange(found);
                Show(frames);
            }
        }

        try
        {
            SetStatus(() => L.T("Starting..."));
            _run = await backend.StartAsync(request);
            await using var run = _run;
            while (run.Status.IsRunning && !stop.Task.IsCompleted)
            {
                await Task.WhenAny(stop.Task, Task.Delay(250));
                Take(run.TakeNew());
                var elapsed = (int)run.Status.Elapsed.TotalSeconds;
                SetStatus(() => L.F("Listening: {0} of {1} s", elapsed, (int)request.MaxDuration.TotalSeconds));
            }

            var final = await run.StopAsync();
            Take(run.TakeNew());
            if (!backend.IsLive && File.Exists(path))
            {
                // The file holds everything that was seen while listening, so it replaces that.
                var recorded = await Task.Run(() => CaptureFile.Read(path, 1000).Packets);
                if (recorded.Count > 0)
                {
                    frames.Clear();
                    Take(recorded);
                }
            }

            if (final.Problem is not null)
            {
                Fail(final.Problem);
            }

            _services.KeepResult(Core.Sites.ResultMaps.Neighbours(adapter.Name, frames));
            var any = frames.Count > 0;
            SetStatus(() => any
                ? L.T("Finished.")
                : L.T("No LLDP or CDP announcement was heard. The switch may not send them, they may be switched off on this port, or listen longer."));
        }
        catch (Exception ex) when (ex is CaptureException or CaptureFormatException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("Listening for neighbours failed", ex);
            SetStatus(() => string.Empty);
            Fail(ex.Message);
        }
        finally
        {
            _run = null;
            _stopRequested = null;
            IsRunning = false;
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                _services.Log.Error("A temporary capture file could not be removed", ex);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _stopRequested?.TrySetResult();

    public async Task EndAsync()
    {
        Stop();
        if (_run is { } run)
        {
            await run.StopAsync();
        }
    }

    public void Clear()
    {
        Stop();
        _heard = [];
        Cards = [];
        SetStatus(() => string.Empty);
    }

    private void Show(IReadOnlyList<NeighborFrame> frames)
    {
        // The latest announcement of every sender.
        _heard = frames.GroupBy(f => (f.Protocol, f.SourceMac, f.PortId)).Select(g => g.Last()).ToList();
        Cards = _heard.Select(n =>
        {
            var facts = new List<Field>();
            void Add(string label, string? value)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    facts.Add(new(label, value));
                }
            }

            Add(L.T("System name"), n.SystemName);
            Add(L.T("Port"), n.PortId);
            Add(L.T("Port description"), n.PortDescription);
            Add(L.T("Management address"), string.Join(", ", n.Addresses));
            Add("VLAN", n.Vlan?.ToString(CultureInfo.InvariantCulture));
            Add(L.T("Voice VLAN"), n.VoiceVlan?.ToString(CultureInfo.InvariantCulture));
            Add(L.T("Capabilities"), string.Join(", ", n.Capabilities));
            Add(L.T("Platform"), n.Platform);
            Add(L.T("System description"), n.SystemDescription);
            Add(L.T("Chassis ID"), n.ChassisId);
            Add(L.T("Sender MAC"), n.SourceMac?.ToString());
            Add(L.T("Heard"), ReportBuilder.Time(n.Heard));
            return new NeighborCard($"{n.Protocol}: {n.SystemName ?? n.ChassisId} | {n.PortId}", facts);
        }).ToList();
    }
}
