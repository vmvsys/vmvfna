using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Snmp;

public enum SnmpVersion
{
    V2c,
    V3,
}

/// <summary>
/// What the user typed to be allowed to read a device. The program has no defaults and tries nothing on its own. The
/// text form never includes a secret.
/// </summary>
public sealed class SnmpCredential
{
    public SnmpVersion Version { get; init; }

    /// <summary>Version 2c only.</summary>
    public string Community { get; init; } = string.Empty;

    public string UserName { get; init; } = string.Empty;

    public SnmpAuthProtocol Auth { get; init; }

    public string AuthPassword { get; init; } = string.Empty;

    public SnmpPrivProtocol Priv { get; init; }

    public string PrivPassword { get; init; } = string.Empty;

    /// <summary>Why the credential cannot be used, or null.</summary>
    public string? Problem()
    {
        if (Version == SnmpVersion.V2c)
        {
            return Community.Length == 0 ? L.T("Enter the community string. The program does not guess it.")
                : Encoding.UTF8.GetByteCount(Community) > 128 ? L.T("The community string is too long.")
                : null;
        }

        if (UserName.Length == 0 || Encoding.UTF8.GetByteCount(UserName) > 32)
        {
            return L.T("Enter the SNMPv3 user name (up to 32 characters).");
        }

        if (Priv != SnmpPrivProtocol.None && Auth == SnmpAuthProtocol.None)
        {
            return L.T("Encryption requires authentication.");
        }

        if (Auth != SnmpAuthProtocol.None && Encoding.UTF8.GetByteCount(AuthPassword) < SnmpSecurity.MinimumPasswordLength)
        {
            return L.T("The authentication password has at least 8 characters.");
        }

        return Priv != SnmpPrivProtocol.None && Encoding.UTF8.GetByteCount(PrivPassword) < SnmpSecurity.MinimumPasswordLength
            ? L.T("The privacy password has at least 8 characters.")
            : null;
    }

    public override string ToString() => $"SNMP {Version} credential";
}

public sealed record SnmpRequestOptions
{
    public const int DefaultPort = 161;

    public required Ipv4Address Target { get; init; }

    public int Port { get; init; } = DefaultPort;

    /// <summary>Address of the chosen interface; the request leaves from it.</summary>
    public Ipv4Address? Source { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often a request without an answer is sent again; UDP may lose it.</summary>
    public int Retries { get; init; } = 1;
}

public enum SnmpFailure
{
    None,

    /// <summary>Silence: wrong address, SNMP off, a filter, or (version 2c) a wrong community.</summary>
    NoAnswer,
    PortUnreachable,
    UnknownUser,
    WrongAuthentication,
    DecryptionFailed,
    SecurityLevelRefused,
    NotInTimeWindow,

    /// <summary>The device answered with an error status or another report.</summary>
    Refused,
    InvalidResponse,

    /// <summary>An answer that should have been signed was not, or its signature was wrong; it was not used.</summary>
    Untrusted,
    NetworkError,
}

public sealed record SnmpResponse(SnmpFailure Failure, IReadOnlyList<SnmpVarBind> Bindings, string Detail = "")
{
    public bool IsSuccess => Failure == SnmpFailure.None;

    public static SnmpResponse Failed(SnmpFailure failure, string detail = "") => new(failure, [], detail);
}

/// <summary>
/// Reads values from one device over SNMP v2c or v3. Only GET requests exist, so nothing on the device can be
/// changed. The socket is connected to the target: requests go nowhere else and answers from elsewhere are not seen.
/// </summary>
public sealed class SnmpClient(IAppLog? log = null)
{
    private const string UsmStatistics = "1.3.6.1.6.3.15.1.1.";

