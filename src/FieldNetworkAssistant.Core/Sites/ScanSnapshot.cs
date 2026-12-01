using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Topology;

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

    /// <summary>UDP ports that answered; absent in scans saved by earlier versions.</summary>
    public List<int>? OpenUdpPorts { get; init; }

    /// <summary>The guess about the device type at the time of the scan.</summary>
    public string? TypeId { get; init; }

    public double Confidence { get; init; }

    public bool IsLocal { get; init; }

    // The facts below come from other tools. An absent value means "not collected", never "none".

    /// <summary>The switch port the device was found on, when the switch tables supported one answer.</summary>
    public string? SwitchName { get; init; }

    public string? SwitchAddress { get; init; }

    public string? SwitchPort { get; init; }

    public PortConfidence? PortConfidence { get; init; }

    public List<int>? Vlans { get; init; }

    /// <summary>The state of power delivery on that port.</summary>
    public PoePortState? PoeState { get; init; }

    public int? PoeClass { get; init; }

    /// <summary>Measured consumption, when the switch reports it.</summary>
    public double? PoeWatts { get; init; }

    public string? Model { get; init; }

    public string? Firmware { get; init; }

    public string? Serial { get; init; }

    public string? SnmpName { get; init; }
}

/// <summary>A link between two pieces of infrastructure at the time of a scan.</summary>
public sealed record SnapshotLink(string From, string? FromPort, string To, string? ToPort, LinkClass Class)
{
    public override string ToString() => $"{From}{(FromPort is null ? string.Empty : " " + FromPort)} - {To}{(ToPort is null ? string.Empty : " " + ToPort)}";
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

    /// <summary>The UDP ports that were asked on detected devices.</summary>
    public List<int>? ScannedUdpPorts { get; init; }

    public int Addresses { get; init; }

    /// <summary>Detected devices only; silence is not recorded.</summary>
    public List<SnapshotHost> Hosts { get; init; } = [];

    /// <summary>When the switch tables behind the port facts were read (the oldest of them).</summary>
    public DateTimeOffset? SwitchDataTaken { get; init; }

    /// <summary>Links between switches and their neighbours; absent when no switch tables had been read.</summary>
    public List<SnapshotLink>? Links { get; init; }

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
            ScannedUdpPorts = request.UdpPorts.Count == 0 ? null : [.. request.UdpPorts],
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
                        OpenUdpPorts = request.UdpPorts.Count == 0 ? null : r.OpenUdpPorts.Select(p => p.Port).Where(request.UdpPorts.Contains).ToList(),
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
    VendorChanged,
    SwitchPortChanged,
    VlanChanged,
    PoeChanged,
    ModelChanged,
    FirmwareChanged,
    SerialChanged,
    SnmpNameChanged,
}

/// <summary>A property that can be compared between two scans.</summary>
public enum ComparedField
{
    MacAddress,
    HostName,
    Vendor,
    Ports,
    DeviceType,
    SwitchPort,
    Vlan,
    Poe,
    Model,
    Firmware,
    SerialNumber,
    SnmpName,
    Links,
}

public enum DeviceStatus
{
    Added,
    Removed,
    Modified,
    Unchanged,

    /// <summary>The other scan did not look at this address, so nothing can be said.</summary>
    NotCollected,
}

/// <param name="NotCollected">Properties one scan has and the other does not: they were not compared.</param>
public sealed record DeviceResult(DeviceStatus Status, Ipv4Address Address, MacAddress? Mac, string Name,
    IReadOnlyList<DeviceChange> Changes, IReadOnlyList<ComparedField> NotCollected);

public sealed record LinkDifference(bool Added, SnapshotLink Link);

public sealed record DeviceChange(ChangeKind Kind, Ipv4Address Address, MacAddress? Mac, string Before, string After);

public sealed record ScanComparison(ScanSnapshot Older, ScanSnapshot Newer, IReadOnlyList<DeviceChange> Changes, IReadOnlyList<string> Notes, int Unchanged)
{
    /// <summary>One entry per device of either scan.</summary>
    public IReadOnlyList<DeviceResult> Devices { get; init; } = [];

    public IReadOnlyList<LinkDifference> Links { get; init; } = [];

    /// <summary>Properties that neither scan, or only one of them, collected at all.</summary>
    public IReadOnlyList<ComparedField> NotCompared { get; init; } = [];

