using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Sites;

public sealed record SnapshotHost
{
    public Ipv4Address Address { get; init; }

    public MacAddress? Mac { get; init; }

    public string? Vendor { get; init; }

    public string? HostName { get; init; }

    public HostState State { get; init; }

    public long? PingMs { get; init; }

    public List<int> OpenPorts { get; init; } = [];

    /// <summary>The guess about the device type at the time of the scan.</summary>
    public string? TypeId { get; init; }

    public double Confidence { get; init; }

    public bool IsLocal { get; init; }
}

/// <summary>The devices one completed scan found. Kept until the user deletes it.</summary>
public sealed record ScanSnapshot
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateTimeOffset Taken { get; init; }

    public Ipv4Subnet Subnet { get; init; }

    public string InterfaceName { get; init; } = string.Empty;

    public Ipv4Address Source { get; init; }

    public ScanMode Mode { get; init; }

    /// <summary>The ports that were probed on detected devices.</summary>
    public List<int> ScannedPorts { get; init; } = [];

    public int Addresses { get; init; }

    /// <summary>Detected devices only; silence is not recorded.</summary>
    public List<SnapshotHost> Hosts { get; init; } = [];

    public static ScanSnapshot Create(ScanRequest request, string interfaceName, IEnumerable<HostResult> results, Func<HostResult, FingerprintFacts?>? fingerprint = null, DateTimeOffset? taken = null)
    {
        var all = results.ToList();
        return new ScanSnapshot
        {
            Taken = taken ?? DateTimeOffset.Now,
            Subnet = request.Subnet,
            InterfaceName = interfaceName,
            Source = request.Source,
            Mode = request.Mode,
            ScannedPorts = [.. request.Ports],
            Addresses = all.Count,
            Hosts = all.Where(r => r.IsPresent)
                .OrderBy(r => r.Address)
                .Select(r =>
                {
                    var guess = fingerprint?.Invoke(r);
                    return new SnapshotHost
                    {
                        Address = r.Address,
                        Mac = r.Mac,
                        Vendor = r.Vendor,
                        HostName = r.HostName,
                        State = r.State,
                        PingMs = r.PingMs,
                        OpenPorts = r.OpenPorts.Select(p => p.Port).ToList(),
                        TypeId = guess?.TypeId,
                        Confidence = guess?.Confidence ?? 0,
                        IsLocal = r.IsLocal,
                    };
                })
                .ToList(),
        };
    }
}

public enum ChangeKind
{
    Appeared,
    Disappeared,
    AddressChanged,
    MacChanged,
    HostNameChanged,
    PortsChanged,
    TypeChanged,
    AvailabilityChanged,
}

public sealed record DeviceChange(ChangeKind Kind, Ipv4Address Address, MacAddress? Mac, string Before, string After);

public sealed record ScanComparison(ScanSnapshot Older, ScanSnapshot Newer, IReadOnlyList<DeviceChange> Changes, IReadOnlyList<string> Notes, int Unchanged);

