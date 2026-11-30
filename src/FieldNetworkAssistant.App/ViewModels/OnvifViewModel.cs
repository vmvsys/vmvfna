using FieldNetworkAssistant.Core.Logging;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class OnvifRow(OnvifDevice device) : ObservableObject
{
    public OnvifDevice Device { get; private set; } = device;

    public MacAddress? Mac { get; set; }

    public string? Vendor { get; set; }

    public OnvifDetails? Details { get; set; }

    public string Address => Device.Address.ToString();

    public uint AddressSort => Device.Address.Value;

    public string Name => Device.Name ?? string.Empty;

    public string Model => Details?.Model ?? Device.Hardware ?? string.Empty;

    public string Manufacturer => Details?.Manufacturer ?? string.Empty;

    public string MacText => Mac?.ToString() ?? string.Empty;

    public string Types => string.Join(", ", Device.Types);

    public void Update(OnvifDevice value)
    {
        Device = value;
        Refresh();
    }

    public void Refresh() => OnPropertyChanged(string.Empty);

    /// <summary>What is known about the device, in the form kept in the inventory.</summary>
    public OnvifFacts Facts() => new()
    {
        EndpointReference = Device.EndpointReference,

        // The address that can actually be used comes first.
        XAddrs = Device.XAddrs.OrderByDescending(x => x == Device.ServiceUrl).ToList(),
        Types = Device.Types,
        Scopes = Device.Scopes,
        Name = Device.Name,
        Hardware = Device.Hardware,
        Manufacturer = Details?.Manufacturer,
        Model = Details?.Model,
        FirmwareVersion = Details?.FirmwareVersion,
        SerialNumber = Details?.SerialNumber,
        Services = Details?.Services ?? [],
        Capabilities = Details?.Capabilities ?? [],
        DetailsRequireCredentials = Details?.Information == OnvifAccess.NotAuthorized,
        Discovered = Device.Discovered,
    };
}

