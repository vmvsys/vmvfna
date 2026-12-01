using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Inventory;

public enum DeviceCategory
{
    Unknown,
    Camera,
    Recorder,
    Switch,
    Router,
    AccessPoint,
    AccessControl,
    Intercom,
    Controller,
    Computer,
    Printer,
    Other,

    // New values go at the end: the numbers are only used in memory, the files store names.
    Server,
}

public sealed record DeviceRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public Ipv4Address IpAddress { get; init; }

    public MacAddress? Mac { get; init; }

    public string? Vendor { get; init; }

    public string? HostName { get; init; }

    public string Description { get; init; } = string.Empty;

    public DeviceCategory Category { get; init; }

    public bool IsFavorite { get; init; }

    public DateTimeOffset? LastSeen { get; init; }

    /// <summary>Name of the network interface the device was last detected through.</summary>
    public string? Interface { get; init; }

    public string Notes { get; init; } = string.Empty;

    /// <summary>TCP ports found open in the most recent port scan.</summary>
    public IReadOnlyList<int> OpenPorts { get; init; } = [];

    /// <summary>UDP ports that answered in the most recent port scan.</summary>
    public IReadOnlyList<int> OpenUdpPorts { get; init; } = [];

    /// <summary>The last time a scan looked at the device, whether or not it answered.</summary>
    public DateTimeOffset? LastScan { get; init; }

    public AvailabilityFacts? Availability { get; init; }

    public OnvifFacts? Onvif { get; init; }

    public RtspFacts? Rtsp { get; init; }

    public SnmpFacts? Snmp { get; init; }

    public SnmpAgentFacts? SnmpAgent { get; init; }

    public SwitchPortFacts? SwitchPort { get; init; }

    public UpnpFacts? Upnp { get; init; }

    public IReadOnlyList<HttpFacts> Http { get; init; } = [];

    /// <summary>Service banners seen on open ports, as "port: text".</summary>
    public IReadOnlyList<string> Banners { get; init; } = [];

    /// <summary>The automatic guess about the device type; <see cref="Category"/> is what the user chose.</summary>
    public FingerprintFacts? Fingerprint { get; init; }

    /// <summary>True when the user has put work into this record, so it must survive automatic clean-up.</summary>
    public bool HasUserData =>
        IsFavorite || Description.Length > 0 || Notes.Length > 0 || Category != DeviceCategory.Unknown;
}

public sealed class DeviceDocument
{
    public int SchemaVersion { get; set; } = 1;

    public List<DeviceRecord> Devices { get; set; } = [];
}

public sealed class DeviceInventory
{
    private const int MaxTextLength = 4000;

    private readonly Lock _gate = new();
    private JsonStore<DeviceDocument> _store;
    private readonly Func<bool> _rememberDiscovered;
    private readonly IAppLog _log;
    private readonly List<DeviceRecord> _records;

    // Which records were observed in which scan; needed to tell "device changed address" from "one MAC, many addresses".
    private readonly Dictionary<Guid, Guid> _seenInScan = [];

    public DeviceInventory(string path, Func<bool>? rememberDiscovered = null, IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _rememberDiscovered = rememberDiscovered ?? (() => true);
        (_store, _records) = Open(path);
    }

    public event EventHandler? Changed;

    /// <summary>
    /// Recalculates the type guess after facts changed. Set once by the application; the inventory itself knows
    /// nothing about the rules.
    /// </summary>
    public Func<DeviceRecord, FingerprintFacts?>? Classify { get; set; }

    public string FilePath
    {
        get
        {
            lock (_gate)
            {
                return _store.FilePath;
            }
        }
    }

    public string? LoadWarning => _store.LoadWarning;

