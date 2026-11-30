using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>A device whose tables the user reads, and what was read last.</summary>
public sealed record ManagedSwitch
{
    public required string Address { get; init; }

    /// <summary>The SNMP profile used for it; secrets are not stored here.</summary>
    public string? ProfileId { get; init; }

    public bool PerVlanBridge { get; init; }

    /// <summary>The last successful reading. A failed one does not replace it.</summary>
    public SwitchSnapshot? Snapshot { get; init; }

    public DateTimeOffset? LastAttempt { get; init; }

    public string? LastProblem { get; init; }
}

public sealed class InfrastructureDocument
{
    public int SchemaVersion { get; set; } = 1;

    public List<ManagedSwitch> Switches { get; set; } = [];
}

/// <summary>The switches of the active site, in one file next to its device list.</summary>
public sealed class InfrastructureStore
{
    public const int MaxSwitches = 500;

    private readonly Func<string> _path;
    private readonly IAppLog _log;
    private readonly Lock _gate = new();
    private JsonStore<InfrastructureDocument> _store = null!;
    private List<ManagedSwitch> _switches = [];

    /// <param name="path">The file of the active site; asked again on <see cref="Reload"/>.</param>
    public InfrastructureStore(Func<string> path, IAppLog? log = null)
    {
        _path = path;
        _log = log ?? NullLog.Instance;
        Open();
    }

    public event EventHandler? Changed;

    public string? LoadWarning => _store.LoadWarning;

    public IReadOnlyList<ManagedSwitch> Switches
    {
        get
        {
            lock (_gate)
            {
                return [.. _switches.OrderBy(s => Ipv4Address.TryParse(s.Address, out var a) ? a.Value : uint.MaxValue)];
            }
        }
    }

    /// <summary>The tables available for port mapping and topology.</summary>
    public IReadOnlyList<SwitchSnapshot> Snapshots => [.. Switches.Where(s => s.Snapshot is not null).Select(s => s.Snapshot!)];

    public ManagedSwitch? Find(string address)
    {
        lock (_gate)
        {
            return _switches.FirstOrDefault(s => s.Address == address);
        }
    }

    /// <summary>Adds or replaces a switch and saves. Returns a message when saving failed.</summary>
    public string? Save(ManagedSwitch entry)
    {
        lock (_gate)
        {
            var index = _switches.FindIndex(s => s.Address == entry.Address);
            if (index >= 0)
            {
                _switches[index] = entry;
            }
            else if (_switches.Count >= MaxSwitches)
            {
                return L.T("There are too many switches in this profile.");
            }
            else
            {
                _switches.Add(entry);
            }
        }

        return Write();
    }

    public string? Remove(string address)
    {
        lock (_gate)
        {
            _switches.RemoveAll(s => s.Address == address);
        }

        return Write();
    }

    /// <summary>Reads the file again after another site became active.</summary>
    public void Reload()
    {
        Open();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Open()
    {
        lock (_gate)
        {
            _store = new JsonStore<InfrastructureDocument>(_path(), () => new InfrastructureDocument(), _log);
            _switches = Clean(_store.Load().Switches);
        }
    }

    /// <summary>Repairs what a hand-edited or imported file may contain.</summary>
    public static List<ManagedSwitch> Clean(IEnumerable<ManagedSwitch>? switches) =>
        [.. (switches ?? [])
            .Where(s => s is not null && Ipv4Address.TryParse(s.Address, out _))
            .DistinctBy(s => s.Address)
            .Take(MaxSwitches)
            .Select(s => s with { Snapshot = s.Snapshot?.Normalize() })];

    private string? Write()
    {
        string? error = null;
        lock (_gate)
        {
            try
            {
                _store.Save(new InfrastructureDocument { Switches = [.. _switches] });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Error("The switch data could not be saved", ex);
                error = L.F("Could not save: {0}", ex.Message);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return error;
    }
}