public sealed partial class OnvifViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly DeviceActions _actions;
    private readonly NetworkViewModel _network;
    private readonly DispatcherTimer _clock;
    private readonly Stopwatch _elapsed = new();
    private CancellationTokenSource? _stop;
    private Func<string>? _statusText;
    private double _duration = 5;

    [ObservableProperty]
    private decimal? _seconds = 5;

    [ObservableProperty]
    private string _directAddress = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(ReadDetailsCommand))]
    private OnvifRow? _selected;

    [ObservableProperty]
    private IReadOnlyList<Field> _selectedFields = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadDetailsCommand))]
    private bool _isReading;

    [ObservableProperty]
    private string? _actionResult;

    public OnvifViewModel(AppServices services, DeviceActions actions, NetworkViewModel network)
    {
        _services = services;
        _actions = actions;
        _network = network;
        Credentials = new CredentialInput(services.Platform.Credentials);
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _clock.Tick += (_, _) => Progress = Math.Min(100, _elapsed.Elapsed.TotalSeconds / _duration * 100);
        SetStatus(() => L.T("Press Start to search for ONVIF devices."));
    }

    public override string Title => L.T("ONVIF discovery");

    public override string Icon => "M12,4A8,8 0 0 0 4,12H6A6,6 0 0 1 12,6Z M12,8A4,4 0 0 0 8,12H10A2,2 0 0 1 12,10Z M12,11A1.5,1.5 0 1 0 12.01,11Z M20,12A8,8 0 0 1 12,20V18A6,6 0 0 0 18,12Z M16,12A4,4 0 0 1 12,16V14A2,2 0 0 0 14,12Z";

    public NetworkViewModel Network => _network;

    public CredentialInput Credentials { get; }

    public ObservableCollection<OnvifRow> Devices { get; } = [];

    public bool HasSelection => Selected is not null;

    private bool CanStart => !IsRunning;

    public override void Relocalize()
    {
        base.Relocalize();
        Status = _statusText?.Invoke() ?? string.Empty;
        ActionResult = null;
        ShowSelected();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        Fail(null);
        ActionResult = null;
        var snapshot = _services.Platform.Environment.Capture();
        var adapter = snapshot.FindAdapter(_network.SelectedAdapter?.Id);
        var (source, problem) = Interfaces.PrimaryAddress(adapter);
        System.Net.IPEndPoint? direct = null;
        if (problem is null && DirectAddress.Trim().Length > 0)
        {
            if (!Ipv4Address.TryParse(DirectAddress, out var target) || !target.IsAssignableUnicast)
            {
                problem = L.T("Enter a valid IPv4 host address.");
            }
            else
            {
                var (choice, refusal) = Interfaces.SourceFor(_services, _network, target);
                (source, problem) = (choice.Source, refusal);
                direct = new System.Net.IPEndPoint(target.ToIPAddress(), WsDiscovery.Port);
            }
        }

        // The whole network is searched from every subnet of the interface, since a device answers on its own subnet.
        var sources = direct is not null || problem is not null
            ? [source ?? default]
            : adapter!.Addresses.Where(a => a.State is DadState.Preferred or DadState.Deprecated).Select(a => a.Address).Take(16).ToList();
        if (problem is not null)
        {
            Fail(problem);
            return;
        }

        Devices.Clear();
        Selected = null;
        _duration = Math.Clamp((double)(Seconds ?? 5), 1, 60);
        Progress = 0;
        IsRunning = true;
        var name = adapter!.Name;
        SetStatus(() => L.F("Searching through '{0}'...", name));
        using var stop = new CancellationTokenSource();
        _stop = stop;
        _elapsed.Restart();
        _clock.Start();
        try
        {
            var runs = sources.Select(from => Task.Run(() => _services.Discovery.DiscoverAsync(
                new DiscoveryOptions
                {
                    Source = from,
                    Duration = TimeSpan.FromSeconds(_duration),
                    Destination = direct ?? _services.Platform.DiscoveryDestination ?? new DiscoveryOptions { Source = from }.Destination,
                },
                device => OnUi(() => Found(device, adapter.Index)),
                stop.Token))).ToList();
            // One address that cannot send (just removed, for example) must not hide the answers to the others.
            try
            {
                await Task.WhenAll(runs);
            }
            catch (System.Net.Sockets.SocketException ex) when (runs.Any(r => r.IsCompletedSuccessfully))
            {
                _services.Log.Error("ONVIF probes could not be sent from one address", ex);
                Fail(L.F("The search could not be sent: {0}", ex.Message));
            }

            foreach (var device in runs.Where(r => r.IsCompletedSuccessfully).SelectMany(r => r.Result.Devices))
            {
                Found(device, adapter.Index);
            }

            var cancelled = stop.IsCancellationRequested;
            if (!cancelled)
            {
                KeepResults(direct is null ? name : $"{name} {direct.Address}");
            }

            SetStatus(() => (cancelled ? L.T("Search stopped.") + " " : L.T("Search finished.") + " ") + L.F("Devices found: {0}.", Devices.Count)
                + (Devices.Count == 0 ? " " + L.T("Devices on another VLAN, behind client isolation or blocked by a firewall cannot answer. A single address can be probed directly.") : string.Empty));
            Progress = 100;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _services.Log.Error("ONVIF discovery failed", ex);
            SetStatus(() => L.T("Search failed."));
            Fail(L.F("The search could not be sent: {0}", ex.Message));
        }
        finally
        {
            _clock.Stop();
            _stop = null;
            IsRunning = false;
        }
    }

    private void KeepResults(string subject, IEnumerable<OnvifRow>? rows = null) =>
        _services.KeepResult(Core.Sites.ResultMaps.Onvif(subject, (rows ?? Devices).Select(r => (r.Device, r.Details))));

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _stop?.Cancel();

    private void Found(OnvifDevice device, int interfaceIndex)
    {
        var row = Devices.FirstOrDefault(r => r.Device.Key == device.Key);
        if (row is null)
        {
            row = new OnvifRow(device);
            var index = Devices.Count(r => r.AddressSort < row.AddressSort);
            Devices.Insert(index, row);
        }
        else
        {
            var merged = row.Device.Merge(device);
            row.Update(merged);
        }

        // The answer has just passed through the neighbor table.
        if (row.Mac is null && _services.Platform.Arp.GetNeighbor(interfaceIndex, row.Device.Address)?.Mac is { IsZero: false } mac)
        {
            row.Mac = mac;
            row.Vendor = _services.VendorName(mac);
        }

        row.Refresh();

        // A device that is already listed learns what discovery found; new ones are added only on request.
        if (Record(row) is not null)
        {
            Store(row);
        }

        if (Selected == row)
        {
            ShowSelected();
        }
    }

    partial void OnSelectedChanged(OnvifRow? value)
    {
        Credentials.SelectDevice(value is null ? null : CredentialKey(value));
        ActionResult = null;
        ShowSelected();
    }

    private static string CredentialKey(OnvifRow row) => $"onvif:{row.Device.Address}";

    private void ShowSelected()
    {
        if (Selected is not { } row)
        {
            SelectedFields = [];
            return;
        }

        var device = row.Device;
        var details = row.Details;
        var needs = details?.Information == OnvifAccess.NotAuthorized ? L.T("Needs credentials") : L.T("Not read");
        string Detail(string? value) => value ?? needs;
        string Lines(IEnumerable<string> values) => string.Join(Environment.NewLine, values) is { Length: > 0 } text ? text : L.T("None");
        var fields = new List<Field>
        {
            new(L.T("IP address"), device.Address.ToString()),
            new(L.T("MAC address"), row.Mac?.ToString() ?? L.T("Not reported")),
            new(L.T("Network interface maker"), row.Vendor is null ? L.T("Not reported") : L.T(row.Vendor)),
            new(L.T("Device name"), device.Name ?? L.T("Not reported")),
            new(L.T("Hardware"), device.Hardware ?? L.T("Not reported")),
            new(L.T("Manufacturer"), Detail(details?.Manufacturer)),
            new(L.T("Model"), Detail(details?.Model)),
            new(L.T("Firmware"), Detail(details?.FirmwareVersion)),
            new(L.T("Serial number"), Detail(details?.SerialNumber)),
            new(L.T("Service address"), device.ServiceUrl ?? L.T("No usable address on this device")),
            new("XAddrs", Lines(device.XAddrs)),
            new(L.T("Types"), Lines(device.Types)),
            new(L.T("Scopes"), Lines(device.Scopes)),
        };
        if (details is not null)
        {
            fields.Add(new(L.T("Services"), Lines(details.Services.Select(s => s.Version.Length > 0 ? $"{s.Namespace}  {s.Version}" : s.Namespace))));
            fields.Add(new(L.T("Capabilities"), Lines(details.Capabilities)));
            if (details.DeviceTime is { } time)
            {
                fields.Add(new(L.T("Device clock"), ReportBuilder.Time(time)));
            }
        }

        SelectedFields = fields;
    }

    private bool CanRead => Selected?.Device.ServiceUrl is not null && !IsReading;

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task ReadDetailsAsync()
    {
        if (Selected is not { Device.ServiceUrl: { } url } row)
        {
            return;
        }

        IsReading = true;
        ActionResult = L.T("Reading the device...");
        try
        {
            Credentials.Use(CredentialKey(row));
            var credential = Credentials.Value;
            var (source, problem) = Interfaces.SourceFor(_services, _network, row.Device.Address);
            if (problem is not null)
            {
                ActionResult = problem;
                return;
            }

            var details = await Task.Run(() => _services.Onvif.GetDetailsAsync(row.Device.Address, url, credential, new OnvifClientOptions { Source = source.Source }));
            row.Details = details;
            if (details.Information == OnvifAccess.Ok)
            {
                KeepResults($"{row.Address} details", [row]);
            }
            row.Refresh();
            if (Record(row) is not null)
            {
                Store(row);
            }

            var storing = Credentials.Apply(CredentialKey(row), details.Information == OnvifAccess.Ok && credential is not null);
            ActionResult = storing ?? (details.Error is { } error ? L.F("The device could not be read: {0}", L.T(error))
                : details.Information switch
                {
                    OnvifAccess.Ok => L.T("Details read."),
                    OnvifAccess.NotAuthorized => credential is null
                        ? L.T("The device gives its details only with a user name and password.")
                        : L.T("The device did not accept the user name and password."),
                    _ => L.T("The device did not give its details."),
                });
            if (Selected == row)
            {
                ShowSelected();
            }
        }
        finally
        {
            IsReading = false;
        }
    }

    private DeviceRecord? Record(OnvifRow row) =>
        _services.Inventory.FindByEndpoint(row.Device.EndpointReference) ?? _services.Inventory.Find(row.Device.Address, row.Mac);

    private DeviceRecord Store(OnvifRow row)
    {
        var existing = Record(row);
        var facts = row.Facts();
        var record = _services.Inventory.Enrich(existing?.IpAddress ?? row.Device.Address, existing?.Mac ?? row.Mac, r => r with
        {
            IpAddress = row.Device.Address,
            Mac = row.Mac ?? r.Mac,
            Vendor = row.Vendor ?? r.Vendor,

            // Details read earlier survive a later discovery, which does not include them.
            Onvif = row.Details is null && r.Onvif is { } old
                ? facts with
                {
                    Manufacturer = old.Manufacturer, Model = old.Model, FirmwareVersion = old.FirmwareVersion, SerialNumber = old.SerialNumber,
                    Services = old.Services, Capabilities = old.Capabilities, DetailsRequireCredentials = old.DetailsRequireCredentials,
                }
                : facts,
            LastSeen = row.Device.Discovered,
            Interface = _network.SelectedAdapter?.Name ?? r.Interface,
        });
        if (_services.Inventory.Save() is { } error)
        {
            Fail(error);
        }

        return record;
    }

    [RelayCommand]
    private void AddToInventory()
    {
        if (Selected is { } row)
        {
            Store(row);
            ActionResult = L.T("The device is in the device list.");
        }
    }

    [RelayCommand]
    private void Favorite()
    {
        if (Selected is { } row)
        {
            var record = Store(row);
            ActionResult = _services.Inventory.Update(record with { IsFavorite = true }) ?? L.T("Added to favorites.");
        }
    }

    [RelayCommand]
    private async Task CopyIpAsync()
    {
        if (Selected is { } row)
        {
            await _actions.CopyAsync(row.Address);
            ActionResult = L.T("IP address copied.");
        }
    }

    [RelayCommand]
    private async Task CopyUrlAsync()
    {
        if (Selected is { } row)
        {
            await _actions.CopyAsync(row.Device.ServiceUrl ?? string.Join(' ', row.Device.XAddrs));
            ActionResult = L.T("Address copied.");
        }
    }

    [RelayCommand]
    private void OpenHttp()
    {
        if (Selected is { } row)
        {
            ActionResult = _actions.OpenWeb(row.Device.Address, secure: false);
        }
    }

    [RelayCommand]
    private void OpenHttps()
    {
        if (Selected is { } row)
        {
            ActionResult = _actions.OpenWeb(row.Device.Address, secure: true);
        }
    }

    [RelayCommand]
    private void TestRtsp()
    {
        if (Selected is { } row)
        {
            _actions.TestRtsp(row.Device.Address, null);
        }
    }

    /// <summary>The results belong to the site that was active when they were found.</summary>
    public void Clear()
    {
        _stop?.Cancel();
        Devices.Clear();
        Selected = null;
        SetStatus(() => L.T("Press Start to search for ONVIF devices."));
    }

    private void SetStatus(Func<string> text)
    {
        _statusText = text;
        Status = text();
    }
}
