using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Broker;

/// <summary>
/// Line-delimited JSON protocol between the unprivileged user interface and the elevated helper. The vocabulary is
/// deliberately tiny: the helper manages this application's addresses and, on the user's request, renews a lease,
/// switches an interface between DHCP and manual settings given as addresses, reads the password of or removes one
/// saved Wi-Fi profile named in the request, or records packets of one interface with the packet monitor of Windows,
/// described by values only. It runs nothing it is handed.
/// </summary>
public static class BrokerProtocol
{
    public const int Version = 1;
    public const int MaxLineBytes = 256 * 1024;

    public const string Add = "add";
    public const string Remove = "remove";
    public const string RemoveAll = "removeAll";
    public const string Owned = "owned";
    public const string Ping = "ping";
    public const string Cancel = "cancel";
    public const string Options = "options";
    public const string Shutdown = "shutdown";
    public const string RenewDhcp = "renewDhcp";
    public const string SetIpv4 = "setIpv4";
    public const string ReadWifiKey = "readWifiKey";
    public const string DeleteWifiProfile = "deleteWifiProfile";
    public const string PacketMonitor = "packetMonitor";

    internal static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed record Request
    {
        public long Id { get; init; }

        public string Op { get; init; } = string.Empty;

        public string? AdapterId { get; init; }

        public string? Address { get; init; }

        public int PrefixLength { get; init; }

        public int DadTimeoutMs { get; init; }

        /// <summary>For <see cref="SetIpv4"/>: DHCP, or the address and prefix above with these.</summary>
        public bool Dhcp { get; init; }

        public string? Gateway { get; init; }

        public List<string>? DnsServers { get; init; }

        /// <summary>The name of a saved Wi-Fi profile.</summary>
        public string? Profile { get; init; }

        public PacketMonitorAction MonitorAction { get; init; }

        public MonitorCaptureRequest? Capture { get; init; }

        public long TargetId { get; init; }

        /// <summary>Whether the helper removes owned addresses when the user interface process ends.</summary>
        public bool CleanupOnExit { get; init; }

        /// <summary>Whether the user allowed addresses on virtual adapters.</summary>
        public bool AllowVirtualAdapters { get; init; }

        /// <summary>Language of the messages returned to the user.</summary>
        public bool Russian { get; init; }
    }

    public sealed record Response
    {
        public long Id { get; init; }

        public BrokerStatus Status { get; init; }

        public string Message { get; init; } = string.Empty;

        public int ProtocolVersion { get; init; } = Version;

        public List<OwnedAddress>? Owned { get; init; }

        /// <summary>A Wi-Fi password the user asked to see. Travels only over the protected pipe; never logged.</summary>
        public string? Secret { get; init; }

        public MonitorCaptureState? Capture { get; init; }

        public override string ToString() => $"Response {{ {Id}, {Status} }}";
    }

    /// <summary>Reads one line with an upper bound; returns null at end of stream.</summary>
    internal sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _offset;
        private int _count;

        public async Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            var line = new MemoryStream();
            while (true)
            {
                if (_offset == _count)
                {
                    _count = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                    _offset = 0;
                    if (_count == 0)
                    {
                        return null;
                    }
                }

                var newline = Array.IndexOf(_buffer, (byte)'\n', _offset, _count - _offset);
                var length = (newline < 0 ? _count : newline) - _offset;
                if (line.Length + length > MaxLineBytes)
                {
                    throw new InvalidDataException("Protocol message is too long.");
                }

                line.Write(_buffer, _offset, length);
                if (newline >= 0)
                {
                    _offset = newline + 1;
                    return Encoding.UTF8.GetString(line.ToArray());
                }

                _offset = _count;
            }
        }
    }

    internal static async Task WriteAsync<T>(Stream stream, SemaphoreSlim gate, T message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Json) + "\n");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>Serves broker requests on an already authenticated stream.</summary>
public sealed class BrokerServer(IAddressBroker broker, IAppLog? log = null, Action<BrokerSettings>? applySettings = null)
{
    private const int MaxConcurrentRequests = 32;
    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>Last value sent by the client; applies when the connection or the parent process goes away.</summary>
    public bool CleanupOnExit { get; private set; } = true;

