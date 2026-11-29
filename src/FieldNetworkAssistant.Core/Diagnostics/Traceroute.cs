using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Diagnostics;

public enum HopStatus
{
    /// <summary>A router on the way reported that the time to live ran out.</summary>
    Intermediate,

    /// <summary>The destination itself answered.</summary>
    Destination,

    /// <summary>A router reported that the destination cannot be reached.</summary>
    Unreachable,

    /// <summary>Nothing came back. Routers often do not answer, so this does not mean the path ends here.</summary>
    TimedOut,

    Error,
}

public sealed record HopReply(HopStatus Status, Ipv4Address? Responder, long RoundTripMs, string? Error = null);

public interface ITtlProbe
{
    Task<HopReply> ProbeAsync(Ipv4Address target, Ipv4Address? source, int ttl, int timeoutMs, CancellationToken cancellationToken = default);
}

public sealed record TraceRequest
{
    public required Ipv4Address Target { get; init; }

    /// <summary>Address of the chosen interface; probes are sent from it.</summary>
    public Ipv4Address? Source { get; init; }

    public int MaxHops { get; init; } = 30;

    public int TimeoutMs { get; init; } = 1000;

    public int ProbesPerHop { get; init; } = 3;

    public bool ResolveNames { get; init; } = true;

    public TraceRequest Normalize() => this with
    {
        MaxHops = Math.Clamp(MaxHops, 1, 64),
        TimeoutMs = Math.Clamp(TimeoutMs, 100, 10000),
        ProbesPerHop = Math.Clamp(ProbesPerHop, 1, 5),
    };
}

public sealed record TraceHop
{
    public required int Ttl { get; init; }

    public HopStatus Status { get; init; }

    /// <summary>Distinct addresses that answered; load-balanced paths can show more than one.</summary>
    public IReadOnlyList<Ipv4Address> Addresses { get; init; } = [];

    public string? HostName { get; init; }

    /// <summary>One entry per probe; null for a probe without an answer.</summary>
    public IReadOnlyList<long?> Times { get; init; } = [];

    public string? Error { get; init; }

    /// <summary>Figures over all samples when the hop was measured repeatedly; null for a plain trace.</summary>
    public PathStatistics? Statistics { get; init; }

    public int Lost => Times.Count(t => t is null);
}

public enum TraceOutcome
{
    Reached,
    Unreachable,
    HopLimit,
    Failed,
}

public sealed record TraceResult(TraceRequest Request, TraceOutcome Outcome, IReadOnlyList<TraceHop> Hops, DateTimeOffset Started, TimeSpan Duration, string Destination = "");

/// <summary>Increases the time to live one step at a time and records who answers.</summary>
public sealed class TracerouteRunner(ITtlProbe probe, IHostNameResolver names)
{
    public async Task<TraceResult> RunAsync(TraceRequest request, Action<TraceHop>? onHop = null, CancellationToken cancellationToken = default)
    {
        request = request.Normalize();
        var started = DateTimeOffset.Now;
        var clock = Stopwatch.StartNew();
        var hops = new List<TraceHop>();
        var outcome = TraceOutcome.HopLimit;
        for (var ttl = 1; ttl <= request.MaxHops; ttl++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var replies = await Task.WhenAll(Enumerable.Range(0, request.ProbesPerHop)
                .Select(_ => probe.ProbeAsync(request.Target, request.Source, ttl, request.TimeoutMs, cancellationToken))).ConfigureAwait(false);

            var status = replies.Any(r => r.Status == HopStatus.Destination) ? HopStatus.Destination
                : replies.Any(r => r.Status == HopStatus.Intermediate) ? HopStatus.Intermediate
                : replies.Any(r => r.Status == HopStatus.Unreachable) ? HopStatus.Unreachable
                : replies.All(r => r.Status == HopStatus.Error) ? HopStatus.Error
                : HopStatus.TimedOut;
            var hop = new TraceHop
            {
                Ttl = ttl,
                Status = status,
                Addresses = replies.Where(r => r.Responder is not null).Select(r => r.Responder!.Value).Distinct().ToList(),
                Times = replies.Select(r => r.Status is HopStatus.Intermediate or HopStatus.Destination or HopStatus.Unreachable ? r.RoundTripMs : (long?)null).ToList(),
                Error = replies.Select(r => r.Error).FirstOrDefault(e => e is not null && status is HopStatus.Error or HopStatus.Unreachable),
            };
            onHop?.Invoke(hop);

            if (request.ResolveNames && hop.Addresses.Count > 0)
            {
                var name = await names.ResolveAsync(hop.Addresses[0], cancellationToken).ConfigureAwait(false);
                if (name is not null)
                {
                    hop = hop with { HostName = name };
                    onHop?.Invoke(hop);
                }
            }

            hops.Add(hop);
            if (status is HopStatus.Destination or HopStatus.Unreachable or HopStatus.Error)
            {
                outcome = status switch
                {
                    HopStatus.Destination => TraceOutcome.Reached,
                    HopStatus.Unreachable => TraceOutcome.Unreachable,
                    _ => TraceOutcome.Failed,
                };
                break;
            }
        }

        return new TraceResult(request, outcome, hops, started, clock.Elapsed);
    }

    /// <summary>The IPv4 addresses behind what the user typed (an address or a name resolved by Windows).</summary>
    public static async Task<IReadOnlyList<Ipv4Address>> ResolveTargetAsync(string text, CancellationToken cancellationToken = default)
    {
        text = text.Trim();
        if (Ipv4Address.TryParse(text, out var literal))
        {
            return [literal];
        }

        // Digits and dots that are not a valid address must not be "resolved" into something else.
        if (text.Length is 0 or > 253 || text.All(c => char.IsAsciiDigit(c) || c == '.') || Uri.CheckHostName(text) != UriHostNameType.Dns)
        {
            return [];
        }

        try
        {
            var found = await Dns.GetHostAddressesAsync(text, AddressFamily.InterNetwork, cancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);
            return found.Select(Ipv4Address.FromIPAddress).Distinct().ToList();
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException)
        {
            return [];
        }
    }
}
