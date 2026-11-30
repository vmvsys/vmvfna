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
    public void The_program_starts_with_an_empty_guest_profile()
    {
        var (settings, sites, inventory) = Start();

        Assert.True(sites.IsGuest);
        Assert.Empty(sites.Sites);
        Assert.Empty(inventory.Records);
        Assert.Null(settings.Current.SelectedAdapterId);
        Assert.False(sites.HasChanges([]));
        Assert.NotNull(sites.Save());
        Assert.Empty(sites.Warnings);

        inventory.Update(Device("192.168.1.9", "office"));
        Assert.True(sites.HasChanges([]));
    }

    [Fact]
    public void The_chosen_interface_stays_only_when_configuration_starts_with_the_program()
    {
        var first = Start();
        first.Settings.Update(s =>
        {
            s.SelectedAdapterId = "{1}";
            s.Startup.StartConfigurationOnLaunch = true;
        });
        first.Sites.EndSession();

        var second = Start();
        Assert.Equal("{1}", second.Settings.Current.SelectedAdapterId);
        Assert.False(second.Sites.HasChanges([]));
        second.Settings.Update(s => s.Startup.StartConfigurationOnLaunch = false);
        second.Sites.EndSession();

        Assert.Null(Start().Settings.Current.SelectedAdapterId);
    }

    [Fact]
    public void A_guest_profile_is_saved_under_a_name_with_its_data_notes_and_files()
    {
        var (settings, sites, inventory) = Start();
        settings.Update(s => s.Profiles.Add(new SubnetProfile { Subnet = S("10.77.0.0/24"), Enabled = true }));
        inventory.Update(Device("10.77.0.5", "camera"));
        var note = Path.Combine(sites.ContentDirectory(SiteProfile.GuestId), ProfileFolders.Files, "plan.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(note)!);
        File.WriteAllText(note, "cabinet 2");

        Assert.NotNull(sites.SaveAs("   ").Error);
        var (saved, error) = sites.SaveAs("Plant: north/1", []);

        Assert.Null(error);
        Assert.False(sites.IsGuest);
        Assert.False(sites.HasChanges([]));
        var folder = sites.ContentDirectory(saved!.Id);
        Assert.Equal("Plant_ north_1", Path.GetFileName(folder));
        Assert.Equal("cabinet 2", File.ReadAllText(Path.Combine(folder, ProfileFolders.Files, "plan.txt")));
        Assert.True(File.Exists(Path.Combine(folder, ProfileFolders.Settings, "devices.json")));
        Assert.True(File.Exists(Path.Combine(folder, ProfileFolders.Settings, ProfileFolders.ProfileFile)));
        Assert.NotEmpty(ProfileLog.Read(folder));
        Assert.False(Directory.Exists(Path.Combine(_dir.Path, "Guest")));
        Assert.NotNull(sites.SaveAs("plant: north/1").Error);
    }

    [Fact]
    public void Nothing_reaches_a_profile_until_it_is_saved()
    {
        var (settings, sites, inventory) = Start();
        inventory.Update(Device("192.168.1.9", "first visit"));
        var saved = sites.SaveAs("Office", []).Site!;
        var monitors = new List<MonitorEntry> { new() { Address = A("192.168.1.9"), Name = "gw", Method = MonitorMethod.Tcp, Port = 80 } };

        inventory.Update(Device("192.168.1.10", "second"));
        settings.Update(s => s.Profiles.Add(new SubnetProfile { Subnet = S("10.77.0.0/24"), Enabled = true }));
        Assert.True(sites.HasChanges([]));

        // Given up: the profile is as it was saved.
        Assert.Null(sites.Open(saved.Id));
        Assert.Single(inventory.Records);
        Assert.DoesNotContain(settings.Current.Profiles, p => p.Subnet == S("10.77.0.0/24"));
        Assert.False(sites.HasChanges(sites.Active.Settings.Monitors));

        // Saved: it is there at the next start, which again is a guest.
        inventory.Update(Device("192.168.1.10", "second"));
        settings.Update(s => s.Profiles.Add(new SubnetProfile { Subnet = S("10.77.0.0/24"), Enabled = true }));
        Assert.Null(sites.Save(monitors, "Ethernet"));
        sites.EndSession();

        var restarted = Start();
        Assert.True(restarted.Sites.IsGuest);
        Assert.Empty(restarted.Inventory.Records);
        Assert.DoesNotContain(restarted.Settings.Current.Profiles, p => p.Subnet == S("10.77.0.0/24"));
        Assert.Null(restarted.Sites.Open(saved.Id));
        Assert.Equal(2, restarted.Inventory.Records.Count);
        Assert.Contains(restarted.Settings.Current.Profiles, p => p.Subnet == S("10.77.0.0/24"));
        Assert.Equal(monitors, restarted.Sites.Active.Settings.Monitors);
        Assert.Equal("Ethernet", restarted.Sites.Active.Settings.PreferredAdapterName);
        Assert.False(restarted.Sites.HasChanges(monitors));
    }

    [Fact]
    public void The_network_setup_of_a_site_is_part_of_its_profile()
    {
        var (_, sites, _) = Start();
        var network = new SiteNetworkState
        {
            AutoConfigure = true,
            AdapterId = "{1}",
            AdapterName = "Ethernet",
            Static = new Core.Broker.Ipv4Configuration { Address = A("10.1.1.5"), PrefixLength = 24, Gateway = A("10.1.1.1"), DnsServers = [A("10.1.1.1")] },
        };
        Assert.Null(sites.SaveNetworkState(network));
        Assert.True(sites.HasChanges([]));
        var saved = sites.SaveAs("Office", []).Site!;
        sites.OpenGuest();
        Assert.True(sites.Active.Settings.Network.IsEmpty);

        Assert.Null(sites.Open(saved.Id));

        var back = sites.Active.Settings.Network;
        Assert.True(back.AutoConfigure);
        Assert.Equal(A("10.1.1.5"), back.Static!.Address);
        Assert.Equal(A("10.1.1.1"), Assert.Single(back.Static.DnsServers));
    }

    [Fact]
    public void Unsaved_work_of_a_run_that_did_not_end_properly_comes_back()
    {
        var first = Start();
        first.Inventory.Update(Device("192.168.1.9", "unsaved"));
        first.Inventory.Save();

        var second = Start();

        Assert.True(second.Sites.IsResumed);
        Assert.True(second.Sites.IsGuest);
        Assert.Equal("unsaved", Assert.Single(second.Inventory.Records).Description);
        Assert.True(second.Sites.HasChanges([]));
        second.Sites.EndSession();

        var third = Start();
        Assert.False(third.Sites.IsResumed);
        Assert.Empty(third.Inventory.Records);
    }

    [Fact]
    public void Files_of_an_unsaved_guest_are_never_removed_by_starting_the_program()
    {
        var first = Start();
        var folder = Path.Combine(first.Sites.ContentDirectory(SiteProfile.GuestId), ProfileFolders.Files);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "backup.cfg"), "config");
        File.WriteAllText(_dir.File("Session/session.json"), "{{{");

        var second = Start();

        Assert.True(second.Sites.IsGuest);
        Assert.Single(Directory.GetFiles(_dir.Path, "backup.cfg", SearchOption.AllDirectories));
        Assert.NotEmpty(second.Sites.Warnings);
    }

    [Fact]
    public void Sites_of_an_earlier_version_become_profiles_and_their_files_stay()
    {
        // Files as version 3011262236 wrote them: the live settings belong to the open site.
        var old = new SettingsService(_dir.File("settings.json"));
        old.Update(s => s.DhcpWaitSeconds = 33);
        old.Update(s => s.Profiles.RemoveAt(0));
        File.WriteAllText(_dir.File("devices.json"), """{ "SchemaVersion": 1, "Devices": [ { "Id": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "IpAddress": "192.168.1.9", "Description": "Core switch", "Category": "Switch", "IsFavorite": true, "OpenPorts": [22] } ] }""");
        const string Other = "0123456789abcdef0123456789abcdef";
        Directory.CreateDirectory(_dir.File($"sites/{Other}/scans"));
        File.WriteAllText(_dir.File($"sites/{Other}/site.json"), $$$"""{ "Site": { "Id": "{{{Other}}}", "Name": "Warehouse", "Notes": "north gate" } }""");
        File.WriteAllText(_dir.File($"sites/{Other}/devices.json"), """{ "Devices": [ { "Id": "7f9619ff-8b86-d011-b42d-00c04fc964ff", "IpAddress": "10.0.0.9", "Description": "camera", "OpenPorts": [] } ] }""");
        var before = File.ReadAllText(_dir.File("devices.json"));

        var (settings, sites, inventory) = Start();

        Assert.True(sites.IsGuest);
        Assert.Empty(inventory.Records);
        Assert.Equal(33, settings.Current.DhcpWaitSeconds);
        Assert.Equal(["Default site", "Warehouse"], sites.Sites.Select(s => s.Name));
        var main = sites.Sites[0];
        Assert.Equal(SiteProfile.DefaultId, main.Id);
        Assert.Equal(13, main.Settings.Profiles.Count);
        Assert.Equal("Core switch", Assert.Single(sites.DevicesOf(main.Id)).Description);
        Assert.Equal("camera", Assert.Single(sites.DevicesOf(Other)).Description);
        Assert.Equal("north gate", sites.Find(Other)!.Notes);
        Assert.Equal(before, File.ReadAllText(_dir.File("devices.json")));
        Assert.Empty(sites.Warnings);

        // Once only: deleting a migrated profile does not bring it back.
        Assert.Null(sites.Delete(Other));
        sites.EndSession();
        Assert.Single(Start().Sites.Sites);
    }

    [Fact]
    public void A_fresh_installation_has_no_profiles()
    {
        Start().Sites.EndSession();
        Assert.Empty(Start().Sites.Sites);
    }

    [Fact]
    public void Create_edit_duplicate_delete()
    {
        var (_, sites, inventory) = Start();
        Assert.NotNull(sites.Create("  ", "", false).Error);
        var site = sites.Create("Lab", "test", true).Site!;
        Assert.NotNull(sites.Create("lab", "", false).Error);
        Assert.Null(sites.Edit(site.Id, "Lab 2", "d", "notes"));
        Assert.Equal(("Lab 2", "d", "notes"), (sites.Find(site.Id)!.Name, sites.Find(site.Id)!.Description, sites.Find(site.Id)!.Notes));
        Assert.Equal("Lab 2", Path.GetFileName(sites.ContentDirectory(site.Id)));
        Assert.NotNull(sites.Edit(SiteProfile.GuestId, "x", "", ""));

        inventory.Update(Device("192.168.1.9", "office"));
        var office = sites.SaveAs("Office", []).Site!;
        var copy = sites.Duplicate(office.Id).Site!;
        Assert.Single(sites.DevicesOf(copy.Id));
        Assert.NotEqual(office.Id, copy.Id);

        Assert.NotNull(sites.Delete(office.Id));
        Assert.Null(sites.Delete(site.Id));
        Assert.Null(sites.Delete(copy.Id));
        Assert.Null(sites.Find(copy.Id));
        Assert.Single(sites.DevicesOf(office.Id));
    }

    [Fact]
    public void A_renamed_open_profile_gets_its_folder_when_saved()
    {
        var (_, sites, _) = Start();
        var office = sites.SaveAs("Office", []).Site!;
        File.WriteAllText(Path.Combine(sites.ContentDirectory(office.Id), "kept.txt"), "x");

        Assert.Null(sites.Edit(office.Id, "Head office", "", ""));
        Assert.True(sites.HasChanges([]));
        Assert.Null(sites.Save([]));

        var folder = sites.ContentDirectory(office.Id);
        Assert.Equal("Head office", Path.GetFileName(folder));
        Assert.True(File.Exists(Path.Combine(folder, "kept.txt")));
        sites.EndSession();
        Assert.Equal("Head office", Assert.Single(Start().Sites.Sites).Name);
    }

    [Fact]
    public void A_profile_folder_copied_by_hand_is_a_profile_of_its_own()
    {
        var (_, sites, _) = Start();
        var office = sites.SaveAs("Office", []).Site!;
        ProfileFolders.Copy(sites.ContentDirectory(office.Id), Path.Combine(sites.ProfilesDirectory, "Office copy"));
        sites.EndSession();

        var profiles = Start().Sites.Sites;

        Assert.Equal(["Office", "Office copy"], profiles.Select(p => p.Name));
        Assert.Equal(2, profiles.Select(p => p.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("Site: A/B", "Site_ A_B")]
    [InlineData("  trailing. . ", "trailing")]
    [InlineData("..", "Profile")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("Склад №2", "Склад №2")]
    [InlineData("", "Profile")]
    public void Folder_names_are_ones_windows_accepts(string name, string expected) =>
        Assert.Equal(expected, ProfileFolders.SafeName(name));

    [Fact]
    public void Export_and_import_make_a_new_site_with_devices_and_scans()
    {
        var (_, sites, inventory) = Start();
        inventory.Update(Device("10.0.0.9", "plc") with { Rtsp = new RtspFacts { Url = "rtsp://10.0.0.9/x?password=hunter2" } });
        var site = sites.SaveAs("Plant", []).Site!;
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
        Assert.Empty(sites.Sites);
    }

    [Fact]
    public void Hostile_values_in_an_imported_file_are_repaired()
    {
        var (_, sites, _) = Start();
        File.WriteAllText(_dir.File("odd.json"), """
            { "Format": "vmvfna-site", "Site": { "Id": "..\\..\\Windows", "Name": "..\\Odd",
              "Settings": { "Scanner": { "Concurrency": 100000 }, "Monitors": [ { "Address": "0.0.0.0" }, { "Address": "10.0.0.1", "Method": "Tcp", "Port": 70000 } ],
                "Network": { "Static": { "Address": "224.0.0.1", "PrefixLength": 24 } } } },
              "Devices": [ null, { "IpAddress": "10.0.0.1", "Description": null } ] }
            """);
        var imported = sites.Import(_dir.File("odd.json")).Site!;
        Assert.True(SiteProfile.IsValidId(imported.Id));
        Assert.Equal(sites.ProfilesDirectory, Path.GetDirectoryName(sites.ContentDirectory(imported.Id)));
        Assert.Equal(128, imported.Settings.Scanner.Concurrency);
        Assert.Empty(imported.Settings.Monitors);
        Assert.Null(imported.Settings.Network.Static);
        Assert.Equal(string.Empty, Assert.Single(sites.DevicesOf(imported.Id)).Description);
    }

    [Fact]
    public void A_damaged_profile_file_is_reported_and_other_profiles_load()
    {
        var (_, sites, _) = Start();
        var good = sites.Create("Good", "", false).Site!;
        var bad = sites.Create("Bad", "", false).Site!;
        var path = Path.Combine(sites.ContentDirectory(bad.Id), ProfileFolders.Settings, ProfileFolders.ProfileFile);
        sites.EndSession();
        File.WriteAllText(path, "{{{");
        File.Delete(path + ".bak");

        var restarted = Start();

        Assert.NotEmpty(restarted.Sites.Warnings);
        Assert.True(restarted.Sites.IsGuest);
        Assert.NotNull(restarted.Sites.Find(good.Id));
        Assert.Null(restarted.Sites.Find(bad.Id));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "profile.json.corrupt-*"));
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
