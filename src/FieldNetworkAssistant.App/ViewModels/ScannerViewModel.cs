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

    /// <summary>The device appeared, vanished or was replaced a moment ago.</summary>
    [ObservableProperty]
    private bool _isChanged;

    /// <summary>Phase of the blinking frame of a changed tile.</summary>
    [ObservableProperty]
    private bool _isBlinkOn;

    /// <summary>An open port of the device is typical for the chosen port profile.</summary>
    [ObservableProperty]
    private bool _isMatch;

    public TileViewModel(Ipv4Address address) => Address = address;

    public Ipv4Address Address { get; }

    public HostResult? Result { get; private set; }

    public HostState State => Result?.State ?? HostState.Pending;

    public string Label => (Address.Value & 255).ToString();

    /// <summary>Text under the number, so the state does not depend on colour alone.</summary>
    public string Marker => State switch
    {
        HostState.Responded => Result!.IsLocal ? L.T("self") : PingText(Result.PingMs),
        HostState.ArpOnly => Result!.Arp == ArpEvidence.Fresh ? "arp" : L.T("cache"),
        HostState.Scanning => "...",
        _ => string.Empty,
    };

    private static string PingText(long? ms) => ms is { } value && value > 0 ? L.F("{0} ms", value) : L.T("<1 ms");

    public bool IsPending => State == HostState.Pending;

    public bool IsScanning => State == HostState.Scanning;

    public bool IsResponded => State == HostState.Responded;

    public bool IsArpOnly => State == HostState.ArpOnly;

    public bool IsNoResponse => State == HostState.NoResponse;

    public bool IsLocal => Result?.IsLocal == true;

    public bool HasOpenPorts => Result is { } r && (r.OpenPorts.Any() || r.OpenUdpPorts.Any());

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

            if (HasOpenPorts)
            {
                lines.Add(L.F("Open ports: {0}", string.Join(", ", r.OpenPorts.Select(p => p.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .Concat(r.OpenUdpPorts.Select(p => p.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/udp")))));
            }

            if (r.Snmp is not null)
            {
                lines.Add(L.T("An SNMP agent answers on UDP 161."));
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

    /// <summary>Devices with an open port typical for the chosen port profile.</summary>
    ProfileMatch,
}

/// <summary>One line of the change log. The text is a recipe, so that it can be written again in another language.</summary>
public sealed class ScanLogRow(DateTimeOffset time, Func<string> text, ScanChange? change = null) : ObservableObject
{
    public ScanChange? Change => change;

    public string Time => time.LocalDateTime.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    public string Text => text();

    public bool IsAppeared => change?.Kind == ScanChangeKind.Appeared;

    public bool IsVanished => change?.Kind == ScanChangeKind.Vanished;

    public bool IsReplaced => change?.Kind == ScanChangeKind.MacChanged;

    public bool IsNote => change is null;

    public void Relocalize() => OnPropertyChanged(nameof(Text));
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

    private const int MaxLogRows = 500;

    private readonly ScanWatch _watch = new();
    private readonly Dictionary<Ipv4Address, DateTimeOffset> _changed = [];
    private readonly HashSet<Ipv4Address> _observed = [];
    private readonly DispatcherTimer _blinkTimer;
    private (Ipv4Subnet Subnet, string AdapterId)? _watched;
    private IReadOnlyList<int> _matchPorts = [];
    private IReadOnlyList<int> _checkedPorts = [];
    private IReadOnlyList<int> _matchUdpPorts = [];
    private IReadOnlyList<int> _checkedUdpPorts = [];
    private string? _scannedPortKey;
    private bool _followSuggestions = true;
    private bool _settingSubnet;
    private int _pass;

    /// <summary>The subnet to scan: picked from the list or typed.</summary>
    [ObservableProperty]
    private string _subnetText = string.Empty;

    /// <summary>The subnets the selected interface can reach, the one from DHCP first.</summary>
    [ObservableProperty]
    private IReadOnlyList<string> _suggestions = [];

    /// <summary>A loop scan is running: the subnet is scanned again and again.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleLoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleScanCommand))]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    [NotifyPropertyChangedFor(nameof(ScanButtonText))]
    private bool _isLooping;

    [ObservableProperty]
    private string _profileNote = string.Empty;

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
    [NotifyCanExecuteChangedFor(nameof(LoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleLoopCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleScanCommand))]
    [NotifyPropertyChangedFor(nameof(LoopButtonText))]
    [NotifyPropertyChangedFor(nameof(ScanButtonText))]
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
    [NotifyPropertyChangedFor(nameof(ShowLog))]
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
        _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _blinkTimer.Tick += (_, _) => Blink();
        services.Settings.Changed += (_, _) => OnUi(LoadProfiles);
        services.Platform.Environment.Changed += OnNetworkChanged;
        network.SnapshotChanged += (_, _) => RefreshSuggestions();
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

    /// <summary>A tile chosen away from the grid should be scrolled into view.</summary>
    public event Action<TileViewModel>? TileRequested;

    /// <summary>How long a changed tile blinks.</summary>
    public TimeSpan HighlightDuration { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Rest between two passes of a loop scan.</summary>
    public TimeSpan LoopPause { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>What appeared and vanished, the newest first.</summary>
    public ObservableCollection<ScanLogRow> Log { get; } = [];

    public bool ShowLog => Details is null;

    public bool IsLogEmpty => Log.Count == 0;

    /// <summary>Completed passes of the current or last scan.</summary>
    public int Passes => _pass;

    /// <summary>The interface selection is shared by all pages.</summary>
    public NetworkViewModel Network => _network;

    public IReadOnlyList<Choice<ScanMode>> Modes { get; private set; } = [];

    public IReadOnlyList<Choice<TileFilter>> Filters { get; private set; } = [];

    public string RespondedText => L.F("Ping reply: {0}", RespondedCount);

    public string ArpOnlyText => L.F("ARP only: {0}", ArpOnlyCount);

    public string NoResponseText => L.F("No response detected: {0}", NoResponseCount);

    public override void Relocalize()
    {
        OnPropertyChanged(nameof(LoopButtonText));
        OnPropertyChanged(nameof(ScanButtonText));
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
        foreach (var row in Log)
        {
            row.Relocalize();
        }

        ShowProfileNote();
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
            new(TileFilter.ProfileMatch, L.T("Matches the port profile")),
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

    private bool CanToggleLoop => !IsScanning || IsLooping;

    private bool CanToggleScan => !IsScanning || !IsLooping;

    public string LoopButtonText => IsLooping ? L.T("Stop loop") : L.T("Loop scan");

    public string ScanButtonText => IsScanning && !IsLooping ? L.T("Stop") : L.T("Scan / rescan");

    /// <summary>The loop button starts the loop and, pressed again, stops it.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleLoop))]
    private void ToggleLoop() => Toggle(LoopCommand);

    [RelayCommand(CanExecute = nameof(CanToggleScan))]
    private void ToggleScan() => Toggle(StartCommand);

    private void Toggle(IAsyncRelayCommand start)
    {
        if (IsScanning)
        {
            CancelCommand.Execute(null);
        }
        else if (!LoopCommand.IsRunning && !StartCommand.IsRunning)
        {
            // A command reads the adapter before it marks itself as scanning; a second press in that moment does nothing.
            start.Execute(null);
        }
    }

    public void Open(Ipv4Subnet subnet)
    {
        RefreshSuggestions();
        if (IsScanning)
        {
            Info(L.T("A scan is running. Cancel it to choose another subnet."));
            return;
        }

        SubnetText = subnet.ToString();
        _followSuggestions = false;
        if (_scanned != subnet)
        {
            Prepare(subnet);
        }

        Fail(null);
    }

    /// <summary>
    /// Lists the subnets in which the selected interface has an address: only those can be scanned. With automatic
    /// configuration off that is the network from DHCP; with it on, the configured subnets as well.
    /// </summary>
    public void RefreshSuggestions()
    {
        var adapter = _network.Snapshot.FindAdapter(_network.SelectedAdapter?.Id);
        var found = (adapter?.Addresses ?? [])
            .Where(a => !a.IsLinkLocal && a.State is DadState.Preferred or DadState.Deprecated && a.PrefixLength <= 30)
            .OrderBy(a => a.Origin != AddressOrigin.Dhcp)
            .ThenBy(a => a.Address)

            // A network wider than the scanner handles is offered as the /24 around the own address.
            .Select(a => (a.PrefixLength < SubnetScanner.MinPrefixLength ? new Ipv4Subnet(a.Address, 24) : a.Subnet).ToString())
            .Distinct()
            .ToList();
        if (found.SequenceEqual(Suggestions))
        {
            return;
        }

        var current = SubnetText;
        var left = Suggestions.Contains(current) && !found.Contains(current);
        var follow = !IsScanning && (current.Length == 0 || _followSuggestions || left);

        // Replacing the list may clear the field of the drop-down, so the value is written afterwards.
        _settingSubnet = true;
        try
        {
            Suggestions = found;
            var next = follow ? found.FirstOrDefault() ?? (left || _followSuggestions ? string.Empty : current) : current;
            SubnetText = next;
            OnPropertyChanged(nameof(SubnetText));
            _followSuggestions |= follow;
        }
        finally
        {
            _settingSubnet = false;
        }
    }

    partial void OnSubnetTextChanged(string value)
    {
        // The drop-down writes null when its list is replaced.
        if (value is null)
        {
            SubnetText = string.Empty;
            return;
        }

        // Something the user typed or picked is not replaced while it can still be scanned.
        if (!_settingSubnet)
        {
            _followSuggestions = value.Length == 0;
        }
    }

    /// <summary>Scans the subnet once.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync() => RunAsync(loop: false);

    /// <summary>Scans the subnet again and again until stopped, to see devices come and go.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task LoopAsync() => RunAsync(loop: true);

    private async Task RunAsync(bool loop)
    {
        CanAddSubnet = false;
        if (!Ipv4Subnet.TryParse(SubnetText, out var subnet))
        {
            Fail(L.T("Enter a subnet such as 192.168.1.0/24."));
            return;
        }

        if (!TryReadPorts(out _, out _, out var profile, out var portText, out var portError))
        {
            Fail(portError);
            return;
        }

        var adapterId = _network.SelectedAdapter?.Id;
        var snapshot = await Task.Run(_services.Platform.Environment.Capture);
        if (!SubnetScanner.TryCreateRequest(snapshot, adapterId, subnet, out _, out var error))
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
        var scanned = snapshot.FindAdapter(adapterId)!;

        // A restored scan is continued by the first scan of its network, whichever interface is used today.
        if (_restored == subnet && _scanned == subnet)
        {
            _watched = (subnet, scanned.Id);
        }

        _restored = null;

        // Scanning the same network again continues the picture, so that changes show.
        if (!_watch.HasBaseline || _watched != (subnet, scanned.Id) || _scanned != subnet)
        {
            Prepare(subnet);
        }

        _scanAdapterId = scanned.Id;
        _watched = (subnet, scanned.Id);
        _abortReason = null;
        _pass = 0;
        IsLooping = loop;
        IsScanning = true;
        using var cancel = new CancellationTokenSource();
        _scan = cancel;
        _flushTimer.Start();
        ScanRequest? last = null;
        try
        {
            do
            {
                var summary = await PassAsync(subnet, scanned, cancel.Token);
                _pass++;
                var first = _pass == 1;
                if (first || !loop)
                {
                    SaveSnapshot(summary.Request, scanned.Name);
                }
                else
                {
                    last = summary.Request;
                }

                Observe(scanned.Name);
                ShowNotes();
                if (loop)
                {
                    var number = _pass;
                    var present = RespondedCount + ArpOnlyCount;
                    SetProgress(() => L.F("Loop scan: pass {0} finished, {1} device(s) detected. The next pass follows.", number, present));
                    await Task.Delay(LoopPause, cancel.Token);
                }
                else
                {
                    var duration = summary.Duration.TotalSeconds;
                    var present = RespondedCount + ArpOnlyCount;
                    var total = summary.Total;
                    var source = summary.Request.Source;
                    SetProgress(() => L.F("Finished in {0:0.0} s on '{1}' from {2}: {3} device(s) detected out of {4} addresses.", duration, scanned.Name, source, present, total));
                }
            }
            while (loop);
        }
        catch (OperationCanceledException)
        {
            Flush();
            var reason = _abortReason;
            var passes = _pass;
            SetProgress(() => reason
                ?? (loop ? L.F("Loop scan stopped after {0} complete pass(es).", passes) : L.T("Scan cancelled. Results so far are shown.")));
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
            // The state at the end of a loop is kept for comparison, like the state at its start.
            if (last is not null)
            {
                SaveSnapshot(last, scanned.Name);
            }

            _flushTimer.Stop();
            _scan = null;
            IsScanning = false;
            IsLooping = false;
            if (_pass == 0)
            {
                Observe(scanned.Name);
            }
        }
    }

    private sealed record PassResult(ScanRequest Request, TimeSpan Duration, int Total);

    /// <summary>One pass over the subnet, followed by a second look at the devices it missed.</summary>
    private async Task<PassResult> PassAsync(Ipv4Subnet subnet, AdapterSnapshot scanned, CancellationToken cancellationToken)
    {
        var snapshot = await Task.Run(_services.Platform.Environment.Capture, cancellationToken);
        if (!SubnetScanner.TryCreateRequest(snapshot, scanned.Id, subnet, out var request, out var error))
        {
            _abortReason = L.F("Scan stopped: {0}", error);
            throw new OperationCanceledException(error);
        }

        // A loop takes up a changed profile or mode with the next pass.
        if (!TryReadPorts(out var ports, out var udpPorts, out var profile, out _, out _))
        {
            (ports, udpPorts) = (_checkedPorts, _checkedUdpPorts);
        }

        var settings = _services.Settings.Current;
        var scan = request! with
        {
            Mode = SelectedMode.Value,
            Ports = ports,
            UdpPorts = udpPorts,
            Concurrency = settings.Scanner.Concurrency,
            IcmpTimeoutMs = settings.Scanner.IcmpTimeoutMs,
            TcpTimeoutMs = settings.Scanner.TcpTimeoutMs,
            TcpConcurrency = settings.Scanner.TcpConcurrency,
        };
        (_checkedPorts, _checkedUdpPorts) = (ports, udpPorts);
        _matchPorts = ProfileMatch.Ports(profile.Id, ports);
        _matchUdpPorts = ProfileMatch.UdpPorts(profile.Id, udpPorts);
        _scannedPortKey = PortKey(profile.Id, ports, udpPorts);
        ShowProfileNote();
        _scanId = Guid.NewGuid();
        _observed.Clear();
        _latestProgress = null;
        var summary = await Task.Run(
            () => _services.Scanner.ScanAsync(scan, _updates.Enqueue, p => Volatile.Write(ref _latestProgress, p), cancellationToken),
            cancellationToken);
        Flush();

        if (!_watch.HasBaseline)
        {
            _watch.Baseline(_results.Values);
            var found = _watch.Count;
            AddLog(new ScanLogRow(DateTimeOffset.Now, () => L.F("Watching {0}: {1} device(s) detected. Changes will be listed here.", subnet, found)));
        }
        else if (_watch.Doubtful is { Count: > 0 } doubtful)
        {
            // A lost packet must not count as a vanished device: look once more, with retries.
            _observed.Clear();
            _latestProgress = null;
            var again = scan with { Targets = doubtful, Mode = ScanMode.Detailed };
            await Task.Run(() => _services.Scanner.ScanAsync(again, _updates.Enqueue, null, cancellationToken), cancellationToken);
            Flush();
        }

        Progress = 100;
        _notesContext = new ScanContext(
            subnet,
            scanned.Category == InterfaceCategory.WiFi,
            scanned.Gateways,
            PrimarySubnet: !(await _services.Platform.Broker.GetOwnedAsync(cancellationToken)).Any(o => o.Address == scan.Source));
        return new PassResult(scan, summary.Duration, summary.Total);
    }

    private bool TryReadPorts(out IReadOnlyList<int> ports, out IReadOnlyList<int> udpPorts, out PortProfile profile, out string text, out string error)
    {
        profile = SelectedPortProfile ?? _services.Settings.Current.PortProfiles[0];
        text = profile.Id == PortProfile.CustomId ? CustomPorts : profile.Ports;
        var parsed = PortSpec.TryParse(text, out var tcp, out var udp, out error);
        (ports, udpPorts) = (tcp, udp);
        return parsed;
    }

    private static string PortKey(string profileId, IReadOnlyList<int> ports, IReadOnlyList<int> udpPorts) =>
        $"{profileId}:{string.Join(',', ports)}:{string.Join(',', udpPorts)}";

    /// <summary>Says what the chosen profile does: it never changes which devices are found.</summary>
    private void ShowProfileNote()
    {
        if (!TryReadPorts(out var ports, out var udpPorts, out var profile, out _, out var error))
        {
            ProfileNote = error;
            return;
        }

        static string Some(IReadOnlyList<int> list) => string.Join(", ", list.Take(8)) + (list.Count > 8 ? L.F(", ... ({0} in all)", list.Count) : string.Empty);
        var match = ProfileMatch.Ports(profile.Id, ports);
        string note;
        if (ports.Count == 0 && udpPorts.Count == 0)
        {
            note = L.T("Devices are found by ping and ARP. This profile checks no ports.");
        }
        else
        {
            note = L.T("Found by ping and ARP.");
            if (ports.Count > 0)
            {
                note += " " + L.F("TCP ports checked: {0}.", Some(ports));
            }

            note += " " + (udpPorts.Count > 0
                ? L.F("UDP ports asked: {0}.", Some(udpPorts))
                : L.T("SNMP (UDP 161) is asked too, without a password."));
        }

        if (match.Count > 0 && match.Count < ports.Count)
        {
            note += " " + L.F("Dot: port {0} open.", Some(match));
        }
        else if (match.Count > 0)
        {
            note += " " + L.T("Dot: one of them open.");
        }

        if (_scannedPortKey is { } done && !IsLooping && done != PortKey(profile.Id, ports, udpPorts))
        {
            note += " " + L.T("Scan again to apply the change.");
        }

        ProfileNote = note;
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
            host => host.IsPresent && !host.IsLocal ? _services.Fingerprint.Evaluate(Observed(host), _services.Gateways()) : null)
            .Enrich(_services.Inventory.Find, _services.Infrastructure.Snapshots);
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
            OpenUdpPorts = host.PortsScanned ? host.OpenUdpPorts.Select(p => p.Port).ToList() : known.OpenUdpPorts,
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
        _restored = null;
        _notesContext = null;
        Details = null;
        ForgetChanges();
        _scannedPortKey = null;
        Tiles.Clear();
        Blocks = [];
        HasBlocks = false;
        Progress = 0;
        SubnetText = string.Empty;
        _followSuggestions = true;
        Suggestions = [];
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

    /// <summary>Closes the device details; the change log shows again.</summary>
    [RelayCommand]
    private void CloseDetails() => Select(null);

    /// <summary>Opens the device a log line is about.</summary>
    [RelayCommand]
    private void ShowChange(ScanLogRow? row)
    {
        if (row?.Change is not { } change)
        {
            return;
        }

        if (HasBlocks && Blocks.FirstOrDefault(b => b.Contains(change.Address)) is { PrefixLength: > 0 } block && block != SelectedBlock)
        {
            SelectedBlock = block;
        }

        if (Tiles.FirstOrDefault(t => t.Address == change.Address) is { } tile)
        {
            Select(tile);
            TileRequested?.Invoke(tile);
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        Log.Clear();
        OnPropertyChanged(nameof(IsLogEmpty));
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

        if (!_loadingProfiles && value is not null)
        {
            ShowProfileNote();
        }
    }

    partial void OnCustomPortsChanged(string value)
    {
        if (!_loadingProfiles && SelectedPortProfile is not null)
        {
            ShowProfileNote();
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

        ShowProfileNote();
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
        ForgetChanges();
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
            tile.IsSelected = Details?.Address == tile.Address;
            tile.IsChanged = _changed.ContainsKey(tile.Address);
            tile.IsBlinkOn = tile.IsChanged;
            Show(tile, _results.GetValueOrDefault(tile.Address));
        }
    }

    private void Show(TileViewModel tile, HostResult? result)
    {
        tile.Apply(result);
        tile.IsMatch = result is not null && ProfileMatch.Matches(result, _matchPorts.ToList(), _matchUdpPorts.ToList());
        tile.IsVisible = Matches(tile);
    }

    private void ForgetChanges()
    {
        _watch.Reset();
        _watched = null;
        _changed.Clear();
        _observed.Clear();
        _blinkTimer.Stop();
        ClearLog();
    }

    private void AddLog(ScanLogRow row)
    {
        Log.Insert(0, row);
        while (Log.Count > MaxLogRows)
        {
            Log.RemoveAt(Log.Count - 1);
        }

        OnPropertyChanged(nameof(IsLogEmpty));
    }

    private void Report(ScanChange change)
    {
        var host = change.Result;
        AddLog(new ScanLogRow(change.Time, () => Describe(change), change));
        _changed[change.Address] = DateTimeOffset.Now + HighlightDuration;
        if (Tiles.FirstOrDefault(t => t.Address == change.Address) is { } tile)
        {
            tile.IsChanged = true;
            tile.IsBlinkOn = true;
            tile.IsVisible = true;
        }

        _blinkTimer.Start();
        _services.Log.Info("Scan change", ("kind", change.Kind), ("address", change.Address), ("mac", host.Mac));
    }

    private static string Describe(ScanChange change)
    {
        var host = change.Result;
        var details = new[]
        {
            host.Mac?.ToString(),
            host.Vendor is { } vendor ? L.T(vendor) : null,
            host.HostName,
            change.Kind == ScanChangeKind.Appeared && host.PingMs is { } ms ? L.F("Ping {0} ms", ms) : null,
        };
        var title = change.Kind switch
        {
            ScanChangeKind.Appeared => L.F("{0} appeared", change.Address),
            ScanChangeKind.Vanished => L.F("{0} disappeared", change.Address),
            _ => L.F("{0}: another device answers (MAC was {1})", change.Address, change.PreviousMac),
        };
        var rest = string.Join(", ", details.Where(d => !string.IsNullOrEmpty(d)));
        return rest.Length == 0 ? title : title + Environment.NewLine + rest;
    }

    private void Blink()
    {
        var now = DateTimeOffset.Now;
        foreach (var address in _changed.Where(c => c.Value <= now).Select(c => c.Key).ToList())
        {
            _changed.Remove(address);
        }

        foreach (var tile in Tiles.Where(t => t.IsChanged))
        {
            if (_changed.ContainsKey(tile.Address))
            {
                tile.IsBlinkOn = !tile.IsBlinkOn;
            }
            else
            {
                tile.IsChanged = false;
                tile.IsBlinkOn = false;
                tile.IsVisible = Matches(tile);
            }
        }

        if (_changed.Count == 0)
        {
            _blinkTimer.Stop();
        }
    }

    private void Flush()
    {
        if (!_updates.IsEmpty)
        {
            var changed = new HashSet<Ipv4Address>();
            while (_updates.TryDequeue(out var update))
            {
                if (!_watch.HasBaseline)
                {
                    // The first pass builds the picture as results come in.
                    var current = _results.GetValueOrDefault(update.Address);
                    _results[update.Address] = update with { State = HostStateRules.Advance(current?.State ?? HostState.Pending, update.State) };
                    changed.Add(update.Address);
                }
                else if (update.State != HostState.Scanning)
                {
                    // Later passes keep what is shown until they know better.
                    if (_observed.Add(update.Address))
                    {
                        var (change, show) = _watch.Observe(update, keepPorts: _checkedPorts.Count + _checkedUdpPorts.Count > 0);
                        _results[update.Address] = show;
                        changed.Add(update.Address);
                        // This computer's own address is not a change on the site.
                        if (change is not null && !change.Result.IsLocal)
                        {
                            Report(change);
                        }
                    }
                    else if (_watch.Enrich(update) is { } richer)
                    {
                        _results[update.Address] = richer;
                        changed.Add(update.Address);
                    }
                }
            }

            foreach (var tile in Tiles.Where(t => changed.Contains(t.Address)))
            {
                Show(tile, _results[tile.Address]);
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
            ProgressText = IsLooping
                ? L.F("Loop scan, pass {0}: {1} of {2} addresses", _pass + 1, progress.Completed, progress.Total)
                : L.F("Scanning: {0} of {1} addresses", progress.Completed, progress.Total);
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

    // A tile that has just changed stays in view whatever the filter says.
    private bool Matches(TileViewModel tile) => tile.IsChanged || SelectedFilter.Value switch
    {
        TileFilter.ProfileMatch => tile.IsMatch,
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
