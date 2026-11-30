using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class MonitorRow(MonitorStats stats) : ObservableObject
{
    public MonitorStats Stats { get; private set; } = stats;

    public string Key => Stats.Target.Key;

    public string Address => Stats.Target.Address.ToString();

    public uint AddressSort => Stats.Target.Address.Value;

    public string Name => Stats.Target.Name;

    public void Relocalize() => OnPropertyChanged(string.Empty);

    public string Check => Stats.Target.Method == MonitorMethod.Tcp ? $"TCP {Stats.Target.Port}" : "ICMP";

    public string State => Stats.State switch
    {
        MonitorState.Unknown => "-",
        MonitorState.Unavailable => L.T("No interface"),
        _ => L.T(Stats.State.ToString()),
    };

    public string Interface => Stats.Target.InterfaceName;

    public string Note => Stats.Detail;

    public bool IsOnline => Stats.State == MonitorState.Online;

    public bool IsOffline => Stats.State == MonitorState.Offline;

    public string Current => Stats.CurrentMs is { } ms ? L.F("{0} ms", ms) : "-";

    public string Average => Stats.AverageMs is { } ms ? L.F("{0:0.0} ms", ms) : "-";

    public string Loss => Stats.LossPercent is { } loss ? $"{loss:0.0} % ({Stats.Sent - Stats.Received}/{Stats.Sent})" : "-";

    public string LastSuccess => Stats.LastSuccess?.ToString("HH:mm:ss") ?? "-";

    public string LastFailure => Stats.LastFailure?.ToString("HH:mm:ss") ?? "-";

    public string Uptime => Stats.UptimePercent is { } uptime ? $"{uptime:0.0} %"
        : Stats.Sent == 0 ? "-" : L.T("collecting");

    public void Update(MonitorStats value)
    {
        Stats = value;
        OnPropertyChanged(string.Empty);
    }
}

public sealed partial class MonitorViewModel : PageViewModel
{
    private readonly AppServices _services;

    [ObservableProperty]
    private string _newAddress = string.Empty;

