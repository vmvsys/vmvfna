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
    private readonly JsonStore<DeviceDocument> _store;
    private readonly Func<bool> _rememberDiscovered;
    private readonly IAppLog _log;
    private readonly List<DeviceRecord> _records;

    // Which records were observed in which scan; needed to tell "device changed address" from "one MAC, many addresses".
    private readonly Dictionary<Guid, Guid> _seenInScan = [];

    public DeviceInventory(string path, Func<bool>? rememberDiscovered = null, IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _rememberDiscovered = rememberDiscovered ?? (() => true);
        _store = new JsonStore<DeviceDocument>(path, () => new DeviceDocument(), _log);
        _records = (_store.Load().Devices ?? []).Where(d => d is not null).DistinctBy(d => d.Id).ToList();
    }

    public event EventHandler? Changed;

    public string? LoadWarning => _store.LoadWarning;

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
        if (!host.IsPresent || host.IsLocal)
        {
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
        };
        Put(merged);
        _seenInScan[merged.Id] = scanId;
        return merged;
    }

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

            var text = string.Join(' ', r.IpAddress.ToString(), r.Mac?.ToString(), r.Mac?.ToString().Replace(':', '-'), r.Vendor, r.HostName, r.Interface, r.Description, r.Notes, r.Category.ToString());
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
