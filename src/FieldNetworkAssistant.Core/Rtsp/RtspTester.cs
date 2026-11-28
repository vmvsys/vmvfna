using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Core.Rtsp;

[Flags]
public enum RtspTransports
{
    None = 0,
    Tcp = 1,
    Udp = 2,
    Both = Tcp | Udp,
}

public sealed record RtspTestRequest
{
    public required RtspUrl Url { get; init; }

    /// <summary>The resolved address of <see cref="RtspUrl.Host"/>.</summary>
    public required Ipv4Address Target { get; init; }

    public Ipv4Address? Source { get; init; }

    public DeviceCredential? Credential { get; init; }

    /// <summary>Basic authentication sends the password in a readable form; only with the user's consent.</summary>
    public bool AllowBasic { get; init; }

    /// <summary>Transports to negotiate with SETUP after a successful DESCRIBE. No media is requested.</summary>
    public RtspTransports Transports { get; init; } = RtspTransports.Both;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
}

public enum RtspStage
{
    Tcp,
    Options,
    Describe,
    Description,
    SetupTcp,
    SetupUdp,
}

public enum RtspOutcome
{
    Ok,
    Failed,

    /// <summary>The device asks for credentials, or did not accept them.</summary>
    AuthenticationRequired,
    Skipped,
}

/// <summary>Machine-readable reason, turned into text for the user by the interface.</summary>
public enum RtspReason
{
    None,
    ConnectionRefused,
    ConnectionTimedOut,
    NetworkUnreachable,
    ConnectionError,
    NoAnswer,
    NotRtsp,
    StatusCode,
    CredentialsNeeded,
    CredentialsRejected,
    BasicNotAllowed,
    UnsupportedAuthentication,
    Redirected,
    NoDescription,
    PreviousStageFailed,
    NotRequested,
    ForeignControlAddress,
    TransportRefused,
}

public sealed record RtspStep(RtspStage Stage, RtspOutcome Outcome, RtspReason Reason = RtspReason.None, int? StatusCode = null, string Detail = "", long ElapsedMs = 0);

public sealed record RtspTestResult
{
    public required string Url { get; init; }

    public required Ipv4Address Target { get; init; }

    public int Port { get; init; }

    public IReadOnlyList<RtspStep> Steps { get; init; } = [];

    public bool TcpConnected { get; init; }

    /// <summary>Something answered with an RTSP status line.</summary>
    public bool EndpointDetected { get; init; }

    public bool OptionsSucceeded { get; init; }

    public bool DescribeSucceeded { get; init; }

    public bool AuthenticationRequired { get; init; }

    public bool CredentialsAccepted { get; init; }

    /// <summary>A session description listing at least one media stream was received.</summary>
    public bool StreamInfoAvailable { get; init; }

    /// <summary>The device answered DESCRIBE and refused it for a reason other than credentials.</summary>
    public bool StreamUnavailable { get; init; }

    public string? Server { get; init; }

    public string? PublicMethods { get; init; }

    public string? AuthenticationScheme { get; init; }

    public string? Realm { get; init; }

    /// <summary>The session description with secret values removed.</summary>
    public string? Sdp { get; init; }

    public IReadOnlyList<SdpMedia> Media { get; init; } = [];

    public DateTimeOffset Checked { get; init; }
}

/// <summary>
/// Steps through TCP, OPTIONS, DESCRIBE and a transport negotiation, reporting each separately: an open port does not
/// mean RTSP works, and OPTIONS does not mean there is a stream. Nothing is played or recorded.
/// </summary>
public sealed class RtspTester(IAppLog? log = null)
{
    private readonly IAppLog _log = log ?? NullLog.Instance;

    public async Task<RtspTestResult> RunAsync(RtspTestRequest request, Action<RtspStep>? onStep = null, CancellationToken cancellationToken = default)
    {
        var run = new Run(request, onStep);
        try
        {
            await run.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await run.CloseAsync().ConfigureAwait(false);
        }

        var result = run.Result;
        _log.Info("RTSP test finished", ("url", result.Url), ("tcp", result.TcpConnected), ("options", result.OptionsSucceeded), ("describe", result.DescribeSucceeded));
        return result;
    }

    private sealed class Run(RtspTestRequest request, Action<RtspStep>? onStep)
    {
        private readonly List<RtspStep> _steps = [];
        private RtspConnection? _connection;
        private AuthChallenge? _challenge;
        private int _authCount;

