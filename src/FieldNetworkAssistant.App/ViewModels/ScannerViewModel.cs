using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed partial class TileViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private bool _isSelected;

    public TileViewModel(Ipv4Address address) => Address = address;

    public Ipv4Address Address { get; }

    public HostResult? Result { get; private set; }

    public HostState State => Result?.State ?? HostState.Pending;

    public string Label => (Address.Value & 255).ToString();

    /// <summary>Text under the number, so the state does not depend on colour alone.</summary>
    public string Marker => State switch
    {
        HostState.Responded => Result!.IsLocal ? L.T("self") : "ping",
        HostState.ArpOnly => Result!.Arp == ArpEvidence.Fresh ? "arp" : L.T("cache"),
        HostState.Scanning => "...",
        _ => string.Empty,
    };

    public bool IsPending => State == HostState.Pending;

    public bool IsScanning => State == HostState.Scanning;

    public bool IsResponded => State == HostState.Responded;

    public bool IsArpOnly => State == HostState.ArpOnly;

    public bool IsNoResponse => State == HostState.NoResponse;

    public bool IsLocal => Result?.IsLocal == true;

    public bool HasOpenPorts => Result?.OpenPorts.Any() == true;

    public string Tooltip
    {
        get
        {
            if (Result is not { IsPresent: true } r)
            {
                return $"{Address}: {L.T(State == HostState.NoResponse ? "nothing detected" : "not scanned yet")}";
            }

            var lines = new List<string> { Address.ToString(), r.DiscoveryMethod };
            if (r.PingMs is { } ms)
            {
                lines.Add(L.F("Ping {0} ms", ms));
            }

            if (r.Mac is { } mac)
            {
                lines.Add($"{mac}  {L.T(r.Vendor ?? string.Empty)}");
            }

            if (r.HostName is not null)
            {
                lines.Add(r.HostName);
            }

            if (r.OpenPorts.Any())
            {
                lines.Add(L.F("Open ports: {0}", string.Join(", ", r.OpenPorts.Select(p => p.Port))));
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public void Apply(HostResult? result)
    {
        Result = result;
        OnPropertyChanged(string.Empty);
    }
}

public sealed record Choice<T>(T Value, string Name)
{
    public override string ToString() => Name;
}

public enum TileFilter
{
    All,
    Detected,
    Responded,
    ArpOnly,
    NoResponse,
}

public sealed partial class ScannerViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly DeviceActions _actions;
    private readonly NetworkViewModel _network;
    private readonly DispatcherTimer _flushTimer;
    private readonly ConcurrentQueue<HostResult> _updates = new();
    private readonly Dictionary<Ipv4Address, HostResult> _results = [];
    private CancellationTokenSource? _scan;
    private ScanProgress? _latestProgress;
    private Ipv4Subnet? _scanned;
    private Ipv4Subnet? _missingSubnet;
    private string? _scanAdapterId;
    private Func<string>? _progressMessage;
    private ScanContext? _notesContext;
    private string? _abortReason;
    private Guid _scanId;
    private bool _loadingProfiles;

    [ObservableProperty]
    private string _subnetText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<string> _suggestions = [];

    [ObservableProperty]
    private string? _pickedSuggestion;

    [ObservableProperty]
    private Choice<ScanMode> _selectedMode = null!;

    [ObservableProperty]
    private IReadOnlyList<PortProfile> _portProfiles = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomProfile))]
    private PortProfile? _selectedPortProfile;

    [ObservableProperty]
    private string _customPorts = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isScanning;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _progressText = L.T("Choose a subnet and press Scan.");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RespondedText))]
    private int _respondedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArpOnlyText))]
    private int _arpOnlyCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoResponseText))]
    private int _noResponseCount;

    [ObservableProperty]
    private Choice<TileFilter> _selectedFilter = null!;

    [ObservableProperty]
    private IReadOnlyList<Ipv4Subnet> _blocks = [];

    [ObservableProperty]
    private Ipv4Subnet? _selectedBlock;

    [ObservableProperty]
    private bool _hasBlocks;

    [ObservableProperty]
    private DeviceDetailsViewModel? _details;

    [ObservableProperty]
    private bool _canAddSubnet;

    public ScannerViewModel(AppServices services, DeviceActions actions, NetworkViewModel network)
    {
        _services = services;
        _actions = actions;
        _network = network;
        BuildChoices(services.Settings.Current.Scanner.Mode, TileFilter.All);
        SetProgress(() => L.T("Choose a subnet and press Scan."));
        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _flushTimer.Tick += (_, _) => Flush();
        services.Settings.Changed += (_, _) => OnUi(LoadProfiles);
        services.Platform.Environment.Changed += OnNetworkChanged;
        network.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkViewModel.SelectedAdapter))
            {
                OnAdapterSelected();
            }
        };
        LoadProfiles();
    }

    public override string Title => L.T("Network scanner");

    public override string Icon => "M3,3H9V9H3Z M11,3H17V9H11Z M3,11H9V17H3Z M14,11A4,4 0 1 0 14.01,11Z M16.5,17.5L21,22L22,21L17.5,16.5Z";

    /// <summary>The interface selection is shared by all pages.</summary>
    public NetworkViewModel Network => _network;

    public IReadOnlyList<Choice<ScanMode>> Modes { get; private set; } = [];

    public IReadOnlyList<Choice<TileFilter>> Filters { get; private set; } = [];

    public string RespondedText => L.F("Ping reply: {0}", RespondedCount);

    public string ArpOnlyText => L.F("ARP only: {0}", ArpOnlyCount);

    public string NoResponseText => L.F("No response detected: {0}", NoResponseCount);

    public override void Relocalize()
    {
        base.Relocalize();
        CanAddSubnet = false;
        BuildChoices(SelectedMode.Value, SelectedFilter.Value);
        var selected = SelectedPortProfile?.Id;
        _loadingProfiles = true;
        var profiles = PortProfiles.ToList();
        PortProfiles = [];
        PortProfiles = profiles;
        SelectedPortProfile = profiles.FirstOrDefault(p => p.Id == selected);
        _loadingProfiles = false;
        ProgressText = _progressMessage?.Invoke() ?? string.Empty;
        ShowNotes();
        foreach (var tile in Tiles)
        {
            tile.Apply(tile.Result);
        }

        OnPropertyChanged(nameof(RespondedText));
        OnPropertyChanged(nameof(ArpOnlyText));
        OnPropertyChanged(nameof(NoResponseText));
        Details?.Relocalize();
    }

    private void BuildChoices(ScanMode mode, TileFilter filter)
    {
        Modes = [new(ScanMode.Fast, L.T("Fast (one ping per address)")), new(ScanMode.Detailed, L.T("Detailed (retries, names, banners)"))];
        Filters =
        [
            new(TileFilter.All, L.T("All addresses")),
            new(TileFilter.Detected, L.T("Detected devices")),
            new(TileFilter.Responded, L.T("Ping reply (green)")),
            new(TileFilter.ArpOnly, L.T("ARP only (yellow)")),
            new(TileFilter.NoResponse, L.T("Nothing detected (gray)")),
        ];
        OnPropertyChanged(nameof(Modes));
        OnPropertyChanged(nameof(Filters));
        SelectedMode = Modes.First(m => m.Value == mode);
        SelectedFilter = Filters.First(f => f.Value == filter);
    }

    /// <summary>Texts are kept as recipes so that they can be written again in another language.</summary>
    private void SetProgress(Func<string> text)
    {
        _progressMessage = text;
        ProgressText = text();
    }

    private void ShowNotes()
    {
        if (_notesContext is not { } context)
        {
            return;
        }

        var notes = ScanLimitations.Describe(_results.Values, context);
        Info(notes.Count == 0 ? null : string.Join(Environment.NewLine, notes));
    }

    public ObservableCollection<TileViewModel> Tiles { get; } = [];

    public bool IsCustomProfile => SelectedPortProfile?.Id == PortProfile.CustomId;

    public IReadOnlyDictionary<Ipv4Address, HostResult> Results => _results;

    private bool CanStart => !IsScanning;

    public void Open(Ipv4Subnet subnet)
    {
        RefreshSuggestions();
        if (IsScanning)
        {
            Info(L.T("A scan is running. Cancel it to choose another subnet."));
            return;
        }

        SubnetText = subnet.ToString();
        if (_scanned != subnet)
        {
            Prepare(subnet);
        }

        Fail(null);
    }

    public void RefreshSuggestions()
    {
        var adapter = _network.Snapshot.FindAdapter(_network.SelectedAdapter?.Id);
        var local = adapter?.Addresses.Where(a => !a.IsLinkLocal).Select(a => a.Subnet.ToString()) ?? [];
        Suggestions = local.Concat(_services.Settings.Current.Profiles.Select(p => p.Subnet.ToString())).Distinct().ToList();
        if (SubnetText.Length == 0 && Suggestions.Count > 0)
        {
            SubnetText = Suggestions[0];
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        CanAddSubnet = false;
        if (!Ipv4Subnet.TryParse(SubnetText, out var subnet))
        {
            Fail(L.T("Enter a subnet such as 192.168.1.0/24."));
            return;
        }

        var settings = _services.Settings.Current;
        var profile = SelectedPortProfile ?? settings.PortProfiles[0];
        var portText = profile.Id == PortProfile.CustomId ? CustomPorts : profile.Ports;
        if (!PortSpec.TryParse(portText, out var ports, out var portError))
        {
            Fail(portError);
            return;
        }

        var adapterId = _network.SelectedAdapter?.Id;
        var snapshot = await Task.Run(_services.Platform.Environment.Capture);
        if (!SubnetScanner.TryCreateRequest(snapshot, adapterId, subnet, out var request, out var error))
        {
            Fail(error);
            var adapter = snapshot.FindAdapter(adapterId);
            if (adapter is { IsLinkUp: true }
                && _network.SelectedAdapter is { Eligible: true }
                && subnet.PrefixLength is >= SubnetScanner.MinPrefixLength and <= 30
                && adapter.Addresses.All(a => !a.Subnet.Overlaps(subnet)))
            {
                _missingSubnet = subnet;
                CanAddSubnet = true;
            }

            return;
        }

        // Remember the choices for next time.
        _services.Settings.Update(s =>
        {
            s.Scanner.Mode = SelectedMode.Value;
            s.Scanner.PortProfileId = profile.Id;
            if (profile.Id == PortProfile.CustomId)
            {
                var index = s.PortProfiles.FindIndex(p => p.Id == profile.Id);
                s.PortProfiles[index] = s.PortProfiles[index] with { Ports = portText };
            }
        });

        Fail(null);
        Prepare(subnet);
        var scanned = snapshot.FindAdapter(adapterId)!;
        _scanAdapterId = scanned.Id;
        var owned = await _services.Platform.Broker.GetOwnedAsync();
        var context = new ScanContext(
            subnet,
            scanned.Category == InterfaceCategory.WiFi,
            scanned.Gateways,
            PrimarySubnet: !owned.Any(o => o.Address == request!.Source));
        _scanId = Guid.NewGuid();
        _abortReason = null;
        IsScanning = true;
        using var cancel = new CancellationTokenSource();
        _scan = cancel;
        _flushTimer.Start();
        var scan = request! with
        {
            Mode = SelectedMode.Value,
            Ports = ports,
            Concurrency = settings.Scanner.Concurrency,
            IcmpTimeoutMs = settings.Scanner.IcmpTimeoutMs,
            TcpTimeoutMs = settings.Scanner.TcpTimeoutMs,
            TcpConcurrency = settings.Scanner.TcpConcurrency,
        };
        try
        {
            var summary = await Task.Run(
                () => _services.Scanner.ScanAsync(scan, _updates.Enqueue, p => Volatile.Write(ref _latestProgress, p), cancel.Token),
                cancel.Token);
            Flush();
            Progress = 100;
            SaveSnapshot(scan, scanned.Name);
            SetProgress(() => L.F("Finished in {0:0.0} s on '{1}' from {2}: {3} device(s) detected out of {4} addresses.", summary.Duration.TotalSeconds, scanned.Name, scan.Source, summary.Present, summary.Total));
            _notesContext = context;
            ShowNotes();
        }
        catch (OperationCanceledException)
        {
            Flush();
            var reason = _abortReason;
            SetProgress(() => reason ?? L.T("Scan cancelled. Results so far are shown."));
            if (_abortReason is not null)
            {
                Fail(_abortReason);
            }

            ResetUnfinished();
        }
        catch (Exception ex)
        {
            // Boundary of a user-initiated operation: report instead of crashing.
            _services.Log.Error("Scan failed", ex);
            Flush();
            SetProgress(() => L.T("Scan failed."));
            Fail(L.F("Scan failed: {0}", ex.Message));
            ResetUnfinished();
        }
        finally
        {
            _flushTimer.Stop();
            _scan = null;
            IsScanning = false;
            Observe(scanned.Name);
        }
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    private void Cancel() => _scan?.Cancel();

    /// <summary>A completed scan is kept with the active site, to compare it with later ones.</summary>
    private void SaveSnapshot(ScanRequest request, string interfaceName)
    {
        var snapshot = ScanSnapshot.Create(
            request,
            interfaceName,
            _results.Values,
            host => host.IsPresent && !host.IsLocal ? _services.Fingerprint.Evaluate(Observed(host), _services.Gateways()) : null);
        if (_services.Sites.Scans(_services.Sites.Active.Id).Save(snapshot) is { } error)
        {
            Fail(error);
        }
    }

    /// <summary>The device as the scan saw it, with the facts other tools have collected about it.</summary>
    private DeviceRecord Observed(HostResult host)
    {
        var known = _services.Inventory.Find(host.Address, host.Mac) ?? new DeviceRecord { IpAddress = host.Address };
        return known with
        {
            Vendor = host.Vendor ?? known.Vendor,
            HostName = host.HostName ?? known.HostName,
            OpenPorts = host.PortsScanned ? host.OpenPorts.Select(p => p.Port).ToList() : known.OpenPorts,
            Banners = host.PortsScanned ? host.OpenPorts.Where(p => p.Banner is not null).Select(p => $"{p.Port}: {p.Banner}").ToList() : known.Banners,
        };
    }

    /// <summary>Results shown belong to the previous site.</summary>
    public void SiteChanged()
    {
        _scan?.Cancel();
        _updates.Clear();
        _results.Clear();
        _scanned = null;
        _notesContext = null;
        Details = null;
        Tiles.Clear();
        Blocks = [];
        HasBlocks = false;
        Progress = 0;
        SubnetText = string.Empty;
        CustomPorts = string.Empty;
        Fail(null);
        CanAddSubnet = false;
        SelectedMode = Modes.First(m => m.Value == _services.Settings.Current.Scanner.Mode);
        SelectedPortProfile = null;
        LoadProfiles();
        UpdateCounts();
        SetProgress(() => L.T("Choose a subnet and press Scan."));
    }

    [RelayCommand]
    private async Task AddSubnetAsync()
    {
        if (_missingSubnet is { } subnet)
        {
            CanAddSubnet = false;
            Info(L.F("Adding {0} to the adapter. Press Scan once the address is active.", subnet));
            await _network.EnsureSubnetAsync(subnet);
        }
    }

    [RelayCommand]
    private void Select(TileViewModel? tile)
    {
        foreach (var other in Tiles)
        {
            other.IsSelected = other == tile;
        }

        Details = tile is null
            ? null
            : new DeviceDetailsViewModel(_actions, tile.Address, tile.Result, _services.Inventory.Find(tile.Address, tile.Result?.Mac));
    }

    partial void OnPickedSuggestionChanged(string? value)
    {
        if (value is not null)
        {
            SubnetText = value;
        }
    }

    partial void OnSelectedBlockChanged(Ipv4Subnet? value) => ShowBlock();

    partial void OnSelectedFilterChanged(Choice<TileFilter> value)
    {
        foreach (var tile in Tiles)
        {
            tile.IsVisible = Matches(tile);
        }
    }

    partial void OnSelectedPortProfileChanged(PortProfile? value)
    {
        if (value?.Id == PortProfile.CustomId && !_loadingProfiles)
        {
            CustomPorts = value.Ports;
        }
    }

    private void LoadProfiles()
    {
        var settings = _services.Settings.Current;
        var current = SelectedPortProfile?.Id ?? settings.Scanner.PortProfileId;
        _loadingProfiles = true;
        PortProfiles = settings.PortProfiles.ToList();
        SelectedPortProfile = PortProfiles.FirstOrDefault(p => p.Id == current) ?? PortProfiles[0];
        _loadingProfiles = false;
        if (CustomPorts.Length == 0)
        {
            CustomPorts = settings.PortProfiles.FirstOrDefault(p => p.Id == PortProfile.CustomId)?.Ports ?? string.Empty;
        }

        RefreshSuggestions();
    }

    private void Prepare(Ipv4Subnet subnet)
    {
        _updates.Clear();
        _results.Clear();
        _latestProgress = null;
        _scanned = subnet;
        Details = null;
        Progress = 0;
        _notesContext = null;
        SetProgress(() => L.T("Ready to scan."));
        UpdateCounts();

        // Ranges larger than a /24 are shown one 256-address block at a time.
        var blocks = new List<Ipv4Subnet>();
        if (subnet.PrefixLength is < 24 and >= SubnetScanner.MinPrefixLength)
        {
            for (uint offset = 0; offset < subnet.Size; offset += 256)
            {
                blocks.Add(new Ipv4Subnet(new Ipv4Address(subnet.Network.Value + offset), 24));
            }
        }

        Blocks = blocks;
        HasBlocks = blocks.Count > 0;
        SelectedBlock = blocks.Count > 0 ? blocks[0] : null;
        ShowBlock();
    }

    private void ShowBlock()
    {
        if (_scanned is not { } subnet || subnet.PrefixLength < SubnetScanner.MinPrefixLength)
        {
            Tiles.Clear();
            return;
        }

        var visible = SelectedBlock ?? (subnet.PrefixLength >= 24 ? subnet : new Ipv4Subnet(subnet.Network, 24));
        var addresses = visible.PrefixLength >= 24 && subnet.PrefixLength >= 24
            ? visible.Hosts()
            : Enumerable.Range(0, 256).Select(i => new Ipv4Address(visible.Network.Value + (uint)i)).Where(subnet.ContainsHost);
        var wanted = addresses.ToList();

        // Rebuilding hundreds of controls freezes the window briefly, so a rescan reuses them.
        if (!Tiles.Select(t => t.Address).SequenceEqual(wanted))
        {
            Tiles.Clear();
            foreach (var address in wanted)
            {
                Tiles.Add(new TileViewModel(address));
            }
        }

        foreach (var tile in Tiles)
        {
            tile.IsSelected = false;
            tile.Apply(_results.GetValueOrDefault(tile.Address));
            tile.IsVisible = Matches(tile);
        }
    }

    private void Flush()
    {
        if (!_updates.IsEmpty)
        {
            var changed = new HashSet<Ipv4Address>();
            while (_updates.TryDequeue(out var update))
            {
                var current = _results.GetValueOrDefault(update.Address);
                _results[update.Address] = update with { State = HostStateRules.Advance(current?.State ?? HostState.Pending, update.State) };
                changed.Add(update.Address);
            }

            foreach (var tile in Tiles.Where(t => changed.Contains(t.Address)))
            {
                tile.Apply(_results[tile.Address]);
                tile.IsVisible = Matches(tile);
                if (Details?.Address == tile.Address)
                {
                    Details.Show(tile.Result!);
                }
            }

            UpdateCounts();
        }

        if (Volatile.Read(ref _latestProgress) is { } progress && IsScanning)
        {
            Progress = 100.0 * progress.Completed / progress.Total;
            ProgressText = L.F("Scanning: {0} of {1} addresses", progress.Completed, progress.Total);
        }
    }

    private void ResetUnfinished()
    {
        foreach (var address in _results.Where(r => r.Value.State == HostState.Scanning).Select(r => r.Key).ToList())
        {
            _results.Remove(address);
        }

        ShowBlock();
        UpdateCounts();
    }

    private void OnAdapterSelected()
    {
        RefreshSuggestions();
        if (IsScanning && _scan is { } running && _network.SelectedAdapter?.Id != _scanAdapterId)
        {
            _abortReason = L.T("Scan stopped: another interface was selected.");
            running.Cancel();
        }
    }

    private void Observe(string interfaceName)
    {
        var recorded = _services.Inventory.ObserveAll(_results.Values.OrderBy(r => r.Address), _scanId, interfaceName);
        if (recorded > 0 && _services.Inventory.Save() is { } error)
        {
            Fail(error);
        }
    }

    private void UpdateCounts()
    {
        RespondedCount = _results.Values.Count(r => r.State == HostState.Responded);
        ArpOnlyCount = _results.Values.Count(r => r.State == HostState.ArpOnly);
        NoResponseCount = _results.Values.Count(r => r.State == HostState.NoResponse);
    }

    private bool Matches(TileViewModel tile) => SelectedFilter.Value switch
    {
        TileFilter.Detected => tile.IsResponded || tile.IsArpOnly,
        TileFilter.Responded => tile.IsResponded,
        TileFilter.ArpOnly => tile.IsArpOnly,
        TileFilter.NoResponse => tile.IsNoResponse,
        _ => true,
    };

    /// <summary>Stops a running scan when the adapter loses its link or the address being scanned from.</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => OnUi(async () =>
    {
        RefreshSuggestions();
        if (!IsScanning || _scanned is not { } subnet || _scan is not { } running)
        {
            return;
        }

        var snapshot = await Task.Run(_services.Platform.Environment.Capture);
        if (_scan == running && !SubnetScanner.TryCreateRequest(snapshot, _scanAdapterId, subnet, out _, out var error))
        {
            _abortReason = L.F("Scan stopped: {0}", error);
            await running.CancelAsync();
        }
    });
}