    /// <summary>Saves the current list and continues with another file (switching the site).</summary>
    public string? SwitchTo(string path)
    {
        var error = Save();
        if (error is not null)
        {
            return error;
        }

        lock (_gate)
        {
            (_store, var records) = Open(path);
            _records.Clear();
            _records.AddRange(records);
            _seenInScan.Clear();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return LoadWarning;
    }

    /// <summary>Reads a list again without saving the one in memory: the data behind it has been replaced.</summary>
    public string? LoadFrom(string path)
    {
        lock (_gate)
        {
            (_store, var records) = Open(path);
            _records.Clear();
            _records.AddRange(records);
            _seenInScan.Clear();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return LoadWarning;
    }

    private (JsonStore<DeviceDocument> Store, List<DeviceRecord> Records) Open(string path)
    {
        var store = new JsonStore<DeviceDocument>(path, () => new DeviceDocument(), _log);
        return (store, (store.Load().Devices ?? []).Where(d => d is not null).DistinctBy(d => d.Id).ToList());
    }

    public IReadOnlyList<DeviceRecord> Records
    {
        get
        {
            lock (_gate)
            {
                return [.. _records];
            }
        }
    }

    public DeviceRecord? Find(Guid id)
    {
        lock (_gate)
        {
            return _records.FirstOrDefault(r => r.Id == id);
        }
    }

    /// <summary>The stored record describing this scan result, if there is one.</summary>
    public DeviceRecord? Find(Ipv4Address address, MacAddress? mac)
    {
        lock (_gate)
        {
            var sameAddress = _records.Where(r => r.IpAddress == address).ToList();
            if (mac is null)
            {
                return sameAddress.OrderByDescending(r => r.LastSeen).FirstOrDefault();
            }

            return sameAddress.FirstOrDefault(r => r.Mac == mac) ?? sameAddress.FirstOrDefault(r => r.Mac is null);
        }
    }

    /// <summary>Merges a detected host into the inventory without overwriting anything the user typed.</summary>
    public DeviceRecord? Observe(HostResult host, Guid scanId, string? interfaceName = null)
    {
        DeviceRecord? merged;
        lock (_gate)
        {
            merged = Merge(host, scanId, interfaceName);
        }

        if (merged is not null)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return merged;
    }

    /// <summary>Merges the results of a whole scan with a single change notification. Returns how many were recorded.</summary>
    public int ObserveAll(IEnumerable<HostResult> hosts, Guid scanId, string? interfaceName = null)
    {
        int recorded;
        lock (_gate)
        {
            recorded = hosts.Count(host => Merge(host, scanId, interfaceName) is not null);
        }

        if (recorded > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return recorded;
    }

    private DeviceRecord? Merge(HostResult host, Guid scanId, string? interfaceName)
    {
        if (host.IsLocal)
        {
            return null;
        }

        if (!host.IsPresent)
        {
            // A known device that did not answer: remember that, but never create a record for silence.
            var silent = host.State == HostState.NoResponse ? Find(host.Address, null) : null;
            if (silent is not null)
            {
                var now = DateTimeOffset.Now;
                Put(silent with { LastScan = now, Availability = new AvailabilityFacts(HostState.NoResponse, null, now) });
            }

            return null;
        }

        var existing = Find(host.Address, host.Mac);
        if (existing is null && host.Mac is { } mac)
        {
            // The same station at a new address: follow it, unless that MAC was already seen elsewhere in this
            // scan (a router answering for several addresses, or a device with several addresses).
            var sameMac = _records.Where(r => r.Mac == mac).ToList();
            if (sameMac.Count == 1 && _seenInScan.GetValueOrDefault(sameMac[0].Id) != scanId)
            {
                existing = sameMac[0];
            }
        }

        var source = existing ?? new DeviceRecord();
        var merged = source with
        {
            IpAddress = host.Address,
            Mac = host.Mac ?? source.Mac,
            Vendor = host.Vendor ?? source.Vendor,
            HostName = host.HostName ?? source.HostName,
            LastSeen = host.LastSeen ?? source.LastSeen,
            Interface = interfaceName ?? source.Interface,
            OpenPorts = host.PortsScanned ? host.OpenPorts.Select(p => p.Port).ToList() : source.OpenPorts,
            SnmpAgent = host.Snmp is { } engine ? new SnmpAgentFacts { EngineId = engine.Id, Checked = DateTimeOffset.Now } : source.SnmpAgent,
            OpenUdpPorts = host.PortsScanned ? host.OpenUdpPorts.Select(p => p.Port).ToList() : source.OpenUdpPorts,
            Banners = host.PortsScanned
                ? [.. host.OpenPorts.Where(p => p.Banner is not null).Select(p => $"{p.Port}: {p.Banner}"),
                   .. host.OpenUdpPorts.Where(p => p.Banner is not null).Select(p => $"{p.Port}/udp: {p.Banner}")]
                : source.Banners,
            LastScan = DateTimeOffset.Now,
            Availability = new AvailabilityFacts(host.State, host.PingMs, DateTimeOffset.Now),
        };
        merged = Classified(merged);
        Put(merged);
        _seenInScan[merged.Id] = scanId;
        return merged;
    }

    /// <summary>
    /// Adds facts found by a diagnostic tool to the device at an address, creating the record if needed. The change
    /// must only touch automatic fields; whatever the user typed is carried over unchanged.
    /// </summary>
    public DeviceRecord Enrich(Ipv4Address address, MacAddress? mac, Func<DeviceRecord, DeviceRecord> addFacts)
    {
        DeviceRecord result;
        lock (_gate)
        {
            var existing = Find(address, mac) ?? new DeviceRecord { IpAddress = address, Mac = mac };
            var changed = addFacts(existing);
            result = Classified(changed with
            {
                Id = existing.Id,
                Description = existing.Description,
                Category = existing.Category,
                Notes = existing.Notes,
                IsFavorite = existing.IsFavorite,
                Mac = changed.Mac ?? existing.Mac,
            });
            Put(result);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>
    /// Adds facts to existing records, with one change notification. No record is created, and what the user typed
    /// stays. Returns how many records changed.
    /// </summary>
    /// <param name="addFacts">The record with new facts, or null to leave it alone.</param>
    public int EnrichExisting(Func<DeviceRecord, DeviceRecord?> addFacts)
    {
        var count = 0;
        lock (_gate)
        {
            foreach (var existing in _records.ToList())
            {
                if (addFacts(existing) is not { } changed)
                {
                    continue;
                }

                Put(Classified(changed with
                {
                    Id = existing.Id,
                    Description = existing.Description,
                    Category = existing.Category,
                    Notes = existing.Notes,
                    IsFavorite = existing.IsFavorite,
                }));
                count++;
            }
        }

        if (count > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return count;
    }

    /// <summary>The record of an ONVIF device, matched by its endpoint reference first (it may have a new address).</summary>
    public DeviceRecord? FindByEndpoint(string endpointReference)
    {
        if (endpointReference.Length == 0)
        {
            return null;
        }

        lock (_gate)
        {
            return _records.FirstOrDefault(r => string.Equals(r.Onvif?.EndpointReference, endpointReference, StringComparison.OrdinalIgnoreCase));
        }
    }

    private DeviceRecord Classified(DeviceRecord record) =>
        Classify is { } classify && classify(record) is { } facts ? record with { Fingerprint = facts } : record;

    /// <summary>Adds or replaces a record after a user edit and saves. Returns an error message on failure.</summary>
    public string? Update(DeviceRecord record)
    {
        lock (_gate)
        {
            Put(record with
            {
                Description = Limit(record.Description),
                Notes = Limit(record.Notes),
            });
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Save();
    }

    public string? Remove(Guid id)
    {
        lock (_gate)
        {
            _records.RemoveAll(r => r.Id == id);
            _seenInScan.Remove(id);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Save();
    }

    /// <summary>Forgets everything except favorites.</summary>
    public string? ClearNonFavorites()
    {
        lock (_gate)
        {
            _records.RemoveAll(r => !r.IsFavorite);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Save();
    }

    public string? Save()
    {
        lock (_gate)
        {
            try
            {
                var remember = _rememberDiscovered();
                _store.Save(new DeviceDocument { Devices = [.. _records.Where(r => remember || r.HasUserData)] });
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Error("The device list could not be saved", ex);
                return L.F("The device list could not be saved: {0}", ex.Message);
            }
        }
    }

    public static IEnumerable<DeviceRecord> Filter(IEnumerable<DeviceRecord> records, string? search, DeviceCategory? category = null, bool favoritesOnly = false)
    {
        var terms = (search ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return records.Where(r =>
        {
            if ((favoritesOnly && !r.IsFavorite) || (category is { } c && r.Category != c))
            {
                return false;
            }

            var text = string.Join(' ', r.IpAddress.ToString(), r.Mac?.ToString(), r.Mac?.ToString().Replace(':', '-'), r.Vendor, r.HostName, r.Interface, r.Description, r.Notes, r.Category.ToString(),
                r.Onvif?.Name, r.Onvif?.Manufacturer, r.Onvif?.Model, r.Onvif?.Hardware, r.Fingerprint?.TypeId, string.Join(' ', r.Http.Select(h => h.Title)),
                r.Snmp?.Name, r.Snmp?.Description, r.Snmp?.Location, r.Upnp?.FriendlyName, r.Upnp?.Manufacturer, r.Upnp?.ModelName);
            return terms.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
        });
    }

    private void Put(DeviceRecord record)
    {
        var index = _records.FindIndex(r => r.Id == record.Id);
        if (index < 0)
        {
            _records.Add(record);
        }
        else
        {
            _records[index] = record;
        }
    }

    private static string Limit(string? text) =>
        text is null ? string.Empty : text.Length <= MaxTextLength ? text : text[..MaxTextLength];
}
