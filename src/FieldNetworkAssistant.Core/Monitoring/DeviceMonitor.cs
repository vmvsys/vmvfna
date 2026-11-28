using System.Diagnostics;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Monitoring;

public enum MonitorMethod
{
    Icmp,
    Tcp,
}

public enum MonitorState
{
    Unknown,
    Online,
    Offline,
}

public sealed record MonitorTarget(Ipv4Address Address, string Name = "", MonitorMethod Method = MonitorMethod.Icmp, int Port = 0)
{
    public string Key => Method == MonitorMethod.Tcp ? $"{Address}:{Port}" : Address.ToString();
}

public sealed record MonitorStats
{
    /// <summary>Samples needed before an uptime percentage is shown.</summary>
    public const int UptimeMinimumSamples = 10;

    public const int FailuresBeforeOffline = 2;

    public required MonitorTarget Target { get; init; }

    public MonitorState State { get; init; }

    public long? CurrentMs { get; init; }

    public int Sent { get; init; }

    public int Received { get; init; }

    public long TotalMs { get; init; }

    public int ConsecutiveFailures { get; init; }

    public int OnlineSamples { get; init; }

    public int RatedSamples { get; init; }

    public DateTimeOffset? LastSuccess { get; init; }

    public DateTimeOffset? LastFailure { get; init; }

    public double? AverageMs => Received == 0 ? null : (double)TotalMs / Received;

    public double? LossPercent => Sent == 0 ? null : 100.0 * (Sent - Received) / Sent;

    /// <summary>Share of samples during which the device was considered online.</summary>
    public double? UptimePercent => RatedSamples < UptimeMinimumSamples ? null : 100.0 * OnlineSamples / RatedSamples;

    /// <summary>Applies one probe result. A single lost packet does not declare an online device offline.</summary>
    public MonitorStats Apply(PingReply reply, DateTimeOffset now)
    {
        var failures = reply.Success ? 0 : ConsecutiveFailures + 1;
        var state = reply.Success ? MonitorState.Online
            : failures >= FailuresBeforeOffline ? MonitorState.Offline
            : State;
        return this with
        {
            Sent = Sent + 1,
            Received = Received + (reply.Success ? 1 : 0),
            TotalMs = TotalMs + (reply.Success ? reply.RoundTripMs : 0),
            CurrentMs = reply.Success ? reply.RoundTripMs : null,
            ConsecutiveFailures = failures,
            State = state,
            LastSuccess = reply.Success ? now : LastSuccess,
            LastFailure = reply.Success ? LastFailure : now,
            RatedSamples = RatedSamples + (state == MonitorState.Unknown ? 0 : 1),
            OnlineSamples = OnlineSamples + (state == MonitorState.Online ? 1 : 0),
        };
    }
}

public sealed record MonitorOptions(TimeSpan Interval, int TimeoutMs, int Concurrency = 32);

/// <summary>Periodic availability checks. Does nothing at all until <see cref="Start"/> is called.</summary>
public sealed class DeviceMonitor : IAsyncDisposable
{
    private readonly IPingService _ping;
    private readonly ITcpPortProbe _tcp;
    private readonly IAppLog _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, MonitorStats> _stats = [];

    private CancellationTokenSource? _stop;
    private Task? _loop;

    public DeviceMonitor(IPingService ping, ITcpPortProbe tcp, IAppLog? log = null)
    {
        _ping = ping;
        _tcp = tcp;
        _log = log ?? NullLog.Instance;
    }

    /// <summary>Raised on a background thread after each sample.</summary>
    public event EventHandler<MonitorStats>? Sampled;

    public bool IsRunning => _loop is { IsCompleted: false };

    public IReadOnlyList<MonitorStats> Stats
    {
        get
        {
            lock (_gate)
            {
                return [.. _stats.Values.OrderBy(s => s.Target.Address).ThenBy(s => s.Target.Port)];
            }
        }
    }

    public bool Add(MonitorTarget target)
    {
        if (target.Method == MonitorMethod.Tcp && target.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(target), "A TCP check needs a port from 1 to 65535.");
        }

        lock (_gate)
        {
            return _stats.TryAdd(target.Key, new MonitorStats { Target = target });
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            _stats.Remove(key);
        }
    }

    public void ResetStatistics()
    {
        lock (_gate)
        {
            foreach (var key in _stats.Keys.ToList())
            {
                _stats[key] = new MonitorStats { Target = _stats[key].Target };
            }
        }
    }

    public void Start(MonitorOptions options)
    {
        if (IsRunning)
        {
            return;
        }

        _stop?.Dispose();
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _loop = Task.Run(() => RunAsync(options, token), CancellationToken.None);
        _log.Info("Monitoring started", ("intervalSeconds", options.Interval.TotalSeconds));
    }

    public async Task StopAsync()
    {
        var stop = _stop;
        var loop = _loop;
        if (stop is null || loop is null)
        {
            return;
        }

        _stop = null;
        _loop = null;
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        stop.Dispose();
        _log.Info("Monitoring stopped");
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task RunAsync(MonitorOptions options, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var elapsed = Stopwatch.StartNew();
                List<MonitorTarget> targets;
                lock (_gate)
                {
                    targets = _stats.Values.Select(s => s.Target).ToList();
                }

                // Rounds never overlap, so an unreachable network cannot pile up probes.
                await Parallel.ForEachAsync(
                    targets,
                    new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = cancellationToken },
                    async (target, token) => await SampleAsync(target, options, token).ConfigureAwait(false)).ConfigureAwait(false);

                var remaining = options.Interval - elapsed.Elapsed;
                await Task.Delay(remaining > TimeSpan.FromMilliseconds(50) ? remaining : TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user.
        }
    }

    private async Task SampleAsync(MonitorTarget target, MonitorOptions options, CancellationToken cancellationToken)
    {
        PingReply reply;
        try
        {
            if (target.Method == MonitorMethod.Tcp)
            {
                var port = await _tcp.ProbeAsync(target.Address, target.Port, null, options.TimeoutMs, identify: false, cancellationToken).ConfigureAwait(false);
                reply = new PingReply(port.Status == PortStatus.Open, port.ElapsedMs, port.Error);
            }
            else
            {
                reply = await _ping.PingAsync(target.Address, null, options.TimeoutMs, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("Monitoring probe failed", ex, ("target", target.Key));
            reply = new PingReply(false, 0, ex.Message);
        }

        cancellationToken.ThrowIfCancellationRequested();
        MonitorStats updated;
        lock (_gate)
        {
            if (!_stats.TryGetValue(target.Key, out var current))
            {
                return;
            }

            updated = current.Apply(reply, DateTimeOffset.Now);
            _stats[target.Key] = updated;
        }

        Sampled?.Invoke(this, updated);
    }
}
