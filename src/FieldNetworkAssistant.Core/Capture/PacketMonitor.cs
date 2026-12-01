using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Capture;

public enum PacketMonitorAction
{
    Start,
    Status,
    Stop,

    /// <summary>Removes the files of the finished capture from the protected folder.</summary>
    Discard,
}

/// <summary>A capture with the packet monitor of Windows, as values only: no text becomes a command.</summary>
public sealed record MonitorCaptureRequest
{
    public required string AdapterId { get; init; }

    public CaptureProtocol Protocol { get; init; }

    public string? Host { get; init; }

    public int? Port { get; init; }

    public int? Vlan { get; init; }

    public bool NeighborsOnly { get; init; }

    public int Seconds { get; init; } = 60;

    public int Megabytes { get; init; } = 100;

    public int SnapLength { get; init; }

    public bool IsValid() =>
        Guid.TryParseExact(AdapterId, "B", out _) && Enum.IsDefined(Protocol)
        && (Host is null || Ipv4Address.TryParse(Host, out _))
        && Port is null or (>= 1 and <= 65535) && Vlan is null or (>= 1 and <= 4094)
        && Seconds is >= 1 and <= CaptureRequest.MaxSeconds && Megabytes is >= 1 and <= CaptureRequest.MaxMegabytes
        && SnapLength is 0 or (>= 64 and <= 65535);
}

/// <param name="File">The finished pcapng file, set once the capture has stopped.</param>
/// <param name="Live">Packets are reported while the capture runs.</param>
/// <param name="Packets">Those that arrived since the last question.</param>
public sealed record MonitorCaptureState(
    CaptureStop Stop,
    double ElapsedSeconds,
    long Bytes = 0,
    string? File = null,
    bool Live = false,
    IReadOnlyList<CapturedPacket>? Packets = null);

