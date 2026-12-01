using System.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Scanning;

public sealed record ScanRequest
{
    public required Ipv4Subnet Subnet { get; init; }

    public required int InterfaceIndex { get; init; }

    /// <summary>Address of the selected adapter inside the scanned subnet; all probes are sent from it.</summary>
    public required Ipv4Address Source { get; init; }

    public MacAddress? SourceMac { get; init; }

    /// <summary>Addresses owned by this computer.</summary>
    public IReadOnlySet<Ipv4Address> LocalAddresses { get; init; } = new HashSet<Ipv4Address>();

    /// <summary>Hosts to scan; the whole subnet when empty.</summary>
    public IReadOnlyList<Ipv4Address> Targets { get; init; } = [];

    public IReadOnlyList<int> Ports { get; init; } = [];

    public IReadOnlyList<int> UdpPorts { get; init; } = [];

    public ScanMode Mode { get; init; } = ScanMode.Fast;

    public int Concurrency { get; init; } = 64;

    public int IcmpTimeoutMs { get; init; } = 1000;

    public int TcpTimeoutMs { get; init; } = 1500;

    public int TcpConcurrency { get; init; } = 100;
}

public sealed record ScanProgress(int Completed, int Total);

public sealed record ScanSummary(int Total, int Responded, int ArpOnly, int NoResponse, TimeSpan Duration)
{
    public int Present => Responded + ArpOnly;
}

public static class ScanAnalysis
{
    public const int SharedMacThreshold = 4;

    /// <summary>Warns when many addresses resolve to one station, which usually is a device answering on their behalf.</summary>
    public static string? DescribeSharedMac(IEnumerable<HostResult> results)
    {
        var largest = results
            .Where(r => r is { IsPresent: true, IsLocal: false, Mac: not null })
            .GroupBy(r => r.Mac!.Value)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        return largest is null || largest.Count() < SharedMacThreshold
            ? null
            : L.F("{0} addresses answer ARP with the same MAC {1}. A router or switch is probably replying on their behalf (proxy ARP), so these may not be separate devices.", largest.Count(), largest.Key);
    }
}

public sealed record ScanContext(Ipv4Subnet Subnet, bool Wireless, IReadOnlyCollection<Ipv4Address> Gateways, bool PrimarySubnet);

public static class ScanLimitations
{
    /// <summary>
    /// Plain-language notes about what the results may be caused by. None of these causes can be proven from this
    /// computer, and the wording says so.
    /// </summary>
    public static IReadOnlyList<string> Describe(IReadOnlyCollection<HostResult> results, ScanContext context)
    {
        var notes = new List<string>();
        var others = results.Where(r => r is { IsPresent: true, IsLocal: false }).ToList();
        var onlyGateway = others.Count > 0 && others.All(r => context.Gateways.Contains(r.Address));

        if (others.Count == 0)
        {
            notes.Add(context.PrimarySubnet
                ? L.T("No other device was detected.")
                : L.F("No device in {0} was detected. An additional address does not give access to another VLAN or a routed network: the devices must be on the same Layer 2 network as this interface.", context.Subnet));
            if (context.Wireless)
            {
                notes.Add(L.T("On Wi-Fi this can also be caused by client isolation on the access point, ARP filtering or a wireless network policy."));
            }
        }
        else if (context.Wireless && onlyGateway)
        {
            notes.Add(L.T("Only the gateway was detected. This is typical of Wi-Fi client (AP) isolation, common on guest networks, but it cannot be proven from this computer."));
        }

        if (ScanAnalysis.DescribeSharedMac(results) is { } shared)
        {
            notes.Add(shared);
        }
        else if (others.Any(r => r is { State: HostState.ArpOnly, Arp: ArpEvidence.Fresh }))
        {
            notes.Add(L.T("Some devices answer ARP but not ping: they are present, and a firewall or device setting probably blocks ICMP."));
        }

        return notes;
    }
}

