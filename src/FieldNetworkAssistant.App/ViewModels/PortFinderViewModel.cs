using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One possible port, with the facts it rests on.</summary>
public sealed record PortCard(string Title, string Confidence, bool IsBest, IReadOnlyList<Field> Facts, string Evidence, string SwitchAddress);

/// <summary>Finds the switch port of a device from the tables already read. Nothing is sent to the network.</summary>
public sealed partial class PortFinderViewModel : PanelViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private (MacAddress Mac, Ipv4Address? Address)? _last;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<PortCard> _cards = [];

    [ObservableProperty]
    private string _result = string.Empty;

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    private string _dataSummary = string.Empty;

    public PortFinderViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        Reload();
    }

    /// <summary>Asks to show a switch on the switches tab.</summary>
    public event EventHandler<string>? SwitchChosen;

    public override void Relocalize()
    {
        base.Relocalize();
        Reload();
    }

    /// <summary>The tables changed: the shown answer is worked out again.</summary>
    public void Reload()
    {
        var snapshots = _services.Infrastructure.Snapshots;
        DataSummary = snapshots.Count == 0
            ? L.T("No switch tables have been read yet. Add switches on the first tab and read them.")
            : L.F("Tables of {0} switch(es), the oldest read {1}.", snapshots.Count, ReportBuilder.Time(snapshots.Min(s => s.CollectedAt)));
        if (_last is var (mac, address))
        {
            Show(mac, address);
        }
    }

    public void Clear()
    {
        _last = null;
        (Query, Result, Notes) = (string.Empty, string.Empty, string.Empty);
        Cards = [];
        Fail(null);
        Reload();
    }

    /// <summary>Finds a device chosen elsewhere in the program.</summary>
    public void Find(MacAddress? mac, Ipv4Address address)
    {
        Query = mac?.ToString() ?? address.ToString();
        Find();
    }

    [RelayCommand]
    private void Find()
    {
        Fail(null);
        var text = Query.Trim();
        MacAddress mac;
        Ipv4Address? address = null;
        if (MacAddress.TryParse(text, out var typed))
        {
            mac = typed;
            address = _services.Inventory.Records.Where(r => r.Mac == typed).OrderByDescending(r => r.LastSeen).Select(r => (Ipv4Address?)r.IpAddress).FirstOrDefault();
        }
        else if (Ipv4Address.TryParse(text, out var wanted))
        {
            address = wanted;
            if (MacOf(wanted) is not { } found)
            {
                _last = null;
                Cards = [];
                Result = Notes = string.Empty;
                Fail(L.F("The MAC address of {0} is not known. Scan or ping it from this network segment first, or enter its MAC address.", wanted));
                return;
            }

            mac = found;
        }
        else
        {
            Fail(L.T("Enter a MAC address or an IPv4 address."));
            return;
        }

        _last = (mac, address);
        Show(mac, address);
    }

    /// <summary>From the device list, or from what Windows already knows about its neighbours. No request is sent.</summary>
    private MacAddress? MacOf(Ipv4Address address)
    {
        var snapshot = _services.Platform.Environment.Capture();
        var index = snapshot.FindAdapter(_network.SelectedAdapter?.Id)?.Index;
        var neighbor = index is { } i ? _services.Platform.Arp.GetNeighbor(i, address)?.Mac : null;
        return neighbor is { IsZero: false } current ? current : _services.Inventory.Find(address, null)?.Mac;
    }

    private void Show(MacAddress mac, Ipv4Address? address)
    {
        var mapping = PortMapper.Find(mac, _services.Infrastructure.Snapshots, address);
        var device = _services.Inventory.Records.Where(r => r.Mac == mac).OrderByDescending(r => r.LastSeen).FirstOrDefault();
        var name = string.Join(", ", new[] { mac.ToString(), address?.ToString(), device?.Description is { Length: > 0 } d ? d : device?.HostName }.Where(v => !string.IsNullOrEmpty(v)));
        Result = mapping.Best is { } best
            ? L.F("{0}: port {1} of {2} ({3}).", name, best.PortName, best.Switch.DisplayName, ConfidenceName(best.Confidence))
            : mapping.Candidates.Count == 0 ? L.F("{0}: no port found.", name)
            : L.F("{0}: the port cannot be named with certainty. Possible places are listed below.", name);
        Notes = string.Join(Environment.NewLine, mapping.Notes);
        Cards = mapping.Candidates.Select(c => Card(c, c == mapping.Best)).ToList();
        _services.KeepResult(Core.Sites.ResultMaps.PortSearch(mac.ToString(), mapping.Candidates));
    }

    private PortCard Card(PortCandidate candidate, bool isBest)
    {
        var facts = new List<Field>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                facts.Add(new(label, value));
            }
        }

        var port = candidate.Interface;
        Add(L.T("Switch"), $"{candidate.Switch.DisplayName} ({candidate.Switch.Address})");
        Add(L.T("Port"), candidate.PortName);
        Add(L.T("Port description"), port?.Alias);
        Add("VLAN", string.Join(", ", candidate.Vlans));
        Add(L.T("Link"), port is null ? null : $"{SwitchesViewModel.LinkState(port)} {SwitchesViewModel.Speed(port.SpeedBitsPerSecond)}".Trim());
        Add(L.T("Member ports"), string.Join(", ", candidate.Members));
        Add(L.T("Behind the port"), candidate.Beyond?.DisplayName);
        var power = candidate.IfIndex is { } index ? PoeDiagnostics.Analyze(candidate.Switch).Ports.Where(p => p.IfIndex == index).Take(2).ToList() : [];
        if (power is [var supply])
        {
            Add("PoE", string.Join(", ", new[]
            {
                PoeDiagnostics.StateName(supply.State),
                supply.Class is { } c ? L.F("class {0}", c) : null,
                supply.Consumption.Watts is not null ? supply.Consumption.ToString() : null,
                supply.InterfaceInferred ? supply.Mapping : null,
            }.Where(v => v is not null)));
        }

        return new PortCard(
            $"{candidate.Switch.DisplayName} | {candidate.PortName}",
            ConfidenceName(candidate.Confidence),
            isBest,
            facts,
            string.Join(Environment.NewLine, candidate.Evidence.Select(e => "• " + e)),
            candidate.Switch.Address);
    }

    public static string ConfidenceName(PortConfidence confidence) => confidence switch
    {
        PortConfidence.Confirmed => L.T("confirmed by the device"),
        PortConfidence.High => L.T("high confidence"),
        PortConfidence.Medium => L.T("medium confidence"),
        _ => L.T("low confidence: leads further"),
    };

    [RelayCommand]
    private void ShowSwitch(string address) => SwitchChosen?.Invoke(this, address);
}