/// <summary>Runs "pktmon" with these arguments and returns what it printed. Implemented on Windows.</summary>
public delegate Task<(int ExitCode, string Output)> PacketMonitorCommand(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

/// <summary>
/// Drives the packet monitor that is part of Windows. It runs with administrator rights, so it accepts values only,
/// writes only into its own folder, and never touches a capture or filters that somebody else has set up.
/// </summary>
public sealed partial class PacketMonitorController : IAsyncDisposable
{
    private const string FilterPrefix = "VMVFNA";

    /// <summary>What one answer carries at most; the answer travels as one limited line to the interface.</summary>
    public const int PacketsPerAnswer = 300;

    public const int BytesPerAnswer = 128 * 1024;

    /// <summary>The name of the logging session, which the status of a running capture prints in every language.</summary>
    private const string LoggerName = "PktMon";

    private readonly PacketMonitorCommand _run;
    private readonly string _folder;
    private readonly Action<string> _prepareFolder;
    private readonly IAppLog _log;
    private readonly Func<ILivePacketFeed?>? _live;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;

    private sealed class Session
    {
        public required string Trace { get; init; }

        public required string Output { get; init; }

        public required bool AddedFilters { get; init; }

        public ILivePacketFeed? Feed { get; set; }

        public Stopwatch Elapsed { get; } = Stopwatch.StartNew();

        public CancellationTokenSource Timer { get; } = new();

        public MonitorCaptureState? Finished { get; set; }
    }

    /// <param name="folder">Where captures are written; only administrators may change its contents.</param>
    /// <param name="prepareFolder">Creates the folder with that protection.</param>
    /// <param name="live">Opens a view of the packets while they are recorded; null where that is not possible.</param>
    public PacketMonitorController(PacketMonitorCommand run, string folder, Action<string>? prepareFolder = null, IAppLog? log = null, Func<ILivePacketFeed?>? live = null)
    {
        _live = live;
        _run = run;
        _folder = folder;
        _prepareFolder = prepareFolder ?? (path => Directory.CreateDirectory(path));
        _log = log ?? NullLog.Instance;
    }

    public async Task<(BrokerResult Result, MonitorCaptureState? State)> PerformAsync(PacketMonitorAction action, MonitorCaptureRequest? request, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            switch (action)
            {
                case PacketMonitorAction.Start:
                    return request is { } wanted && wanted.IsValid()
                        ? await StartAsync(wanted).ConfigureAwait(false)
                        : (new(BrokerStatus.Rejected, L.T("Invalid capture settings.")), null);
                case PacketMonitorAction.Status:
                    var state = Current();
                    if (state is { Stop: CaptureStop.Running } && _session?.Feed is { } feed)
                    {
                        state = state with { Packets = feed.Take(PacketsPerAnswer, BytesPerAnswer) };
                    }

                    return (BrokerResult.Ok, state);
                case PacketMonitorAction.Stop:
                    return _session is null
                        ? (new(BrokerStatus.Rejected, L.T("No capture is running.")), null)
                        : await StopAsync(_session, CaptureStop.User).ConfigureAwait(false);
                case PacketMonitorAction.Discard:
                    if (_session is { Finished: not null } done)
                    {
                        Delete(done.Output);
                        _session = null;
                    }

                    return (BrokerResult.Ok, null);
                default:
                    return (new(BrokerStatus.Rejected, L.T("Unknown operation.")), null);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private MonitorCaptureState? Current()
    {
        if (_session is not { } session)
        {
            return null;
        }

        return session.Finished ?? new MonitorCaptureState(CaptureStop.Running, session.Elapsed.Elapsed.TotalSeconds, Size(session.Trace), Live: session.Feed is not null);
    }

    // The steps of starting and stopping are not cancelled half way: that could leave a capture running.
    private async Task<(BrokerResult, MonitorCaptureState?)> StartAsync(MonitorCaptureRequest request)
    {
        if (_session is { Finished: null })
        {
            return (new(BrokerStatus.Rejected, L.T("A capture is already running.")), null);
        }

        _prepareFolder(_folder);
        var status = await _run(["status"], CancellationToken.None).ConfigureAwait(false);
        if (status.ExitCode != 0)
        {
            return (Failed(status.Output), null);
        }

        if (status.Output.Contains(LoggerName, StringComparison.Ordinal))
        {
            // One left behind by this program (its helper was ended) writes into our folder and may be stopped.
            if (!status.Output.Contains(_folder, StringComparison.OrdinalIgnoreCase))
            {
                return (new(BrokerStatus.Rejected, L.T("The packet monitor of Windows is already in use by another tool. It is left alone.")), null);
            }

            await _run(["stop"], CancellationToken.None).ConfigureAwait(false);
        }

        var filters = await _run(["filter", "list"], CancellationToken.None).ConfigureAwait(false);
        var rows = FilterRow().Matches(filters.Output).Select(m => m.Groups[1].Value).ToList();
        if (rows.Count > 0)
        {
            if (rows.Any(name => !name.StartsWith(FilterPrefix, StringComparison.Ordinal)))
            {
                return (new(BrokerStatus.Rejected,
                    L.T("The packet monitor of Windows has filters set by another tool, which would change what is recorded. Remove them (\"pktmon filter remove\") if they are no longer needed, then start again.")), null);
            }

            await _run(["filter", "remove"], CancellationToken.None).ConfigureAwait(false);
        }

        var list = await _run(["list", "--json"], CancellationToken.None).ConfigureAwait(false);
        if (Component(list.Output, request.AdapterId) is not { } component)
        {
            return (new(BrokerStatus.AdapterUnavailable, L.T("The packet monitor of Windows does not list this interface.")), null);
        }

        DeleteLeftovers();
        var added = false;
        foreach (var filter in Filters(request))
        {
            var result = await _run(filter, CancellationToken.None).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                await RemoveFiltersAsync(added).ConfigureAwait(false);
                return (Failed(result.Output), null);
            }

            added = true;
        }

        var name = Path.Combine(_folder, "capture-" + Guid.NewGuid().ToString("N"));
        // Opened first, so that the view misses nothing of the beginning.
        var feed = _live?.Invoke();
        var started = await _run(
            ["start", "--capture", "--comp", component.ToString(CultureInfo.InvariantCulture), "--pkt-size", request.SnapLength.ToString(CultureInfo.InvariantCulture),
             "--file-name", name + ".etl", "--file-size", request.Megabytes.ToString(CultureInfo.InvariantCulture)],
            CancellationToken.None).ConfigureAwait(false);
        if (started.ExitCode != 0)
        {
            feed?.Dispose();
            await RemoveFiltersAsync(added).ConfigureAwait(false);
            return (Failed(started.Output), null);
        }

        var session = _session = new Session { Trace = name + ".etl", Output = name + ".pcapng", AddedFilters = added, Feed = feed };
        _ = EndAfterAsync(session, TimeSpan.FromSeconds(request.Seconds));
        _log.Info("Packet monitor capture started", ("component", component), ("seconds", request.Seconds));
        return (BrokerResult.Ok, Current());
    }

    /// <summary>The duration limit holds even when nobody asks any more.</summary>
    private async Task EndAfterAsync(Session session, TimeSpan duration)
    {
        try
        {
            await Task.Delay(duration, session.Timer.Token).ConfigureAwait(false);
            await _gate.WaitAsync(session.Timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_session == session && session.Finished is null)
            {
                await StopAsync(session, CaptureStop.Duration).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log.Error("The capture could not be stopped at its time limit", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(BrokerResult, MonitorCaptureState?)> StopAsync(Session session, CaptureStop reason)
    {
        if (session.Finished is { } already)
        {
            return (BrokerResult.Ok, already);
        }

        await session.Timer.CancelAsync().ConfigureAwait(false);
        var seconds = session.Elapsed.Elapsed.TotalSeconds;
        var stopped = await _run(["stop"], CancellationToken.None).ConfigureAwait(false);
        session.Feed?.Dispose();
        session.Feed = null;
        await RemoveFiltersAsync(session.AddedFilters).ConfigureAwait(false);
        var converted = await _run(["etl2pcap", session.Trace, "--out", session.Output], CancellationToken.None).ConfigureAwait(false);
        Delete(session.Trace);
        if (converted.ExitCode != 0 || !File.Exists(session.Output))
        {
            session.Finished = new(CaptureStop.Error, seconds);
            _log.Warn("Packet monitor capture could not be converted", ("stop", stopped.ExitCode), ("convert", converted.ExitCode));
            return (Failed(converted.Output), session.Finished);
        }

        session.Finished = new(reason, seconds, Size(session.Output), session.Output);
        _log.Info("Packet monitor capture finished", ("end", reason));
        return (BrokerResult.Ok, session.Finished);
    }

    private async Task RemoveFiltersAsync(bool added)
    {
        // "remove" removes all filters; there were none before ours.
        if (added)
        {
            await _run(["filter", "remove"], CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>One filter matches packets with all of its conditions; a packet passes when any filter matches.</summary>
    internal static IEnumerable<IReadOnlyList<string>> Filters(MonitorCaptureRequest request)
    {
        if (request.NeighborsOnly)
        {
            yield return ["filter", "add", FilterPrefix + "-LLDP", "-d", "0x88cc"];
            yield return ["filter", "add", FilterPrefix + "-CDP", "-m", "01-00-0C-CC-CC-CC"];
            yield break;
        }

        var arguments = new List<string> { "filter", "add", FilterPrefix };
        if (request.Protocol == CaptureProtocol.Arp)
        {
            arguments.AddRange(["-d", "ARP"]);
        }
        else if (request.Protocol != CaptureProtocol.Any)
        {
            arguments.AddRange(["-t", request.Protocol.ToString().ToUpperInvariant()]);
        }

        if (request.Host is { } host)
        {
            arguments.AddRange(["-i", host]);
        }

        if (request.Port is { } port)
        {
            arguments.AddRange(["-p", port.ToString(CultureInfo.InvariantCulture)]);
        }

        if (request.Vlan is { } vlan)
        {
            arguments.AddRange(["-v", vlan.ToString(CultureInfo.InvariantCulture)]);
        }

        if (arguments.Count > 3)
        {
            yield return arguments;
        }
    }

    /// <summary>The identifier of the component that stands for an adapter, from "pktmon list --json".</summary>
    internal static int? Component(string json, string adapterId)
    {
        var start = json.IndexOf('[');
        if (start < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json[start..(json.LastIndexOf(']') + 1)]);
            foreach (var group in document.RootElement.EnumerateArray())
            {
                if (!group.TryGetProperty("Components", out var components))
                {
                    continue;
                }

                foreach (var component in components.EnumerateArray())
                {
                    if (component.TryGetProperty("Properties", out var properties) && component.TryGetProperty("Id", out var id)
                        && properties.EnumerateArray().Any(p => p.TryGetProperty("Name", out var name) && name.GetString() == "ifGuid"
                            && p.TryGetProperty("Value", out var value) && value.ValueKind == JsonValueKind.String
                            && string.Equals(value.GetString(), adapterId, StringComparison.OrdinalIgnoreCase))
                        && id.TryGetInt32(out var number))
                    {
                        return number;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }

        return null;
    }

    private static BrokerResult Failed(string output)
    {
        var text = string.Join(' ', output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        return new(BrokerStatus.Failed, L.F("The packet monitor of Windows reported: {0}", text.Length > 300 ? text[..300] : text));
    }

    private static long Size(string path)
    {
        try
        {
            return new FileInfo(path) is { Exists: true } file ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn("A capture file could not be removed", ("path", path), ("reason", ex.Message));
        }
    }

    /// <summary>Captures that were never collected are not kept.</summary>
    private void DeleteLeftovers()
    {
        foreach (var file in Directory.Exists(_folder) ? Directory.GetFiles(_folder, "capture-*") : [])
        {
            Delete(file);
        }
    }

    /// <summary>Ends a running capture and removes its files; used when the helper ends.</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_session is { } session)
            {
                await StopAsync(session, CaptureStop.User).ConfigureAwait(false);
                Delete(session.Output);
                _session = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log.Error("The capture could not be ended", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A row of the filter table: a number, then the name. The headings may be translated; this is not.</summary>
    [GeneratedRegex(@"^\s*\d+\s+(\S+)", RegexOptions.Multiline)]
    private static partial Regex FilterRow();
}
