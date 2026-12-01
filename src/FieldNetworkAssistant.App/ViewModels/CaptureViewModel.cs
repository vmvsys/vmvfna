using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record PacketRow(DecodedPacket Packet, string Time)
{
    public int Number => Packet.Number;

    public string Source => Packet.SourcePort is { } port ? $"{Packet.Source}:{port}" : Packet.Source;

    public string Destination => Packet.DestinationPort is { } port ? $"{Packet.Destination}:{port}" : Packet.Destination;

    public string Protocol => Packet.Protocol;

    public int Length => Packet.Length;

    public string Info => Packet.Info;
}

public sealed record PacketSection(string Name, IReadOnlyList<Field> Fields);

/// <summary>
/// Records packets of one interface when the user presses Start, within the limits shown, into a file on this
/// computer. Nothing is sent anywhere and nothing is recorded otherwise.
/// </summary>
public sealed partial class CaptureViewModel : PageViewModel
{
    private const int KeptPackets = 100_000;
    private const int ShownPackets = 20_000;

    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly NetworkViewModel _network;
    private readonly List<DecodedPacket> _packets = [];
    private DisplayFilter _filter = DisplayFilter.Everything;
    private ICaptureRun? _run;
    private TaskCompletionSource? _stopRequested;
    private DateTimeOffset? _first;
    private bool _discarded;
    private Func<string>? _statusText;

    [ObservableProperty]
    private IReadOnlyList<Choice<CaptureProtocol>> _protocols = [];

    [ObservableProperty]
    private Choice<CaptureProtocol>? _protocol;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private string _portText = string.Empty;

    [ObservableProperty]
    private string _vlanText = string.Empty;

    [ObservableProperty]
    private string _expression = string.Empty;

    [ObservableProperty]
    private decimal? _seconds = 60;

    [ObservableProperty]
    private decimal? _maxPackets = 100_000;

    [ObservableProperty]
    private decimal? _megabytes = 100;