    private readonly IAppLog _log = log ?? NullLog.Instance;
    private long _salt = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8)) & 0x3FFF_FFFF;

    public async Task<SnmpResponse> GetAsync(SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids, CancellationToken cancellationToken = default)
    {
        if (credential.Problem() is { } problem)
        {
            throw new ArgumentException(problem, nameof(credential));
        }

        SnmpResponse response;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            if (options.Source is { } source)
            {
                socket.Bind(new IPEndPoint(source.ToIPAddress(), 0));
            }

            await socket.ConnectAsync(new IPEndPoint(options.Target.ToIPAddress(), options.Port), cancellationToken).ConfigureAwait(false);
            response = credential.Version == SnmpVersion.V2c
                ? await CommunityAsync(socket, options, credential, oids, cancellationToken).ConfigureAwait(false)
                : await UserAsync(socket, options, credential, oids, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset)
        {
            // How an ICMP "port unreachable" shows on a connected UDP socket.
            response = SnmpResponse.Failed(SnmpFailure.PortUnreachable);
        }
        catch (SocketException ex)
        {
            response = SnmpResponse.Failed(SnmpFailure.NetworkError, ex.SocketErrorCode.ToString());
        }

        _log.Info("SNMP request finished", ("target", options.Target), ("port", options.Port), ("version", credential.Version), ("result", response.Failure));
        return response;
    }

    private static async Task<SnmpResponse> CommunityAsync(Socket socket, SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids, CancellationToken cancellationToken)
    {
        var requestId = RandomId();
        var community = Encoding.UTF8.GetBytes(credential.Community);
        var request = new SnmpCommunityMessage(SnmpCommunityMessage.Version2c, community, SnmpPdu.Get(requestId, oids)).Encode();
        return await ExchangeAsync(socket, options, request, data =>
        {
            var message = SnmpCommunityMessage.Parse(data);
            if (message.Pdu.Type != BerTag.Response || message.Pdu.RequestId != requestId)
            {
                return null;
            }

            return Answer(message.Pdu);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SnmpResponse> UserAsync(Socket socket, SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids, CancellationToken cancellationToken)
    {
        // Step 1: ask the device who it is and what its clock says. Nothing secret is involved.
        var discoveryId = RandomId();
        var discovery = new SnmpV3Message
        {
            MessageId = discoveryId,
            Flags = SnmpV3Message.ReportableFlag,
            Data = SnmpV3Message.ScopedData([], [], SnmpPdu.Get(discoveryId, [])),
        }.Encode();
        SnmpV3Message? engine = null;
        var found = await ExchangeAsync(socket, options, discovery, data =>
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

        // Step 2: the signed (and, if chosen, encrypted) request.
        var authKey = credential.Auth == SnmpAuthProtocol.None ? null : SnmpSecurity.LocalizeKey(credential.Auth, credential.AuthPassword, engine.EngineId);
        var privKey = credential.Priv == SnmpPrivProtocol.None ? null : SnmpSecurity.LocalizeKey(credential.Auth, credential.PrivPassword, engine.EngineId);
        try
        {
            var boots = engine.Boots;
            var time = engine.Time;
            for (var attempt = 0; ; attempt++)
            {
                var messageId = RandomId();
                var requestId = RandomId();
                var request = Build(credential, engine.EngineId, boots, time, messageId, requestId, oids, authKey, privKey);
                SnmpV3Message? newClock = null;
                var response = await ExchangeAsync(socket, options, request, data =>
                {
                    var message = SnmpV3Message.Parse(data);
                    if (message.MessageId != messageId)
                    {
                        return null;
                    }

                    var trusted = authKey is not null && message.EngineId.AsSpan().SequenceEqual(engine.EngineId) && message.Verify(data, credential.Auth, authKey);
                    if (message.IsEncrypted && (!trusted || privKey is null))
                    {
                        return SnmpResponse.Failed(SnmpFailure.Untrusted);
                    }

                    var scoped = message.IsEncrypted
                        ? SnmpSecurity.Decrypt(credential.Priv, privKey!, message.Boots, message.Time, message.PrivParameters, message.Data)
                        : message.Data;
                    var pdu = SnmpV3Message.ReadScopedData(scoped);
                    if (pdu.Type == BerTag.Report)
                    {
                        var failure = ReportReason(pdu);

                        // Only a signed report may set our idea of the device's clock.
                        if (failure == SnmpFailure.NotInTimeWindow && trusted)
                        {
                            newClock = message;
                        }

                        return SnmpResponse.Failed(failure, pdu.Bindings.Count > 0 ? pdu.Bindings[0].Oid : string.Empty);
                    }

                    if (pdu.Type != BerTag.Response || pdu.RequestId != requestId)
                    {
                        return null;
                    }

                    // Data is accepted only with the protection that was asked for.
                    if ((authKey is not null && !trusted) || (privKey is not null && !message.IsEncrypted))
                    {
                        return SnmpResponse.Failed(SnmpFailure.Untrusted);
                    }

                    return Answer(pdu);
                }, cancellationToken).ConfigureAwait(false);

                if (newClock is null || attempt > 0)
                {
                    return response;
                }

                (boots, time) = (newClock.Boots, newClock.Time);
            }
        }
        finally
        {
            Array.Clear(authKey ?? []);
            Array.Clear(privKey ?? []);
        }
    }

    private byte[] Build(SnmpCredential credential, byte[] engineId, int boots, int time, int messageId, int requestId, IReadOnlyList<string> oids, byte[]? authKey, byte[]? privKey)
    {
        var flags = SnmpV3Message.ReportableFlag;
        var data = SnmpV3Message.ScopedData(engineId, [], SnmpPdu.Get(requestId, oids));
        byte[] salt = [];
        if (authKey is not null)
        {
            flags |= SnmpV3Message.AuthFlag;
        }

        if (privKey is not null)
        {
            flags |= SnmpV3Message.PrivFlag;
            (data, salt) = SnmpSecurity.Encrypt(credential.Priv, privKey, boots, time, Interlocked.Increment(ref _salt), data);
        }

        return new SnmpV3Message
        {
            MessageId = messageId,
            Flags = flags,
            EngineId = engineId,
            Boots = boots,
            Time = time,
            UserName = Encoding.UTF8.GetBytes(credential.UserName),
            PrivParameters = salt,
            Data = data,
        }.Encode(credential.Auth, authKey);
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
        : SnmpResponse.Failed(SnmpFailure.Refused, string.Create(CultureInfo.InvariantCulture, $"error-status {pdu.ErrorStatus}"));

    /// <summary>
    /// Sends a datagram and waits for the answer that <paramref name="read"/> accepts. Anything else, including broken
    /// messages, is skipped.
    /// </summary>
    private static async Task<SnmpResponse> ExchangeAsync(Socket socket, SnmpRequestOptions options, byte[] request, Func<byte[], SnmpResponse?> read, CancellationToken cancellationToken)
    {
        var buffer = new byte[65535];
        var problem = SnmpResponse.Failed(SnmpFailure.NoAnswer);
        for (var attempt = 0; attempt <= Math.Clamp(options.Retries, 0, 5); attempt++)
        {
            await socket.SendAsync(request, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(options.Timeout);
            for (var received = 0; received < 64; received++)
            {
                int count;
                try
                {
                    count = await socket.ReceiveAsync(buffer, SocketFlags.None, limit.Token).ConfigureAwait(false);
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
