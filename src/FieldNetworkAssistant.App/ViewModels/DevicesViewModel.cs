using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class DeviceRow(DeviceRecord record) : ObservableObject
{
    public DeviceRecord Record { get; private set; } = record;

    public string Star => Record.IsFavorite ? "★" : string.Empty;

    public string Ip => Record.IpAddress.ToString();

    /// <summary>Numeric key so that .9 sorts before .10.</summary>
    public uint IpSort => Record.IpAddress.Value;

    public string Mac => Record.Mac?.ToString() ?? string.Empty;

    public string Vendor => Record.Vendor ?? string.Empty;

    public string HostName => Record.HostName ?? string.Empty;

    public string Interface => Record.Interface ?? string.Empty;

    public string Category => Record.Category == DeviceCategory.Unknown ? string.Empty : Record.Category.ToString();

    public string Description => Record.Description;

    public string OpenPorts => string.Join(", ", Record.OpenPorts);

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

    public DevicesViewModel(AppServices services, IUserInterface ui, DeviceActions actions)
    {
        _services = services;
        _ui = ui;
        _actions = actions;
        Categories = [new(null, "All categories"), .. Enum.GetValues<DeviceCategory>().Select(c => new Choice<DeviceCategory?>(c, c.ToString()))];
        _selectedCategory = Categories[0];
        services.Inventory.Changed += (_, _) => OnUi(Reload);
        Reload();
    }

    public override string Title => "Devices";

    public override string Icon => "M4,5H20V9H4Z M4,11H20V15H4Z M4,17H20V21H4Z";

    public ObservableCollection<DeviceRow> Rows { get; } = [];

    public IReadOnlyList<Choice<DeviceCategory?>> Categories { get; }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedRow is not { } row
            || !await _ui.ConfirmAsync("Delete device", $"Delete {row.Ip} from the device list, including its notes?", "Delete"))
        {
            return;
        }

        Details = null;
        Fail(_services.Inventory.Remove(row.Record.Id));
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (await _ui.ConfirmAsync("Clear device list", "Remove every device that is not a favorite?", "Remove"))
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
            Fail("Enter a valid IPv4 host address.");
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
                Rows.Add(new DeviceRow(record));
            }
            else if (row.Record != record)
            {
                row.Update(record);
            }
        }

        CountText = Rows.Count == all.Count ? $"{all.Count} device(s)" : $"{Rows.Count} of {all.Count} device(s)";
    }
}
