using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Topology;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record LinkRow(string Neighbor, string Ports, string Class, string Source, string NodeId);

/// <summary>The network as a drawing, built from the tables read from switches and from the device list.</summary>
public sealed partial class TopologyViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private readonly IUserInterface _ui;
    private TopologyGraph _all = TopologyGraph.Empty;
    private bool _stale = true;
    private bool _shown;
    private int _version;

    [ObservableProperty]
    private TopologyGraph? _graph;

    [ObservableProperty]
    private LayoutResult? _arrangement;

    [ObservableProperty]
    private string? _selectedId;

    [ObservableProperty]
    private IReadOnlySet<string>? _matches;

    [ObservableProperty]
    private double _zoom = 1;

    [ObservableProperty]
    private int _fitRequest;

    [ObservableProperty]
    private bool _showConfirmed = true;

    [ObservableProperty]
    private bool _showNeighbor = true;

    [ObservableProperty]
    private bool _showSnmp = true;

    [ObservableProperty]
    private bool _showInferred = true;

    [ObservableProperty]
    private bool _showUnknown = true;

    [ObservableProperty]
    private bool _endDevices = true;

    [ObservableProperty]
    private bool _unconnected;

    [ObservableProperty]
    private string _search = string.Empty;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _selectedTitle = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Field> _selectedFacts = [];

    [ObservableProperty]
    private IReadOnlyList<LinkRow> _selectedLinks = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(CanShowSwitch))]
    [NotifyPropertyChangedFor(nameof(CanShowDevice))]
    [NotifyPropertyChangedFor(nameof(CanFindPort))]
    private TopologyNode? _selected;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    private bool _hasData;

    public TopologyViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _ui = ui;
        _network = network;
        services.Inventory.Changed += (_, _) => OnUi(Invalidate);
        services.Infrastructure.Changed += (_, _) => OnUi(Invalidate);
    }

    public override string Title => L.T("Topology");

    public override string Icon => "M9,3H15V8H13V11H19V16H21V21H15V16H17V13H7V16H9V21H3V16H5V11H11V8H9Z";

    public bool HasSelection => Selected is not null;

    public bool CanShowSwitch => Selected?.SnapshotAddress is not null;

    public bool CanShowDevice => Selected?.DeviceId is not null;

    public bool CanFindPort => Selected is { Mac: not null, SnapshotAddress: null };

    /// <summary>Set by the main window: navigation to other pages.</summary>
    public Action<string>? ShowSwitchPage { get; set; }

    public Action<Guid>? ShowDevicePage { get; set; }

    public Action<MacAddress?, Ipv4Address>? FindPortPage { get; set; }

    /// <summary>Whether the page is the visible one; the drawing is only rebuilt then.</summary>
    public bool IsShown
    {
        get => _shown;
        set
        {
            _shown = value;
            if (value && _stale)
            {
                _ = RefreshAsync();
            }
        }
    }

    private void Invalidate()
    {
        _stale = true;
        if (_shown)
        {
            _ = RefreshAsync();
        }
    }

    public override void Relocalize()
    {
        base.Relocalize();
        Invalidate();
    }

    public void Clear()
    {
        _all = TopologyGraph.Empty;
        (Graph, Arrangement, SelectedId, Matches) = (null, null, null, null);
        Search = string.Empty;
        HasData = false;
        Invalidate();
    }

    private LocalComputer Computer()
    {
        var snapshot = _services.Platform.Environment.Capture();
        var adapter = snapshot.FindAdapter(_network.SelectedAdapter?.Id);
        MacAddress? accessPoint = null;
        string? network = null;
        if (adapter is not null && adapter.Kind == AdapterKind.Wireless)
        {
            try
            {
                var wireless = _services.Platform.Wireless.Query(adapter.Id, _services.Settings.Current.ReadWirelessNetworkName);
                (accessPoint, network) = (wireless.Bssid, wireless.Ssid);
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _services.Log.Error("Wi-Fi information could not be read", ex);
            }
        }

        var address = adapter?.Addresses.Where(a => !a.IsLinkLocal).OrderBy(a => a.Origin != AddressOrigin.Dhcp).FirstOrDefault();
        return new LocalComputer(System.Environment.MachineName)
        {
            Address = address?.Address.ToString(),
            Mac = adapter?.Mac,
            Gateway = adapter?.Gateways.Count > 0 ? adapter.Gateways[0].ToString() : null,
            AccessPoint = accessPoint,
            Network = network,
        };
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        _stale = false;
        var version = ++_version;
        var switches = _services.Infrastructure.Snapshots;
        var devices = _services.Inventory.Records;
        var input = new TopologyInput { Switches = switches, Devices = devices, Computer = Computer(), Vendor = _services.VendorName };
        try
        {
            var built = await Task.Run(() => TopologyBuilder.Build(input));
            if (version != _version)
            {
                return;
            }

            _all = built;
            await ArrangeAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            _services.Log.Error("The topology could not be built", ex);
            Fail(L.F("The topology could not be built: {0}", ex.Message));
        }
    }

    private IReadOnlySet<LinkClass> Classes()
    {
        var classes = new HashSet<LinkClass>();
        void Add(bool shown, LinkClass value)
        {
            if (shown)
            {
                classes.Add(value);
            }
        }

        Add(ShowConfirmed, LinkClass.Confirmed);
        Add(ShowNeighbor, LinkClass.Neighbor);
        Add(ShowSnmp, LinkClass.Snmp);
        Add(ShowInferred, LinkClass.Inferred);
        Add(ShowUnknown, LinkClass.Unknown);
        return classes;
    }

    private async Task ArrangeAsync()
    {
        var version = _version;
        var filtered = _all.Filter(Classes(), EndDevices, Unconnected);
        var layout = await Task.Run(() => TopologyLayout.Arrange(filtered));
        if (version != _version)
        {
            return;
        }

        Graph = filtered;
        Arrangement = layout;
        HasData = filtered.Nodes.Count > 0;
        if (SelectedId is not null && filtered.Node(SelectedId) is null)
        {
            SelectedId = null;
        }

        ShowSelection();
        ShowMatches();
        var hidden = _all.Nodes.Count - filtered.Nodes.Count;
        Summary = _services.Infrastructure.Snapshots.Count == 0
            ? L.T("No switch tables have been read: only this computer and the device list are shown, without cabling. Read switches on the Infrastructure page.")
            : L.F("Devices: {0}, links: {1}, hidden by the filters: {2}. Oldest switch data: {3}.", filtered.Nodes.Count, filtered.Edges.Count, hidden,
                _all.OldestData is { } oldest ? ReportBuilder.Time(oldest) : "-");
    }

    partial void OnShowConfirmedChanged(bool value) => _ = ArrangeAsync();

    partial void OnShowNeighborChanged(bool value) => _ = ArrangeAsync();

    partial void OnShowSnmpChanged(bool value) => _ = ArrangeAsync();

    partial void OnShowInferredChanged(bool value) => _ = ArrangeAsync();

    partial void OnShowUnknownChanged(bool value) => _ = ArrangeAsync();

    partial void OnEndDevicesChanged(bool value) => _ = ArrangeAsync();

    partial void OnUnconnectedChanged(bool value) => _ = ArrangeAsync();

    partial void OnSearchChanged(string value) => ShowMatches();

    partial void OnSelectedIdChanged(string? value) => ShowSelection();

    private void ShowMatches()
    {
        var text = Search.Trim();
        if (text.Length == 0 || Graph is null)
        {
            Matches = null;
            return;
        }

        var found = Graph.Nodes.Where(n => n.Matches(text)).Select(n => n.Id).ToList();
        Matches = found.ToHashSet();
        if (found.Count > 0)
        {
            SelectedId = found[0];
            Fail(null);
        }
        else
        {
            Info(L.F("Nothing in the drawing matches '{0}'.", text));
        }
    }

    private void ShowSelection()
    {
        var node = SelectedId is null ? null : Graph?.Node(SelectedId);
        Selected = node;
        if (node is null || Graph is null)
        {
            SelectedTitle = string.Empty;
            (SelectedFacts, SelectedLinks) = ([], []);
            return;
        }

        SelectedTitle = node.Label;
        var facts = new List<Field>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                facts.Add(new(label, value));
            }
        }

        Add(L.T("Type"), TopologyGraph.KindName(node.Kind));
        Add(L.T("IP address"), node.Address);
        Add("MAC", node.Mac?.ToString());
        Add(L.T("Vendor"), node.Vendor is { } vendor ? L.T(vendor) : null);
        Add(L.T("Model"), node.Model);
        SelectedFacts = facts;
        SelectedLinks = Graph.Edges.Where(e => e.Touches(node.Id)).Select(e =>
        {
            var forward = e.From == node.Id;
            var other = Graph.Node(forward ? e.To : e.From)!;
            var (mine, theirs) = forward ? (e.FromPort, e.ToPort) : (e.ToPort, e.FromPort);
            return new LinkRow(
                other.Label,
                string.Join(" -> ", new[] { mine ?? "?", theirs ?? "?" }) + (e.Vlans.Count > 0 ? "  VLAN " + string.Join(", ", e.Vlans) : string.Empty),
                TopologyGraph.ClassName(e.Class),
                string.Join(Environment.NewLine, e.Sources),
                other.Id);
        }).OrderBy(l => l.Neighbor, StringComparer.OrdinalIgnoreCase).ToList();
    }

    [RelayCommand]
    private void Select(string id) => SelectedId = id;

    [RelayCommand]
    private void ZoomIn() => Zoom = Math.Min(TopologyCanvas.MaxZoom, Zoom * 1.25);

    [RelayCommand]
    private void ZoomOut() => Zoom = Math.Max(TopologyCanvas.MinZoom, Zoom / 1.25);

    [RelayCommand]
    private void Fit() => FitRequest++;

    [RelayCommand]
    private void ShowSwitch()
    {
        if (Selected?.SnapshotAddress is { } address)
        {
            ShowSwitchPage?.Invoke(address);
        }
    }

    [RelayCommand]
    private void ShowDevice()
    {
        if (Selected?.DeviceId is { } id)
        {
            ShowDevicePage?.Invoke(id);
        }
    }

    [RelayCommand]
    private void FindPort()
    {
        if (Selected is { Mac: { } mac } node)
        {
            FindPortPage?.Invoke(mac, Ipv4Address.TryParse(node.Address, out var address) ? address : default);
        }
    }

    /// <param name="format">"svg", "json" or "csv". What is shown is what is written.</param>
    [RelayCommand(CanExecute = nameof(HasData))]
    private async Task ExportAsync(string format)
    {
        Fail(null);
        if (Graph is not { } graph || Arrangement is not { } layout)
        {
            return;
        }

        var name = string.Create(CultureInfo.InvariantCulture, $"topology-{DateTime.Now:yyyyMMdd-HHmm}");
        if (await _ui.PickSaveFileAsync(L.T("Export the topology"), name, format.ToUpperInvariant(), format) is not { } path)
        {
            return;
        }

        try
        {
            var bytes = format switch
            {
                "svg" => Encoding.UTF8.GetBytes(TopologyExport.Svg(graph, layout)),
                "json" => Encoding.UTF8.GetBytes(TopologyExport.Json(graph)),
                _ => CsvExport.Encode(TopologyExport.Csv(graph)),
            };
            File.WriteAllBytes(path, bytes);
            Info(L.F("Saved to {0}", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(L.F("Could not save: {0}", ex.Message));
        }
    }
}