public static class HostStateRules
{
    public static HostState Classify(bool icmpReply, ArpEvidence arp, bool isLocal) =>
        isLocal || icmpReply ? HostState.Responded
        : arp != ArpEvidence.None ? HostState.ArpOnly
        : HostState.NoResponse;

    /// <summary>
    /// Evidence gathered during one scan only ever strengthens: a late or weaker update never turns a detected device
    /// back into an undetected one. A new scan starts again from <see cref="HostState.Pending"/>.
    /// </summary>
    public static HostState Advance(HostState current, HostState next) => Rank(next) >= Rank(current) ? next : current;

    private static int Rank(HostState state) => state switch
    {
        HostState.Pending => 0,
        HostState.Scanning => 1,
        HostState.NoResponse => 2,
        HostState.ArpOnly => 3,
        HostState.Responded => 4,
        _ => 0,
    };

    public static (ArpEvidence Evidence, MacAddress? Mac) ClassifyArp(NeighborEntry? before, MacAddress? resolved, NeighborEntry? after)
    {
        if (resolved is { IsZero: false } mac)
        {
            // A resolution that appeared during the scan, or that Windows marks reachable, is a real reply. A result
            // that matches an old, unconfirmed entry may simply have been served from the cache.
            var fresh = after?.State == NeighborState.Reachable || before is not { IndicatesPresence: true };
            return (fresh ? ArpEvidence.Fresh : ArpEvidence.Cached, mac);
        }

        var entry = after ?? before;
        if (entry is { IndicatesPresence: true })
        {
            return (entry.State == NeighborState.Reachable ? ArpEvidence.Fresh : ArpEvidence.Cached, entry.Mac);
        }

        return (ArpEvidence.None, null);
    }
}

