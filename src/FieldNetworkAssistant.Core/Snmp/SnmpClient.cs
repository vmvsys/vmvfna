using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Snmp;

public enum SnmpVersion
{
    V2c,
    V3,

    /// <summary>The oldest version: no bulk requests and no 64-bit counters.</summary>
    V1,
}

/// <summary>
/// What the user typed to be allowed to read a device. The program has no defaults and tries nothing on its own. The
/// text form never includes a secret.
/// </summary>
public sealed class SnmpCredential
{
    public SnmpVersion Version { get; init; }

    /// <summary>Versions 1 and 2c only.</summary>
    public string Community { get; init; } = string.Empty;

    public string UserName { get; init; } = string.Empty;

    public SnmpAuthProtocol Auth { get; init; }

    public string AuthPassword { get; init; } = string.Empty;

    public SnmpPrivProtocol Priv { get; init; }

    public string PrivPassword { get; init; } = string.Empty;

    /// <summary>SNMPv3 context, for example "vlan-10" on some switches; usually empty.</summary>
    public string ContextName { get; init; } = string.Empty;

    /// <summary>The same credential for another context or community.</summary>
    public SnmpCredential With(string? community = null, string? contextName = null) => new()
    {
        Version = Version,
        Community = community ?? Community,
        UserName = UserName,
        Auth = Auth,
        AuthPassword = AuthPassword,
        Priv = Priv,
        PrivPassword = PrivPassword,
        ContextName = contextName ?? ContextName,
    };

    /// <summary>Why the credential cannot be used, or null.</summary>
    public string? Problem()
    {
        if (Version != SnmpVersion.V3)
        {
            return Community.Length == 0 ? L.T("Enter the community string. The program does not guess it.")
                : Encoding.UTF8.GetByteCount(Community) > 128 ? L.T("The community string is too long.")
                : null;
        }

        if (Encoding.UTF8.GetByteCount(ContextName) > 32)
        {
            return L.T("The context name is too long.");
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

    /// <summary>The error status of the answer, when the device refused the request.</summary>
    public int ErrorStatus { get; init; }

    /// <summary>The 1-based position of the object the error is about.</summary>
    public int ErrorIndex { get; init; }

    public static SnmpResponse Failed(SnmpFailure failure, string detail = "") => new(failure, [], detail);
}

/// <summary>
/// Reads values from devices over SNMP v1, v2c or v3. Only reading requests exist, so nothing on a device can be
/// changed. Each session's socket is connected to its target: requests go nowhere else.
/// </summary>
public sealed class SnmpClient(IAppLog? log = null)
{
    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>
    /// Whether an SNMPv3 agent answers, and why not when it does not. This is the first step of every SNMPv3
    /// conversation: no user name, password or community is sent and no value of the device is read.
    /// </summary>
    public async Task<(SnmpEngine? Engine, SnmpFailure Failure)> DiscoverAsync(SnmpRequestOptions options, CancellationToken cancellationToken = default)
    {
        try
        {
            return await SnmpSession.ProbeAsync(options, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return (null, SnmpFailure.NetworkError);
        }
    }

    /// <summary>A conversation for several requests to one device. Nothing is sent until the first request.</summary>
    public Task<SnmpSession> OpenAsync(SnmpRequestOptions options, SnmpCredential credential, CancellationToken cancellationToken = default) =>
        SnmpSession.ConnectAsync(options, credential, cancellationToken);

    public Task<SnmpResponse> GetAsync(SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids, CancellationToken cancellationToken = default) =>
        OnceAsync(options, credential, session => session.GetAsync(oids, cancellationToken), cancellationToken);

    public Task<SnmpResponse> GetNextAsync(SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids, CancellationToken cancellationToken = default) =>
        OnceAsync(options, credential, session => session.GetNextAsync(oids, cancellationToken), cancellationToken);

    public Task<SnmpResponse> GetBulkAsync(SnmpRequestOptions options, SnmpCredential credential, IReadOnlyList<string> oids, int repetitions, CancellationToken cancellationToken = default) =>
        OnceAsync(options, credential, session => session.GetBulkAsync(oids, repetitions, 0, cancellationToken), cancellationToken);

    public async Task<SnmpWalkResult> WalkAsync(SnmpRequestOptions options, SnmpCredential credential, string root, SnmpWalkOptions? walk = null, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        SnmpWalkResult result;
        try
        {
            using var session = await OpenAsync(options, credential, cancellationToken).ConfigureAwait(false);
            result = await session.WalkAsync(root, walk, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            result = new(SnmpFailure.NetworkError, [], false, ex.SocketErrorCode.ToString());
        }

        Log(options, credential, result.Failure, result.Bindings.Count);
        return result;
    }

    private async Task<SnmpResponse> OnceAsync(SnmpRequestOptions options, SnmpCredential credential, Func<SnmpSession, Task<SnmpResponse>> request, CancellationToken cancellationToken)
    {
        SnmpResponse response;
        try
        {
            using var session = await OpenAsync(options, credential, cancellationToken).ConfigureAwait(false);
            response = await request(session).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            response = SnmpResponse.Failed(SnmpFailure.NetworkError, ex.SocketErrorCode.ToString());
        }

        Log(options, credential, response.Failure, response.Bindings.Count);
        return response;
    }

    private void Log(SnmpRequestOptions options, SnmpCredential credential, SnmpFailure failure, int values) =>
        _log.Info("SNMP request finished", ("target", options.Target), ("port", options.Port), ("version", credential.Version), ("result", failure), ("values", values));
}
