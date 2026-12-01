using FieldNetworkAssistant.Core.Logging;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.App.Localization;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class DeviceRow(DeviceRecord record) : ObservableObject
{
    public DeviceRecord Record { get; private set; } = record;

    public string Star => Record.IsFavorite ? "★" : string.Empty;

    public string Ip => Record.IpAddress.ToString();

    /// <summary>Numeric key so that .9 sorts before .10.</summary>
    public uint IpSort => Record.IpAddress.Value;

    public string Mac => Record.Mac?.ToString() ?? string.Empty;

    public string Vendor => L.T(Record.Vendor ?? string.Empty);

    public string HostName => Record.HostName ?? string.Empty;

    public string Interface => Record.Interface ?? string.Empty;

    public string Category => Record.Category == DeviceCategory.Unknown ? string.Empty : Translate.Category(Record.Category);

    public string Description => Record.Description;

    /// <summary>Set by the page: the automatic type guess as text.</summary>
    public Func<DeviceRecord, string>? Guesser { get; init; }

    public string Guess => Guesser?.Invoke(Record) ?? string.Empty;

    public void Relocalize() => OnPropertyChanged(string.Empty);

    public string OpenPorts => string.Join(", ", Record.OpenPorts.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture))
        .Concat(Record.OpenUdpPorts.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/udp")));

    public string LastSeen => Record.LastSeen?.LocalDateTime.ToString("yyyy-MM-dd HH:mm") ?? string.Empty;

    public void Update(DeviceRecord value)
    {
        Record = value;
        OnPropertyChanged(string.Empty);
    }
}

