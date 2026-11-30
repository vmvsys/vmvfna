using FieldNetworkAssistant.Core.Topology;
using FieldNetworkAssistant.Core.Infrastructure;
using System.Text.Json;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Persistence;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Sites;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public sealed class SiteTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private (SettingsService Settings, SiteManager Sites, DeviceInventory Inventory) Start()
    {
        var settings = new SettingsService(_dir.File("settings.json"));
        var sites = new SiteManager(_dir.Path, settings);
        var inventory = new DeviceInventory(sites.DevicesPath(sites.Active.Id));
        sites.Attach(inventory);
        return (settings, sites, inventory);
    }

    private static DeviceRecord Device(string ip, string description) => new() { IpAddress = A(ip), Description = description, IsFavorite = true };

    [Fact]
    public void Data_of_the_previous_version_becomes_the_default_site_unchanged()
    {
        // Files as version 2811261854 wrote them.
        var old = new SettingsService(_dir.File("settings.json"));
        old.Update(s => s.DhcpWaitSeconds = 33);
        old.Update(s => s.Profiles.RemoveAt(0));
        File.WriteAllText(_dir.File("devices.json"), """{ "SchemaVersion": 1, "Devices": [ { "Id": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "IpAddress": "192.168.1.9", "Description": "Core switch", "Category": "Switch", "IsFavorite": true, "OpenPorts": [22] } ] }""");
        var before = File.ReadAllText(_dir.File("settings.json"));

        var (settings, sites, inventory) = Start();

        Assert.True(sites.Active.IsDefault);
        Assert.Equal("Core switch", Assert.Single(inventory.Records).Description);
        Assert.Equal(13, sites.Active.Settings.Profiles.Count);
        Assert.Equal(33, settings.Current.DhcpWaitSeconds);
        Assert.Equal(before, File.ReadAllText(_dir.File("settings.json")));
        Assert.Empty(sites.Warnings);
    }

    [Fact]
    public void Switching_sites_swaps_settings_devices_and_monitors_and_survives_a_restart()
    {
        var (settings, sites, inventory) = Start();
        inventory.Update(Device("192.168.1.9", "office"));
        var (warehouse, error) = sites.Create("Warehouse", "north", copyCurrentSettings: false);
        Assert.Null(error);
        var monitors = new List<MonitorEntry> { new() { Address = A("192.168.1.9"), Name = "gw", Method = MonitorMethod.Tcp, Port = 80 } };

        Assert.Null(sites.Activate(warehouse!.Id, monitors, "Ethernet"));
        Assert.Empty(inventory.Records);
        settings.Update(s => s.Profiles.Add(new SubnetProfile { Subnet = S("10.77.0.0/24"), Enabled = true }));
        inventory.Update(Device("10.77.0.5", "camera"));

        var restarted = Start();
        Assert.Equal(warehouse.Id, restarted.Sites.Active.Id);
        Assert.Equal("camera", Assert.Single(restarted.Inventory.Records).Description);
        Assert.Contains(restarted.Settings.Current.Profiles, p => p.Subnet == S("10.77.0.0/24"));

        Assert.Null(restarted.Sites.Activate(SiteProfile.DefaultId, []));
        Assert.Equal("office", Assert.Single(restarted.Inventory.Records).Description);
        Assert.DoesNotContain(restarted.Settings.Current.Profiles, p => p.Subnet == S("10.77.0.0/24"));
        var saved = restarted.Sites.Active.Settings;
        Assert.Equal(monitors, saved.Monitors);
        Assert.Equal("Ethernet", saved.PreferredAdapterName);
        Assert.Contains(restarted.Sites.Find(warehouse.Id)!.Settings.Profiles, p => p.Subnet == S("10.77.0.0/24"));
    }

    [Fact]
    public void Create_edit_duplicate_delete()
    {
        var (_, sites, inventory) = Start();
        Assert.NotNull(sites.Create("  ", "", false).Error);
        var site = sites.Create("Lab", "test", true).Site!;
        Assert.Null(sites.Edit(site.Id, "Lab 2", "d", "notes"));
        Assert.Equal(("Lab 2", "d", "notes"), (sites.Find(site.Id)!.Name, sites.Find(site.Id)!.Description, sites.Find(site.Id)!.Notes));

        inventory.Update(Device("192.168.1.9", "office"));
        var copy = sites.Duplicate(SiteProfile.DefaultId).Site!;
        Assert.Single(sites.DevicesOf(copy.Id));
        Assert.NotEqual(SiteProfile.DefaultId, copy.Id);

        Assert.NotNull(sites.Delete(SiteProfile.DefaultId));
        sites.Activate(site.Id, []);
        Assert.NotNull(sites.Delete(site.Id));
        Assert.Null(sites.Delete(copy.Id));
        Assert.Null(sites.Find(copy.Id));
        Assert.False(Directory.Exists(Path.Combine(_dir.Path, "sites", copy.Id)));
        Assert.Single(sites.DevicesOf(SiteProfile.DefaultId));
    }

    [Fact]
    public void Export_and_import_make_a_new_site_with_devices_and_scans()
    {
        var (_, sites, inventory) = Start();
        var site = sites.Create("Plant", "industrial", true).Site!;
        sites.Activate(site.Id, []);
        inventory.Update(Device("10.0.0.9", "plc") with { Rtsp = new RtspFacts { Url = "rtsp://10.0.0.9/x?password=hunter2" } });
        sites.Scans(site.Id).Save(Snapshot("10.0.0.0/24", Host("10.0.0.9")));
        var file = _dir.File("plant.json");

        Assert.Null(sites.Export(site.Id, file));
        var (imported, error) = sites.Import(file);

        Assert.Null(error);
        Assert.NotEqual(site.Id, imported!.Id);
        Assert.Equal("Plant (2)", imported.Name);
        Assert.Equal("plc", Assert.Single(sites.DevicesOf(imported.Id)).Description);
        Assert.DoesNotContain("hunter2", Assert.Single(sites.DevicesOf(imported.Id)).Rtsp!.Url);
        Assert.Single(sites.Scans(imported.Id).LoadAll());
        Assert.DoesNotContain("password\":", File.ReadAllText(file), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("{}")]
    [InlineData("{ \"Format\": \"something-else\" }")]
    [InlineData("{ \"Format\": \"vmvfna-site\", \"Version\": 9, \"Site\": {} }")]
    [InlineData("{ \"Format\": \"vmvfna-site\", \"Site\": { \"Settings\": { \"Profiles\": [ { \"Subnet\": \"nonsense\" } ] } } }")]
    public void A_damaged_or_foreign_file_is_refused_and_nothing_changes(string content)
    {
        var (_, sites, _) = Start();
        File.WriteAllText(_dir.File("bad.json"), content);
        var (imported, error) = sites.Import(_dir.File("bad.json"));
        Assert.Null(imported);
        Assert.NotEmpty(error!);
        Assert.Single(sites.Sites);
    }

    [Fact]
    public void Hostile_values_in_an_imported_file_are_repaired()
    {
        var (_, sites, _) = Start();
        File.WriteAllText(_dir.File("odd.json"), """
            { "Format": "vmvfna-site", "Site": { "Id": "..\\..\\Windows", "Name": "Odd",
              "Settings": { "Scanner": { "Concurrency": 100000 }, "Monitors": [ { "Address": "0.0.0.0" }, { "Address": "10.0.0.1", "Method": "Tcp", "Port": 70000 } ] } },
              "Devices": [ null, { "IpAddress": "10.0.0.1", "Description": null } ] }
            """);
        var imported = sites.Import(_dir.File("odd.json")).Site!;
        Assert.True(SiteProfile.IsValidId(imported.Id));
        Assert.Equal(128, imported.Settings.Scanner.Concurrency);
        Assert.Empty(imported.Settings.Monitors);
        Assert.Equal(string.Empty, Assert.Single(sites.DevicesOf(imported.Id)).Description);
    }

    [Fact]
    public void A_damaged_site_file_is_reported_and_other_sites_load()
    {
        var (_, sites, _) = Start();
        var good = sites.Create("Good", "", false).Site!;
        var bad = sites.Create("Bad", "", false).Site!;
        sites.Activate(bad.Id, []);
        var path = Path.Combine(_dir.Path, "sites", bad.Id, "site.json");
        File.WriteAllText(path, "{{{");
        File.Delete(path + ".bak");

        // The live settings are those of the damaged site and must not end up in the default one.
        new SettingsService(_dir.File("settings.json")).Update(s => s.Profiles.Add(new SubnetProfile { Subnet = S("10.99.0.0/24") }));

        var restarted = Start();

        Assert.DoesNotContain(restarted.Settings.Current.Profiles, p => p.Subnet == S("10.99.0.0/24"));
        Assert.NotEmpty(restarted.Sites.Warnings);
        Assert.True(restarted.Sites.Active.IsDefault);
        Assert.NotNull(restarted.Sites.Find(good.Id));
        Assert.Null(restarted.Sites.Find(bad.Id));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "site.json.corrupt-*"));
    }

    private static SnapshotHost Host(string ip, string? mac = null, string? name = null, HostState state = HostState.Responded, string? type = null, params int[] ports) => new()
    {
        Address = A(ip),
        Mac = mac is null ? null : MacAddress.Parse(mac),
        HostName = name,
        State = state,
        TypeId = type,
        OpenPorts = [.. ports],
    };

    private static ScanSnapshot Snapshot(string subnet, params SnapshotHost[] hosts) => new()
    {
        Taken = DateTimeOffset.Now,
        Subnet = S(subnet),
        ScannedPorts = [22, 80, 554],
        Hosts = [.. hosts],
    };

    [Fact]
    public void Comparison_reports_every_kind_of_change()
    {
        var older = Snapshot(
            "10.0.0.0/24",
            Host("10.0.0.1", "00:00:00:00:00:01", "gw", ports: [22]),
            Host("10.0.0.2", "00:00:00:00:00:02"),
            Host("10.0.0.3", "00:00:00:00:00:03"),
            Host("10.0.0.4", "00:00:00:00:00:04"),
            Host("10.0.0.5", "00:00:00:00:00:05", "old-name", type: "camera", ports: [80]),
            Host("10.0.0.9", "00:00:00:00:00:09")) with { Taken = DateTimeOffset.Now.AddDays(-1) };
        var newer = Snapshot(
            "10.0.0.0/24",
            Host("10.0.0.1", "00:00:00:00:00:01", "gw", ports: [22]),
            Host("10.0.0.22", "00:00:00:00:00:02"),
            Host("10.0.0.3", "00:00:00:00:00:33"),
            Host("10.0.0.5", "00:00:00:00:00:05", "new-name", HostState.ArpOnly, "recorder", ports: [80, 554]),
            Host("10.0.0.9", "00:00:00:00:00:09"),
            Host("10.0.0.50", "00:00:00:00:00:50"));

        var result = ScanComparer.Compare(newer, older);

        string[] Changes(ChangeKind kind) => result.Changes.Where(c => c.Kind == kind).Select(c => c.Address.ToString()).ToArray();
        Assert.Equal(["10.0.0.50"], Changes(ChangeKind.Appeared));
        Assert.Equal(["10.0.0.4"], Changes(ChangeKind.Disappeared));
        Assert.Equal(["10.0.0.22"], Changes(ChangeKind.AddressChanged));
        Assert.Equal(["10.0.0.3"], Changes(ChangeKind.MacChanged));
        Assert.Equal(["10.0.0.5"], Changes(ChangeKind.HostNameChanged));
        Assert.Equal(["10.0.0.5"], Changes(ChangeKind.PortsChanged));
        Assert.Equal(["10.0.0.5"], Changes(ChangeKind.TypeChanged));
        Assert.Equal(["10.0.0.5"], Changes(ChangeKind.AvailabilityChanged));
        Assert.Equal(2, result.Unchanged);
        Assert.Same(older, result.Older);
    }

    [Fact]
    public void Comparison_only_compares_what_both_scans_covered()
    {
        var older = Snapshot("10.0.0.0/24", Host("10.0.0.200", ports: [22]), Host("10.0.0.5", ports: [80])) with { Taken = DateTimeOffset.Now.AddHours(-1) };
        var newer = Snapshot("10.0.0.0/25", Host("10.0.0.5", ports: [])) with { ScannedPorts = [] };
        var result = ScanComparer.Compare(older, newer);
        Assert.Empty(result.Changes);
        Assert.Equal(2, result.Notes.Count);

        var other = ScanComparer.Compare(older, Snapshot("192.168.5.0/24"));
        Assert.Empty(other.Changes);
        Assert.Single(other.Notes);
    }

    [Fact]
    public void A_router_answering_for_many_addresses_is_not_mistaken_for_a_moving_device()
    {
        const string Proxy = "12:34:56:78:9A:BC";
        var older = Snapshot("10.0.0.0/24", Host("10.0.0.1", Proxy), Host("10.0.0.2", Proxy)) with { Taken = DateTimeOffset.Now.AddHours(-1) };
        var newer = Snapshot("10.0.0.0/24", Host("10.0.0.3", Proxy), Host("10.0.0.4", Proxy));
        var result = ScanComparer.Compare(older, newer);
        Assert.DoesNotContain(result.Changes, c => c.Kind == ChangeKind.AddressChanged);
        Assert.Equal(4, result.Changes.Count);
    }

    [Fact]
    public void Collected_facts_are_compared_and_missing_ones_are_said_to_be_missing()
    {
        var before = Host("10.0.0.5", "00:00:00:00:00:05") with
        {
            SwitchName = "sw", SwitchPort = "Gi1/0/1", Vlans = [10], PoeState = PoePortState.Delivering, PoeClass = 3, PoeWatts = 6.1, Firmware = "1.0", Model = "C1",
        };
        var older = Snapshot("10.0.0.0/24", before, Host("10.0.0.6", "00:00:00:00:00:06"), Host("10.0.0.200")) with
        {
            Taken = DateTimeOffset.Now.AddHours(-1), SwitchDataTaken = DateTimeOffset.Now.AddHours(-1), Links = [new SnapshotLink("sw", "Gi1/0/24", "core", "Te1", LinkClass.Confirmed)],
        };
        var newer = Snapshot("10.0.0.0/25",
            before with { SwitchPort = "Gi1/0/7", Vlans = [20], PoeWatts = 6.9, Firmware = "1.1", Model = null },
            Host("10.0.0.6", "00:00:00:00:00:06") with { SwitchName = "sw", SwitchPort = "Gi1/0/2" })
            with { SwitchDataTaken = DateTimeOffset.Now, Links = [new SnapshotLink("core", "Te2", "sw", "Gi1/0/23", LinkClass.Neighbor)] };

        var result = ScanComparer.Compare(older, newer);

        Assert.Equal([ChangeKind.SwitchPortChanged, ChangeKind.VlanChanged, ChangeKind.FirmwareChanged], result.Changes.Select(c => c.Kind));
        Assert.Equal(("sw | Gi1/0/1", "sw | Gi1/0/7"), (result.Changes[0].Before, result.Changes[0].After));
        var moved = result.Devices.Single(d => d.Address.ToString() == "10.0.0.5");
        Assert.Equal(DeviceStatus.Modified, moved.Status);
        Assert.Equal([ComparedField.Model], moved.NotCollected);

        // A port that only the newer scan knows is not a change.
        var quiet = result.Devices.Single(d => d.Address.ToString() == "10.0.0.6");
        Assert.Equal(DeviceStatus.Unchanged, quiet.Status);
        Assert.Contains(ComparedField.SwitchPort, quiet.NotCollected);
        Assert.Equal(DeviceStatus.NotCollected, result.Devices.Single(d => d.Address.ToString() == "10.0.0.200").Status);
        Assert.Contains(ComparedField.SerialNumber, result.NotCompared);
        Assert.DoesNotContain(ComparedField.Links, result.NotCompared);
        Assert.Equal([false, true], result.Links.Select(l => l.Added));

        // A clear step in consumption counts.
        var drawing = ScanComparer.Compare(older, newer with { Hosts = [before with { PoeWatts = 12.4 }] });
        Assert.Contains(drawing.Changes, c => c.Kind == ChangeKind.PoeChanged);
    }

    [Fact]
    public void Scan_history_is_kept_until_deleted_and_survives_a_damaged_file()
    {
        var history = new ScanHistory(_dir.File("scans"));
        var first = Snapshot("10.0.0.0/24", Host("10.0.0.1")) with { Taken = DateTimeOffset.Now.AddDays(-400) };
        var second = Snapshot("10.0.0.0/24");
        Assert.Null(history.Save(first));
        Assert.Null(history.Save(second));
        File.WriteAllText(Path.Combine(_dir.File("scans"), "junk.json"), "junk");
        Assert.Equal([second.Id, first.Id], history.LoadAll().Select(s => s.Id));
        Assert.Null(history.Delete(first.Id));
        Assert.Equal(second.Id, Assert.Single(history.LoadAll()).Id);
    }

    [Fact]
    public void A_snapshot_records_detected_devices_only()
    {
        var request = new ScanRequest { Subnet = S("10.0.0.0/24"), InterfaceIndex = 1, Source = A("10.0.0.2"), Ports = [80] };
        var snapshot = ScanSnapshot.Create(request, "Ethernet",
        [
            new HostResult { Address = A("10.0.0.1"), State = HostState.Responded, Ports = [new PortResult(80, PortStatus.Open, 1)], PortsScanned = true },
            new HostResult { Address = A("10.0.0.3"), State = HostState.NoResponse },
        ]);
        Assert.Equal(2, snapshot.Addresses);
        Assert.Equal([80], Assert.Single(snapshot.Hosts).OpenPorts);
        var json = JsonSerializer.Serialize(snapshot, JsonDefaults.Options);
        Assert.Equal(snapshot.Subnet, JsonSerializer.Deserialize<ScanSnapshot>(json, JsonDefaults.Options)!.Subnet);
    }
}
