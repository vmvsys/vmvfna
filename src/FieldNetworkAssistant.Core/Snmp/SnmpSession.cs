using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace FieldNetworkAssistant.Core.Snmp;

public sealed record SnmpWalkOptions
{
    /// <summary>Rows after which a walk stops and reports that there is more.</summary>
    public int MaxRows { get; init; } = 20_000;

    /// <summary>Rows asked for in one GETBULK request (SNMPv2c and v3).</summary>
    public int Repetitions { get; init; } = 20;

    /// <summary>Use GETNEXT even where GETBULK exists; for devices that answer bulk requests wrongly.</summary>
    public bool NoBulk { get; init; }
}

/// <param name="Truncated">The walk ended before the subtree did: a limit, or answers that could not be followed.</param>
public sealed record SnmpWalkResult(SnmpFailure Failure, IReadOnlyList<SnmpVarBind> Bindings, bool Truncated = false, string Detail = "")
{
    /// <summary>Everything below the root was read.</summary>
    public bool IsComplete => Failure == SnmpFailure.None && !Truncated;
}

/// <summary>
/// A conversation with one device. For SNMPv3 the engine is asked once who it is and what its clock says, and the keys
/// are derived once, so that a walk of thousands of rows costs one derivation. Only reading requests exist: GET,
/// GETNEXT and GETBULK. Not for use from several threads at once.
/// </summary>
public sealed class SnmpSession : IDisposable
{
    private const string UsmStatistics = "1.3.6.1.6.3.15.1.1.";
    private const int NoSuchName = 2;
    private const int TooBig = 1;

    private readonly Socket _socket;
    private readonly SnmpRequestOptions _options;
    private readonly SnmpCredential _credential;
    private readonly Stopwatch _sinceClock = new();
    private byte[]? _engineId;
    private byte[]? _authKey;
    private byte[]? _privKey;
    private int _boots;
    private int _time;
    private long _salt = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & 0x3FFF_FFFF;

    private SnmpSession(Socket socket, SnmpRequestOptions options, SnmpCredential credential)
    {
        _socket = socket;
        _options = options;
        _credential = credential;
    }

