using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Scanning;

public enum ScanChangeKind
{
    Appeared,
    Vanished,

    /// <summary>The same address is now answered by another station.</summary>
    MacChanged,
}

/// <summary>A difference between two looks at the same subnet.</summary>
public sealed record ScanChange(ScanChangeKind Kind, Ipv4Address Address, HostResult Result, DateTimeOffset Time, MacAddress? PreviousMac = null);

/// <summary>
/// Follows one subnet over repeated scans and says which devices appeared and which went away.
/// <para>
/// A device appears when it answers ping or ARP during a scan; an old ARP cache entry alone is not enough, because
/// Windows keeps entries of devices that have just been unplugged. A device is gone only after it was missed twice
/// in a row, so that one lost packet is not reported: the caller checks missed addresses again right after a scan.
/// </para>
/// </summary>
public sealed class ScanWatch
{
    /// <summary>Misses in a row after which a device counts as gone.</summary>
    public const int MissesToVanish = 2;

    private readonly Dictionary<Ipv4Address, Entry> _present = [];

    private sealed class Entry
    {
        public required HostResult Result { get; set; }

        /// <summary>The device has answered ping at some time, so silence tells something about it.</summary>
        public bool AnsweredPing { get; set; }

        public int Misses { get; set; }
    }

    /// <summary>The first complete scan has been taken as the starting point.</summary>
    public bool HasBaseline { get; private set; }

    public int Count => _present.Count;

    public bool IsPresent(Ipv4Address address) => _present.ContainsKey(address);

    /// <summary>The last result that showed the device.</summary>
    public HostResult? LastSeen(Ipv4Address address) => _present.GetValueOrDefault(address)?.Result;

    /// <summary>Devices that were missed and should be checked again before anything is reported.</summary>
    public IReadOnlyList<Ipv4Address> Doubtful => _present.Where(p => p.Value.Misses > 0).Select(p => p.Key).Order().ToList();

    /// <summary>Takes the results of the first complete scan as what is there. Nothing is reported.</summary>
    public void Baseline(IEnumerable<HostResult> results)
    {
        _present.Clear();
        foreach (var result in results.Where(r => r.IsPresent))
        {
            _present[result.Address] = new Entry { Result = result, AnsweredPing = result.State == HostState.Responded };
        }

        HasBaseline = true;
    }

    public void Reset()
    {
        _present.Clear();
        HasBaseline = false;
    }

    /// <summary>
    /// Takes the finished result of one address in a later scan. Returns the change it proves, if any, and what should
    /// be shown for the address: a device that is only doubted keeps its last known picture.
    /// </summary>
    /// <param name="keepPorts">Ports are being checked, so those found earlier stay until this scan has checked them.</param>
    public (ScanChange? Change, HostResult Show) Observe(HostResult result, DateTimeOffset? now = null, bool keepPorts = true)
    {
        var time = now ?? DateTimeOffset.Now;
        var confirmed = result.State == HostState.Responded || (result.State == HostState.ArpOnly && result.Arp == ArpEvidence.Fresh);
        if (!_present.TryGetValue(result.Address, out var entry))
        {
            if (!confirmed)
            {
                return (null, result.State == HostState.ArpOnly ? result with { State = HostState.NoResponse } : result);
            }

            _present[result.Address] = new Entry { Result = result, AnsweredPing = result.State == HostState.Responded };
            return (new ScanChange(ScanChangeKind.Appeared, result.Address, result, time), result);
        }

        // A cached entry says nothing new about a device that never answered ping, but for one that did, silence
        // together with an unconfirmed entry is a miss.
        var missed = !confirmed && (result.State != HostState.ArpOnly || entry.AnsweredPing);
        if (missed)
        {
            if (++entry.Misses < MissesToVanish)
            {
                return (null, entry.Result);
            }

            _present.Remove(result.Address);
            var gone = result with { State = HostState.NoResponse, PingMs = null };
            return (new ScanChange(ScanChangeKind.Vanished, result.Address, entry.Result, time), gone);
        }

        var previous = entry.Result;

        // Names and ports found earlier stay until this scan has found them anew.
        var merged = result with
        {
            HostName = result.HostName ?? previous.HostName,
            Mac = result.Mac ?? previous.Mac,
            Vendor = result.Vendor ?? previous.Vendor,
            Ports = result.PortsScanned || !keepPorts ? result.Ports : previous.Ports,
            UdpPorts = result.PortsScanned || !keepPorts ? result.UdpPorts : previous.UdpPorts,
            PortsScanned = result.PortsScanned || (keepPorts && previous.PortsScanned),
            Snmp = result.Snmp ?? previous.Snmp,
            LastSeen = result.LastSeen ?? previous.LastSeen,
        };
        entry.Misses = 0;
        entry.AnsweredPing |= result.State == HostState.Responded;
        entry.Result = merged;
        var swapped = result.Mac is { } mac && previous.Mac is { } old && mac != old;
        return (swapped ? new ScanChange(ScanChangeKind.MacChanged, result.Address, merged, time, previous.Mac) : null, merged);
    }

    /// <summary>
    /// Adds what the same scan found later about a device it has already observed (its name, its open ports). Does
    /// not count as another observation. Returns what to show, or null when the device is not being followed.
    /// </summary>
    public HostResult? Enrich(HostResult result)
    {
        if (!_present.TryGetValue(result.Address, out var entry) || entry.Misses > 0)
        {
            return null;
        }

        return entry.Result = entry.Result with
        {
            HostName = result.HostName ?? entry.Result.HostName,
            Ports = result.PortsScanned ? result.Ports : entry.Result.Ports,
            UdpPorts = result.PortsScanned ? result.UdpPorts : entry.Result.UdpPorts,
            PortsScanned = result.PortsScanned || entry.Result.PortsScanned,
            Snmp = result.Snmp ?? entry.Result.Snmp,
        };
    }
}