        public RtspTestResult Result { get; private set; } = new()
        {
            Url = request.Url.Display,
            Target = request.Target,
            Port = request.Url.Port,
            Checked = DateTimeOffset.Now,
        };

        private DeviceCredential? Credential => request.Credential ?? request.Url.Embedded;

        public async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            if (!await ConnectStepAsync(cancellationToken).ConfigureAwait(false))
            {
                Skip(RtspStage.Options, RtspStage.Describe, RtspStage.Description, RtspStage.SetupTcp, RtspStage.SetupUdp);
                return;
            }

            await OptionsAsync(cancellationToken).ConfigureAwait(false);
            if (!Result.EndpointDetected)
            {
                Skip(RtspStage.Describe, RtspStage.Description, RtspStage.SetupTcp, RtspStage.SetupUdp);
                return;
            }

            var described = await DescribeAsync(cancellationToken).ConfigureAwait(false);
            if (described is not { } description)
            {
                Skip(RtspStage.Description, RtspStage.SetupTcp, RtspStage.SetupUdp);
                return;
            }

            var sdp = SdpParser.Parse(description.Body);
            if (sdp is null || sdp.Media.Count == 0)
            {
                Add(new(RtspStage.Description, RtspOutcome.Failed, RtspReason.NoDescription));
                Skip(RtspStage.SetupTcp, RtspStage.SetupUdp);
                return;
            }

            Result = Result with { Sdp = RtspUrl.Redact(description.Body), Media = sdp.Media, StreamInfoAvailable = true };
            Add(new(RtspStage.Description, RtspOutcome.Ok, Detail: string.Join("; ", sdp.Media.Select(m => m.Summary))));

            var media = sdp.Media.FirstOrDefault(m => m.Kind == "video") ?? sdp.Media[0];
            var baseUrl = description.Header("Content-Base") ?? description.Header("Content-Location") ?? request.Url.RequestUrl;
            var control = ControlUrl(baseUrl, media.Control);
            await SetupAsync(RtspStage.SetupTcp, RtspTransports.Tcp, control, cancellationToken).ConfigureAwait(false);
            await SetupAsync(RtspStage.SetupUdp, RtspTransports.Udp, control, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask CloseAsync()
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }
        }

        /// <summary>
        /// The address for SETUP. A description may name another host; credentials must not follow it there, so such
        /// an address is not used.
        /// </summary>
        private string? ControlUrl(string baseUrl, string? control)
        {
            if (!RtspUrl.TryParse(baseUrl, out var from, out _) || !SameDevice(from))
            {
                from = request.Url;
                baseUrl = request.Url.RequestUrl;
            }

            if (string.IsNullOrEmpty(control) || control == "*")
            {
                return baseUrl;
            }

            if (control.Contains("://", StringComparison.Ordinal))
            {
                return RtspUrl.TryParse(control, out var absolute, out _) && SameDevice(absolute) ? absolute.RequestUrl : null;
            }

            if (control.Any(c => char.IsControl(c) || c == ' '))
            {
                return null;
            }

            return baseUrl.TrimEnd('/') + "/" + control.TrimStart('/');
        }

        private bool SameDevice(RtspUrl other) =>
            other.Host.Equals(request.Url.Host, StringComparison.OrdinalIgnoreCase)
            || (Ipv4Address.TryParse(other.Host, out var address) && address == request.Target);

