using FieldNetworkAssistant.Core.Logging;
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class RouteRow(RouteView view)
{
    public RouteView View => view;

    public string Destination => view.Route.Destination.Network.ToString();

    /// <summary>Numeric order: by network address, then by prefix.</summary>
    public ulong DestinationSort => ((ulong)view.Route.Destination.Network.Value << 8) | (uint)view.Route.Destination.PrefixLength;

    public int Prefix => view.Route.Destination.PrefixLength;

    public string Netmask => view.Route.Destination.Mask.ToString();

    public string Gateway => view.Route.NextHop == Ipv4Address.Any ? L.T("On-link") : view.Route.NextHop.ToString();

    public string Interface => view.InterfaceName;

    public string InterfaceAddress => view.InterfaceAddress?.ToString() ?? string.Empty;

    public long Metric => view.EffectiveMetric;

    public string Kind => RouteAnalysis.Describe(view.Kind);

    public string Origin => RouteAnalysis.DescribeProtocol(view.Route.Protocol);

    public string State => !view.InterfaceConnected ? L.T("Not connected")
        : !view.HasAlternatives ? L.T("Active")
        : view.Preferred ? L.T("Preferred") : L.T("Alternative");

    public string MetricDetail => view.Route.InterfaceMetric is { } own
        ? string.Create(CultureInfo.InvariantCulture, $"{view.Route.RouteMetric} + {own}")
        : view.Route.RouteMetric.ToString(CultureInfo.InvariantCulture);

    public bool IsDefault => view.Kind == RouteKind.Default;
}

/// <summary>The Windows route table, for reading. The program has no way to change routes.</summary>
public sealed partial class RoutesViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private IReadOnlyList<RouteView> _all = [];
    private int _version;

    [ObservableProperty]
    private string _filter = string.Empty;

    [ObservableProperty]
    private bool _selectedInterfaceOnly;

    [ObservableProperty]
    private bool _defaultOnly;

    [ObservableProperty]
    private string _countText = string.Empty;

    public RoutesViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        network.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkViewModel.SelectedAdapter))
            {
                OnUi(Apply);
            }
        };
        services.Platform.Environment.Changed += (_, _) => OnUi(() =>
        {
            if (IsShown)
            {
                _ = RefreshAsync();
            }
        });
    }

    public override string Title => L.T("Route table");

    public override string Icon => "M3,11H11V3L15,7L11,11H21V13H11L15,17L11,21V13H3Z";

    public NetworkViewModel Network => _network;

    /// <summary>Set by the main window: network changes are only followed while the page is visible.</summary>
    public bool IsShown { get; set; }

    public ObservableCollection<RouteRow> Rows { get; } = [];

    public override void Activate() => _ = RefreshAsync();

    public override void Relocalize()
    {
        base.Relocalize();
        _ = RefreshAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var version = ++_version;
        try
        {
            var views = await Task.Run(() => RouteAnalysis.Build(_services.Platform.Routes.Read(), _services.Platform.Environment.Capture()));
            if (version != _version)
            {
                return;
            }

            _all = views;
            Apply();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("The route table could not be read", ex);
            Fail(L.F("The route table could not be read: {0}", ex.Message));
        }
    }

    partial void OnFilterChanged(string value) => Apply();

    partial void OnSelectedInterfaceOnlyChanged(bool value) => Apply();

    partial void OnDefaultOnlyChanged(bool value) => Apply();

    private void Apply()
    {
        var terms = Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var selected = _network.SelectedAdapter?.Id;
        var rows = _all
            .Where(v => !DefaultOnly || v.Kind == RouteKind.Default)
            .Where(v => !SelectedInterfaceOnly || string.Equals(v.InterfaceId, selected, StringComparison.OrdinalIgnoreCase))
            .Select(v => new RouteRow(v))
            .Where(r => terms.All(t => string.Join(' ', $"{r.Destination}/{r.Prefix}", r.Netmask, r.Gateway, r.Interface, r.InterfaceAddress, r.Kind, r.Origin, r.State)
                .Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Rows.Clear();
        foreach (var row in rows)
        {
            Rows.Add(row);
        }

        var defaults = _all.Count(v => v.Kind == RouteKind.Default);
        CountText = L.F("Routes shown: {0} of {1}. Default routes: {2}.", rows.Count, _all.Count, defaults);
    }
}
