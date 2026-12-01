using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Core.Wireless;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>
/// Everything the computer can work through, at a glance: one tile for each interface with its settings and traffic,
/// and the state of the open profile. Reads only.
/// </summary>
public sealed partial class DashboardViewModel : PageViewModel
{
    private const int SampleSeconds = 2;

    /// <summary>Samples after which settings and Wi-Fi signal are read again although nothing announced a change.</summary>
    private const int SamplesPerRefresh = 5;

    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(SampleSeconds) };
    private int _version;
    private int _samples;
    private bool _sampling;
    private bool _shown;

    [ObservableProperty]
    private IReadOnlyList<Field> _site = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _inventory = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _lastScan = [];

    [ObservableProperty]
    private string _configurationText = string.Empty;

    public DashboardViewModel(AppServices services, MainViewModel main)
    {
        _services = services;
        _main = main;
        services.Inventory.Changed += (_, _) => OnUi(() => ShowInventory());
        services.Sites.Changed += (_, _) => OnUi(() => _ = RefreshAsync());
        main.Network.SnapshotChanged += (_, _) =>
        {
            if (IsShown)
            {
                OnUi(() => _ = RefreshAsync());
            }
        };
        main.Network.PropertyChanged += (_, e) =>
        {
            // The network page keeps this text in the current language.
            if (e.PropertyName == nameof(NetworkViewModel.ConfigurationStatus))
            {
                OnUi(() => ConfigurationText = main.Network.ConfigurationStatus);
            }

            if (e.PropertyName == nameof(NetworkViewModel.SelectedAdapter))
            {
                OnUi(ShowSelection);
            }
        };
        ConfigurationText = main.Network.ConfigurationStatus;
        _timer.Tick += async (_, _) =>
        {
            if (++_samples % SamplesPerRefresh == 0)
            {
                await RefreshAsync();
            }

            await SampleTrafficAsync();
        };
    }

    public override string Title => L.T("Dashboard");

    public override string Icon => "M3,3H11V13H3Z M13,3H21V9H13Z M13,11H21V21H13Z M3,15H11V21H3Z";

    public ObservableCollection<InterfaceTile> Interfaces { get; } = [];

    /// <summary>Whether the page is the visible one; traffic is only measured then.</summary>
    public bool IsShown
    {
        get => _shown;
        set
        {
            if (_shown == value)
            {
                return;
            }

            _shown = value;
            if (value)
            {
                _timer.Start();
            }
            else
            {
                _timer.Stop();
                foreach (var tile in Interfaces)
                {
                    tile.Forget();
                }
            }
        }
    }

    public override void Activate() => _ = ShowAsync();

    public override void Relocalize()
    {
        base.Relocalize();
        foreach (var tile in Interfaces)
        {
            tile.Forget();
        }

        _ = ShowAsync();
    }

    private async Task ShowAsync()
    {
        await RefreshAsync();
        await SampleTrafficAsync();
    }

    public async Task RefreshAsync()
    {
        var version = ++_version;
        var readName = _services.Settings.Current.ReadWirelessNetworkName;
        try
        {
            var (adapters, last) = await Task.Run(() =>
            {
                var found = _services.Platform.Environment.Capture().Adapters
                    .Where(Usable)
                    .OrderByDescending(a => a.IsLinkUp)
                    .ThenBy(a => a.Category)
                    .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(a => (
                        Adapter: a,
                        Lease: a.DhcpEnabled ? _services.Platform.DhcpInfo.Read(a) : null,
                        Wireless: a.Category == InterfaceCategory.WiFi && a.IsLinkUp ? Wireless(a, readName) : null))
                    .ToList();
                return (found, _services.Sites.Scans(_services.Sites.Active.Id).LoadAll().FirstOrDefault());
            });
            var owned = await _services.Platform.Broker.GetOwnedAsync();
            if (version != _version)
            {
                return;
            }

            for (var i = 0; i < adapters.Count; i++)
            {
                var (adapter, lease, wireless) = adapters[i];
                var tile = Interfaces.FirstOrDefault(t => t.Id == adapter.Id);
                if (tile is null)
                {
                    Interfaces.Insert(Math.Min(i, Interfaces.Count), tile = new InterfaceTile(adapter.Id));
                }
                else if (Interfaces.IndexOf(tile) != i && i < Interfaces.Count)
                {
                    Interfaces.Move(Interfaces.IndexOf(tile), i);
                }

                Show(tile, adapter, lease, wireless, owned);
            }

            while (Interfaces.Count > adapters.Count)
            {
                Interfaces.RemoveAt(Interfaces.Count - 1);
            }

            ShowSelection();
            ShowSite();
            ShowInventory();
            ShowLastScan(last);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("The overview could not be read", ex);
            Fail(L.F("Network state could not be read: {0}", ex.Message));
        }
    }

    /// <summary>Reads the byte counters; the rates are those since the previous reading.</summary>
    public async Task SampleTrafficAsync()
    {
        if (_sampling)
        {
            return;
        }

        _sampling = true;
        try
        {
            var counters = await Task.Run(_services.Platform.Environment.ReadTraffic);
            var now = System.Environment.TickCount64;
            foreach (var tile in Interfaces)
            {
                tile.Measure(counters.TryGetValue(tile.Id, out var found) ? found : null, now);
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or System.Net.NetworkInformation.NetworkInformationException)
        {
            _services.Log.Error("Traffic counters could not be read", ex);
        }
        finally
        {
            _sampling = false;
        }
    }

    /// <summary>
    /// Wired and Wi-Fi adapters whether or not they are connected; software adapters only while they carry an address,
    /// so that the many helpers of Windows do not fill the page.
    /// </summary>
    private static bool Usable(AdapterSnapshot adapter) => adapter.Category switch
    {
        InterfaceCategory.Loopback => false,
        InterfaceCategory.Ethernet or InterfaceCategory.UsbEthernet or InterfaceCategory.WiFi => true,
        _ => adapter.IsLinkUp && adapter.Addresses.Any(a => !a.IsLinkLocal),
    };

    private WirelessInfo? Wireless(AdapterSnapshot adapter, bool readName)
    {
        try
        {
            return _services.Platform.Wireless.Query(adapter.Id, readName);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _services.Log.Error("Wi-Fi information could not be read", ex);
            return null;
        }
    }

    private static void Show(InterfaceTile tile, AdapterSnapshot adapter, DhcpLeaseDetails? lease, WirelessInfo? wireless, IReadOnlyList<OwnedAddress> owned)
    {
        tile.Name = adapter.Name;
        tile.Kind = InterfaceClassifier.Describe(adapter.Category);
        tile.Hardware = adapter.Description;
        tile.IsUp = adapter.IsLinkUp;
        tile.State = adapter.IsLinkUp ? L.T("Connected")
            : !adapter.IsUp && adapter.MediaConnected ? L.T("Down")
            : adapter.Category == InterfaceCategory.WiFi ? L.T("Not connected") : L.T("Cable disconnected");

        var fields = new List<Field>();
        if (wireless is { IsAvailable: true })
        {
            if (wireless.Ssid is { Length: > 0 } name)
            {
                fields.Add(new(L.T("Network name"), name));
            }

            var signal = new[]
            {
                wireless.SignalPercent is { } percent ? string.Create(CultureInfo.InvariantCulture, $"{percent}%") : null,
                wireless.RssiDbm is { } dbm ? L.F("{0} dBm", dbm) : null,
                wireless.Channel is { } channel ? L.F("channel {0}", channel) : null,
            }.Where(t => t is not null).ToList();
            if (signal.Count > 0)
            {
                fields.Add(new(L.T("Signal"), string.Join(", ", signal)));
            }
        }

        if (adapter.IsLinkUp)
        {
            var dhcp = DhcpInspector.Inspect(adapter, lease, DateTimeOffset.Now);
            fields.Add(new(L.T("IPv4 addresses"), adapter.Addresses.Count == 0
                ? L.T("None")
                : string.Join(System.Environment.NewLine, adapter.Addresses.Select(a => NetworkViewModel.Describe(a, OwnershipRules.IsOwned(owned, adapter.Id, a))))));
            fields.Add(new(L.T("Gateway"), adapter.Gateways.Count == 0 ? L.T("None") : string.Join(", ", adapter.Gateways)));
            fields.Add(new("DNS", adapter.DnsServers.Count == 0 ? L.T("None") : string.Join(", ", adapter.DnsServers)));
            fields.Add(new("DHCP", DhcpInspector.Describe(dhcp.Status)));
            if (dhcp.LeaseUnlimited)
            {
                fields.Add(new(L.T("Lease expires"), L.T("Never (unlimited lease)")));
            }
            else if (dhcp.LeaseExpires is { } expires)
            {
                fields.Add(new(L.T("Lease expires"), ReportBuilder.Time(expires)));
            }

            if (adapter.LinkSpeedBitsPerSecond > 0)
            {
                fields.Add(new(L.T("Link speed"), L.F("{0:N0} Mbit/s", adapter.LinkSpeedBitsPerSecond / 1_000_000)));
            }
        }
        else
        {
            fields.Add(new("DHCP", adapter.DhcpEnabled ? L.T("Enabled") : L.T("Disabled (static)")));
        }

        if (adapter.Mac is { } mac)
        {
            fields.Add(new("MAC", mac.ToString()!));
        }

        // The same text is not replaced, so that a selected value stays selected.
        if (!tile.Facts.SequenceEqual(fields))
        {
            tile.Facts = fields;
        }
    }

    private void ShowSelection()
    {
        var selected = _main.Network.SelectedAdapter?.Id;
        foreach (var tile in Interfaces)
        {
            tile.IsSelected = string.Equals(tile.Id, selected, StringComparison.OrdinalIgnoreCase);
            tile.IsSelectable = _main.Network.Adapters.Any(a => string.Equals(a.Id, tile.Id, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Makes an interface the one the tools work through. Nothing on the computer is changed.</summary>
    [RelayCommand]
    private void Use(InterfaceTile tile)
    {
        if (_main.Network.Adapters.FirstOrDefault(a => string.Equals(a.Id, tile.Id, StringComparison.OrdinalIgnoreCase)) is { } choice)
        {
            _main.Network.SelectedAdapter = choice;
        }

        ShowSelection();
    }

    private void ShowSite()
    {
        var site = _services.Sites.Active;
        var fields = new List<Field> { new(L.T("Name"), SiteManager.DisplayName(site)) };
        if (site.Description.Length > 0)
        {
            fields.Add(new(L.T("Description"), site.Description));
        }

        fields.Add(new(L.T("Subnets selected"), _services.Settings.Current.Profiles.Count(p => p.Enabled).ToString(CultureInfo.InvariantCulture)));
        Site = fields;
    }

    private void ShowInventory()
    {
        var records = _services.Inventory.Records;
        var fields = new List<Field>
        {
            new(L.T("Devices"), records.Count.ToString(CultureInfo.InvariantCulture)),
            new(L.T("Favorites"), records.Count(r => r.IsFavorite).ToString(CultureInfo.InvariantCulture)),
        };
        fields.AddRange(records
            .Where(r => r.Fingerprint is { TypeId: not FingerprintEngine.Unknown })
            .GroupBy(r => r.Fingerprint!.TypeId)
            .OrderByDescending(g => g.Count())
            .Take(6)
            .Select(g => new Field(_services.Fingerprint.CategoryName(g.Key), L.F("{0} (by guess)", g.Count()))));
        Inventory = fields;
    }

    private void ShowLastScan(ScanSnapshot? scan) => LastScan = scan is null
        ? [new(L.T("Last scan"), L.T("No scans yet."))]
        :
        [
            new(L.T("Started"), ReportBuilder.Time(scan.Taken)),
            new(L.T("Subnet"), scan.Subnet.ToString()),
            new(L.T("Interface"), scan.InterfaceName),
            new(L.T("Devices detected"), scan.Hosts.Count.ToString(CultureInfo.InvariantCulture)),
        ];
}