    /// <summary>Runs until the client disconnects or asks for shutdown.</summary>
    public async Task RunAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var writeGate = new SemaphoreSlim(1, 1);
        using var slots = new SemaphoreSlim(MaxConcurrentRequests);
        var running = new ConcurrentDictionary<long, (CancellationTokenSource Cancel, Task Task)>();
        var reader = new BrokerProtocol.LineReader(stream);
        try
        {
            while (true)
            {
                var line = await reader.ReadAsync(stop.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                BrokerProtocol.Request? request;
                try
                {
                    request = JsonSerializer.Deserialize<BrokerProtocol.Request>(line, BrokerProtocol.Json);
                }
                catch (JsonException ex)
                {
                    _log.Error("Malformed request from the user interface", ex);
                    break;
                }

                if (request is null)
                {
                    break;
                }

                if (request.Op == BrokerProtocol.Cancel)
                {
                    if (running.TryGetValue(request.TargetId, out var target))
                    {
                        TryCancel(target.Cancel);
                    }

                    continue;
                }

                if (request.Op == BrokerProtocol.Shutdown)
                {
                    CleanupOnExit = request.CleanupOnExit;
                    await CancelAndWaitAsync(running).ConfigureAwait(false);
                    var result = request.CleanupOnExit
                        ? await broker.RemoveAllAsync(CancellationToken.None).ConfigureAwait(false)
                        : BrokerResult.Ok;
                    await BrokerProtocol.WriteAsync(stream, writeGate, new BrokerProtocol.Response { Id = request.Id, Status = result.Status, Message = result.Message }, stop.Token).ConfigureAwait(false);
                    break;
                }

                await slots.WaitAsync(stop.Token).ConfigureAwait(false);
                var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var started = new TaskCompletionSource();
                var task = Task.Run(
                    async () =>
                    {
                        await started.Task.ConfigureAwait(false);
                        try
                        {
                            var response = await HandleAsync(request, cancel.Token).ConfigureAwait(false);
                            await BrokerProtocol.WriteAsync(stream, writeGate, response, stop.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                            _log.Warn("Response could not be delivered", ("op", request.Op), ("reason", ex.Message));
                        }
                        finally
                        {
                            running.TryRemove(request.Id, out _);
                            cancel.Dispose();
                            slots.Release();
                        }
                    },
                    CancellationToken.None);
                running[request.Id] = (cancel, task);
                started.SetResult();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            _log.Warn("Helper connection closed", ("reason", ex.Message));
        }
        finally
        {
            // In-flight additions roll themselves back when cancelled.
            await CancelAndWaitAsync(running).ConfigureAwait(false);
        }
    }

    private async Task<BrokerProtocol.Response> HandleAsync(BrokerProtocol.Request request, CancellationToken cancellationToken)
    {
        BrokerResult result;
        List<OwnedAddress>? owned = null;
        string? secret = null;
        MonitorCaptureState? capture = null;
        try
        {
            switch (request.Op)
            {
                case BrokerProtocol.Ping:
                    result = BrokerResult.Ok;
                    break;
                case BrokerProtocol.Options:
                    CleanupOnExit = request.CleanupOnExit;
                    applySettings?.Invoke(new BrokerSettings(request.CleanupOnExit, request.AllowVirtualAdapters, request.Russian));
                    result = BrokerResult.Ok;
                    break;
                case BrokerProtocol.Owned:
                    owned = [.. await broker.GetOwnedAsync(cancellationToken).ConfigureAwait(false)];
                    result = BrokerResult.Ok;
                    break;
                case BrokerProtocol.RemoveAll:
                    result = await broker.RemoveAllAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case BrokerProtocol.RenewDhcp:
                    result = string.IsNullOrWhiteSpace(request.AdapterId)
                        ? new(BrokerStatus.Rejected, L.T("Invalid adapter or address."))
                        : await broker.RenewDhcpAsync(request.AdapterId, cancellationToken).ConfigureAwait(false);
                    break;
                case BrokerProtocol.SetIpv4:
                    result = ReadConfiguration(request) is { } configuration && !string.IsNullOrWhiteSpace(request.AdapterId)
                        ? await broker.SetIpv4Async(request.AdapterId, configuration, cancellationToken).ConfigureAwait(false)
                        : new(BrokerStatus.Rejected, L.T("Invalid adapter or address."));
                    break;
                case BrokerProtocol.ReadWifiKey or BrokerProtocol.DeleteWifiProfile:
                    if (string.IsNullOrWhiteSpace(request.AdapterId) || string.IsNullOrEmpty(request.Profile) || request.Profile.Length > 255)
                    {
                        result = new(BrokerStatus.Rejected, L.T("Invalid adapter or profile."));
                    }
                    else if (request.Op == BrokerProtocol.ReadWifiKey)
                    {
                        (result, secret) = await broker.ReadWifiKeyAsync(request.AdapterId, request.Profile, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        result = await broker.DeleteWifiProfileAsync(request.AdapterId, request.Profile, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                case BrokerProtocol.PacketMonitor:
                    (result, capture) = await broker.PacketMonitorAsync(request.MonitorAction, request.Capture, cancellationToken).ConfigureAwait(false);
                    break;
                case BrokerProtocol.Add or BrokerProtocol.Remove:
                    if (string.IsNullOrWhiteSpace(request.AdapterId) || !Ipv4Address.TryParse(request.Address, out var address))
                    {
                        result = new(BrokerStatus.Rejected, L.T("Invalid adapter or address."));
                    }
                    else if (request.Op == BrokerProtocol.Add)
                    {
                        result = await broker.AddAsync(request.AdapterId, address, request.PrefixLength, TimeSpan.FromMilliseconds(request.DadTimeoutMs), cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        result = await broker.RemoveAsync(request.AdapterId, address, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                default:
                    result = new(BrokerStatus.Rejected, L.T("Unknown operation."));
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            result = new(BrokerStatus.Failed, L.T("Cancelled."));
        }
        catch (Exception ex)
        {
            // Process boundary: every failure must reach the user as a message rather than end the helper.
            _log.Error("Helper operation failed", ex, ("op", request.Op));
            result = new(BrokerStatus.Failed, ex.Message);
        }

        return new BrokerProtocol.Response { Id = request.Id, Status = result.Status, Message = result.Message, Owned = owned, Secret = secret, Capture = capture };
    }

    /// <summary>The requested settings, or null when a field cannot be read. Nothing is passed on as text.</summary>
    private static Ipv4Configuration? ReadConfiguration(BrokerProtocol.Request request)
    {
        if (request.Dhcp)
        {
            return Ipv4Configuration.Automatic;
        }

        if (!Ipv4Address.TryParse(request.Address, out var address))
        {
            return null;
        }

        Ipv4Address? gateway = null;
        if (!string.IsNullOrEmpty(request.Gateway))
        {
            if (!Ipv4Address.TryParse(request.Gateway, out var parsed))
            {
                return null;
            }

            gateway = parsed;
        }

        var servers = new List<Ipv4Address>();
        foreach (var text in request.DnsServers ?? [])
        {
            if (!Ipv4Address.TryParse(text, out var server))
            {
                return null;
            }

            servers.Add(server);
        }

        return new Ipv4Configuration { Address = address, PrefixLength = request.PrefixLength, Gateway = gateway, DnsServers = servers };
    }

    private static async Task CancelAndWaitAsync(ConcurrentDictionary<long, (CancellationTokenSource Cancel, Task Task)> running)
    {
        var pending = running.Values.ToList();
        foreach (var item in pending)
        {
            TryCancel(item.Cancel);
        }

        await Task.WhenAll(pending.Select(p => p.Task)).ConfigureAwait(false);
    }

    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The request completed in the meantime.
        }
    }
}

/// <summary>Client side of the helper protocol.</summary>
public sealed class RemoteAddressBroker : IAddressBroker, IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<BrokerProtocol.Response>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _readLoop;
    private long _nextId;
    private volatile bool _connected = true;

    public RemoteAddressBroker(Stream stream)
    {
        _stream = stream;
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public bool IsConnected => _connected;

    public async Task<BrokerResult> PrepareAsync(CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(new() { Op = BrokerProtocol.Ping }, cancellationToken).ConfigureAwait(false));

    public async Task<BrokerResult> AddAsync(string adapterId, Ipv4Address address, int prefixLength, TimeSpan dadTimeout, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(
            new()
            {
                Op = BrokerProtocol.Add,
                AdapterId = adapterId,
                Address = address.ToString(),
                PrefixLength = prefixLength,
                DadTimeoutMs = (int)dadTimeout.TotalMilliseconds,
            },
            cancellationToken).ConfigureAwait(false);

        // The helper has answered, so any rollback is complete before cancellation is reported.
        cancellationToken.ThrowIfCancellationRequested();
        return ToResult(response);
    }

    public async Task<BrokerResult> RemoveAsync(string adapterId, Ipv4Address address, CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(new() { Op = BrokerProtocol.Remove, AdapterId = adapterId, Address = address.ToString() }, cancellationToken).ConfigureAwait(false));

    public async Task<BrokerResult> RemoveAllAsync(CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(new() { Op = BrokerProtocol.RemoveAll }, cancellationToken).ConfigureAwait(false));

    // Windows waits up to about a minute for a DHCP server before giving up.
    public async Task<BrokerResult> RenewDhcpAsync(string adapterId, CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(new() { Op = BrokerProtocol.RenewDhcp, AdapterId = adapterId }, cancellationToken, TimeSpan.FromSeconds(150)).ConfigureAwait(false));

    public async Task<BrokerResult> SetIpv4Async(string adapterId, Ipv4Configuration configuration, CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(
            new()
            {
                Op = BrokerProtocol.SetIpv4,
                AdapterId = adapterId,
                Dhcp = configuration.Dhcp,
                Address = configuration.Dhcp ? null : configuration.Address.ToString(),
                PrefixLength = configuration.PrefixLength,
                Gateway = configuration.Gateway?.ToString(),
                DnsServers = configuration.DnsServers.Select(d => d.ToString()).ToList(),
            },
            cancellationToken,
            TimeSpan.FromSeconds(120)).ConfigureAwait(false));

    public async Task<(BrokerResult Result, string? Key)> ReadWifiKeyAsync(string adapterId, string profile, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new() { Op = BrokerProtocol.ReadWifiKey, AdapterId = adapterId, Profile = profile }, cancellationToken).ConfigureAwait(false);
        return (ToResult(response), response.Status == BrokerStatus.Success ? response.Secret : null);
    }

    public async Task<BrokerResult> DeleteWifiProfileAsync(string adapterId, string profile, CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(new() { Op = BrokerProtocol.DeleteWifiProfile, AdapterId = adapterId, Profile = profile }, cancellationToken).ConfigureAwait(false));

    // Converting a large capture takes a while.
    public async Task<(BrokerResult Result, MonitorCaptureState? State)> PacketMonitorAsync(PacketMonitorAction action, MonitorCaptureRequest? request, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new() { Op = BrokerProtocol.PacketMonitor, MonitorAction = action, Capture = request }, cancellationToken, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        return (ToResult(response), response.Capture);
    }

    public async Task<IReadOnlyList<OwnedAddress>> GetOwnedAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new() { Op = BrokerProtocol.Owned }, cancellationToken).ConfigureAwait(false);
        return response.Status == BrokerStatus.Success
            ? response.Owned ?? []
            : throw new IOException(response.Message);
    }

    public async Task<BrokerResult> SetOptionsAsync(BrokerSettings settings, CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(
            new()
            {
                Op = BrokerProtocol.Options,
                CleanupOnExit = settings.CleanupOnExit,
                AllowVirtualAdapters = settings.AllowVirtualAdapters,
                Russian = settings.Russian,
            },
            cancellationToken).ConfigureAwait(false));

    public async Task<BrokerResult> ShutdownAsync(bool cleanup, CancellationToken cancellationToken = default) =>
        ToResult(await SendAsync(new() { Op = BrokerProtocol.Shutdown, CleanupOnExit = cleanup }, cancellationToken).ConfigureAwait(false));

    public async ValueTask DisposeAsync()
    {
        _connected = false;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        await _readLoop.ConfigureAwait(false);
        _stop.Dispose();
    }

    private static BrokerResult ToResult(BrokerProtocol.Response response) => new(response.Status, response.Message);

    private static BrokerProtocol.Response Lost(long id) =>
        new() { Id = id, Status = BrokerStatus.Failed, Message = L.T("The connection to the elevated helper was lost.") };

    private async Task<BrokerProtocol.Response> SendAsync(BrokerProtocol.Request request, CancellationToken cancellationToken, TimeSpan? limit = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<BrokerProtocol.Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            if (!_connected)
            {
                return Lost(id);
            }

            await BrokerProtocol.WriteAsync(_stream, _writeGate, request with { Id = id }, CancellationToken.None).ConfigureAwait(false);
            await using var registration = cancellationToken.Register(() => _ = SendCancelAsync(id)).ConfigureAwait(false);
            return await completion.Task.WaitAsync(limit ?? TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or InvalidOperationException)
        {
            _connected = false;
            return Lost(id);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendCancelAsync(long target)
    {
        try
        {
            await BrokerProtocol.WriteAsync(_stream, _writeGate, new BrokerProtocol.Request { Op = BrokerProtocol.Cancel, TargetId = target }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _connected = false;
        }
    }

    private async Task ReadLoopAsync()
    {
        var reader = new BrokerProtocol.LineReader(_stream);
        try
        {
            while (await reader.ReadAsync(_stop.Token).ConfigureAwait(false) is { } line)
            {
                var response = JsonSerializer.Deserialize<BrokerProtocol.Response>(line, BrokerProtocol.Json);
                if (response is not null && _pending.TryGetValue(response.Id, out var completion))
                {
                    completion.TrySetResult(response);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException or ObjectDisposedException)
        {
            // Reported to callers below.
        }
        finally
        {
            _connected = false;
            foreach (var (id, completion) in _pending)
            {
                completion.TrySetResult(Lost(id));
            }
        }
    }
}
