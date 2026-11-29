using System.Diagnostics;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Diagnostics;

/// <summary>One probe of one hop; <paramref name="Ms"/> is null when no answer came.</summary>
public readonly record struct PathSample(DateTimeOffset Time, long? Ms);

/// <summary>Figures over a number of the latest samples of a hop.</summary>
public sealed record PathStatistics(int Sent, int Lost, long? Current, double? Average, long? Minimum, long? Maximum)
{
    public static readonly PathStatistics Empty = new(0, 0, null, null, null, null);

    public double LossPercent => Sent == 0 ? 0 : 100.0 * Lost / Sent;

    /// <param name="focus">How many of the latest samples count; zero or less means all.</param>
    public static PathStatistics Of(IReadOnlyList<PathSample> samples, int focus = 0)
    {
        var from = focus > 0 ? Math.Max(0, samples.Count - focus) : 0;
        var sent = samples.Count - from;
        if (sent == 0)
        {
            return Empty;
        }

        var lost = 0;
        long sum = 0;
        long? minimum = null;
        long? maximum = null;
        for (var i = from; i < samples.Count; i++)
        {
            if (samples[i].Ms is not { } ms)
            {
                lost++;
                continue;
            }

            sum += ms;
            minimum = minimum is { } low ? Math.Min(low, ms) : ms;
            maximum = maximum is { } high ? Math.Max(high, ms) : ms;
        }

        var answered = sent - lost;
        return new(sent, lost, samples[^1].Ms, answered == 0 ? null : (double)sum / answered, minimum, maximum);
    }
}

/// <summary>What is known about one step of the path after a number of rounds.</summary>
public sealed class PathHop(int ttl)
{
    /// <summary>Samples kept per hop: two hours at one per second.</summary>
    public const int Capacity = 7200;

    private readonly List<PathSample> _samples = [];
    private readonly List<Ipv4Address> _seen = [];

    public int Ttl { get; } = ttl;

    /// <summary>The router that answered last.</summary>
    public Ipv4Address? Address { get; private set; }

    /// <summary>Every address that has answered at this step.</summary>
    public IReadOnlyList<Ipv4Address> Seen => _seen;

    public string? HostName { get; set; }

    public HopStatus Status { get; private set; } = HopStatus.TimedOut;

    public string? Error { get; private set; }

    public IReadOnlyList<PathSample> Samples => _samples;

    public PathStatistics Statistics(int focus = 0) => PathStatistics.Of(_samples, focus);

    /// <summary>Records a reply; returns the earlier address when another router now answers at this step.</summary>
    internal Ipv4Address? Add(HopReply reply, DateTimeOffset time)
    {
        var answered = reply.Status is HopStatus.Intermediate or HopStatus.Destination or HopStatus.Unreachable;
        if (_samples.Count == Capacity)
        {
            _samples.RemoveAt(0);
        }

        _samples.Add(new(time, answered ? reply.RoundTripMs : null));
        Error = reply.Status is HopStatus.Error or HopStatus.Unreachable ? reply.Error : null;

        // A lost probe says nothing about who the router is.
        if (answered || Address is null)
        {
            Status = reply.Status;
        }

        if (reply.Responder is not { } responder)
        {
            return null;
        }

        var previous = Address;
        Address = responder;
        if (!_seen.Contains(responder))
        {
            _seen.Add(responder);
        }

        if (previous is { } old && old != responder)
        {
            HostName = null;
            return old;
        }

        return null;
    }
}

/// <summary>Another router answers at a step than before.</summary>
public sealed record RouteChange(DateTimeOffset Time, int Ttl, Ipv4Address Previous, Ipv4Address Current);

/// <summary>The growing picture of the path to one destination.</summary>
public sealed class PathSession(TraceRequest request, string destination = "")
{
    private readonly List<PathHop> _hops = [];
    private readonly List<RouteChange> _changes = [];

    public TraceRequest Request { get; } = request.Normalize();

    /// <summary>What the user typed.</summary>
    public string Destination { get; } = destination;

    public IReadOnlyList<PathHop> Hops => _hops;

    public IReadOnlyList<RouteChange> RouteChanges => _changes;

    public int Rounds { get; private set; }

    public DateTimeOffset Started { get; private set; }

    public DateTimeOffset LastRound { get; private set; }

    public TraceOutcome Outcome { get; private set; } = TraceOutcome.HopLimit;

    /// <summary>Distance of the destination when the last round that heard from it found it.</summary>
    private int? _distance;

    /// <summary>How many steps the next round has to probe.</summary>
    public int Depth => _distance ?? Request.MaxHops;