public sealed class SubnetScanner(
    IPingService ping,
    IArpService arp,
    ITcpPortProbe tcp,
    IHostNameResolver names,
    Func<MacAddress, string?>? vendorLookup = null,
    IAppLog? log = null,
    IUdpPortProbe? udp = null)
{
    /// <summary>Largest range scanned in one run (/20 = 4094 hosts).</summary>
    public const int MinPrefixLength = 20;

    private const int PortsPerHost = 16;
    private const int KeepAllPortResultsUpTo = 64;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>
    /// Builds a request for a subnet that is directly attached to the selected adapter. Returns a user-facing reason
    /// when that subnet cannot be scanned; ARP only works for on-link ranges and nothing else is ever scanned.
    /// </summary>
    public static bool TryCreateRequest(NetworkSnapshot snapshot, string? adapterId, Ipv4Subnet subnet, out ScanRequest? request, out string error)
    {
        request = null;
        var adapter = snapshot.FindAdapter(adapterId);
        if (adapter is null)
        {
            error = L.T("Select a network adapter that is present and enabled.");
            return false;
        }

        if (!adapter.IsLinkUp)
        {
            error = L.F("'{0}' has no link. Connect the cable first.", adapter.Name);
            return false;
        }

        if (subnet.PrefixLength is < MinPrefixLength or > 30)
        {
            error = L.F("The scanner handles ranges from /{0} to /30. Enter a smaller part of {1}.", MinPrefixLength, subnet);
            return false;
        }

        var source = adapter.Addresses
            .Where(a => a.State is DadState.Preferred or DadState.Deprecated && a.Subnet.Overlaps(subnet))
            .OrderByDescending(a => subnet.Contains(a.Address))
            .FirstOrDefault();
        if (source is null)
        {
            error = L.F("'{0}' has no address in {1}. Add the subnet on the Network page and start configuration.", adapter.Name, subnet);
            return false;
        }

        // A range wider than the adapter's own prefix would partly go through a router.
        if (subnet.PrefixLength < source.PrefixLength)
        {
            error = L.F("{0} is wider than the adapter's local network {1}. Scan {1} instead.", subnet, source.Subnet);
            return false;
        }

        if (!source.Subnet.Contains(subnet.Network))
        {
            error = L.F("{0} is not part of the adapter's local network.", subnet);
            return false;
        }

        request = new ScanRequest
        {
            Subnet = subnet,
            InterfaceIndex = adapter.Index,
            Source = source.Address,
            SourceMac = adapter.Mac,
            LocalAddresses = snapshot.Adapters.SelectMany(a => a.Addresses).Select(a => a.Address).ToHashSet(),
        };
        error = string.Empty;
        return true;
    }

    /// <param name="onHost">Called from worker threads with progressively richer results.</param>
    /// <param name="onProgress">Called from worker threads when a host is finished.</param>
    public async Task<ScanSummary> ScanAsync(ScanRequest request, Action<HostResult> onHost, Action<ScanProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        var targets = request.Targets.Count > 0
            ? request.Targets.Where(request.Subnet.ContainsHost).Distinct().ToList()
            : request.Subnet.Hosts().ToList();
        var elapsed = Stopwatch.StartNew();
        var counts = new int[3];
        var completed = 0;
        using var tcpSlots = new SemaphoreSlim(Math.Max(1, request.TcpConcurrency));

        _log.Info("Scan started", ("subnet", request.Subnet), ("hosts", targets.Count), ("ports", request.Ports.Count), ("udpPorts", request.UdpPorts.Count), ("mode", request.Mode));
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, request.Concurrency), CancellationToken = cancellationToken },
            async (address, token) =>
            {
                var result = await ScanHostAsync(request, address, tcpSlots, onHost, token).ConfigureAwait(false);
                var bucket = result.State switch { HostState.Responded => 0, HostState.ArpOnly => 1, _ => 2 };
                Interlocked.Increment(ref counts[bucket]);
                onProgress?.Invoke(new ScanProgress(Interlocked.Increment(ref completed), targets.Count));
            }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var summary = new ScanSummary(targets.Count, counts[0], counts[1], counts[2], elapsed.Elapsed);
        _log.Info("Scan finished", ("subnet", request.Subnet), ("responded", summary.Responded), ("arpOnly", summary.ArpOnly), ("seconds", (int)summary.Duration.TotalSeconds));
        return summary;
    }

    private async Task<HostResult> ScanHostAsync(ScanRequest request, Ipv4Address address, SemaphoreSlim tcpSlots, Action<HostResult> onHost, CancellationToken cancellationToken)
    {
        onHost(new HostResult { Address = address, State = HostState.Scanning });
        var result = await DetectAsync(request, address, cancellationToken).ConfigureAwait(false);
        onHost(result);

        if (!result.IsPresent)
        {
            return result;
        }

        if (request.Mode == ScanMode.Detailed)
        {
            var name = await names.ResolveAsync(address, cancellationToken).ConfigureAwait(false);
            if (name is not null)
            {
                result = result with { HostName = name };
                onHost(result);
            }
        }

        if (request.Ports.Count > 0 || request.UdpPorts.Count > 0)
        {
            var ports = new List<PortResult>();
            var udpPorts = ProbeUdpAsync(request, address, result.IsLocal, tcpSlots, cancellationToken);
            await Parallel.ForEachAsync(
                request.Ports,
                new ParallelOptions { MaxDegreeOfParallelism = PortsPerHost, CancellationToken = cancellationToken },
                async (port, token) =>
                {
                    await tcpSlots.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        var probe = await tcp.ProbeAsync(address, port, result.IsLocal ? null : request.Source, request.TcpTimeoutMs, request.Mode == ScanMode.Detailed, token).ConfigureAwait(false);
                        if (probe.Status == PortStatus.Open || request.Ports.Count <= KeepAllPortResultsUpTo)
                        {
                            lock (ports)
                            {
                                ports.Add(probe);
                            }
                        }
                    }
                    finally
                    {
                        tcpSlots.Release();
                    }
                }).ConfigureAwait(false);
            var answers = await udpPorts.ConfigureAwait(false);
            result = result with
            {
                Ports = [.. ports.OrderBy(p => p.Port)],
                UdpPorts = answers,
                Snmp = answers.FirstOrDefault(p => p.EngineId is not null) is { } agent ? new SnmpEngine(agent.EngineId!) : null,
                PortsScanned = true,
            };
            onHost(result);
        }

        return result;
    }

    /// <summary>
    /// The chosen UDP ports, and always the SNMP port: a check of TCP ports would never show an SNMP agent. This
    /// computer's own address is not asked.
    /// </summary>
    private async Task<IReadOnlyList<PortResult>> ProbeUdpAsync(ScanRequest request, Ipv4Address address, bool local, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        if (udp is null || local)
        {
            return [];
        }

        const int Snmp = 161;
        var answers = new List<PortResult>();
        await Parallel.ForEachAsync(
            request.UdpPorts.Append(Snmp).Distinct(),
            new ParallelOptions { MaxDegreeOfParallelism = PortsPerHost, CancellationToken = cancellationToken },
            async (port, token) =>
            {
                await slots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var probe = await udp.ProbeAsync(address, port, request.Source, request.TcpTimeoutMs, token).ConfigureAwait(false);
                    var asked = request.UdpPorts.Contains(port);
                    if (probe.Status == PortStatus.Open || (asked && request.UdpPorts.Count <= KeepAllPortResultsUpTo))
                    {
                        lock (answers)
                        {
                            answers.Add(probe);
                        }
                    }
                }
                finally
                {
                    slots.Release();
                }
            }).ConfigureAwait(false);
        return [.. answers.OrderBy(p => p.Port)];
    }

    private async Task<HostResult> DetectAsync(ScanRequest request, Ipv4Address address, CancellationToken cancellationToken)
    {
        if (request.LocalAddresses.Contains(address))
        {
            return new HostResult
            {
                Address = address,
                State = HostState.Responded,
                IsLocal = true,
                Mac = address == request.Source ? request.SourceMac : null,
                Vendor = address == request.Source && request.SourceMac is { } own ? vendorLookup?.Invoke(own) : null,
                LastSeen = DateTimeOffset.Now,
            };
        }

        var before = arp.GetNeighbor(request.InterfaceIndex, address);
        var arpTask = arp.ResolveAsync(address, request.Source, cancellationToken);
        var pingTask = PingAsync(request, address, cancellationToken);
        await Task.WhenAll(arpTask, pingTask).ConfigureAwait(false);

        var reply = await pingTask.ConfigureAwait(false);
        var resolved = await arpTask.ConfigureAwait(false);
        var after = arp.GetNeighbor(request.InterfaceIndex, address);
        var (evidence, mac) = HostStateRules.ClassifyArp(before, resolved, after);
        var state = HostStateRules.Classify(reply.Success, evidence, isLocal: false);

        return new HostResult
        {
            Address = address,
            State = state,
            PingMs = reply.Success ? reply.RoundTripMs : null,
            PingDetail = reply.Success ? null : reply.Error,
            Arp = evidence,
            NeighborState = after?.State,
            Mac = mac,
            Vendor = mac is { } m ? vendorLookup?.Invoke(m) : null,
            LastSeen = state == HostState.NoResponse || (state == HostState.ArpOnly && evidence == ArpEvidence.Cached)
                ? null
                : DateTimeOffset.Now,
        };
    }

    private async Task<PingReply> PingAsync(ScanRequest request, Ipv4Address address, CancellationToken cancellationToken)
    {
        var attempts = request.Mode == ScanMode.Detailed ? 3 : 1;
        PingReply reply = new(false, 0);
        for (var i = 0; i < attempts && !reply.Success; i++)
        {
            reply = await ping.PingAsync(address, request.Source, request.IcmpTimeoutMs, cancellationToken).ConfigureAwait(false);
        }

        return reply;
    }
}
