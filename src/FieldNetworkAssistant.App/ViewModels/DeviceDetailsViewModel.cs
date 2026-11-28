using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.App.Localization;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record RescanOutcome(HostResult? Host, string? Error);

/// <summary>Operations on one device, shared by the scanner and the device list.</summary>
public sealed class DeviceActions(AppServices services, IUserInterface ui, MainViewModel main)
{
    private const int PingCount = 4;

    public AppServices Services => services;

    public string? OpenWeb(Ipv4Address address, bool secure)
    {
        var warning = RouteWarning(address);
        return ui.Open($"{(secure ? "https" : "http")}://{address}/") ?? warning;
    }

    /// <summary>A browser cannot be tied to an interface; say so when Windows would send it elsewhere.</summary>
    private string? RouteWarning(Ipv4Address address)
    {
        var snapshot = services.Platform.Environment.Capture();
        var selected = snapshot.FindAdapter(SelectedAdapterId);
        var routed = services.Platform.Environment.FindRouteInterface(address);
        if (selected is null || routed is null || routed == selected.Index)
        {
            return null;
        }

        var other = snapshot.Adapters.FirstOrDefault(a => a.Index == routed)?.Name ?? L.F("interface {0}", routed);
        return L.F("Opened in the browser. Note: Windows routes {0} through '{1}', not the selected '{2}', and the browser follows Windows routing.", address, other, selected.Name);
    }

    private string? SelectedAdapterId => main.Network.SelectedAdapter?.Id ?? services.Settings.Current.SelectedAdapterId;

    public Task CopyAsync(string text) => ui.SetClipboardAsync(text);

    public void Monitor(Ipv4Address address, string name) => main.AddToMonitor(address, name);

    public async Task<string> PingAsync(Ipv4Address address, CancellationToken cancellationToken = default)
    {
        try
        {
            var choice = SourceChoice.For(services.Platform.Environment.Capture(), SelectedAdapterId, address);
            if (choice.Problem != SourceProblem.None)
            {
                return L.F("Ping was not sent: {0}", choice.Message);
            }

            var source = choice.Source;
            var times = new List<long>();
            string? failure = null;
            for (var i = 0; i < PingCount; i++)
            {
                var reply = await services.Platform.Ping.PingAsync(address, source, services.Settings.Current.Scanner.IcmpTimeoutMs, cancellationToken);
                if (reply.Success)
                {
                    times.Add(reply.RoundTripMs);
                }
                else
                {
                    failure = reply.Error;
                }
            }

            return times.Count == 0
                ? L.F("Ping via '{0}': {1} sent, none answered ({2}). The device may ignore ICMP.", choice.InterfaceName, PingCount, L.T(failure ?? L.T("no reply")))
                : L.F("Ping via '{0}': {1} sent, {2} received, min/avg/max {3}/{4:0}/{5} ms", choice.InterfaceName, PingCount, times.Count, times.Min(), times.Average(), times.Max());
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            services.Log.Error("Ping failed", ex, ("address", address));
            return L.F("Ping failed: {0}", ex.Message);
        }
    }

    /// <summary>Detailed scan of a single address with the currently selected port profile.</summary>
    public async Task<RescanOutcome> RescanAsync(Ipv4Address address, CancellationToken cancellationToken = default)
    {
        try
        {
            if (LocalSource(address) is not { } local)
            {
                return new(null, L.F("The selected adapter has no address in the network of {0}. Add that subnet first.", address));
            }

            var settings = services.Settings.Current;
            var subnet = new Ipv4Subnet(address, Math.Clamp(Math.Max(local.PrefixLength, 24), 24, 30));
            if (!SubnetScanner.TryCreateRequest(local.Snapshot, local.AdapterId, subnet, out var request, out var error))
            {
                return new(null, error);
            }

            var profile = settings.PortProfiles.FirstOrDefault(p => p.Id == settings.Scanner.PortProfileId);
            PortSpec.TryParse(profile?.Ports, out var ports, out _);
            HostResult? result = null;
            await services.Scanner.ScanAsync(
                request! with
                {
                    Targets = [address],
                    Mode = ScanMode.Detailed,
                    Ports = ports,
                    IcmpTimeoutMs = settings.Scanner.IcmpTimeoutMs,
                    TcpTimeoutMs = settings.Scanner.TcpTimeoutMs,
                    TcpConcurrency = settings.Scanner.TcpConcurrency,
                },
                r => result = r,
                cancellationToken: cancellationToken);
            if (result is null)
            {
                return new(null, L.F("{0} is not a host address.", address));
            }

            services.Inventory.Observe(result, Guid.NewGuid(), local.Snapshot.FindAdapter(local.AdapterId)?.Name);
            return new(result, services.Inventory.Save());
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            services.Log.Error("Rescan failed", ex, ("address", address));
            return new(null, L.F("Rescan failed: {0}", ex.Message));
        }
    }

