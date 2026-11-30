using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record SwitchRow(string Address, uint AddressSort, string Name, string Profile, string Interfaces, string Addresses, string Neighbors, string Poe, string Read, string State);

public sealed record InterfaceRow(int Index, string Name, string Description, string Status, string Speed, string Vlan, string Lag, string Addresses, string Errors, string Mac);

public sealed record AddressRow(string Mac, string Port, string Vlan, string Device, string Vendor, string Kind);

public sealed record VlanRow(int Id, string Name, string Database);

public sealed record NeighborRow(string Protocol, string LocalPort, string Name, string RemotePort, string Address, string Capabilities, string Platform, string Note);

public sealed record HardwareRow(string Class, string Name, string Model, string Serial, string Software, string Description);

/// <summary>The switches of the site: which ones, how to read them, and what was read.</summary>
public sealed partial class SwitchesViewModel : PanelViewModel
{
    private const int ShownAddresses = 5_000;

    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private readonly IUserInterface _ui;
    private CancellationTokenSource? _stop;

    // The switch the page is about. A table that is rebuilt reports "nothing selected" for a moment.
    private string? _current;

    [ObservableProperty]
    private IReadOnlyList<SwitchRow> _rows = [];

    [ObservableProperty]
    private SwitchRow? _selectedRow;

    [ObservableProperty]
    private string _newAddress = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<string>> _profiles = [];

    [ObservableProperty]
    private Choice<string>? _profile;

    [ObservableProperty]
    private bool _perVlan;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReadAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private string _progress = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Field> _summary = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _sections = [];

    [ObservableProperty]
    private IReadOnlyList<InterfaceRow> _interfaces = [];

    [ObservableProperty]
    private IReadOnlyList<AddressRow> _addresses = [];

    [ObservableProperty]
    private IReadOnlyList<VlanRow> _vlans = [];

    [ObservableProperty]
    private IReadOnlyList<NeighborRow> _neighbors = [];

    [ObservableProperty]
    private IReadOnlyList<HardwareRow> _hardware = [];

    [ObservableProperty]
    private string _addressFilter = string.Empty;

    [ObservableProperty]
    private string _addressNote = string.Empty;

    /// <summary>What to check on the switch when tables do not arrive.</summary>
    [ObservableProperty]
    private string _guidance = string.Empty;

