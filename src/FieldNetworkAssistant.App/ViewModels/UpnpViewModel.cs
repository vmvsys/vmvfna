using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Ssdp;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class UpnpRow(SsdpDevice device) : ObservableObject
{
    public SsdpDevice Device { get; private set; } = device;

    public MacAddress? Mac { get; set; }

    public string? Vendor { get; set; }

    public UpnpDescription? Description { get; set; }

    public string Address => Device.Address.ToString();

    public uint AddressSort => Device.Address.Value;

    public string Name => Description?.FriendlyName ?? string.Empty;

    public string Model => Description?.ModelName ?? string.Empty;

    public string Manufacturer => Description?.Manufacturer ?? string.Empty;

    public string Types => string.Join(", ", Device.DeviceTypes);

    public string Server => Device.Server ?? string.Empty;

    public void Update(SsdpDevice value)
    {
        Device = value;
        Refresh();
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>Searches the segment for UPnP devices and, on request, reads the description one of them offers.</summary>
public sealed partial class UpnpViewModel : PageViewModel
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
    [NotifyCanExecuteChangedFor(nameof(ReadDescriptionCommand))]
    private UpnpRow? _selected;

    [ObservableProperty]
    private IReadOnlyList<Field> _selectedFields = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReadDescriptionCommand))]
    private bool _isReading;

    [ObservableProperty]
    private string? _actionResult;

    public UpnpViewModel(AppServices services, DeviceActions actions, NetworkViewModel network)
    {
        _services = services;
        _actions = actions;
        _network = network;
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _clock.Tick += (_, _) => Progress = Math.Min(100, _elapsed.Elapsed.TotalSeconds / _duration * 100);
        SetStatus(Prompt);
    }

    public override string Title => L.T("UPnP discovery");

    public override string Icon => "M12,10A2,2 0 1 0 12.01,10Z M3,4H9V9H3Z M15,4H21V9H15Z M9,16H15V21H9Z M7,9L11,11L10,12.5L6,10Z M17,9L13,11L14,12.5L18,10Z M11,13H13V16H11Z";

    public NetworkViewModel Network => _network;

    public ObservableCollection<UpnpRow> Devices { get; } = [];

    public bool HasSelection => Selected is not null;

    private bool CanStart => !IsRunning;

    private static Func<string> Prompt => () => L.T("Press Start to search for UPnP devices.");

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
                direct = new System.Net.IPEndPoint(target.ToIPAddress(), SsdpOptions.Port);
            }
        }

        if (problem is not null)
        {
            Fail(problem);
            return;
        }

        // A device answers on its own subnet, so the segment is searched from every subnet of the interface.
        var sources = direct is not null
            ? [source ?? default]
            : adapter!.Addresses.Where(a => a.State is DadState.Preferred or DadState.Deprecated).Select(a => a.Address).Take(16).ToList();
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
            var runs = sources.Select(from => Task.Run(() => _services.Ssdp.SearchAsync(
                new SsdpOptions
                {
                    Source = from,
                    Duration = TimeSpan.FromSeconds(_duration),
                    Destination = direct ?? _services.Platform.SsdpDestination ?? new SsdpOptions { Source = from }.Destination,
                },
                device => OnUi(() => Found(device, adapter.Index)),
                stop.Token))).ToList();

            // One address that cannot send must not hide the answers to the others.
            try
            {
                await Task.WhenAll(runs);
            }
            catch (System.Net.Sockets.SocketException ex) when (runs.Any(r => r.IsCompletedSuccessfully))
            {
                _services.Log.Error("The SSDP search could not be sent from one address", ex);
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

            SetStatus(() => (cancelled ? L.T("Search stopped.") + " " : L.T("Search finished.") + " ") + L.F("Entries found: {0}.", Devices.Count)
                + (Devices.Count == 0 ? " " + L.T("Devices on another VLAN, behind client isolation or blocked by a firewall cannot answer. A single address can be probed directly.") : string.Empty));
            Progress = 100;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            _services.Log.Error("SSDP search failed", ex);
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

    private void KeepResults(string subject, IEnumerable<UpnpRow>? rows = null) =>
        _services.KeepResult(Core.Sites.ResultMaps.Upnp(subject, (rows ?? Devices).Select(r => (r.Device, r.Description))));

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Stop() => _stop?.Cancel();

    private void Found(SsdpDevice device, int interfaceIndex)
    {
        var row = Devices.FirstOrDefault(r => r.Device.Key == device.Key);
        if (row is null)
        {
            row = new UpnpRow(device);
            var index = Devices.Count(r => r.AddressSort <= row.AddressSort);
            Devices.Insert(index, row);
        }
        else
        {
            // Answers may reach the program out of order; nothing already known is dropped.
            row.Update(row.Device with
            {
                Server = row.Device.Server ?? device.Server,
                SearchTargets = row.Device.SearchTargets.Union(device.SearchTargets, StringComparer.OrdinalIgnoreCase).ToList(),
                Usns = row.Device.Usns.Union(device.Usns, StringComparer.OrdinalIgnoreCase).ToList(),
            });
        }

        // The answer has just passed through the neighbor table.
        if (row.Mac is null && _services.Platform.Arp.GetNeighbor(interfaceIndex, row.Device.Address)?.Mac is { IsZero: false } mac)
        {
            row.Mac = mac;
            row.Vendor = _services.VendorName(mac);
        }

        row.Refresh();

        // A device that is already listed learns what the search found; new ones are added only on request.
        if (_services.Inventory.Find(row.Device.Address, row.Mac) is not null)
        {
            Store(row.Device.Address);
        }

        if (Selected == row)
        {
            ShowSelected();
        }
    }

    partial void OnSelectedChanged(UpnpRow? value)
    {
        ActionResult = null;
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (Selected is not { } row)
        {
            SelectedFields = [];
            return;
        }

        var device = row.Device;
        var description = row.Description;
        var unread = L.T("Not read");
        string Detail(string? value) => value ?? (description is null ? unread : L.T("Not reported"));
        string Lines(IEnumerable<string> values) => string.Join(Environment.NewLine, values) is { Length: > 0 } text ? text : L.T("None");
        SelectedFields =
        [
            new(L.T("IP address"), device.Address.ToString()),
            new(L.T("MAC address"), row.Mac?.ToString() ?? L.T("Not reported")),
            new(L.T("Network interface maker"), row.Vendor is null ? L.T("Not reported") : L.T(row.Vendor)),
            new(L.T("Device name"), Detail(description?.FriendlyName)),
            new(L.T("Manufacturer"), Detail(description?.Manufacturer)),
            new(L.T("Model"), Detail(description?.ModelName)),
            new(L.T("Model number"), Detail(description?.ModelNumber)),
            new(L.T("Serial number"), Detail(description?.SerialNumber)),
            new(L.T("Server"), device.Server ?? L.T("Not reported")),
            new(L.T("Description address"), device.Location ?? L.T("Not reported")),
            new(L.T("Web page"), Detail(description?.PresentationUrl)),
            new(L.T("Device types"), Lines(device.DeviceTypes)),
            new(L.T("Announced services"), Lines(device.SearchTargets)),
        ];
    }

    private bool CanRead => Selected?.Device.DescriptionUrl is not null && !IsReading;

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task ReadDescriptionAsync()
    {
        if (Selected is not { Device.DescriptionUrl: { } url } row)
        {
            return;
        }

        IsReading = true;
        ActionResult = L.T("Reading the device...");
        try
        {
            var (source, problem) = Interfaces.SourceFor(_services, _network, row.Device.Address);
            if (problem is not null)
            {
                ActionResult = problem;
                return;
            }

            var description = await Task.Run(() => _services.UpnpDescriptions.GetAsync(row.Device.Address, url, source.Source));
            if (description.Error is { } error)
            {
                ActionResult = L.F("The device could not be read: {0}", L.T(error));
                return;
            }

            row.Description = description;
            row.Refresh();
            KeepResults($"{row.Address} details", [row]);
            if (_services.Inventory.Find(row.Device.Address, row.Mac) is not null)
            {
                Store(row.Device.Address);
            }

            ActionResult = L.T("Details read.");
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

    /// <summary>Saves what all entries of one address say with that device.</summary>
    private DeviceRecord Store(Ipv4Address address)
    {
        var rows = Devices.Where(r => r.Device.Address == address).ToList();
        var mac = rows.Select(r => r.Mac).FirstOrDefault(m => m is not null);
        var described = rows.Select(r => r.Description).FirstOrDefault(d => d is not null);
        var record = _services.Inventory.Enrich(address, mac, r =>
        {
            var old = r.Upnp;
            return r with
            {
                Mac = mac ?? r.Mac,
                Vendor = rows.Select(x => x.Vendor).FirstOrDefault(v => v is not null) ?? r.Vendor,
                Upnp = new UpnpFacts
                {
                    Server = rows.Select(x => x.Device.Server).FirstOrDefault(s => s is not null) ?? old?.Server,
                    Locations = rows.Select(x => x.Device.Location).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    DeviceTypes = rows.SelectMany(x => x.Device.DeviceTypes).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),

                    // Details read earlier survive a later search, which does not include them.
                    FriendlyName = described is null ? old?.FriendlyName : described.FriendlyName,
                    Manufacturer = described is null ? old?.Manufacturer : described.Manufacturer,
                    ModelName = described is null ? old?.ModelName : described.ModelName,
                    ModelNumber = described is null ? old?.ModelNumber : described.ModelNumber,
                    SerialNumber = described is null ? old?.SerialNumber : described.SerialNumber,
                    Discovered = rows.Max(x => x.Device.Discovered),
                },
                LastSeen = rows.Max(x => x.Device.Discovered),
                Interface = _network.SelectedAdapter?.Name ?? r.Interface,
            };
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
            Store(row.Device.Address);
            ActionResult = L.T("The device is in the device list.");
        }
    }

    [RelayCommand]
    private void Favorite()
    {
        if (Selected is { } row)
        {
            var record = Store(row.Device.Address);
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
        if (Selected is { Device.Location: { } location })
        {
            await _actions.CopyAsync(location);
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
    private void QuerySnmp()
    {
        if (Selected is { } row)
        {
            _actions.QuerySnmp(row.Device.Address);
        }
    }

    /// <summary>The results belong to the site that was active when they were found.</summary>
    public void Clear()
    {
        _stop?.Cancel();
        Devices.Clear();
        Selected = null;
        SetStatus(Prompt);
    }

    private void SetStatus(Func<string> text)
    {
        _statusText = text;
        Status = text();
    }
}