    /// <summary>Takes the replies of one round; reply <c>i</c> belongs to time to live <c>i + 1</c>.</summary>
    public void Apply(IReadOnlyList<HopReply> replies, DateTimeOffset time)
    {
        if (replies.Count == 0)
        {
            return;
        }

        var end = -1;
        for (var i = 0; i < replies.Count && end < 0; i++)
        {
            if (replies[i].Status is HopStatus.Destination or HopStatus.Unreachable)
            {
                end = i;
            }
        }

        var answering = -1;
        for (var i = 0; i < replies.Count; i++)
        {
            if (replies[i].Status is HopStatus.Intermediate or HopStatus.Destination or HopStatus.Unreachable)
            {
                answering = i;
            }
        }

        int length;
        if (end >= 0)
        {
            length = end + 1;
            _distance = replies[end].Status == HopStatus.Destination ? length : null;
            Outcome = replies[end].Status == HopStatus.Destination ? TraceOutcome.Reached : TraceOutcome.Unreachable;
        }
        else if (_distance is { } known && replies.Count >= known && replies[known - 1].Status != HopStatus.Intermediate)
        {
            // The destination missed this round; it is a loss at its step, not a different path.
            length = known;
        }
        else
        {
            // Either nothing was ever heard from the destination, or the path has grown past it: look further.
            _distance = null;
            length = Math.Min(replies.Count, Math.Max(answering + 2, 1));
            Outcome = replies.All(r => r.Status == HopStatus.Error) ? TraceOutcome.Failed : TraceOutcome.HopLimit;

            // Steps probed before stay, so that a quiet round does not shorten the picture.
            length = Math.Max(length, Math.Min(_hops.Count, replies.Count));
        }

        if (Rounds == 0)
        {
            Started = time;
        }

        for (var i = 0; i < length; i++)
        {
            if (i == _hops.Count)
            {
                var hop = new PathHop(i + 1);
                _hops.Add(hop);
            }

            if (_hops[i].Add(replies[i], time) is { } previous)
            {
                _changes.Add(new(time, i + 1, previous, replies[i].Responder!.Value));
            }
        }

        // A shorter path: the steps behind the destination are no longer part of it.
        if (end >= 0 && _hops.Count > length)
        {
            _hops.RemoveRange(length, _hops.Count - length);
        }

        Rounds++;
        LastRound = time;
    }

    /// <summary>The state as a finished trace, for reports.</summary>
    public TraceResult ToResult() => new(
        Request,
        Outcome,
        _hops.Select(h => new TraceHop
        {
            Ttl = h.Ttl,
            Status = h.Status,
            Addresses = [.. h.Seen],
            HostName = h.HostName,
            Times = h.Samples.TakeLast(5).Select(s => s.Ms).ToList(),
            Error = h.Error,
            Statistics = h.Statistics(),
        }).ToList(),
        Started,
        LastRound - Started,
        Destination);
}

/// <summary>
/// Traceroute and ping together: every round sends one probe to each step of the path at the same time, so the route
/// is traced again and the delay of every router is measured.
/// </summary>
public sealed class PathMonitor(ITtlProbe probe, IHostNameResolver names)
{
    /// <summary>Pause between the probes of one round: routers limit how fast they answer.</summary>
    public static readonly TimeSpan Spacing = TimeSpan.FromMilliseconds(20);

    /// <summary>Probes one round and returns the replies in order of time to live. Changes nothing in the session.</summary>
    public async Task<IReadOnlyList<HopReply>> ProbeRoundAsync(PathSession session, CancellationToken cancellationToken = default)
    {
        var request = session.Request;
        var depth = session.Depth;
        var probes = new List<Task<HopReply>>(depth);
        var clock = Stopwatch.StartNew();
        for (var ttl = 1; ttl <= depth; ttl++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            probes.Add(probe.ProbeAsync(request.Target, request.Source, ttl, request.TimeoutMs, cancellationToken));
            if (ttl < depth)
            {
                // Once the destination has answered, nothing behind it needs a probe.
                if (probes.Any(p => p.IsCompletedSuccessfully && p.Result.Status == HopStatus.Destination))
                {
                    break;
                }

                await Task.Delay(Spacing, cancellationToken).ConfigureAwait(false);
            }
        }

        return await Task.WhenAll(probes).ConfigureAwait(false);
    }

    /// <summary>Looks up names for steps that have an address but no name yet.</summary>
    public async Task<IReadOnlyDictionary<Ipv4Address, string>> ResolveNamesAsync(IEnumerable<Ipv4Address> addresses, CancellationToken cancellationToken = default)
    {
        var found = await Task.WhenAll(addresses.Distinct().Select(async address =>
            (Address: address, Name: await names.ResolveAsync(address, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
        return found.Where(f => f.Name is not null).ToDictionary(f => f.Address, f => f.Name!);
    }
}