    public SwitchesViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _ui = ui;
        _network = network;
        Reload();
    }

    /// <summary>New tables were read or switches removed.</summary>
    public event EventHandler? DataChanged;

    public bool HasProfiles => _services.SnmpProfiles.All.Count > 0;

    private bool Idle => !IsRunning;

    private bool CanRead => !IsRunning && _current is not null;

    private ManagedSwitch? Current => _current is null ? null : _services.Infrastructure.Find(_current);

    public override void Relocalize()
    {
        base.Relocalize();
        Reload();
    }

    /// <summary>Reads the list again, after a site change or a change of profiles.</summary>
    public void Reload()
    {
        var chosen = Profile?.Value;
        Profiles = [.. _services.SnmpProfiles.All.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new Choice<string>(p.Id, $"{p.Name} ({SnmpText.Version(p.Version)})"))];
        Profile = Profiles.FirstOrDefault(p => p.Value == chosen) ?? Profiles.FirstOrDefault();
        OnPropertyChanged(nameof(HasProfiles));

        var selected = _current;
        Rows = _services.Infrastructure.Switches.Select(Row).ToList();
        _current = (Rows.FirstOrDefault(r => r.Address == selected) ?? Rows.FirstOrDefault())?.Address;
        Highlight();
        ShowDetails();
        NotifyCommands();
    }

    /// <summary>Selects a switch chosen elsewhere in the program.</summary>
    public void Select(string address)
    {
        if (Rows.FirstOrDefault(r => r.Address == address) is { } row)
        {
            SelectedRow = row;
            if (_current != address)
            {
                _current = address;
                ShowDetails();
            }
        }
    }

    /// <summary>Shows the current switch as selected again, for example after the table was created anew.</summary>
    public void Highlight() => SelectedRow = Rows.FirstOrDefault(r => r.Address == _current);

    private void NotifyCommands()
    {
        ReadCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        ApplyCommand.NotifyCanExecuteChanged();
    }

    private SwitchRow Row(ManagedSwitch entry)
    {
        var data = entry.Snapshot;
        string Count(CollectionSection section, int count) => data?.Section(section).HasData == true ? count.ToString(CultureInfo.InvariantCulture) : "-";
        var state = entry.LastProblem
            ?? (data is null ? L.T("Not read yet")
                : data.Sections.Any(s => s.State is SectionState.Failed or SectionState.Partial) ? L.T("Read partly") : L.T("Read completely"));
        return new SwitchRow(
            entry.Address,
            Ipv4Address.TryParse(entry.Address, out var address) ? address.Value : 0,
            data?.System.Name ?? string.Empty,
            _services.SnmpProfiles.Find(entry.ProfileId)?.Name ?? L.T("No profile"),
            Count(CollectionSection.Interfaces, data?.Interfaces.Count ?? 0),
            Count(CollectionSection.ForwardingTable, data?.ForwardingTable.Select(e => e.Mac).Distinct().Count() ?? 0),
            data is null ? "-" : data.Neighbors().Count().ToString(CultureInfo.InvariantCulture),
            Count(CollectionSection.Poe, data?.PoePorts.Count ?? 0),
            data is null ? "-" : ReportBuilder.Time(data.CollectedAt),
            state);
    }

    partial void OnSelectedRowChanged(SwitchRow? value)
    {
        if (value is null || _services.Infrastructure.Find(value.Address) is not { } entry)
        {
            return;
        }

        var changed = _current != value.Address;
        _current = value.Address;
        Profile = Profiles.FirstOrDefault(p => p.Value == entry.ProfileId) ?? Profile;
        PerVlan = entry.PerVlanBridge;
        if (changed)
        {
            ShowDetails();
            NotifyCommands();
        }
    }

    partial void OnAddressFilterChanged(string value) => ShowAddresses(Current?.Snapshot);

    [RelayCommand]
    private void Add()
    {
        Fail(null);
        if (!Ipv4Address.TryParse(NewAddress.Trim(), out var address) || !(address.IsAssignableUnicast || address.IsLoopback))
        {
            Fail(L.T("Enter a valid IPv4 host address."));
            return;
        }

        if (Profile is null)
        {
            Fail(L.T("Create an SNMP profile first: it holds the access details of the switch."));
            return;
        }

        var text = address.ToString();
        var entry = (_services.Infrastructure.Find(text) ?? new ManagedSwitch { Address = text }) with { ProfileId = Profile.Value, PerVlanBridge = PerVlan };
        if (_services.Infrastructure.Save(entry) is { } error)
        {
            Fail(error);
            return;
        }

        NewAddress = string.Empty;
        Reload();
        Select(text);
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Gives the selected switch the chosen profile and option.</summary>
    [RelayCommand(CanExecute = nameof(CanRead))]
    private void Apply()
    {
        if (Current is { } entry)
        {
            Fail(_services.Infrastructure.Save(entry with { ProfileId = Profile?.Value, PerVlanBridge = PerVlan }));
            Reload();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task ReadAsync()
    {
        if (Current is { } entry)
        {
            // What is chosen on the page is what the user expects to be used.
            await ReadSwitchesAsync([entry with { ProfileId = Profile?.Value ?? entry.ProfileId, PerVlanBridge = PerVlan }]);
        }
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private Task ReadAllAsync() => ReadSwitchesAsync(_services.Infrastructure.Switches);

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Cancel() => _stop?.Cancel();

    private async Task ReadSwitchesAsync(IReadOnlyList<ManagedSwitch> switches)
    {
        Fail(null);
        if (switches.Count == 0)
        {
            Fail(L.T("Add a switch first."));
            return;
        }

        IsRunning = true;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        var site = _services.Sites.Active.Id;
        var done = 0;
        var problems = new List<string>();
        try
        {
            // One after another: reading a switch is work for it too.
            foreach (var entry in switches)
            {
                stop.Token.ThrowIfCancellationRequested();
                var (updated, problem) = await ReadOneAsync(entry, stop.Token);
                if (site != _services.Sites.Active.Id)
                {
                    return;
                }

                if (_services.Infrastructure.Save(updated) is { } error)
                {
                    problems.Add(error);
                }

                if (problem is null)
                {
                    done++;
                    if (updated.Snapshot is { } read)
                    {
                        _services.KeepResult(Core.Sites.ResultMaps.Switch(read));
                    }
                }
                else
                {
                    problems.Add($"{entry.Address}: {problem}");
                }

                Reload();
            }
        }
        catch (OperationCanceledException)
        {
            problems.Add(L.T("Reading cancelled."));
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
        {
            // Windows in FIPS mode refuses the older algorithms.
            _services.Log.Error("The SNMP request could not be protected", ex);
            problems.Add(L.F("Windows refused the chosen algorithm: {0}", ex.Message));
        }
        finally
        {
            _stop = null;
            IsRunning = false;
            Progress = string.Empty;
        }

        if (done > 0)
        {
            var placed = PortAssignments.Apply(_services.Inventory, _services.Infrastructure.Snapshots);
            if (placed > 0 && _services.Inventory.Save() is { } error)
            {
                problems.Add(error);
            }

            Info(L.F("Switches read: {0}. Devices in the list with a known port: {1}.", done, placed));
            DataChanged?.Invoke(this, EventArgs.Empty);
        }

        if (problems.Count > 0)
        {
            Fail(string.Join(Environment.NewLine, new[] { done > 0 ? Message : null }.Concat(problems).Where(p => p is not null)));
        }
    }

    private async Task<(ManagedSwitch Entry, string? Problem)> ReadOneAsync(ManagedSwitch entry, CancellationToken cancellationToken)
    {
        ManagedSwitch Failed(string problem) => entry with { LastAttempt = DateTimeOffset.Now, LastProblem = problem };

        if (_services.SnmpProfiles.Find(entry.ProfileId) is not { } profile)
        {
            var text = L.T("No profile is assigned.");
            return (Failed(text), text);
        }

        if (_services.SnmpProfiles.Credential(profile) is not { } credential)
        {
            var text = L.F("The secrets of the profile '{0}' are not available; enter them on the profiles tab.", profile.Name);
            return (Failed(text), text);
        }

        var target = Ipv4Address.Parse(entry.Address);
        var (choice, refusal) = ViewModels.Interfaces.SourceFor(_services, _network, target);
        if (refusal is not null)
        {
            return (Failed(refusal), refusal);
        }

        var options = new SnmpRequestOptions
        {
            Target = target,
            Port = profile.Port,
            Source = choice.Source,
            Timeout = TimeSpan.FromMilliseconds(profile.TimeoutMilliseconds),
            Retries = profile.Retries,
        };
        var progress = new Progress<CollectionProgress>(p =>
        {
            if (IsRunning)
            {
                Progress = p.Vlan is { } vlan
                    ? L.F("{0}: VLAN {1}, {2} rows", entry.Address, vlan, p.Rows)
                    : L.F("{0}: {1}, {2} rows", entry.Address, SectionName(p.Section), p.Rows);
            }
        });
        Progress = L.F("{0}: connecting", entry.Address);

        // Deriving the keys of SNMPv3 takes a moment; it must not stop the interface.
        var result = await Task.Run(() => _services.Switches.CollectAsync(options, credential,
            new CollectionOptions { PerVlanBridge = entry.PerVlanBridge }, progress, cancellationToken), cancellationToken);
        if (result.Snapshot is not { } snapshot)
        {
            var text = SnmpText.Explain(result.Failure, credential.Version != SnmpVersion.V3, result.Detail);
            return (Failed(text), text);
        }

        // The switch itself is a device of the site.
        if (_services.Inventory.Find(target, null) is not null)
        {
            _services.Inventory.Enrich(target, null, record => record with
            {
                Snmp = new SnmpFacts
                {
                    Version = SnmpText.Version(credential.Version)[1..],
                    Port = profile.Port,
                    Description = snapshot.System.Description,
                    ObjectId = snapshot.System.ObjectId,
                    Name = snapshot.System.Name,
                    Location = snapshot.System.Location,
                    Contact = snapshot.System.Contact,
                    UpTimeSeconds = snapshot.System.UpTime is { } up ? (long)up.TotalSeconds : null,
                    Services = snapshot.System.Services,
                    Interfaces = snapshot.System.Interfaces,
                    Checked = DateTimeOffset.Now,
                },
            });
        }

        return (entry with { Snapshot = snapshot, LastAttempt = DateTimeOffset.Now, LastProblem = null }, null);
    }

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task RemoveAsync()
    {
        if (_current is not { } address || !await _ui.ConfirmAsync(L.T("Remove switch"), L.F("Remove {0} and the tables read from it from this profile?", address), L.T("Remove")))
        {
            return;
        }

        Fail(_services.Infrastructure.Remove(address));
        _current = null;
        Reload();
        DataChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string SectionName(CollectionSection section) => section switch
    {
        CollectionSection.Interfaces => L.T("Interfaces"),
        CollectionSection.Lag => L.T("Link aggregation"),
        CollectionSection.Bridge => L.T("Bridge ports"),
        CollectionSection.Vlans => "VLAN",
        CollectionSection.ForwardingTable => L.T("Forwarding table"),
        CollectionSection.Lldp => "LLDP",
        CollectionSection.Cdp => "CDP",
        CollectionSection.Entity => L.T("Hardware"),
        _ => "PoE",
    };

    private static string StateName(SectionResult section) => section.State switch
    {
        SectionState.Collected => L.F("Read, {0} rows", section.Rows),
        SectionState.Empty => L.T("No data: not supported, not permitted or empty"),
        SectionState.Partial => L.F("Partly, {0} rows: {1}", section.Rows, section.Detail),
        SectionState.Failed => L.F("Failed: {0}", section.Detail),
        _ => L.T("Not read"),
    };

    public static string Speed(long? bits) => bits switch
    {
        null or <= 0 => string.Empty,
        >= 1_000_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000_000.0:0.#} {L.T("Gbit/s")}"),
        >= 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000.0:0.#} {L.T("Mbit/s")}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bits / 1000.0:0.#} {L.T("kbit/s")}"),
    };

    public static string LinkState(SwitchInterface port) => port.AdminUp == false ? L.T("Disabled")
        : port.OperStatus switch
        {
            1 => L.T("Up"),
            2 => L.T("Down"),
            5 => L.T("Dormant"),
            6 => L.T("Not present"),
            7 => L.T("Lower layer down"),
            _ => L.T("Unknown"),
        };

    private void ShowDetails()
    {
        var entry = Current;
        var data = entry?.Snapshot;

        // The maker is taken from the switch's own address, or from the device list.
        var mac = data?.BridgeAddress ?? (entry is not null && Ipv4Address.TryParse(entry.Address, out var own) ? _services.Inventory.Find(own, null)?.Mac : null);
        var vendor = mac is { } m ? _services.VendorName(m) : null;
        Guidance = entry is null ? string.Empty
            : string.Join(Environment.NewLine, SwitchGuidance.For(data, vendor, entry.LastProblem is null).Select(h => "• " + h));
        if (data is null)
        {
            (Summary, Sections, Interfaces, Vlans, Neighbors, Hardware) = ([], [], [], [], [], []);
            ShowAddresses(null);
            return;
        }

        var none = L.T("Not reported");
        Summary =
        [
            new(L.T("IP address"), data.Address),
            new(L.T("System name"), data.System.Name ?? none),
            new(L.T("System description"), data.System.Description ?? none),
            new(L.T("Location"), data.System.Location ?? none),
            new(L.T("Running time"), data.System.UpTime is { } up ? ReportBuilder.Duration(up) : none),
            new(L.T("Bridge address"), data.BridgeAddress?.ToString() ?? none),
            new(L.T("Tables read"), ReportBuilder.Time(data.CollectedAt)),
        ];
        Sections = data.Sections.Select(s => new Field(SectionName(s.Section), StateName(s))).ToList();

        var learned = data.ForwardingTable.Where(e => e.Status is not (2 or FdbEntry.Self))
            .GroupBy(e => data.IfIndexOfBridgePort(e.BridgePort, e.Vlan) ?? -1)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Mac).Distinct().Count());
        var pvid = data.PortVlans.Select(p => (IfIndex: data.IfIndexOfBridgePort(p.BridgePort), p.Vlan)).Where(p => p.IfIndex is not null)
            .GroupBy(p => p.IfIndex!.Value).ToDictionary(g => g.Key, g => g.First().Vlan);
        Interfaces = data.Interfaces.Select(i => new InterfaceRow(
            i.Index,
            i.Label,
            i.Alias ?? i.Description ?? string.Empty,
            LinkState(i),
            i.OperStatus == 1 ? Speed(i.SpeedBitsPerSecond) : string.Empty,
            pvid.TryGetValue(i.Index, out var vlan) ? vlan.ToString(CultureInfo.InvariantCulture) : string.Empty,
            data.Interface(i.LagIndex)?.Label ?? string.Empty,
            learned.TryGetValue(i.Index, out var count) ? count.ToString(CultureInfo.InvariantCulture) : string.Empty,
            i.InErrors is null && i.OutErrors is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"{i.InErrors ?? 0} / {i.OutErrors ?? 0}"),
            i.Mac?.ToString() ?? string.Empty)).ToList();

        Vlans = data.Vlans.Select(v => new VlanRow(v.Id, v.Name ?? string.Empty, v.FdbId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)).ToList();
        Neighbors = data.Neighbors().Select(n => new NeighborRow(
            n.Protocol == DiscoveryProtocol.Lldp ? "LLDP" : "CDP",
            data.Interface(n.LocalIfIndex)?.Label ?? L.T("Unknown"),
            n.DisplayName,
            n.PortId ?? string.Empty,
            string.Join(", ", n.Addresses),
            string.Join(", ", n.Capabilities),
            n.Platform ?? string.Empty,
            n.LocalSource == LocalPortSource.Inferred ? L.T("Local port inferred from its number") : string.Empty)).ToList();
        Hardware = data.Entities.Select(e => new HardwareRow(
            e.Class switch { 3 => L.T("Chassis"), 6 => L.T("Power supply"), 7 => L.T("Fan"), 9 => L.T("Module"), 10 => L.T("Port"), 11 => L.T("Stack"), _ => L.T("Other") },
            e.Name ?? string.Empty, e.Model ?? string.Empty, e.Serial ?? string.Empty, e.SoftwareRevision ?? string.Empty, e.Description ?? string.Empty)).ToList();
        ShowAddresses(data);
    }

    private void ShowAddresses(SwitchSnapshot? data)
    {
        if (data is null)
        {
            Addresses = [];
            AddressNote = string.Empty;
            return;
        }

        var devices = _services.Inventory.Records.Where(r => r.Mac is not null).GroupBy(r => r.Mac!.Value).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.LastSeen).First());
        var filter = AddressFilter.Trim();
        var rows = new List<AddressRow>();
        var matching = 0;
        foreach (var entry in data.ForwardingTable.OrderBy(e => e.BridgePort).ThenBy(e => e.Mac.Value))
        {
            var port = data.Interface(data.IfIndexOfBridgePort(entry.BridgePort, entry.Vlan))?.Label ?? L.F("bridge port {0}", entry.BridgePort);
            var device = devices.GetValueOrDefault(entry.Mac);
            var row = new AddressRow(
                entry.Mac.ToString(),
                port,
                entry.Vlan?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                device is null ? string.Empty : device.Description.Length > 0 ? device.Description : device.HostName ?? device.IpAddress.ToString(),
                _services.VendorName(entry.Mac) is { } vendor ? L.T(vendor) : string.Empty,
                entry.Status switch { 3 => L.T("Learned"), 4 => L.T("The switch itself"), 5 => L.T("Configured"), 2 => L.T("Invalid"), _ => L.T("Other") });
            if (filter.Length > 0 && !new[] { row.Mac, row.Port, row.Vlan, row.Device, row.Vendor }.Any(v => v.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            matching++;
            if (rows.Count < ShownAddresses)
            {
                rows.Add(row);
            }
        }

        Addresses = rows;
        AddressNote = matching > rows.Count ? L.F("Showing {0} of {1} entries; use the search field.", rows.Count, matching) : L.F("Entries: {0}", matching);
    }
}