    [ObservableProperty]
    private bool _headersOnly;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowFolderCommand))]
    private string _file = string.Empty;

    [ObservableProperty]
    private string _displayText = string.Empty;

    [ObservableProperty]
    private string _countText = string.Empty;

    [ObservableProperty]
    private PacketRow? _selectedPacket;

    /// <summary>The table moves to each new packet while capturing.</summary>
    [ObservableProperty]
    private bool _follow = true;

    [ObservableProperty]
    private IReadOnlyList<PacketSection> _details = [];

    [ObservableProperty]
    private string _hex = string.Empty;

    public CaptureViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _ui = ui;
        _network = network;
        Method = new CaptureMethodChoice(services);
        Localize();
        SetStatus(() => L.T("Nothing is being captured."));
        ShowRows();
    }

    public override string Title => L.T("Packet capture");

    public override string Icon => "M3,5H21V7H3Z M3,11H15V13H3Z M3,17H18V19H3Z M19,9L23,12L19,15Z";

    public NetworkViewModel Network => _network;

    public CaptureMethodChoice Method { get; }

    public ObservableCollection<PacketRow> Rows { get; } = [];

    /// <summary>Rows were added during a capture and the newest should be in sight.</summary>
    public event Action<PacketRow>? Follows;

    private bool Idle => !IsRunning;

    public override void Activate() => _ = Method.CheckAsync();

    public override void Relocalize()
    {
        base.Relocalize();
        Method.Localize();
        Localize();
        Status = _statusText?.Invoke() ?? string.Empty;
        ShowRows();
    }

    private void Localize()
    {
        var chosen = Protocol?.Value ?? CaptureProtocol.Any;
        Protocols = [new(CaptureProtocol.Any, L.T("All")), new(CaptureProtocol.Arp, "ARP"), new(CaptureProtocol.Icmp, "ICMP"), new(CaptureProtocol.Tcp, "TCP"), new(CaptureProtocol.Udp, "UDP")];
        Protocol = Protocols.First(p => p.Value == chosen);
    }

    private void SetStatus(Func<string> text)
    {
        _statusText = text;
        Status = text();
    }

    private CaptureRequest? Request(ICaptureBackend backend)
    {
        if (_network.SelectedAdapter is not { } choice || _services.Platform.Environment.Capture().FindAdapter(choice.Id) is not { } adapter)
        {
            Fail(L.T("Select a network adapter that is present and enabled."));
            return null;
        }

        Ipv4Address? host = null;
        if (Host.Trim().Length > 0)
        {
            if (!Ipv4Address.TryParse(Host.Trim(), out var address))
            {
                Fail(L.T("Enter a valid IPv4 host address."));
                return null;
            }

            host = address;
        }

        bool Number(string text, out int? value)
        {
            value = null;
            if (text.Trim().Length == 0)
            {
                return true;
            }

            if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                return false;
            }

            value = parsed;
            return true;
        }

        if (!Number(PortText, out var port))
        {
            Fail(L.T("The port must be a number from 1 to 65535."));
            return null;
        }

        if (!Number(VlanText, out var vlan))
        {
            Fail(L.T("A VLAN number is from 1 to 4094."));
            return null;
        }

        // A capture belongs to the site it was made on: it goes to the files of the open profile.
        var folder = Path.Combine(_services.Sites.ContentDirectory(_services.Sites.Active.Id), Core.Sites.ProfileFolders.Files, "Captures");
        var name = string.Create(CultureInfo.InvariantCulture, $"capture-{DateTime.Now:yyyyMMdd-HHmmss}{backend.FileExtension}");
        var request = new CaptureRequest
        {
            AdapterId = adapter.Id,
            AdapterName = adapter.Name,
            AdapterMac = adapter.Mac,
            OutputPath = Path.Combine(folder, name),
            Bpf = backend.SupportsExpressions ? Expression.Trim() : string.Empty,
            Protocol = Protocol?.Value ?? CaptureProtocol.Any,
            Host = host,
            Port = port,
            Vlan = vlan,
            MaxDuration = TimeSpan.FromSeconds((double)(Seconds ?? 0)),
            MaxPackets = (int)(MaxPackets ?? 0),
            MaxFileMegabytes = (int)(Megabytes ?? 0),
            SnapLength = HeadersOnly ? 128 : 0,
        };
        if ((request.Problem() ?? backend.ValidateFilter(request)) is { } problem)
        {
            Fail(problem);
            return null;
        }

        return request;
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task StartAsync()
    {
        Fail(null);
        if (Method.Backend is not { } backend || Request(backend) is not { } request)
        {
            return;
        }

        IsRunning = true;
        _discarded = false;
        var stop = _stopRequested = new TaskCompletionSource();
        Reset();
        File = string.Empty;
        try
        {
            SetStatus(() => L.T("Starting..."));
            _run = await backend.StartAsync(request);
            await using (var run = _run)
            {
                while (run.Status.IsRunning && !stop.Task.IsCompleted)
                {
                    await Task.WhenAny(stop.Task, Task.Delay(250));
                    Append(run.TakeNew());
                    var current = run.Status;
                    SetStatus(() => Describe(current));
                }

                var final = await run.StopAsync();
                Append(run.TakeNew());
                if (_discarded)
                {
                    return;
                }

                SetStatus(() => Describe(final));
                if (final.Problem is not null)
                {
                    Fail(final.Problem);
                }

                if (System.IO.File.Exists(request.OutputPath))
                {
                    File = request.OutputPath;
                    if (!backend.IsLive)
                    {
                        await LoadAsync(request.OutputPath);
                    }

                    _services.KeepResult(Core.Sites.ResultMaps.Capture(request.AdapterName, request.OutputPath, _packets.Count, new FileInfo(request.OutputPath).Length));
                }
            }
        }
        catch (Exception ex) when (ex is CaptureException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("Packet capture failed", ex);
            SetStatus(() => L.T("Nothing is being captured."));
            Fail(ex.Message);
        }
        finally
        {
            _run = null;
            _stopRequested = null;
            IsRunning = false;
        }
    }

    private static string Describe(CaptureStatus status)
    {
        var parts = new List<string> { CaptureStatus.Describe(status.Stop), L.F("{0} s", (int)status.Elapsed.TotalSeconds) };
        if (status.Packets is { } packets)
        {
            parts.Add(L.F("{0} packets", packets));
        }

        if (status.Bytes is { } bytes)
        {
            parts.Add(L.F("{0} KB", bytes / 1024));
        }

        if (status.NoLiveView)
        {
            parts.Add(L.T("no live view on this computer: packets appear after stop"));
        }

        if (status.Dropped is > 0)
        {
            parts.Add(L.F("lost: {0}", status.Dropped));
        }

        return string.Join(" | ", parts);
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _stopRequested?.TrySetResult();

    /// <summary>Ends a capture and forgets what is shown, for example when the site changes.</summary>
    public void Clear()
    {
        _discarded = true;
        Stop();
        Reset();
        File = string.Empty;
        SetStatus(() => L.T("Nothing is being captured."));
    }

    /// <summary>Used when the program closes: a running capture is completed.</summary>
    public async Task EndAsync()
    {
        Stop();
        if (_run is { } run)
        {
            await run.StopAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(Idle))]
    private async Task OpenAsync()
    {
        Fail(null);
        if (await _ui.PickOpenFileAsync(L.T("Open a capture file"), L.T("Capture files"), "pcapng;pcap") is { } path)
        {
            Reset();
            File = path;
            await LoadAsync(path);
        }
    }

    private async Task LoadAsync(string path)
    {
        try
        {
            var (packets, truncated) = await Task.Run(() =>
            {
                var content = CaptureFile.Read(path, KeptPackets);
                return (content.Packets.Select((p, i) => PacketDecoder.Decode(p, i + 1)).ToList(), content.Truncated);
            });
            if (File != path)
            {
                return;
            }

            _packets.Clear();
            _packets.AddRange(packets);
            _first = packets.Count > 0 ? packets[0].Time : null;
            ShowRows();
            if (truncated)
            {
                Info(L.F("Only the first {0} packets are shown, or the end of the file is incomplete.", packets.Count));
            }
        }
        catch (Exception ex) when (ex is CaptureFormatException or IOException or UnauthorizedAccessException)
        {
            _services.Log.Error("The capture file could not be read", ex);
            Fail(L.F("The capture file could not be read: {0}", ex is CaptureFormatException ? L.T("it is not a valid capture file.") : ex.Message));
        }
    }

    private void Reset()
    {
        _packets.Clear();
        _first = null;
        SelectedPacket = null;
        (Details, Hex) = ([], string.Empty);
        ShowRows();
    }

    private void Append(IReadOnlyList<CapturedPacket> arrived)
    {
        if (arrived.Count == 0)
        {
            return;
        }

        foreach (var captured in arrived)
        {
            if (_packets.Count >= KeptPackets)
            {
                break;
            }

            var packet = PacketDecoder.Decode(captured, _packets.Count + 1);
            _packets.Add(packet);
            _first ??= packet.Time;
            if (_filter.Matches(packet))
            {
                // While capturing, the newest stay in the table.
                if (Rows.Count >= ShownPackets)
                {
                    Rows.RemoveAt(0);
                }

                Rows.Add(Row(packet));
            }
        }

        Count();
        if (Follow && Rows.Count > 0)
        {
            Follows?.Invoke(Rows[^1]);
        }
    }

    private PacketRow Row(DecodedPacket packet) =>
        new(packet, string.Create(CultureInfo.InvariantCulture, $"{(packet.Time - (_first ?? packet.Time)).TotalSeconds:0.000000}"));

    private void ShowRows()
    {
        Rows.Clear();
        foreach (var packet in _packets.Where(_filter.Matches).Take(ShownPackets))
        {
            Rows.Add(Row(packet));
        }

        Count();
    }

    private void Count() => CountText = _packets.Count == 0 ? string.Empty : L.F("Shown {0} of {1} packets", Rows.Count, _packets.Count);

    partial void OnDisplayTextChanged(string value)
    {
        if (DisplayFilter.TryParse(value, out var filter, out var error))
        {
            Fail(null);
            _filter = filter;
            ShowRows();
        }
        else
        {
            Fail(error);
        }
    }

    partial void OnSelectedPacketChanged(PacketRow? value)
    {
        // A table that is rebuilt reports "nothing selected"; the details of the opened packet stay.
        if (value is not null)
        {
            // Somebody looking at a packet does not want the table to move away from it.
            if (IsRunning)
            {
                Follow = false;
            }

            Details = [.. value.Packet.Layers.Select(l => new PacketSection(l.Name, [.. l.Fields.Select(f => new Field(f.Name, f.Value))]))];
            Hex = value.Packet.HexDump();
        }
    }

    private bool HasFile => File.Length > 0;

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void ShowFolder()
    {
        if (Path.GetDirectoryName(File) is { } folder && _ui.Open(folder) is { } error)
        {
            Fail(error);
        }
    }
}
