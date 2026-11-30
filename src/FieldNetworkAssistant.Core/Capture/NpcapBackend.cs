using System.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>Capture through an Npcap that the user has installed: filter expressions and a live view.</summary>
public sealed class NpcapBackend(Func<PcapLibrary?>? load = null, IAppLog? log = null) : ICaptureBackend
{
    public const string BackendId = "npcap";
    public const string Website = "https://npcap.com/";

    private readonly Func<PcapLibrary?> _load = load ?? PcapLibrary.LoadNpcap;
    private readonly IAppLog _log = log ?? NullLog.Instance;
    private PcapLibrary? _library;

    /// <summary>How a device is opened; replaced in tests, which have no right to capture.</summary>
    internal Func<PcapLibrary, CaptureRequest, PcapLibrary.Handle>? Open { get; set; }

    public string Id => BackendId;

    public string Name => "Npcap";

    public bool IsLive => true;

    public bool SupportsExpressions => true;

    public bool NeedsElevation => false;

    public string FileExtension => ".pcap";

    private PcapLibrary? Library => _library ??= _load();

    public Task<CaptureAvailability> CheckAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (Library is not { } library)
        {
            return new CaptureAvailability(false, L.T("Npcap is not installed."),
                L.T("Npcap is a separate product with its own licence (free for up to five computers). Download it from npcap.com and install it, or use the capture method built into Windows."));
        }

        try
        {
            return library.Devices().Count > 0
                ? new CaptureAvailability(true, library.Version)
                : new CaptureAvailability(false, L.T("Npcap lists no interfaces."),
                    L.T("Npcap may be restricted to administrators (an option of its installer), or its service is not running."));
        }
        catch (CaptureException ex)
        {
            return new CaptureAvailability(false, ex.Message);
        }
    }, cancellationToken);

    public string? ValidateFilter(CaptureRequest request) =>
        Library is not { } library ? L.T("Npcap is not installed.")
        : request.Expression() is var expression && expression.Length > 0 && library.CheckFilter(expression) is { } problem ? L.F("The filter is not accepted: {0}", problem)
        : null;

    public Task<ICaptureRun> StartAsync(CaptureRequest request, CancellationToken cancellationToken = default) => Task.Run<ICaptureRun>(() =>
    {
        if (request.Problem() is { } problem)
        {
            throw new CaptureException(problem);
        }

        var library = Library ?? throw new CaptureException(L.T("Npcap is not installed."));
        PcapLibrary.Handle? handle = null;
        try
        {
            handle = Open?.Invoke(library, request) ?? OpenDevice(library, request);
            handle.SetFilter(request.Expression());
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
            handle.WriteTo(request.OutputPath);
        }
        catch
        {
            handle?.Dispose();
            throw;
        }

        _log.Info("Packet capture started", ("method", Id), ("interface", request.AdapterName));
        return new Run(handle, request, _log);
    }, cancellationToken);

    private static PcapLibrary.Handle OpenDevice(PcapLibrary library, CaptureRequest request)
    {
        // Npcap names a device after the identifier of the adapter: \Device\NPF_{GUID}.
        var device = library.Devices().FirstOrDefault(d => d.EndsWith("_" + request.AdapterId, StringComparison.OrdinalIgnoreCase))
            ?? throw new CaptureException(L.T("Npcap does not offer this interface."));
        return library.OpenLive(device, request.SnapLength == 0 ? CaptureFile.MaxPacketBytes : request.SnapLength, request.Promiscuous, 200);
    }

    private sealed class Run : ICaptureRun
    {
        /// <summary>Packets waiting to be shown; when nobody takes them, older ones are only in the file.</summary>
        private const int ViewQueue = 5_000;

        private readonly Queue<CapturedPacket> _view = new();
        private readonly Lock _gate = new();
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private readonly Task _loop;
        private volatile bool _stop;
        private CaptureStatus _status = new(CaptureStop.Running, TimeSpan.Zero, 0, 24, 0);

        public Run(PcapLibrary.Handle handle, CaptureRequest request, IAppLog log) =>
            _loop = Task.Factory.StartNew(() => Capture(handle, request, log), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        public CaptureStatus Status
        {
            get
            {
                lock (_gate)
                {
                    return _status.IsRunning ? _status with { Elapsed = _elapsed.Elapsed } : _status;
                }
            }
        }

        public IReadOnlyList<CapturedPacket> TakeNew()
        {
            lock (_gate)
            {
                var taken = _view.ToList();
                _view.Clear();
                return taken;
            }
        }

        public async Task<CaptureStatus> StopAsync()
        {
            _stop = true;
            await _loop.ConfigureAwait(false);
            return Status;
        }

        public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

        private void Capture(PcapLibrary.Handle handle, CaptureRequest request, IAppLog log)
        {
            long packets = 0;
            long bytes = 24;
            long? dropped = null;
            var reason = CaptureStop.User;
            string? problem = null;
            var limit = (long)request.MaxFileMegabytes * 1024 * 1024;
            var lastCount = TimeSpan.Zero;
            try
            {
                while (!_stop)
                {
                    if (_elapsed.Elapsed >= request.MaxDuration)
                    {
                        reason = CaptureStop.Duration;
                        break;
                    }

                    var packet = handle.Next(out var ended);
                    if (ended)
                    {
                        break;
                    }

                    if (_elapsed.Elapsed - lastCount > TimeSpan.FromSeconds(1))
                    {
                        lastCount = _elapsed.Elapsed;
                        dropped = handle.Dropped() ?? dropped;
                    }

                    if (packet is null)
                    {
                        continue;
                    }

                    packets++;
                    bytes += 16 + packet.Data.Length;
                    lock (_gate)
                    {
                        if (_view.Count >= ViewQueue)
                        {
                            _view.Dequeue();
                        }

                        _view.Enqueue(packet);
                        _status = new(CaptureStop.Running, _elapsed.Elapsed, packets, bytes, dropped);
                    }

                    if (packets >= request.MaxPackets)
                    {
                        reason = CaptureStop.Packets;
                        break;
                    }

                    if (bytes >= limit)
                    {
                        reason = CaptureStop.Size;
                        break;
                    }
                }
            }
            catch (CaptureException ex)
            {
                // For example the adapter was removed or disabled.
                reason = CaptureStop.Error;
                problem = ex.Message;
                log.Warn("Packet capture ended with an error", ("reason", ex.Message));
            }
            finally
            {
                handle.Dispose();
                lock (_gate)
                {
                    _status = new(reason, _elapsed.Elapsed, packets, bytes, dropped, problem);
                }

                log.Info("Packet capture finished", ("packets", packets), ("end", reason));
            }
        }
    }
}