    public int Count(DeviceStatus status) => Devices.Count(d => d.Status == status);
}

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
            return new(older, newer, changes, notes, 0)
            {
                Devices = [.. older.Hosts.Concat(newer.Hosts).Where(h => !h.IsLocal).Select(h => Result(DeviceStatus.NotCollected, h))],
            };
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

        var commonUdp = (older.ScannedUdpPorts ?? []).Intersect(newer.ScannedUdpPorts ?? []).ToHashSet();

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

        var devices = new List<DeviceResult>();
        devices.AddRange(changes.Where(c => c.Kind == ChangeKind.Disappeared).Select(c => Result(DeviceStatus.Removed, before.First(h => h.Address == c.Address), [c])));
        devices.AddRange(unmatched.Values.Select(h => Result(DeviceStatus.Added, h, [.. changes.Where(c => c.Kind == ChangeKind.Appeared && c.Address == h.Address)])));
        devices.AddRange(older.Hosts.Where(h => !h.IsLocal && !newer.Subnet.Contains(h.Address))
            .Concat(newer.Hosts.Where(h => !h.IsLocal && !older.Subnet.Contains(h.Address)))
            .Select(h => Result(DeviceStatus.NotCollected, h)));

        var unchanged = 0;
        foreach (var (old, now) in matched)
        {
            var count = changes.Count;
            var missing = new List<ComparedField>();

            // Compared only when both scans have a value.
            void Fact(ComparedField field, ChangeKind kind, string? was, string? isNow)
            {
                if (was is null || isNow is null)
                {
                    if (was is not null || isNow is not null)
                    {
                        missing.Add(field);
                    }
                }
                else if (!was.Equals(isNow, StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add(new(kind, now.Address, now.Mac, was, isNow));
                }
            }

            if ((old.Mac is null) != (now.Mac is null))
            {
                missing.Add(ComparedField.MacAddress);
            }

            Fact(ComparedField.Vendor, ChangeKind.VendorChanged, old.Vendor, now.Vendor);
            Fact(ComparedField.SwitchPort, ChangeKind.SwitchPortChanged, Port(old), Port(now));
            Fact(ComparedField.Vlan, ChangeKind.VlanChanged, Vlans(old), Vlans(now));
            Fact(ComparedField.Model, ChangeKind.ModelChanged, old.Model, now.Model);
            Fact(ComparedField.Firmware, ChangeKind.FirmwareChanged, old.Firmware, now.Firmware);
            Fact(ComparedField.SerialNumber, ChangeKind.SerialChanged, old.Serial, now.Serial);
            Fact(ComparedField.SnmpName, ChangeKind.SnmpNameChanged, old.SnmpName, now.SnmpName);
            if (old.PoeState is { } powerWas && now.PoeState is { } powerNow)
            {
                // A measured value wanders; only a clear step counts.
                if (powerWas != powerNow || (old.PoeClass is not null && now.PoeClass is not null && old.PoeClass != now.PoeClass)
                    || Math.Abs((old.PoeWatts ?? 0) - (now.PoeWatts ?? 0)) >= 2 && old.PoeWatts is not null && now.PoeWatts is not null)
                {
                    changes.Add(new(ChangeKind.PoeChanged, now.Address, now.Mac, Power(old), Power(now)));
                }
            }
            else if (old.PoeState is not null || now.PoeState is not null)
            {
                missing.Add(ComparedField.Poe);
            }

            if ((old.HostName is null) != (now.HostName is null))
            {
                missing.Add(ComparedField.HostName);
            }

            if (old.HostName is not null && now.HostName is not null && !old.HostName.Equals(now.HostName, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new(ChangeKind.HostNameChanged, now.Address, now.Mac, old.HostName, now.HostName));
            }

            List<string> Compared(SnapshotHost host) =>
            [
                .. host.OpenPorts.Where(commonPorts.Contains).Order().Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                .. (host.OpenUdpPorts ?? []).Where(commonUdp.Contains).Order().Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/udp"),
            ];
            var portsBefore = Compared(old);
            var portsAfter = Compared(now);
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

            if (old.TypeId is null != now.TypeId is null)
            {
                missing.Add(ComparedField.DeviceType);
            }

            var same = changes.Count == count && old.Address == now.Address && (old.Mac == now.Mac || old.Mac is null || now.Mac is null);
            if (same)
            {
                unchanged++;
            }

            // Everything recorded about this device, including a change of its address or MAC address found above.
            var own = changes.Where(c => c.Address == now.Address && c.Kind is not (ChangeKind.Appeared or ChangeKind.Disappeared)).ToList();
            devices.Add(Result(same ? DeviceStatus.Unchanged : DeviceStatus.Modified, now, own, missing));
        }

        var links = new List<LinkDifference>();
        if (older.Links is { } linksBefore && newer.Links is { } linksAfter)
        {
            static (string, string?, string, string?) Key(SnapshotLink l) =>
                string.CompareOrdinal(l.From, l.To) <= 0 ? (l.From, l.FromPort, l.To, l.ToPort) : (l.To, l.ToPort, l.From, l.FromPort);
            var had = linksBefore.Select(Key).ToHashSet();
            var has = linksAfter.Select(Key).ToHashSet();
            links.AddRange(linksBefore.Where(l => !has.Contains(Key(l))).Select(l => new LinkDifference(false, l)));
            links.AddRange(linksAfter.Where(l => !had.Contains(Key(l))).Select(l => new LinkDifference(true, l)));
        }

        var notCompared = new List<ComparedField>();
        void Group(ComparedField field, Func<SnapshotHost, bool> has)
        {
            if (!before.Any(has) || !after.Any(has))
            {
                notCompared.Add(field);
            }
        }

        Group(ComparedField.SwitchPort, h => h.SwitchPort is not null);
        Group(ComparedField.Vlan, h => h.Vlans is not null);
        Group(ComparedField.Poe, h => h.PoeState is not null);
        Group(ComparedField.Model, h => h.Model is not null);
        Group(ComparedField.Firmware, h => h.Firmware is not null);
        Group(ComparedField.SerialNumber, h => h.Serial is not null);
        Group(ComparedField.SnmpName, h => h.SnmpName is not null);
        if (commonPorts.Count == 0)
        {
            notCompared.Add(ComparedField.Ports);
        }

        if (older.Links is null || newer.Links is null)
        {
            notCompared.Add(ComparedField.Links);
        }
        else if (older.SwitchDataTaken == newer.SwitchDataTaken && older.SwitchDataTaken is not null)
        {
            notes.Add(L.T("Both scans use the same reading of the switch tables: changes of ports and links cannot show. Read the switches again before a scan."));
        }

        return new(older, newer, changes.OrderBy(c => c.Address).ThenBy(c => c.Kind).ToList(), notes, unchanged)
        {
            Devices = [.. devices.OrderBy(d => d.Address)],
            Links = links,
            NotCompared = notCompared,
        };
    }

    private static DeviceResult Result(DeviceStatus status, SnapshotHost host, IReadOnlyList<DeviceChange>? changes = null, IReadOnlyList<ComparedField>? missing = null) =>
        new(status, host.Address, host.Mac, host.HostName ?? host.SnmpName ?? host.Model ?? string.Empty, changes ?? [], missing ?? []);

    private static string? Port(SnapshotHost host) => host.SwitchPort is null ? null : $"{host.SwitchName ?? host.SwitchAddress} | {host.SwitchPort}";

    private static string? Vlans(SnapshotHost host) => host.Vlans is { Count: > 0 } list ? string.Join(", ", list.Order()) : null;

    private static string Power(SnapshotHost host) => string.Join(", ", new[]
    {
        host.PoeState is { } state ? PoeDiagnostics.StateName(state) : null,
        host.PoeClass is { } powerClass ? L.F("class {0}", powerClass) : null,
        host.PoeWatts is { } watts ? new PowerValue(watts).ToString() : null,
    }.Where(v => v is not null));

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
        ChangeKind.VendorChanged => L.T("Vendor changed"),
        ChangeKind.SwitchPortChanged => L.T("Switch port changed"),
        ChangeKind.VlanChanged => L.T("VLAN changed"),
        ChangeKind.PoeChanged => L.T("PoE changed"),
        ChangeKind.ModelChanged => L.T("Model changed"),
        ChangeKind.FirmwareChanged => L.T("Firmware changed"),
        ChangeKind.SerialChanged => L.T("Serial number changed"),
        ChangeKind.SnmpNameChanged => L.T("SNMP system name changed"),
        _ => L.T("Ping availability changed"),
    };

    public static string Describe(DeviceStatus status) => status switch
    {
        DeviceStatus.Added => L.T("Added"),
        DeviceStatus.Removed => L.T("Removed"),
        DeviceStatus.Modified => L.T("Modified"),
        DeviceStatus.Unchanged => L.T("Unchanged"),
        _ => L.T("Not collected"),
    };

    public static string Describe(ComparedField field) => field switch
    {
        ComparedField.MacAddress => L.T("MAC address"),
        ComparedField.HostName => L.T("Host name"),
        ComparedField.Vendor => L.T("Vendor"),
        ComparedField.Ports => L.T("Open ports"),
        ComparedField.DeviceType => L.T("Device type"),
        ComparedField.SwitchPort => L.T("Switch port"),
        ComparedField.Vlan => "VLAN",
        ComparedField.Poe => "PoE",
        ComparedField.Model => L.T("Model"),
        ComparedField.Firmware => L.T("Firmware"),
        ComparedField.SerialNumber => L.T("Serial number"),
        ComparedField.SnmpName => L.T("SNMP system name"),
        _ => L.T("Links between devices"),
    };
}
