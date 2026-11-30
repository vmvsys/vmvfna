using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

public sealed class InfrastructureStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly MemoryCredentials _credentials = new();

    public void Dispose() => _dir.Dispose();

    private SiteManager Sites() => new(_dir.Path, new SettingsService(_dir.File("settings.json")));

    private static SwitchSnapshot Snapshot(string address) => new()
    {
        Address = address,
        CollectedAt = new DateTimeOffset(2026, 11, 30, 8, 0, 0, TimeSpan.Zero),
        System = new SnmpSystemInfo { Name = "sw" },
        BridgeAddress = Core.Net.MacAddress.Parse(LabNetwork.AccessMac),
        ForwardingTable = [new FdbEntry(Core.Net.MacAddress.Parse(LabNetwork.Camera1), 1, 3, FdbSource.QBridgeMib, 10, 1)],
        Sections = [new SectionResult(CollectionSection.ForwardingTable, SectionState.Collected, 1)],
    };

    private static SnmpProfile Profile(string name = "Core switches") => new()
    {
        Name = name,
        Version = SnmpVersion.V3,
        UserName = "reader",
        Auth = SnmpAuthProtocol.Sha256,
        Priv = SnmpPrivProtocol.Aes128,
    };

    private static SnmpCredential Secret => new()
    {
        Version = SnmpVersion.V3,
        UserName = "reader",
        Auth = SnmpAuthProtocol.Sha256,
        AuthPassword = "auth-secret-value",
        Priv = SnmpPrivProtocol.Aes128,
        PrivPassword = "priv-secret-value",
    };

    [Fact]
    public void Secrets_stay_in_the_protected_store_and_never_reach_a_file()
    {
        var sites = Sites();
        var profiles = new SnmpProfiles(sites, _credentials);

        Assert.Null(profiles.Save(Profile(), Secret));

        var saved = Assert.Single(profiles.All);
        Assert.Equal("auth-secret-value", profiles.Credential(saved)!.AuthPassword);
        Assert.Single(_credentials.Entries);
        var export = _dir.File("site.vmvfna-site");
        Assert.Null(sites.Export(sites.Active.Id, export));
        foreach (var file in Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("secret-value", text);
        }

        var exported = File.ReadAllText(export);
        Assert.Contains("Core switches", exported);
        Assert.DoesNotContain("reader", exported);

        // The profile survives a restart.
        Assert.Equal("reader", new SnmpProfiles(Sites(), _credentials).All.Single().UserName);
    }

    [Fact]
    public void A_copied_or_imported_site_gets_the_profiles_and_switches_but_no_secrets()
    {
        var sites = Sites();
        var profiles = new SnmpProfiles(sites, _credentials);
        Assert.Null(profiles.Save(Profile(), Secret));
        var store = new InfrastructureStore(() => sites.InfrastructurePath(sites.Active.Id));
        Assert.Null(store.Save(new ManagedSwitch { Address = "10.0.0.2", ProfileId = profiles.All[0].Id, Snapshot = Snapshot("10.0.0.2") }));
        var original = sites.SaveAs("Original", []).Site!;
        Assert.Null(profiles.CopySecrets(SiteProfile.GuestId, original.Id));
        Assert.NotNull(profiles.Credential(profiles.All[0]));
        var export = _dir.File("export.json");
        Assert.Null(sites.Export(original.Id, export));

        var (imported, error) = sites.Import(export);
        Assert.Null(error);
        Assert.Null(sites.Open(imported!.Id));
        store.Reload();

        var profile = Assert.Single(profiles.All);
        Assert.Null(profiles.Credential(profile));
        var entry = Assert.Single(store.Switches);
        Assert.Equal(profile.Id, entry.ProfileId);
        Assert.Equal(10, entry.Snapshot!.ForwardingTable.Single().Vlan);

        var (copy, copyError) = sites.Duplicate(original.Id);
        Assert.Null(copyError);
        Assert.Single(sites.SwitchesOf(copy!.Id));
    }

    [Fact]
    public void Switches_belong_to_their_site()
    {
        var sites = Sites();
        var store = new InfrastructureStore(() => sites.InfrastructurePath(sites.Active.Id));
        store.Save(new ManagedSwitch { Address = "10.0.0.2", Snapshot = Snapshot("10.0.0.2") });
        var first = sites.SaveAs("Office", []).Site!;
        var (other, _) = sites.Create("Warehouse", string.Empty, false);

        sites.Open(other!.Id);
        store.Reload();
        Assert.Empty(store.Switches);

        sites.Open(first.Id);
        store.Reload();
        Assert.Equal("sw", Assert.Single(store.Snapshots).DisplayName);
    }

    [Fact]
    public void Removing_a_profile_or_a_site_removes_its_secrets()
    {
        var sites = Sites();
        var profiles = new SnmpProfiles(sites, _credentials);
        profiles.Save(Profile("a"), Secret);
        profiles.Save(Profile("b"), Secret);

        Assert.NotNull(profiles.Save(Profile("A"), null));
        Assert.NotNull(profiles.Save(Profile(" "), null));
        Assert.Null(profiles.Remove(profiles.All.Single(p => p.Name == "a").Id));
        Assert.Single(_credentials.Entries);

        Assert.Null(profiles.ForgetSite(sites.Active.Id));
        Assert.Empty(_credentials.Entries);
    }

    [Fact]
    public void A_profile_that_no_longer_fits_its_secret_is_not_used()
    {
        var profiles = new SnmpProfiles(Sites(), _credentials);
        profiles.Save(Profile(), Secret);

        Assert.Null(profiles.Save(profiles.All[0] with { Version = SnmpVersion.V2c }, null));

        Assert.Null(profiles.Credential(profiles.All[0]));
        var tooShort = new SnmpCredential { Version = SnmpVersion.V3, UserName = "x", Auth = SnmpAuthProtocol.Sha1, AuthPassword = "short" };
        Assert.NotNull(profiles.Save(Profile("short"), tooShort));
    }

    [Fact]
    public void A_damaged_or_hand_edited_switch_file_is_repaired()
    {
        var path = _dir.File("infrastructure.json");
        File.WriteAllText(path, """
            { "switches": [ { "address": "10.0.0.2", "snapshot": { "address": "10.0.0.2", "collectedAt": "2026-11-30T00:00:00Z", "interfaces": null, "lldpNeighbors": [ null ] } },
                            { "address": "nonsense" }, { "address": "10.0.0.2" }, null ] }
            """);

        var store = new InfrastructureStore(() => path);

        var snapshot = Assert.Single(store.Switches).Snapshot!;
        Assert.Empty(snapshot.Interfaces);
        Assert.Empty(snapshot.LldpNeighbors);
    }

    private sealed class MemoryCredentials : ICredentialStore
    {
        public Dictionary<string, DeviceCredential> Entries { get; } = [];

        public bool IsAvailable => true;

        public DeviceCredential? Read(string key) => Entries.GetValueOrDefault(key);

        public bool Save(string key, DeviceCredential credential)
        {
            Entries[key] = credential;
            return true;
        }

        public void Delete(string key) => Entries.Remove(key);
    }
}