    private (NetworkSnapshot Snapshot, string AdapterId, Ipv4Address Source, int PrefixLength)? LocalSource(Ipv4Address target)
    {
        var snapshot = services.Platform.Environment.Capture();
        var adapter = snapshot.FindAdapter(SelectedAdapterId);
        var address = adapter?.Addresses
            .Where(a => a.State is DadState.Preferred or DadState.Deprecated && a.Subnet.Contains(target))
            .OrderByDescending(a => a.PrefixLength)
            .FirstOrDefault();
        return address is null ? null : (snapshot, adapter!.Id, address.Address, address.PrefixLength);
    }
}

public sealed record PortLine(int Port, string Status, string Detail, bool IsOpen);

public sealed partial class DeviceDetailsViewModel : ObservableObject
{
    private readonly DeviceActions _actions;
    private Guid? _recordId;
    private DeviceRecord? _record;
    private HostResult? _host;

    [ObservableProperty]
    private string _macText = "-";

    [ObservableProperty]
    private string _vendorText = "-";

    [ObservableProperty]
    private string _hostNameText = "-";

    [ObservableProperty]
    private string _stateText = L.T("Not scanned");

    [ObservableProperty]
    private string _pingText = "-";

    [ObservableProperty]
    private string _arpText = "-";

    [ObservableProperty]
    private string _lastSeenText = "-";

    [ObservableProperty]
    private string _interfaceText = "-";

    [ObservableProperty]
    private string _portsNote = L.T("Ports have not been scanned.");

