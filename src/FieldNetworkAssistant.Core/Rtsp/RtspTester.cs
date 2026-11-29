using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using FieldNetworkAssistant.Core.Inventory;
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

    /// <summary>
    /// Transports to negotiate with SETUP after a successful DESCRIBE. Without <see cref="MediaDuration"/> no media
    /// is requested.
    /// </summary>
    public RtspTransports Transports { get; init; } = RtspTransports.Both;

    /// <summary>
    /// When set, the user asked to check that video arrives: for each chosen transport (TCP when none is chosen) the
    /// stream is requested for this long, its packets are counted and the session is ended.
    /// </summary>
    public TimeSpan? MediaDuration { get; init; }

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
    MediaTcp,
    MediaUdp,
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
    NoSession,
    NoMedia,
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

    /// <summary>What arrived during the video check, one entry per transport that was played.</summary>
    public IReadOnlyList<RtpReception> Reception { get; init; } = [];

    public DateTimeOffset Checked { get; init; }
}

/// <summary>
/// Steps through TCP, OPTIONS, DESCRIBE and a transport negotiation, reporting each separately: an open port does not
/// mean RTSP works, and OPTIONS does not mean there is a stream. Only when asked, the stream is requested for a few
/// seconds to count its packets; nothing is decoded, shown or recorded.
/// </summary>
public sealed class RtspTester(IAppLog? log = null)
{
    private delegate void RtspDataSink(ReadOnlySpan<byte> packet);