        private async Task<bool> ConnectStepAsync(CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                await OpenAsync(cancellationToken).ConfigureAwait(false);
                Result = Result with { TcpConnected = true };
                Add(new(RtspStage.Tcp, RtspOutcome.Ok, ElapsedMs: clock.ElapsedMilliseconds));
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Add(new(RtspStage.Tcp, RtspOutcome.Failed, RtspReason.ConnectionTimedOut, ElapsedMs: clock.ElapsedMilliseconds));
            }
            catch (SocketException ex)
            {
                var reason = ex.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => RtspReason.ConnectionRefused,
                    SocketError.TimedOut => RtspReason.ConnectionTimedOut,
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => RtspReason.NetworkUnreachable,
                    _ => RtspReason.ConnectionError,
                };
                Add(new(RtspStage.Tcp, RtspOutcome.Failed, reason, Detail: ex.SocketErrorCode.ToString(), ElapsedMs: clock.ElapsedMilliseconds));
            }

            return false;
        }

        private async Task OpenAsync(CancellationToken cancellationToken)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(request.Timeout);
            _connection = await RtspConnection.OpenAsync(request.Target, request.Url.Port, request.Source, limit.Token).ConfigureAwait(false);
        }

        private async Task OptionsAsync(CancellationToken cancellationToken)
        {
            var (response, failure) = await ExchangeAsync("OPTIONS", request.Url.RequestUrl, [], cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                Add(failure! with { Stage = RtspStage.Options });
                return;
            }

            Result = Result with
            {
                EndpointDetected = true,
                Server = Printable(response.Header("Server")),
                PublicMethods = Printable(response.Header("Public")),
                OptionsSucceeded = response.StatusCode == 200,
            };
            Add(Judge(RtspStage.Options, response));
        }

        private async Task<RtspResponse?> DescribeAsync(CancellationToken cancellationToken)
        {
            var (response, failure) = await ExchangeAsync("DESCRIBE", request.Url.RequestUrl, [("Accept", "application/sdp")], cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                Add(failure! with { Stage = RtspStage.Describe });
                return null;
            }

            Result = Result with { Server = Result.Server ?? Printable(response.Header("Server")) };
            var step = Judge(RtspStage.Describe, response);
            Add(step);
            if (response.StatusCode == 200)
            {
                Result = Result with { DescribeSucceeded = true };
                return response;
            }

            if (step.Outcome != RtspOutcome.AuthenticationRequired)
            {
                Result = Result with { StreamUnavailable = true };
            }

            return null;
        }

        private RtspStep Judge(RtspStage stage, RtspResponse response) => response.StatusCode switch
        {
            200 => new(stage, RtspOutcome.Ok, StatusCode: 200),
            401 => new(stage, RtspOutcome.AuthenticationRequired, AuthenticationProblem(response), 401),
            >= 300 and < 400 => new(stage, RtspOutcome.Failed, RtspReason.Redirected, response.StatusCode, RtspUrl.Redact(Printable(response.Header("Location")) ?? string.Empty)),
            _ => new(stage, RtspOutcome.Failed, RtspReason.StatusCode, response.StatusCode, Printable(response.Reason) ?? string.Empty),
        };

        private RtspReason AuthenticationProblem(RtspResponse response)
        {
            var challenge = AuthChallenge.Strongest(response.All("WWW-Authenticate"));
            if (challenge is null)
            {
                return RtspReason.UnsupportedAuthentication;
            }

            return Credential is null ? RtspReason.CredentialsNeeded
                : challenge.IsBasic && !request.AllowBasic ? RtspReason.BasicNotAllowed
                : RtspReason.CredentialsRejected;
        }

        /// <summary>
        /// Sends a request, answering one authentication challenge when credentials are available. A rejected password
        /// is never tried again or varied.
        /// </summary>
        private async Task<(RtspResponse? Response, RtspStep? Failure)> ExchangeAsync(string method, string url, List<(string, string)> headers, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                var response = await SendAsync(method, url, headers, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != 401)
                {
                    if (_challenge is not null && response.StatusCode == 200)
                    {
                        Result = Result with { CredentialsAccepted = true };
                    }

                    return (response, null);
                }

                var challenge = AuthChallenge.Strongest(response.All("WWW-Authenticate"));
                Result = Result with { AuthenticationRequired = true, AuthenticationScheme = challenge?.Scheme, Realm = Printable(challenge?.Realm) };
                var stale = challenge?.Parameters.GetValueOrDefault("stale")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;

                // Some devices issue a new nonce for the next request without saying "stale". Once the password has
                // been accepted, answering the new nonce repeats a correct password; it is not another guess.
                var renewed = Result.CredentialsAccepted && challenge?.Parameters.GetValueOrDefault("nonce") != _challenge?.Parameters.GetValueOrDefault("nonce");
                var alreadyAnswered = _challenge is not null && !stale && !renewed;
                if (challenge is null || Credential is null || alreadyAnswered || (challenge.IsBasic && !request.AllowBasic))
                {
                    return (response, null);
                }

                _challenge = challenge;
                response = await SendAsync(method, url, headers, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == 200)
                {
                    Result = Result with { CredentialsAccepted = true };
                }

                return (response, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await CloseAsync().ConfigureAwait(false);
                return (null, new(RtspStage.Options, RtspOutcome.Failed, RtspReason.NoAnswer, ElapsedMs: clock.ElapsedMilliseconds));
            }
            catch (RtspProtocolException ex)
            {
                await CloseAsync().ConfigureAwait(false);
                return (null, new(RtspStage.Options, RtspOutcome.Failed, RtspReason.NotRtsp, Detail: ex.Message, ElapsedMs: clock.ElapsedMilliseconds));
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                await CloseAsync().ConfigureAwait(false);
                return (null, new(RtspStage.Options, RtspOutcome.Failed, RtspReason.ConnectionError, Detail: ex.Message, ElapsedMs: clock.ElapsedMilliseconds));
            }
        }

        private async Task<RtspResponse> SendAsync(string method, string url, List<(string, string)> headers, CancellationToken cancellationToken)
        {
            // Some devices close the connection after refusing a request; open a new one when needed.
            for (var attempt = 0; ; attempt++)
            {
                if (_connection is null)
                {
                    await OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                var all = headers.ToList();
                if (_challenge is not null && Credential is { } credential)
                {
                    all.Add(("Authorization", DigestAuth.Authorize(_challenge, credential, method, url, count: ++_authCount)));
                }

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(request.Timeout);
                try
                {
                    return await _connection!.SendAsync(method, url, all, limit.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt == 0 && method != "OPTIONS" && ex is IOException or RtspProtocolException)
                {
                    await CloseAsync().ConfigureAwait(false);
                }
            }
        }

        private async Task SetupAsync(RtspStage stage, RtspTransports transport, string? control, CancellationToken cancellationToken)
        {
            if (!request.Transports.HasFlag(transport))
            {
                Add(new(stage, RtspOutcome.Skipped, RtspReason.NotRequested));
                return;
            }

            if (control is null)
            {
                Add(new(stage, RtspOutcome.Skipped, RtspReason.ForeignControlAddress));
                return;
            }

            Socket? rtp = null;
            Socket? rtcp = null;
            try
            {
                var offer = "RTP/AVP/TCP;unicast;interleaved=0-1";
                if (transport == RtspTransports.Udp)
                {
                    (rtp, rtcp) = ReserveUdpPair(request.Source);
                    var port = ((IPEndPoint)rtp.LocalEndPoint!).Port;
                    offer = string.Create(CultureInfo.InvariantCulture, $"RTP/AVP;unicast;client_port={port}-{port + 1}");
                }

                var (response, failure) = await ExchangeAsync("SETUP", control, [("Transport", offer)], cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    Add(failure! with { Stage = stage });
                    return;
                }

                if (response.StatusCode == 461)
                {
                    Add(new(stage, RtspOutcome.Failed, RtspReason.TransportRefused, 461));
                    return;
                }

                var step = Judge(stage, response);
                if (step.Outcome == RtspOutcome.Ok)
                {
                    step = step with { Detail = Printable(response.Header("Transport")) ?? string.Empty };

                    // Release the session at once: nothing is played.
                    if (response.Header("Session")?.Split(';')[0].Trim() is { Length: > 0 and <= 128 } session)
                    {
                        await ExchangeAsync("TEARDOWN", control, [("Session", session)], cancellationToken).ConfigureAwait(false);
                    }

                    await CloseAsync().ConfigureAwait(false);
                }

                Add(step);
            }
            catch (SocketException ex)
            {
                Add(new(stage, RtspOutcome.Failed, RtspReason.ConnectionError, Detail: ex.SocketErrorCode.ToString()));
            }
            finally
            {
                rtp?.Dispose();
                rtcp?.Dispose();
            }
        }

        /// <summary>An even port and the following odd one, as RTP expects.</summary>
        private static (Socket Rtp, Socket Rtcp) ReserveUdpPair(Ipv4Address? source)
        {
            var address = source?.ToIPAddress() ?? IPAddress.Any;
            for (var attempt = 0; ; attempt++)
            {
                var port = 2 * Random.Shared.Next(25000, 30000);
                var first = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                var second = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    first.Bind(new IPEndPoint(address, port));
                    second.Bind(new IPEndPoint(address, port + 1));
                    return (first, second);
                }
                catch (SocketException) when (attempt < 20)
                {
                    first.Dispose();
                    second.Dispose();
                }
            }
        }

        private void Skip(params RtspStage[] stages)
        {
            foreach (var stage in stages)
            {
                Add(new(stage, RtspOutcome.Skipped, RtspReason.PreviousStageFailed));
            }
        }

        private void Add(RtspStep step)
        {
            _steps.Add(step);
            Result = Result with { Steps = [.. _steps] };
            onStep?.Invoke(step);
        }

        private static string? Printable(string? text) =>
            text is null ? null : new string(text.Where(c => !char.IsControl(c)).Take(512).ToArray()).Trim();
    }
}
