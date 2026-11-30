using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Core.Rtsp;

public sealed record RtspPathSearchRequest
{
    public required string Host { get; init; }

    public required Ipv4Address Target { get; init; }

    public int Port { get; init; } = RtspUrl.DefaultPort;

    public required IReadOnlyList<RtspCandidate> Candidates { get; init; }

    public Ipv4Address? Source { get; init; }

    public DeviceCredential? Credential { get; init; }

    public bool AllowBasic { get; init; }

    /// <summary>Stop as soon as one address describes a stream.</summary>
    public bool StopAtFirst { get; init; } = true;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Rest between two requests, to be gentle with the device.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(500);
}

public enum RtspSearchEnd
{
    /// <summary>Every address of the list was tried.</summary>
    Finished,
    Found,

    /// <summary>
    /// The device asked for credentials or refused them. Going on could lock the account, so nothing more is sent.
    /// </summary>
    Authentication,

    /// <summary>The device does not answer RTSP on this port.</summary>
    NoRtsp,
}

public sealed record RtspAttempt(RtspCandidate Candidate, RtspTestResult Result)
{
    public bool Works => Result.DescribeSucceeded && Result.StreamInfoAvailable;
}

public sealed record RtspSearchResult(RtspSearchEnd End, IReadOnlyList<RtspAttempt> Attempts);

/// <summary>
/// Tries the addresses of one maker, one after another, with the credentials the user entered and no others. Only the
/// stream description is asked for; no video is requested. Started and stopped by the user.
/// </summary>
public sealed class RtspPathSearch(RtspTester tester)
{
    public const int MaxCandidates = 16;

    public async Task<RtspSearchResult> RunAsync(RtspPathSearchRequest request, IProgress<RtspAttempt>? progress = null, CancellationToken cancellationToken = default)
    {
        var attempts = new List<RtspAttempt>();
        foreach (var candidate in request.Candidates.Take(MaxCandidates))
        {
            if (attempts.Count > 0)
            {
                await Task.Delay(request.Pause, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!RtspUrl.TryParse(RtspUrl.Compose(request.Host, request.Port, candidate.Path), out var url, out _))
            {
                continue;
            }

            var result = await tester.RunAsync(new RtspTestRequest
            {
                Url = url,
                Target = request.Target,
                Source = request.Source,
                Credential = request.Credential,
                AllowBasic = request.AllowBasic,
                Transports = RtspTransports.None,
                Timeout = request.Timeout,
            }, null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var attempt = new RtspAttempt(candidate, result);
            attempts.Add(attempt);
            progress?.Report(attempt);

            if (attempt.Works && request.StopAtFirst)
            {
                return new(RtspSearchEnd.Found, attempts);
            }

            if (result.AuthenticationRequired && !result.CredentialsAccepted)
            {
                return new(RtspSearchEnd.Authentication, attempts);
            }

            if (!result.EndpointDetected)
            {
                return new(RtspSearchEnd.NoRtsp, attempts);
            }
        }

        return new(attempts.Any(a => a.Works) ? RtspSearchEnd.Found : RtspSearchEnd.Finished, attempts);
    }
}
