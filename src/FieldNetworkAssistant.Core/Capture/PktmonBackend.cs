using System.Collections.Concurrent;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>
/// Capture with the packet monitor that is part of Windows, through the elevated helper. Nothing to install; simple
/// filters only, and the file holds the most recent packets when the size limit is reached. Packets are shown while
/// they arrive; the file, complete after the capture has stopped, then replaces that view.
/// </summary>
public sealed class PktmonBackend(IAddressBroker broker, Func<bool> available, IAppLog? log = null) : ICaptureBackend
{
    public const string BackendId = "pktmon";

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public string Id => BackendId;

    public string Name => L.T("Built into Windows (pktmon)");

    /// <summary>The view during the capture is not the record: the file is read after the capture.</summary>
    public bool IsLive => false;

    public bool SupportsExpressions => false;

    public bool NeedsElevation => true;

    public string FileExtension => ".pcapng";

    public Task<CaptureAvailability> CheckAsync(CancellationToken cancellationToken = default) => Task.FromResult(available()
        ? new CaptureAvailability(true, L.T("Requires administrator rights. Packets appear while they arrive; when the capture stops, the complete file is shown."))
        : new CaptureAvailability(false, L.T("This version of Windows has no packet monitor."), L.T("Install Npcap, or update Windows.")));

    public string? ValidateFilter(CaptureRequest request) => !request.NeighborsOnly && !string.IsNullOrWhiteSpace(request.Bpf)
        ? L.T("This capture method accepts no filter expression. Use the protocol, address, port and VLAN fields, or Npcap.")
        : null;

    public async Task<ICaptureRun> StartAsync(CaptureRequest request, CancellationToken cancellationToken = default)
    {
        if ((request.Problem() ?? ValidateFilter(request)) is { } problem)
        {
            throw new CaptureException(problem);
        }

        // A user action: this may show the elevation prompt.
        var ready = await broker.PrepareAsync(cancellationToken).ConfigureAwait(false);
        if (!ready.IsSuccess)
        {
            throw new CaptureException(ready.Message);
        }

        var (result, state) = await broker.PacketMonitorAsync(PacketMonitorAction.Start, new MonitorCaptureRequest
        {
            AdapterId = request.AdapterId,
            Protocol = request.NeighborsOnly ? CaptureProtocol.Any : request.Protocol,
            Host = request.NeighborsOnly ? null : request.Host?.ToString(),
            Port = request.NeighborsOnly ? null : request.Port,
            Vlan = request.NeighborsOnly ? null : request.Vlan,
            NeighborsOnly = request.NeighborsOnly,
            Seconds = (int)Math.Ceiling(request.MaxDuration.TotalSeconds),
            Megabytes = request.MaxFileMegabytes,
            SnapLength = request.SnapLength,
        }, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || state is null)
        {
            throw new CaptureException(result.Message);
        }

        _log.Info("Packet capture started", ("method", Id), ("interface", request.AdapterName));
        return new Run(broker, request.OutputPath, _log);
    }

    private sealed class Run : ICaptureRun
    {
        private readonly IAddressBroker _broker;
        private readonly string _output;
        private readonly IAppLog _log;
        private readonly CancellationTokenSource _watch = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Task _loop;
        private readonly ConcurrentQueue<CapturedPacket> _view = new();
        private volatile CaptureStatus _status = new(CaptureStop.Running, TimeSpan.Zero);

        public Run(IAddressBroker broker, string output, IAppLog log)
        {
            (_broker, _output, _log) = (broker, output, log);
            _loop = WatchAsync();
        }

        public CaptureStatus Status => _status;

        public IReadOnlyList<CapturedPacket> TakeNew()
        {
            var taken = new List<CapturedPacket>();
            while (_view.TryDequeue(out var packet))
            {
                taken.Add(packet);
            }

            return taken;
        }

        private async Task WatchAsync()
        {
            try
            {
                var more = false;
                while (_status.IsRunning)
                {
                    // At once again while packets are waiting.
                    await Task.Delay(more ? 20 : 250, _watch.Token).ConfigureAwait(false);
                    more = false;
                    var (result, state) = await _broker.PacketMonitorAsync(PacketMonitorAction.Status, null, _watch.Token).ConfigureAwait(false);
                    if (!result.IsSuccess || state is null)
                    {
                        // For example the helper was ended.
                        _status = new(CaptureStop.Error, _status.Elapsed, Problem: result.IsSuccess ? L.T("The capture is no longer known to the helper.") : result.Message);
                    }
                    else if (state.Stop == CaptureStop.Running)
                    {
                        foreach (var packet in state.Packets ?? [])
                        {
                            _view.Enqueue(packet);
                        }

                        more = state.Packets is { Count: >= 100 };
                        _status = new(CaptureStop.Running, TimeSpan.FromSeconds(state.ElapsedSeconds), Bytes: state.Bytes, NoLiveView: !state.Live);
                    }
                    else
                    {
                        await CollectAsync(state, null).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped by the user.
            }
        }

        public async Task<CaptureStatus> StopAsync()
        {
            await _watch.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
            if (_status.IsRunning)
            {
                var (result, state) = await _broker.PacketMonitorAsync(PacketMonitorAction.Stop, null, CancellationToken.None).ConfigureAwait(false);
                await CollectAsync(state, result.IsSuccess ? null : result.Message).ConfigureAwait(false);
            }

            return _status;
        }

        /// <summary>Copies the finished file to where the user wants it and removes it from the protected folder.</summary>
        private async Task CollectAsync(MonitorCaptureState? state, string? problem)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_status.IsRunning)
                {
                    return;
                }

                var elapsed = state is null ? _status.Elapsed : TimeSpan.FromSeconds(state.ElapsedSeconds);
                if (state?.File is not { } source)
                {
                    _status = new(CaptureStop.Error, elapsed, Problem: problem ?? L.T("The capture produced no file."));
                    return;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_output))!);
                    File.Copy(source, _output, overwrite: true);
                    _status = new(state.Stop, elapsed, Bytes: new FileInfo(_output).Length, Problem: problem);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Error("The capture file could not be copied", ex);
                    _status = new(CaptureStop.Error, elapsed, Problem: L.F("The capture file could not be saved: {0}", ex.Message));
                }

                await _broker.PacketMonitorAsync(PacketMonitorAction.Discard, null, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            _watch.Dispose();
            _gate.Dispose();
        }
    }
}