    /// <summary>
    /// Opens a socket connected to the target, from the chosen interface address. Nothing is sent yet.
    /// </summary>
    internal static async Task<SnmpSession> ConnectAsync(SnmpRequestOptions options, SnmpCredential credential, CancellationToken cancellationToken)
    {
        if (credential.Problem() is { } problem)
        {
            throw new ArgumentException(problem, nameof(credential));
        }

        return await BindAsync(options, credential, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The first exchange of SNMPv3 on its own: it needs no credential and reads nothing.</summary>
    internal static async Task<(SnmpEngine? Engine, SnmpFailure Failure)> ProbeAsync(SnmpRequestOptions options, CancellationToken cancellationToken)
    {
        using var session = await BindAsync(options, new SnmpCredential { Version = SnmpVersion.V3 }, cancellationToken).ConfigureAwait(false);
        try
        {
            var failure = await session.DiscoverAsync(cancellationToken).ConfigureAwait(false);
            return session._engineId is { } id
                ? (new SnmpEngine(Convert.ToHexString(id)), SnmpFailure.None)
                : (null, failure?.Failure ?? SnmpFailure.NoAnswer);
        }
        catch (SocketException ex)
        {
            return (null, ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset ? SnmpFailure.PortUnreachable : SnmpFailure.NetworkError);
        }
    }

    private static async Task<SnmpSession> BindAsync(SnmpRequestOptions options, SnmpCredential credential, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (options.Source is { } source)
            {
                socket.Bind(new IPEndPoint(source.ToIPAddress(), 0));
            }

            await socket.ConnectAsync(new IPEndPoint(options.Target.ToIPAddress(), options.Port), cancellationToken).ConfigureAwait(false);
            return new SnmpSession(socket, options, credential);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<SnmpResponse> GetAsync(IReadOnlyList<string> oids, CancellationToken cancellationToken = default)
    {
        var wanted = oids.ToList();
        while (true)
        {
            var response = await SendAsync(id => SnmpPdu.Get(id, wanted), cancellationToken).ConfigureAwait(false);

            // SNMPv1 refuses the whole request when one object is missing; ask again without it.
            if (_credential.Version == SnmpVersion.V1 && response.ErrorStatus == NoSuchName && response.ErrorIndex >= 1 && response.ErrorIndex <= wanted.Count && wanted.Count > 1)
            {
                wanted.RemoveAt(response.ErrorIndex - 1);
                continue;
            }

            return response;
        }
    }

    public Task<SnmpResponse> GetNextAsync(IReadOnlyList<string> oids, CancellationToken cancellationToken = default) =>
        SendAsync(id => SnmpPdu.GetNext(id, oids), cancellationToken);

    /// <summary>SNMPv2c and v3 only.</summary>
    public Task<SnmpResponse> GetBulkAsync(IReadOnlyList<string> oids, int repetitions, int nonRepeaters = 0, CancellationToken cancellationToken = default) =>
        _credential.Version == SnmpVersion.V1
            ? Task.FromResult(SnmpResponse.Failed(SnmpFailure.Refused, "SNMPv1 has no GETBULK"))
            : SendAsync(id => SnmpPdu.GetBulk(id, Math.Clamp(nonRepeaters, 0, oids.Count), Math.Clamp(repetitions, 1, 100), oids), cancellationToken);

    /// <summary>
    /// Reads every object below a root. Answers that leave the subtree end the walk; answers that do not move forward
    /// end it as truncated, so that a faulty device cannot keep it going for ever.
    /// </summary>
    public async Task<SnmpWalkResult> WalkAsync(string root, SnmpWalkOptions? options = null, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        options ??= new SnmpWalkOptions();
        if (Oid.Parse(root) is null)
        {
            throw new ArgumentException("Not an object identifier.", nameof(root));
        }

        root = root.TrimStart('.');
        var rows = new List<SnmpVarBind>();
        var last = root;
        var repetitions = Math.Clamp(options.Repetitions, 1, 100);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bulk = !options.NoBulk && _credential.Version != SnmpVersion.V1;
            var response = bulk
                ? await GetBulkAsync([last], repetitions, 0, cancellationToken).ConfigureAwait(false)
                : await GetNextAsync([last], cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess)
            {
                if (response.ErrorStatus == NoSuchName && _credential.Version == SnmpVersion.V1)
                {
                    return new(SnmpFailure.None, rows);
                }

                if (response.ErrorStatus == TooBig && bulk && repetitions > 1)
                {
                    repetitions /= 2;
                    continue;
                }

                return new(response.Failure, rows, rows.Count > 0, response.Detail);
            }

            if (response.Bindings.Count == 0)
            {
                return new(SnmpFailure.None, rows);
            }

            foreach (var binding in response.Bindings)
            {
                if (binding.Tag == BerTag.EndOfMibView)
                {
                    return new(SnmpFailure.None, rows);
                }

                if (Oid.Compare(binding.Oid, last) <= 0)
                {
                    return new(SnmpFailure.None, rows, true, $"the device answered out of order at {binding.Oid}");
                }

                if (!Oid.IsUnder(binding.Oid, root))
                {
                    return new(SnmpFailure.None, rows);
                }

                if (rows.Count >= options.MaxRows)
                {
                    return new(SnmpFailure.None, rows, true, "row limit reached");
                }

                rows.Add(binding);
                last = binding.Oid;
            }

            progress?.Report(rows.Count);
        }
    }

    public void Dispose()
    {
        _socket.Dispose();
        Array.Clear(_authKey ?? []);
        Array.Clear(_privKey ?? []);
    }

    private async Task<SnmpResponse> SendAsync(Func<int, SnmpPdu> request, CancellationToken cancellationToken)
    {
        try
        {
            return _credential.Version == SnmpVersion.V3
                ? await UserAsync(request, cancellationToken).ConfigureAwait(false)
                : await CommunityAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset)
        {
            // How an ICMP "port unreachable" shows on a connected UDP socket.
            return SnmpResponse.Failed(SnmpFailure.PortUnreachable);
        }
        catch (SocketException ex)
        {
            return SnmpResponse.Failed(SnmpFailure.NetworkError, ex.SocketErrorCode.ToString());
        }
    }

    private async Task<SnmpResponse> CommunityAsync(Func<int, SnmpPdu> build, CancellationToken cancellationToken)
    {
        var requestId = RandomId();
        var version = _credential.Version == SnmpVersion.V1 ? SnmpCommunityMessage.Version1 : SnmpCommunityMessage.Version2c;
        var request = new SnmpCommunityMessage(version, Encoding.UTF8.GetBytes(_credential.Community), build(requestId)).Encode();
        return await ExchangeAsync(request, data =>
        {
            var message = SnmpCommunityMessage.Parse(data);
            return message.Pdu.Type != BerTag.Response || message.Pdu.RequestId != requestId ? null : Answer(message.Pdu);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks the device who it is and what its clock says. Nothing secret is involved.</summary>
    private async Task<SnmpResponse?> DiscoverAsync(CancellationToken cancellationToken)
    {
        var discoveryId = RandomId();
        var discovery = new SnmpV3Message
        {
            MessageId = discoveryId,
            Flags = SnmpV3Message.ReportableFlag,
            Data = SnmpV3Message.ScopedData([], [], SnmpPdu.Get(discoveryId, [])),
        }.Encode();
        SnmpV3Message? engine = null;
        var found = await ExchangeAsync(discovery, data =>
        {
            var message = SnmpV3Message.Parse(data);
            if (message.MessageId != discoveryId || message.IsEncrypted || message.EngineId.Length is < 5 or > 32)
            {
                return null;
            }

            engine = message;
            return new SnmpResponse(SnmpFailure.None, []);
        }, cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return found;
        }

        _engineId = engine.EngineId;
        SetClock(engine);
        _authKey = _credential.Auth == SnmpAuthProtocol.None ? null : SnmpSecurity.LocalizeKey(_credential.Auth, _credential.AuthPassword, _engineId);
        _privKey = _credential.Priv == SnmpPrivProtocol.None ? null : SnmpSecurity.PrivacyKey(_credential.Auth, _credential.Priv, _credential.PrivPassword, _engineId);
        return null;
    }

    private void SetClock(SnmpV3Message message)
    {
        (_boots, _time) = (message.Boots, message.Time);
        _sinceClock.Restart();
    }

    private async Task<SnmpResponse> UserAsync(Func<int, SnmpPdu> build, CancellationToken cancellationToken)
    {
        if (_engineId is null && await DiscoverAsync(cancellationToken).ConfigureAwait(false) is { } failure)
        {
            return failure;
        }

        for (var attempt = 0; ; attempt++)
        {
            var messageId = RandomId();
            var requestId = RandomId();

            // The device's clock runs on while we talk; it accepts only a time close to its own.
            var now = (int)Math.Min(int.MaxValue, _time + (long)_sinceClock.Elapsed.TotalSeconds);
            var request = Build(build(requestId), now, messageId);
            SnmpV3Message? newClock = null;
            var response = await ExchangeAsync(request, data =>
            {
                var message = SnmpV3Message.Parse(data);
                if (message.MessageId != messageId)
                {
                    return null;
                }

                var trusted = _authKey is not null && message.EngineId.AsSpan().SequenceEqual(_engineId) && message.Verify(data, _credential.Auth, _authKey);
                if (message.IsEncrypted && (!trusted || _privKey is null))
                {
                    return SnmpResponse.Failed(SnmpFailure.Untrusted);
                }

                var scoped = message.IsEncrypted
                    ? SnmpSecurity.Decrypt(_credential.Priv, _privKey!, message.Boots, message.Time, message.PrivParameters, message.Data)
                    : message.Data;
                var pdu = SnmpV3Message.ReadScopedData(scoped);
                if (pdu.Type == BerTag.Report)
                {
                    var reason = ReportReason(pdu);

                    // Only a signed report may set our idea of the device's clock.
                    if (reason == SnmpFailure.NotInTimeWindow && trusted)
                    {
                        newClock = message;
                    }

                    return SnmpResponse.Failed(reason, pdu.Bindings.Count > 0 ? pdu.Bindings[0].Oid : string.Empty);
                }

                if (pdu.Type != BerTag.Response || pdu.RequestId != requestId)
                {
                    return null;
                }

                // Data is accepted only with the protection that was asked for.
                if ((_authKey is not null && !trusted) || (_privKey is not null && !message.IsEncrypted))
                {
                    return SnmpResponse.Failed(SnmpFailure.Untrusted);
                }

                return Answer(pdu);
            }, cancellationToken).ConfigureAwait(false);

            if (newClock is null || attempt > 0)
            {
                return response;
            }

            SetClock(newClock);
        }
    }

    private byte[] Build(SnmpPdu pdu, int time, int messageId)
    {
        var flags = SnmpV3Message.ReportableFlag;
        var data = SnmpV3Message.ScopedData(_engineId!, Encoding.UTF8.GetBytes(_credential.ContextName), pdu);
        byte[] salt = [];
        if (_authKey is not null)
        {
            flags |= SnmpV3Message.AuthFlag;
        }

        if (_privKey is not null)
        {
            flags |= SnmpV3Message.PrivFlag;
            (data, salt) = SnmpSecurity.Encrypt(_credential.Priv, _privKey, _boots, time, Interlocked.Increment(ref _salt), data);
        }

        return new SnmpV3Message
        {
            MessageId = messageId,
            Flags = flags,
            EngineId = _engineId!,
            Boots = _boots,
            Time = time,
            UserName = Encoding.UTF8.GetBytes(_credential.UserName),
            PrivParameters = salt,
            Data = data,
        }.Encode(_credential.Auth, _authKey);
    }

    private static SnmpFailure ReportReason(SnmpPdu report)
    {
        var oid = report.Bindings.Count > 0 ? report.Bindings[0].Oid : string.Empty;
        return !oid.StartsWith(UsmStatistics, StringComparison.Ordinal) ? SnmpFailure.Refused
            : oid[UsmStatistics.Length..].Split('.')[0] switch
            {
                "1" => SnmpFailure.SecurityLevelRefused,
                "2" => SnmpFailure.NotInTimeWindow,
                "3" => SnmpFailure.UnknownUser,
                "5" => SnmpFailure.WrongAuthentication,
                "6" => SnmpFailure.DecryptionFailed,
                _ => SnmpFailure.Refused,
            };
    }

    private static SnmpResponse Answer(SnmpPdu pdu) => pdu.ErrorStatus == 0
        ? new SnmpResponse(SnmpFailure.None, pdu.Bindings)
        : SnmpResponse.Failed(SnmpFailure.Refused, string.Create(CultureInfo.InvariantCulture, $"error-status {pdu.ErrorStatus}")) with
        {
            ErrorStatus = pdu.ErrorStatus,
            ErrorIndex = pdu.ErrorIndex,
        };

    /// <summary>
    /// Sends a datagram and waits for the answer that <paramref name="read"/> accepts. Anything else, including broken
    /// messages, is skipped.
    /// </summary>
    private async Task<SnmpResponse> ExchangeAsync(byte[] request, Func<byte[], SnmpResponse?> read, CancellationToken cancellationToken)
    {
        var buffer = new byte[65535];
        var problem = SnmpResponse.Failed(SnmpFailure.NoAnswer);
        for (var attempt = 0; attempt <= Math.Clamp(_options.Retries, 0, 5); attempt++)
        {
            await _socket.SendAsync(request, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_options.Timeout);
            for (var received = 0; received < 64; received++)
            {
                int count;
                try
                {
                    count = await _socket.ReceiveAsync(buffer, SocketFlags.None, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    if (read(buffer.AsSpan(0, count).ToArray()) is { } response)
                    {
                        return response;
                    }
                }
                catch (Exception ex) when (ex is SnmpFormatException or CryptographicException)
                {
                    problem = SnmpResponse.Failed(SnmpFailure.InvalidResponse, ex.Message);
                }
            }
        }

        return problem;
    }

    private static int RandomId() => RandomNumberGenerator.GetInt32(1, int.MaxValue);
}