    [ObservableProperty]
    private string _newName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTcp))]
    private Choice<MonitorMethod> _selectedMethod = null!;

    [ObservableProperty]
    private decimal? _newPort = 80;

    [ObservableProperty]
    private decimal? _intervalSeconds;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private MonitorRow? _selectedRow;

    [ObservableProperty]
    private string _statusText = L.T("Monitoring is off.");

    private readonly NetworkViewModel _network;

    public MonitorViewModel(AppServices services, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        BuildMethods(MonitorMethod.Icmp);
        _intervalSeconds = services.Settings.Current.Monitoring.IntervalSeconds;
        services.Monitor.Sampled += (_, stats) => OnUi(() => Rows.FirstOrDefault(r => r.Key == stats.Target.Key)?.Update(stats));
        services.Settings.Changed += (_, _) => OnUi(() => IntervalSeconds = _services.Settings.Current.Monitoring.IntervalSeconds);
    }

    public override string Title => L.T("Monitor");

    public override string Icon => "M2,12H7L9,5L13,19L16,10L17.5,12H22V14H16.5L16,13L13,22L9,10L8.5,14H2Z";

    public IReadOnlyList<Choice<MonitorMethod>> Methods { get; private set; } = [];

    public override void Relocalize()
    {
        base.Relocalize();
        BuildMethods(SelectedMethod.Value);
        foreach (var row in Rows)
        {
            row.Relocalize();
        }

        StatusText = IsRunning
            ? L.F("Monitoring every {0} s.", _services.Settings.Current.Monitoring.IntervalSeconds)
            : L.T("Monitoring is off.");
    }

    private void BuildMethods(MonitorMethod selected)
    {
        Methods = [new(MonitorMethod.Icmp, L.T("ICMP ping")), new(MonitorMethod.Tcp, L.T("TCP port"))];
        OnPropertyChanged(nameof(Methods));
        SelectedMethod = Methods.First(m => m.Value == selected);
    }

    public bool IsTcp => SelectedMethod.Value == MonitorMethod.Tcp;

    public ObservableCollection<MonitorRow> Rows { get; } = [];

    /// <summary>The interface selection is shared by all pages.</summary>
    public NetworkViewModel Network => _network;

    private bool CanStart => !IsRunning;

    public void AddTarget(Ipv4Address address, string name) => Add(Bind(new MonitorTarget(address, name)));

    [RelayCommand]
    private void AddNew()
    {
        if (!Ipv4Address.TryParse(NewAddress, out var address) || !address.IsAssignableUnicast)
        {
            Fail(L.T("Enter a valid IPv4 host address."));
            return;
        }

        var port = 0;
        if (IsTcp)
        {
            if (NewPort is not { } value || value < 1 || value > 65535)
            {
                Fail(L.T("Enter a TCP port from 1 to 65535."));
                return;
            }

            port = (int)value;
        }

        Add(Bind(new MonitorTarget(address, NewName.Trim(), SelectedMethod.Value, port)));
        NewAddress = NewName = string.Empty;
    }

    [RelayCommand]
    private void AddFavorites()
    {
        var favorites = _services.Inventory.Records.Where(r => r.IsFavorite).OrderBy(r => r.IpAddress).ToList();
        foreach (var record in favorites)
        {
            Add(Bind(new MonitorTarget(record.IpAddress, record.Description)));
        }

        Info(favorites.Count == 0 ? L.T("There are no favorites yet.") : L.F("{0} favorite(s) are in the list.", favorites.Count));
    }

    [RelayCommand]
    private void Remove()
    {
        if (SelectedRow is { } row)
        {
            _services.Monitor.Remove(row.Key);
            Rows.Remove(row);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (Rows.Count == 0)
        {
            Fail(L.T("Add at least one device to monitor."));
            return;
        }

        var interval = (int)Math.Clamp(IntervalSeconds ?? 5, 1, 3600);
        Fail(_services.Settings.Update(s => s.Monitoring.IntervalSeconds = interval));
        _services.Monitor.Start(new MonitorOptions(TimeSpan.FromSeconds(interval), _services.Settings.Current.Monitoring.TimeoutMs));
        IsRunning = true;
        StatusText = L.F("Monitoring every {0} s.", interval);
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private async Task StopAsync()
    {
        var measured = _services.Monitor.Stats.ToList();
        await _services.Monitor.StopAsync();
        IsRunning = false;
        StatusText = L.T("Monitoring is off.");
        _services.KeepResult(Core.Sites.ResultMaps.Monitor(measured));
    }

    /// <summary>Keeps what a running monitor has measured so far, before the profile is saved or left.</summary>
    public void KeepResults()
    {
        if (IsRunning)
        {
            _services.KeepResult(Core.Sites.ResultMaps.Monitor(_services.Monitor.Stats.ToList()));
        }
    }

    [RelayCommand]
    private void ResetStatistics()
    {
        _services.Monitor.ResetStatistics();
        foreach (var stats in _services.Monitor.Stats)
        {
            Rows.FirstOrDefault(r => r.Key == stats.Target.Key)?.Update(stats);
        }
    }

    /// <summary>The monitored devices, in the form stored with a site.</summary>
    public IReadOnlyList<MonitorEntry> Entries() => Rows
        .Select(r => r.Stats.Target)
        .Select(t => new MonitorEntry { Address = t.Address, Name = t.Name, Method = t.Method, Port = t.Port, AdapterId = t.AdapterId, InterfaceName = t.InterfaceName })
        .ToList();

    /// <summary>Replaces the list with the devices of a site. Monitoring is not started.</summary>
    public void Load(IReadOnlyList<MonitorEntry> entries)
    {
        foreach (var row in Rows.ToList())
        {
            _services.Monitor.Remove(row.Key);
        }

        Rows.Clear();
        foreach (var entry in entries)
        {
            Add(new MonitorTarget(entry.Address, entry.Name, entry.Method, entry.Port, entry.AdapterId, entry.InterfaceName));
        }

        Message = null;
    }

    /// <summary>A monitored device stays tied to the interface that was selected when it was added.</summary>
    private MonitorTarget Bind(MonitorTarget target) => _network.SelectedAdapter is { } adapter
        ? target with { AdapterId = adapter.Id, InterfaceName = adapter.Name }
        : target;

    private void Add(MonitorTarget target)
    {
        if (_services.Monitor.Add(target))
        {
            Rows.Add(new MonitorRow(new MonitorStats { Target = target }));
            Fail(null);
        }
        else
        {
            Info(L.F("{0} is already monitored on this interface.", target.Address));
        }
    }
}
