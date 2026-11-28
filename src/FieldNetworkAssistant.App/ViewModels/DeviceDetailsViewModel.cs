using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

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

        var other = snapshot.Adapters.FirstOrDefault(a => a.Index == routed)?.Name ?? $"interface {routed}";
        return $"Opened in the browser. Note: Windows routes {address} through '{other}', not the selected '{selected.Name}', "
               + "and the browser follows Windows routing.";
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
                return $"Ping was not sent: {choice.Message}";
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
                ? $"Ping via '{choice.InterfaceName}': {PingCount} sent, none answered ({failure ?? "no reply"}). The device may ignore ICMP."
                : $"Ping via '{choice.InterfaceName}': {PingCount} sent, {times.Count} received, min/avg/max {times.Min()}/{times.Average():0}/{times.Max()} ms";
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            services.Log.Error("Ping failed", ex, ("address", address));
            return $"Ping failed: {ex.Message}";
        }
    }

    /// <summary>Detailed scan of a single address with the currently selected port profile.</summary>
    public async Task<RescanOutcome> RescanAsync(Ipv4Address address, CancellationToken cancellationToken = default)
    {
        try
        {
            if (LocalSource(address) is not { } local)
            {
                return new(null, $"The selected adapter has no address in the network of {address}. Add that subnet first.");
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
                return new(null, $"{address} is not a host address.");
            }

            services.Inventory.Observe(result, Guid.NewGuid(), local.Snapshot.FindAdapter(local.AdapterId)?.Name);
            return new(result, services.Inventory.Save());
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            services.Log.Error("Rescan failed", ex, ("address", address));
            return new(null, $"Rescan failed: {ex.Message}");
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

    [ObservableProperty]
    private string _macText = "-";

    [ObservableProperty]
    private string _vendorText = "-";

    [ObservableProperty]
    private string _hostNameText = "-";

    [ObservableProperty]
    private string _stateText = "Not scanned";

    [ObservableProperty]
    private string _pingText = "-";

    [ObservableProperty]
    private string _arpText = "-";

    [ObservableProperty]
    private string _lastSeenText = "-";

    [ObservableProperty]
    private string _interfaceText = "-";

    [ObservableProperty]
    private string _portsNote = "Ports have not been scanned.";

    [ObservableProperty]
    private IReadOnlyList<PortLine> _ports = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoriteText))]
    private bool _isFavorite;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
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

    public string FavoriteText => IsFavorite ? "★ Favorite" : "☆ Add to favorites";

    public static IReadOnlyList<DeviceCategory> Categories { get; } = Enum.GetValues<DeviceCategory>();

    /// <summary>Shows live scan data without touching the fields the user is editing.</summary>
    public void Show(HostResult host)
    {
        if (host.Mac is { } mac)
        {
            MacText = mac.ToString();
        }

        VendorText = host.Vendor ?? VendorText;
        HostNameText = host.HostName ?? HostNameText;
        StateText = host.State switch
        {
            HostState.Responded when host.IsLocal => "This computer",
            HostState.Responded => "Responded to ping",
            HostState.ArpOnly => "No ping reply, but ARP shows a device",
            HostState.NoResponse => "Nothing detected (this does not prove the address is unused)",
            HostState.Scanning => "Scanning...",
            _ => "Not scanned yet",
        };
        PingText = host.PingMs is { } ms ? $"Reply in {ms} ms"
            : host.IsLocal ? "-"
            : host.PingDetail ?? "No reply";
        ArpText = host.Arp switch
        {
            ArpEvidence.Fresh => "Fresh reply during this scan",
            ArpEvidence.Cached => $"Neighbor cache entry only ({host.NeighborState?.ToString() ?? "unknown"}); may be outdated",
            _ => host.IsLocal ? "-" : "No ARP answer",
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
                        PortStatus.Open => "Open",
                        PortStatus.Closed => "Closed",
                        PortStatus.TimedOut => "No answer",
                        PortStatus.Unreachable => "Unreachable",
                        _ => "Error",
                    },
                    p.Status == PortStatus.Open
                        ? $"{p.ElapsedMs} ms{(p.Banner is not null ? $"  {p.Banner}" : p.Service is not null ? $"  usually {p.Service}" : string.Empty)}"
                        : p.Status == PortStatus.Error ? p.Error ?? string.Empty : p.Service ?? string.Empty,
                    p.Status == PortStatus.Open))
                .ToList();
            PortsNote = host.Ports.Any(p => p.Status == PortStatus.Open) ? string.Empty : "No open TCP ports among those scanned.";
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
        ActionResult = _actions.Services.Inventory.Update(record) ?? "Saved.";
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        IsFavorite = !IsFavorite;
        Save();
        if (ActionResult == "Saved.")
        {
            ActionResult = IsFavorite ? "Added to favorites." : "Removed from favorites.";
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
        ActionResult = "IP address copied.";
    }

    [RelayCommand]
    private async Task CopyMacAsync()
    {
        if (MacText == "-")
        {
            ActionResult = "No MAC address is known.";
            return;
        }

        await _actions.CopyAsync(MacText);
        ActionResult = "MAC address copied.";
    }

    [RelayCommand]
    private void Monitor() => _actions.Monitor(Address, Description);

    [RelayCommand]
    private async Task PingAsync()
    {
        IsWorking = true;
        ActionResult = "Pinging...";
        ActionResult = await _actions.PingAsync(Address);
        IsWorking = false;
    }

    [RelayCommand]
    private async Task RescanAsync()
    {
        IsWorking = true;
        ActionResult = "Rescanning...";
        var outcome = await _actions.RescanAsync(Address);
        if (outcome.Host is { } host)
        {
            Show(host);
            var record = _actions.Services.Inventory.Find(Address, host.Mac);
            _recordId ??= record?.Id;
            InterfaceText = record?.Interface ?? InterfaceText;
        }

        ActionResult = outcome.Error ?? "Rescan finished.";
        IsWorking = false;
    }

    private void Load(DeviceRecord record)
    {
        _recordId = record.Id;
        MacText = record.Mac?.ToString() ?? "-";
        VendorText = record.Vendor ?? "-";
        HostNameText = record.HostName ?? "-";
        LastSeenText = record.LastSeen?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "-";
        IsFavorite = record.IsFavorite;
        Description = record.Description;
        Category = record.Category;
        Notes = record.Notes;
        InterfaceText = record.Interface ?? "-";
        if (record.OpenPorts.Count > 0)
        {
            Ports = record.OpenPorts.Select(p => new PortLine(p, "Open", ServiceCatalog.UsualService(p) is { } s ? $"last scan; usually {s}" : "last scan", true)).ToList();
            PortsNote = string.Empty;
        }
    }
}