    [ObservableProperty]
    private IReadOnlyList<PortLine> _ports = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoriteText))]
    private bool _isFavorite;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCategory))]
    private DeviceCategory _category;

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private string? _actionResult;

    [ObservableProperty]
    private bool _isWorking;

    public DeviceDetailsViewModel(DeviceActions actions, Ipv4Address address, HostResult? host, DeviceRecord? record)
    {
        _actions = actions;
        Address = address;
        if (record is not null)
        {
            Load(record);
        }

        if (host is not null)
        {
            Show(host);
        }
    }

    public Ipv4Address Address { get; }

    public Guid? RecordId => _recordId;

    public string IpText => Address.ToString();

    public string FavoriteText => IsFavorite ? "★ " + L.T("Favorite") : "☆ " + L.T("Add to favorites");

    public IReadOnlyList<Choice<DeviceCategory>> Categories { get; private set; } = CategoryChoices();

    public Choice<DeviceCategory>? SelectedCategory
    {
        get => Categories.FirstOrDefault(c => c.Value == Category);
        set
        {
            if (value is not null)
            {
                Category = value.Value;
            }
        }
    }

    /// <summary>Rewrites the texts in the current language, keeping anything the user is editing.</summary>
    public void Relocalize()
    {
        var (description, category, notes, favorite) = (Description, Category, Notes, IsFavorite);
        Categories = CategoryChoices();
        OnPropertyChanged(nameof(Categories));
        StateText = L.T("Not scanned");
        PingText = ArpText = "-";
        PortsNote = L.T("Ports have not been scanned.");
        Ports = [];
        if (_record is not null)
        {
            Load(_record);
        }

        if (_host is not null)
        {
            Show(_host);
        }

        (Description, Category, Notes, IsFavorite) = (description, category, notes, favorite);
        ActionResult = null;
        OnPropertyChanged(nameof(SelectedCategory));
        OnPropertyChanged(nameof(FavoriteText));
    }

    private static List<Choice<DeviceCategory>> CategoryChoices() =>
        Enum.GetValues<DeviceCategory>().Select(c => new Choice<DeviceCategory>(c, Translate.Category(c))).ToList();

    /// <summary>Shows live scan data without touching the fields the user is editing.</summary>
    public void Show(HostResult host)
    {
        _host = host;
        if (host.Mac is { } mac)
        {
            MacText = mac.ToString();
        }

        VendorText = host.Vendor is { } vendor ? L.T(vendor) : VendorText;
        HostNameText = host.HostName ?? HostNameText;
        StateText = host.State switch
        {
            HostState.Responded when host.IsLocal => L.T("This computer"),
            HostState.Responded => L.T("Responded to ping"),
            HostState.ArpOnly => L.T("No ping reply, but ARP shows a device"),
            HostState.NoResponse => L.T("Nothing detected (this does not prove the address is unused)"),
            HostState.Scanning => L.T("Scanning..."),
            _ => L.T("Not scanned yet"),
        };
        PingText = host.PingMs is { } ms ? L.F("Reply in {0} ms", ms)
            : host.IsLocal ? "-"
            : L.T(host.PingDetail ?? L.T("No reply"));
        ArpText = host.Arp switch
        {
            ArpEvidence.Fresh => L.T("Fresh reply during this scan"),
            ArpEvidence.Cached => L.F("Neighbor cache entry only ({0}); may be outdated", L.T(host.NeighborState?.ToString() ?? "unknown")),
            _ => host.IsLocal ? "-" : L.T("No ARP answer"),
        };
        if (host.LastSeen is { } seen)
        {
            LastSeenText = seen.ToString("yyyy-MM-dd HH:mm:ss");
        }

        if (host.PortsScanned)
        {
            Ports = host.Ports
                .OrderByDescending(p => p.Status == PortStatus.Open)
                .ThenBy(p => p.Port)
                .Select(p => new PortLine(
                    p.Port,
                    p.Status switch
                    {
                        PortStatus.Open => L.T("Open"),
                        PortStatus.Closed => L.T("Closed"),
                        PortStatus.TimedOut => L.T("No answer"),
                        PortStatus.Unreachable => L.T("Unreachable"),
                        _ => L.T("Error"),
                    },
                    p.Status == PortStatus.Open
                        ? L.F("{0} ms", p.ElapsedMs) + (p.Banner is not null ? $"  {p.Banner}" : p.Service is not null ? "  " + L.F("usually {0}", L.T(p.Service)) : string.Empty)
                        : p.Status == PortStatus.Error ? L.T(p.Error ?? string.Empty) : L.T(p.Service ?? string.Empty),
                    p.Status == PortStatus.Open))
                .ToList();
            PortsNote = host.Ports.Any(p => p.Status == PortStatus.Open) ? string.Empty : L.T("No open TCP ports among those scanned.");
        }
    }

    [RelayCommand]
    private void Save()
    {
        var existing = _recordId is { } id ? _actions.Services.Inventory.Find(id) : null;
        MacAddress? mac = MacAddress.TryParse(MacText, out var parsed) ? parsed : null;
        existing ??= _actions.Services.Inventory.Find(Address, mac);
        var record = (existing ?? new DeviceRecord
        {
            IpAddress = Address,
            Mac = mac,
            Vendor = VendorText == "-" ? null : VendorText,
            HostName = HostNameText == "-" ? null : HostNameText,
        }) with
        {
            IsFavorite = IsFavorite,
            Description = Description.Trim(),
            Category = Category,
            Notes = Notes,
        };
        _recordId = record.Id;
        ActionResult = _actions.Services.Inventory.Update(record) ?? L.T("Saved.");
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        IsFavorite = !IsFavorite;
        Save();
        if (ActionResult == L.T("Saved."))
        {
            ActionResult = IsFavorite ? L.T("Added to favorites.") : L.T("Removed from favorites.");
        }
    }

    [RelayCommand]
    private void OpenHttp() => ActionResult = _actions.OpenWeb(Address, secure: false);

    [RelayCommand]
    private void OpenHttps() => ActionResult = _actions.OpenWeb(Address, secure: true);

    [RelayCommand]
    private async Task CopyIpAsync()
    {
        await _actions.CopyAsync(IpText);
        ActionResult = L.T("IP address copied.");
    }

    [RelayCommand]
    private async Task CopyMacAsync()
    {
        if (MacText == "-")
        {
            ActionResult = L.T("No MAC address is known.");
            return;
        }

        await _actions.CopyAsync(MacText);
        ActionResult = L.T("MAC address copied.");
    }

    [RelayCommand]
    private void Monitor() => _actions.Monitor(Address, Description);

    [RelayCommand]
    private async Task PingAsync()
    {
        IsWorking = true;
        ActionResult = L.T("Pinging...");
        ActionResult = await _actions.PingAsync(Address);
        IsWorking = false;
    }

    [RelayCommand]
    private async Task RescanAsync()
    {
        IsWorking = true;
        ActionResult = L.T("Rescanning...");
        var outcome = await _actions.RescanAsync(Address);
        if (outcome.Host is { } host)
        {
            Show(host);
            var record = _actions.Services.Inventory.Find(Address, host.Mac);
            _recordId ??= record?.Id;
            InterfaceText = record?.Interface ?? InterfaceText;
        }

        ActionResult = outcome.Error ?? L.T("Rescan finished.");
        IsWorking = false;
    }

    private void Load(DeviceRecord record)
    {
        _record = record;
        _recordId = record.Id;
        MacText = record.Mac?.ToString() ?? "-";
        VendorText = record.Vendor is { } stored ? L.T(stored) : "-";
        HostNameText = record.HostName ?? "-";
        LastSeenText = record.LastSeen?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "-";
        IsFavorite = record.IsFavorite;
        Description = record.Description;
        Category = record.Category;
        Notes = record.Notes;
        InterfaceText = record.Interface ?? "-";
        if (record.OpenPorts.Count > 0)
        {
            Ports = record.OpenPorts.Select(p => new PortLine(p, L.T("Open"), ServiceCatalog.UsualService(p) is { } s ? L.F("last scan; usually {0}", L.T(s)) : L.T("last scan"), true)).ToList();
            PortsNote = string.Empty;
        }
    }
}