    /// <summary>Limits of the video check.</summary>
    public static readonly TimeSpan MinimumMediaDuration = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaximumMediaDuration = TimeSpan.FromSeconds(30);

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
        private RtspDataHandler? _onData;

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
                Skip([RtspStage.Options, RtspStage.Describe, RtspStage.Description, .. LaterStages()]);
                return;
            }

            await OptionsAsync(cancellationToken).ConfigureAwait(false);
            if (!Result.EndpointDetected)
            {
                Skip([RtspStage.Describe, RtspStage.Description, .. LaterStages()]);
                return;
            }

            var described = await DescribeAsync(cancellationToken).ConfigureAwait(false);
            if (described is not { } description)
            {
                Skip([RtspStage.Description, .. LaterStages()]);
                return;
            }

            var sdp = SdpParser.Parse(description.Body);
            if (sdp is null || sdp.Media.Count == 0)
            {
                Add(new(RtspStage.Description, RtspOutcome.Failed, RtspReason.NoDescription));
                Skip(LaterStages());
                return;
            }

            Result = Result with { Sdp = RtspUrl.Redact(description.Body), Media = sdp.Media, StreamInfoAvailable = true };
            Add(new(RtspStage.Description, RtspOutcome.Ok, Detail: string.Join("; ", sdp.Media.Select(m => m.Summary))));

            var media = sdp.Media.FirstOrDefault(m => m.Kind == "video") ?? sdp.Media[0];
            var baseUrl = description.Header("Content-Base") ?? description.Header("Content-Location") ?? request.Url.RequestUrl;
            var control = ControlUrl(baseUrl, media.Control);
            if (request.MediaDuration is not { } duration)
            {
                await SetupAsync(RtspStage.SetupTcp, RtspTransports.Tcp, control, cancellationToken).ConfigureAwait(false);
                await SetupAsync(RtspStage.SetupUdp, RtspTransports.Udp, control, cancellationToken).ConfigureAwait(false);
                return;
            }

            // PLAY addresses the presentation as a whole.
            var whole = ControlUrl(baseUrl, sdp.SessionControl);
            duration = TimeSpan.FromTicks(Math.Clamp(duration.Ticks, MinimumMediaDuration.Ticks, MaximumMediaDuration.Ticks));
            foreach (var stage in LaterStages())
            {
                var transport = stage == RtspStage.MediaTcp ? RtspTransports.Tcp : RtspTransports.Udp;
                await MediaAsync(stage, transport, control, whole, media, duration, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>The steps that follow the description.</summary>
        private RtspStage[] LaterStages()
        {
            if (request.MediaDuration is null)
            {
                return [RtspStage.SetupTcp, RtspStage.SetupUdp];
            }

            return request.Transports switch
            {
                RtspTransports.Udp => [RtspStage.MediaUdp],
                RtspTransports.Both => [RtspStage.MediaTcp, RtspStage.MediaUdp],
                _ => [RtspStage.MediaTcp],
            };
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
            _connection.OnData = _onData;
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

        /// <summary>
        /// SETUP, PLAY, count what arrives for the given time, TEARDOWN. The session is ended even when the user
        /// cancels.
        /// </summary>
        private async Task MediaAsync(RtspStage stage, RtspTransports transport, string? control, string? whole, SdpMedia media, TimeSpan duration, CancellationToken cancellationToken)
        {
            if (control is null || whole is null)
            {
                Add(new(stage, RtspOutcome.Skipped, RtspReason.ForeignControlAddress));
                return;
            }

            var udp = transport == RtspTransports.Udp;
            var counter = new RtpCounter();
            var gate = new Lock();
            var clock = new Stopwatch();
            long? firstPacket = null;
            var foreign = 0;
            Socket? rtp = null;
            Socket? rtcp = null;
            string? session = null;
            using var receiving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var datagrams = Task.CompletedTask;

            void Count(ReadOnlySpan<byte> packet)
            {
                lock (gate)
                {
                    if (counter.Add(packet))
                    {
                        firstPacket ??= clock.ElapsedMilliseconds;
                    }
                }
            }

            try
            {
                var offer = "RTP/AVP/TCP;unicast;interleaved=0-1";
                if (udp)
                {
                    (rtp, rtcp) = ReserveUdpPair(request.Source);
                    rtp.ReceiveBufferSize = 4 << 20;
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

                var setup = Judge(stage, response);
                if (setup.Outcome != RtspOutcome.Ok)
                {
                    Add(setup);
                    return;
                }

                session = response.Header("Session")?.Split(';')[0].Trim() is { Length: > 0 and <= 128 } id ? id : null;
                if (session is null)
                {
                    Add(new(stage, RtspOutcome.Failed, RtspReason.NoSession));
                    return;
                }

                var agreed = response.Header("Transport") ?? string.Empty;
                clock.Start();
                if (udp)
                {
                    // Listening starts before PLAY: packets may come before its answer.
                    datagrams = ReceiveDatagramsAsync(rtp!, Count, () => foreign++, receiving.Token);

                    // One empty datagram to the ports the device named lets Windows Firewall accept the stream. It
                    // goes to the tested device only, whatever other address the answer mentions.
                    if (Ports(agreed, "server_port") is { } server)
                    {
                        var target = request.Target.ToIPAddress();
                        await rtp!.SendToAsync(new byte[4], SocketFlags.None, new IPEndPoint(target, server.First), cancellationToken).ConfigureAwait(false);
                        await rtcp!.SendToAsync(new byte[4], SocketFlags.None, new IPEndPoint(target, server.Second), cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    var channel = Ports(agreed, "interleaved")?.First ?? 0;
                    _onData = (from, data) =>
                    {
                        if (from == channel)
                        {
                            Count(data);
                        }
                    };
                    if (_connection is not null)
                    {
                        _connection.OnData = _onData;
                    }
                }

                var (play, playFailure) = await ExchangeAsync("PLAY", whole, [("Session", session), ("Range", "npt=0.000-")], cancellationToken).ConfigureAwait(false);
                if (play is null || play.StatusCode != 200)
                {
                    Add(play is null ? playFailure! with { Stage = stage } : Judge(stage, play));
                    return;
                }

                receiving.CancelAfter(duration);
                try
                {
                    if (udp)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, receiving.Token).ConfigureAwait(false);
                    }
                    else if (_connection is not null)
                    {
                        await _connection.ReceiveAsync(receiving.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The time is over.
                }
                catch (Exception ex) when (ex is IOException or SocketException or RtspProtocolException)
                {
                    // The device ended the stream; what arrived until then counts.
                }

                var seconds = clock.Elapsed.TotalSeconds;
                await receiving.CancelAsync().ConfigureAwait(false);
                await datagrams.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                RtpReception reception;
                lock (gate)
                {
                    reception = new RtpReception
                    {
                        Transport = udp ? "UDP" : "TCP",
                        Seconds = Math.Round(seconds, 1),
                        Packets = counter.Packets,
                        Bytes = counter.Bytes,
                        Lost = counter.Lost,
                        Frames = counter.Frames,
                        PayloadType = counter.PayloadType,
                        Codec = media.Formats.FirstOrDefault(f => f.PayloadType == counter.PayloadType)?.Codec,
                        FirstPacketMs = firstPacket,
                        Checked = DateTimeOffset.Now,
                    };
                }

                Result = Result with { Reception = [.. Result.Reception, reception] };
                var ignored = foreign > 0 ? string.Create(CultureInfo.InvariantCulture, $"{foreign} datagram(s) from another address ignored") : string.Empty;
                Add(reception.Packets > 0
                    ? new(stage, RtspOutcome.Ok, Detail: ignored)
                    : new(stage, RtspOutcome.Failed, RtspReason.NoMedia, Detail: ignored));
            }
            catch (SocketException ex)
            {
                Add(new(stage, RtspOutcome.Failed, RtspReason.ConnectionError, Detail: ex.SocketErrorCode.ToString()));
            }
            finally
            {
                await receiving.CancelAsync().ConfigureAwait(false);
                await datagrams.ConfigureAwait(false);
                if (session is not null)
                {
                    await EndSessionAsync(whole!, session).ConfigureAwait(false);
                }

                _onData = null;
                await CloseAsync().ConfigureAwait(false);
                rtp?.Dispose();
                rtcp?.Dispose();
            }
        }

        private async Task EndSessionAsync(string url, string session)
        {
            // Its own short limit: this also runs after the user cancelled.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await ExchangeAsync("TEARDOWN", url, [("Session", session)], limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The device did not answer; closing the connection ends the session on most devices.
            }
        }

        private async Task ReceiveDatagramsAsync(Socket socket, RtspDataSink count, Action foreign, CancellationToken cancellationToken)
        {
            var buffer = new byte[65536];
            var expected = request.Target.ToIPAddress();
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken).ConfigureAwait(false);
                    if (((IPEndPoint)received.RemoteEndPoint).Address.Equals(expected))
                    {
                        count(buffer.AsSpan(0, received.ReceivedBytes));
                    }
                    else
                    {
                        foreign();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    // Windows reports an ICMP error caused by the opening datagram here.
                }
                catch (SocketException)
                {
                    return;
                }
            }
        }

        /// <summary>The pair of numbers of a transport parameter such as "server_port=6970-6971".</summary>
        private static (int First, int Second)? Ports(string transport, string name)
        {
            var value = transport.Split(';').Select(p => p.Trim().Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Equals(name, StringComparison.OrdinalIgnoreCase))?[1];
            var numbers = value?.Split('-');
            if (numbers is null || !int.TryParse(numbers[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first) || first is < 0 or > 65535)
            {
                return null;
            }

            var second = numbers.Length > 1 && int.TryParse(numbers[1], NumberStyles.None, CultureInfo.InvariantCulture, out var next) && next is >= 0 and <= 65535
                ? next
                : Math.Min(first + 1, 65535);
            return (first, second);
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