public static class ScanComparer
{
    /// <summary>Compares the parts of two scans that cover the same addresses.</summary>
    public static ScanComparison Compare(ScanSnapshot first, ScanSnapshot second)
    {
        var (older, newer) = first.Taken <= second.Taken ? (first, second) : (second, first);
        var notes = new List<string>();
        var changes = new List<DeviceChange>();
        if (!older.Subnet.Overlaps(newer.Subnet))
        {
            notes.Add(L.F("The scans cover different networks ({0} and {1}); there is nothing to compare.", older.Subnet, newer.Subnet));
            return new(older, newer, changes, notes, 0);
        }

        if (older.Subnet != newer.Subnet)
        {
            notes.Add(L.T("The scans cover different ranges; only the common addresses are compared."));
        }

        var commonPorts = older.ScannedPorts.Intersect(newer.ScannedPorts).ToHashSet();
        if (!older.ScannedPorts.ToHashSet().SetEquals(newer.ScannedPorts))
        {
            notes.Add(commonPorts.Count == 0
                ? L.T("Ports are not compared: the scans did not probe the same ports.")
                : L.T("Different port lists were used; only ports probed in both scans are compared."));
        }

        List<SnapshotHost> Common(ScanSnapshot scan) =>
            scan.Hosts.Where(h => !h.IsLocal && older.Subnet.Contains(h.Address) && newer.Subnet.Contains(h.Address)).ToList();
        var before = Common(older);
        var after = Common(newer);

        // A MAC address identifies a device only when it stands for a single address in both scans (not a router
        // answering for many).
        static HashSet<MacAddress> Unique(List<SnapshotHost> hosts) =>
            hosts.Where(h => h.Mac is not null).GroupBy(h => h.Mac!.Value).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
        var uniqueBefore = Unique(before);
        var uniqueAfter = Unique(after);
        var unmatched = after.ToDictionary(h => h.Address);
        var matched = new List<(SnapshotHost Old, SnapshotHost New)>();
        var rest = new List<SnapshotHost>();

        // First the same device at the same address.
        foreach (var old in before)
        {
            if (unmatched.TryGetValue(old.Address, out var same) && (old.Mac is null || same.Mac is null || old.Mac == same.Mac))
            {
                matched.Add((old, same));
                unmatched.Remove(old.Address);
            }
            else
            {
                rest.Add(old);
            }
        }

        // Then devices that moved to another address.
        foreach (var old in rest.ToList())
        {
            if (old.Mac is { } mac && uniqueBefore.Contains(mac) && uniqueAfter.Contains(mac)
                && unmatched.Values.FirstOrDefault(h => h.Mac == mac) is { } moved)
            {
                changes.Add(new(ChangeKind.AddressChanged, moved.Address, mac, old.Address.ToString(), moved.Address.ToString()));
                matched.Add((old, moved));
                unmatched.Remove(moved.Address);
                rest.Remove(old);
            }
        }

        foreach (var old in rest)
        {
            if (unmatched.TryGetValue(old.Address, out var other))
            {
                changes.Add(new(ChangeKind.MacChanged, old.Address, other.Mac, old.Mac?.ToString() ?? string.Empty, other.Mac?.ToString() ?? string.Empty));
                matched.Add((old, other));
                unmatched.Remove(old.Address);
            }
            else
            {
                changes.Add(new(ChangeKind.Disappeared, old.Address, old.Mac, Describe(old), string.Empty));
            }
        }

        changes.AddRange(unmatched.Values.Select(h => new DeviceChange(ChangeKind.Appeared, h.Address, h.Mac, string.Empty, Describe(h))));

        var unchanged = 0;
        foreach (var (old, now) in matched)
        {
            var count = changes.Count;
            if (old.HostName is not null && now.HostName is not null && !old.HostName.Equals(now.HostName, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new(ChangeKind.HostNameChanged, now.Address, now.Mac, old.HostName, now.HostName));
            }

            var portsBefore = old.OpenPorts.Where(commonPorts.Contains).Order().ToList();
            var portsAfter = now.OpenPorts.Where(commonPorts.Contains).Order().ToList();
            if (!portsBefore.SequenceEqual(portsAfter))
            {
                changes.Add(new(ChangeKind.PortsChanged, now.Address, now.Mac, string.Join(", ", portsBefore), string.Join(", ", portsAfter)));
            }

            if (old.TypeId is { } was && now.TypeId is { } isNow && was != isNow && was != "unknown" && isNow != "unknown")
            {
                changes.Add(new(ChangeKind.TypeChanged, now.Address, now.Mac, was, isNow));
            }

            if (old.State != now.State)
            {
                changes.Add(new(ChangeKind.AvailabilityChanged, now.Address, now.Mac, old.State.ToString(), now.State.ToString()));
            }

            if (changes.Count == count && old.Address == now.Address && (old.Mac == now.Mac || old.Mac is null || now.Mac is null))
            {
                unchanged++;
            }
        }

        return new(older, newer, changes.OrderBy(c => c.Address).ThenBy(c => c.Kind).ToList(), notes, unchanged);
    }

    private static string Describe(SnapshotHost host) =>
        string.Join("  ", new[] { host.Mac?.ToString(), host.HostName, host.Vendor is null ? null : L.T(host.Vendor) }.Where(v => !string.IsNullOrEmpty(v)));

    public static string Describe(ChangeKind kind) => kind switch
    {
        ChangeKind.Appeared => L.T("New device"),
        ChangeKind.Disappeared => L.T("Not found any more"),
        ChangeKind.AddressChanged => L.T("IP address changed"),
        ChangeKind.MacChanged => L.T("MAC address changed"),
        ChangeKind.HostNameChanged => L.T("Host name changed"),
        ChangeKind.PortsChanged => L.T("Open ports changed"),
        ChangeKind.TypeChanged => L.T("Device type guess changed"),
        _ => L.T("Ping availability changed"),
    };
}