public sealed partial class DevicesViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly DeviceActions _actions;

    [ObservableProperty]
    private string _search = string.Empty;

    [ObservableProperty]
    private Choice<DeviceCategory?> _selectedCategory;

    [ObservableProperty]
    private bool _favoritesOnly;

    [ObservableProperty]
    private DeviceRow? _selectedRow;

    [ObservableProperty]
    private DeviceDetailsViewModel? _details;

    [ObservableProperty]
    private string _countText = string.Empty;

    [ObservableProperty]
    private string _newAddress = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(IdentifyAllCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelIdentificationCommand))]
    private bool _isIdentifying;

    private CancellationTokenSource? _identification;

    public DevicesViewModel(AppServices services, IUserInterface ui, DeviceActions actions)
    {
        _services = services;
        _ui = ui;
        _actions = actions;
        Categories = CategoryChoices();
        _selectedCategory = Categories[0];
        services.Inventory.Changed += (_, _) => OnUi(Reload);
        Reload();
    }

    public override string Title => L.T("Device inventory");

    public override string Icon => "M4,5H20V9H4Z M4,11H20V15H4Z M4,17H20V21H4Z";

    public ObservableCollection<DeviceRow> Rows { get; } = [];

    public IReadOnlyList<Choice<DeviceCategory?>> Categories { get; private set; }

    public override void Relocalize()
    {
        base.Relocalize();
        var selected = SelectedCategory.Value;
        Categories = CategoryChoices();
        OnPropertyChanged(nameof(Categories));
        SelectedCategory = Categories.First(c => c.Value == selected);
        foreach (var row in Rows)
        {
            row.Relocalize();
        }

        Reload();
        Details?.Relocalize();
    }

    private string Guess(DeviceRecord record) => record.Fingerprint is { TypeId: not Core.Fingerprinting.FingerprintEngine.Unknown } guess
        ? $"{_services.Fingerprint.CategoryName(guess.TypeId)} ({Math.Round(guess.Confidence * 100)} %)"
        : string.Empty;

    private bool CanIdentify => !IsIdentifying;

    /// <summary>Identifies every device in the list, a few at a time, through the selected interface.</summary>
    [RelayCommand(CanExecute = nameof(CanIdentify))]
    private async Task IdentifyAllAsync()
    {
        var targets = Rows.Select(r => r.Record.IpAddress).Distinct().ToList();
        if (targets.Count == 0
            || !await _ui.ConfirmAsync(
                L.T("Identify devices"),
                L.F("Connect to a few well-known ports of {0} device(s), read their start web pages and ask for RTSP options? No passwords are used.", targets.Count),
                L.T("Identify")))
        {
            return;
        }

        IsIdentifying = true;
        using var stop = new CancellationTokenSource();
        _identification = stop;
        var done = 0;
        Info(L.F("Identifying: {0} of {1}", 0, targets.Count));
        try
        {
            using var slots = new SemaphoreSlim(4);
            await Task.WhenAll(targets.Select(async address =>
            {
                await slots.WaitAsync(stop.Token);
                try
                {
                    await _actions.IdentifyAsync(address, stop.Token);
                    Info(L.F("Identifying: {0} of {1}", ++done, targets.Count));
                }
                finally
                {
                    slots.Release();
                }
            }));
            Info(L.F("Identification finished for {0} device(s).", done));
        }
        catch (OperationCanceledException)
        {
            Info(L.F("Identification stopped after {0} device(s).", done));
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            _services.Log.Error("Identification failed", ex);
            Fail(L.F("Identification failed: {0}", ex.Message));
        }
        finally
        {
            _identification = null;
            IsIdentifying = false;
            Details?.ShowFacts(Details.RecordId is { } id ? _services.Inventory.Find(id) : null);
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdentifying))]
    public void CancelIdentification() => _identification?.Cancel();

    /// <summary>Selects a device chosen elsewhere in the program, removing filters that would hide it.</summary>
    public void Select(Guid id)
    {
        if (Rows.All(r => r.Record.Id != id))
        {
            (Search, FavoritesOnly, SelectedCategory) = (string.Empty, false, Categories[0]);
        }

        SelectedRow = Rows.FirstOrDefault(r => r.Record.Id == id) ?? SelectedRow;
    }

    public void SiteChanged()
    {
        CancelIdentification();
        Details = null;
        SelectedRow = null;
        Rows.Clear();
        Search = string.Empty;
        Message = null;
        Reload();
    }

    private static List<Choice<DeviceCategory?>> CategoryChoices() =>
    [
        new(null, L.T("All categories")),
        .. Enum.GetValues<DeviceCategory>().Select(c => new Choice<DeviceCategory?>(c, Translate.Category(c))),
    ];

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedRow is not { } row
            || !await _ui.ConfirmAsync(L.T("Delete device"), L.F("Delete {0} from the device list, including its notes?", row.Ip), L.T("Delete")))
        {
            return;
        }

        Details = null;
        Fail(_services.Inventory.Remove(row.Record.Id));
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (await _ui.ConfirmAsync(L.T("Clear device list"), L.T("Remove every device that is not a favorite?"), L.T("Remove")))
        {
            Details = null;
            Fail(_services.Inventory.ClearNonFavorites());
        }
    }

    [RelayCommand]
    private void AddDevice()
    {
        if (!Ipv4Address.TryParse(NewAddress, out var address) || !address.IsAssignableUnicast)
        {
            Fail(L.T("Enter a valid IPv4 host address."));
            return;
        }

        var record = _services.Inventory.Find(address, null) ?? new DeviceRecord { IpAddress = address, IsFavorite = true };
        Fail(_services.Inventory.Update(record));
        NewAddress = string.Empty;
        SelectedRow = Rows.FirstOrDefault(r => r.Record.Id == record.Id);
    }

    partial void OnSearchChanged(string value) => Reload();

    partial void OnSelectedCategoryChanged(Choice<DeviceCategory?> value) => Reload();

    partial void OnFavoritesOnlyChanged(bool value) => Reload();

    partial void OnSelectedRowChanged(DeviceRow? value)
    {
        // Selection is lost momentarily while rows are refreshed; keep the panel (and unsaved text) for the same device.
        if (value is not null && Details?.RecordId != value.Record.Id)
        {
            Details = new DeviceDetailsViewModel(_actions, value.Record.IpAddress, null, value.Record);
        }
    }

    private void Reload()
    {
        var all = _services.Inventory.Records;
        var wanted = DeviceInventory.Filter(all, Search, SelectedCategory.Value, FavoritesOnly)
            .OrderByDescending(r => r.IsFavorite)
            .ThenBy(r => r.IpAddress)
            .ToList();
        var ids = wanted.Select(r => r.Id).ToHashSet();
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            if (!ids.Contains(Rows[i].Record.Id))
            {
                Rows.RemoveAt(i);
            }
        }

        var existing = Rows.ToDictionary(r => r.Record.Id);
        foreach (var record in wanted)
        {
            if (!existing.TryGetValue(record.Id, out var row))
            {
                Rows.Add(new DeviceRow(record) { Guesser = Guess });
            }
            else if (row.Record != record)
            {
                row.Update(record);
            }
        }

        CountText = Rows.Count == all.Count ? L.F("{0} device(s)", all.Count) : L.F("{0} of {1} device(s)", Rows.Count, all.Count);
    }
}
