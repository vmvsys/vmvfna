using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

public class SwitchCollectorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SwitchSnapshot> Collect(FakeSnmpAgent agent, SnmpCredential? credential = null, CollectionOptions? options = null)
    {
        var result = await new SwitchCollector(new SnmpClient()).CollectAsync(LabNetwork.To(agent), credential ?? FakeSnmpAgent.CommunityCredential, options, null, Ct);
        Assert.Equal(SnmpFailure.None, result.Failure);
        return result.Snapshot!;
    }

    [Theory]
    [InlineData(SnmpVersion.V1)]
    [InlineData(SnmpVersion.V2c)]
    [InlineData(SnmpVersion.V3)]
    public async Task Every_section_is_read_from_a_switch(SnmpVersion version)
    {
        await using var agent = LabNetwork.AccessSwitch();
        var credential = version == SnmpVersion.V3 ? agent.UserCredential() : new SnmpCredential { Version = version, Community = FakeSnmpAgent.Community };

        var snapshot = await Collect(agent, credential);

        Assert.All(snapshot.Sections, s => Assert.True(s.State == SectionState.Collected, $"{s.Section}: {s.State} {s.Detail}"));
        Assert.Equal("sw-access", snapshot.DisplayName);
        Assert.Equal(MacAddress.Parse(LabNetwork.AccessMac), snapshot.BridgeAddress);
        Assert.Equal(7, snapshot.Interfaces.Count);

        var first = snapshot.Interface(1)!;
        Assert.Equal(("Gi1/0/1", "GigabitEthernet1/0/1", "Entrance camera"), (first.Name, first.Description, first.Alias));
        Assert.Equal((1_000_000_000L, true, 1, 1UL), (first.SpeedBitsPerSecond, first.AdminUp, first.OperStatus, first.InErrors));
        Assert.True(first.LargeCounters);
        Assert.Equal(5_000_000_001UL, first.InOctets);
        Assert.Equal(20_000_000_000L, snapshot.Interface(100)!.SpeedBitsPerSecond);
        Assert.Equal([25, 26], snapshot.Interfaces.Where(i => i.LagIndex == 100).Select(i => i.Index));

        Assert.Equal(24, snapshot.IfIndexOfBridgePort(4));
        Assert.Equal([(10, "Cameras", 1), (20, "Office", 2)], snapshot.Vlans.Select(v => (v.Id, v.Name!, v.FdbId!.Value)));
        Assert.Equal(new PortVlan(1, 10), Assert.Single(snapshot.PortVlans));

        var camera = Assert.Single(snapshot.ForwardingTable, e => e.Mac == MacAddress.Parse(LabNetwork.Camera1));
        Assert.Equal((1, (int?)10, FdbSource.QBridgeMib, FdbEntry.Learned), (camera.BridgePort, camera.Vlan, camera.Source, camera.Status));
        Assert.Equal(7, snapshot.ForwardingTable.Count);

        Assert.Equal(LabNetwork.AccessMac, snapshot.LldpChassisId);
        var core = Assert.Single(snapshot.LldpNeighbors, n => n.SystemName == "sw-core");
        Assert.Equal((524, (int?)24, LocalPortSource.Matched, "Te1/0/1", LabNetwork.CoreMac), (core.LocalPort, core.LocalIfIndex, core.LocalSource, core.PortId, core.ChassisId));
        Assert.Equal(["bridge", "router"], core.Capabilities);
        Assert.Equal([LabNetwork.CoreAddress], core.ManagementAddresses);
        Assert.Equal(2, snapshot.LldpNeighbors.Single(n => n.SystemName == "phone-reception").LocalIfIndex);

        var cdp = Assert.Single(snapshot.CdpNeighbors);
        Assert.Equal((24, "sw-core.example", LabNetwork.CoreAddress, "TenGigabitEthernet1/0/1"), (cdp.LocalIfIndex, cdp.DeviceId, cdp.Address, cdp.PortId));
        Assert.Equal(["router", "switch"], cdp.Capabilities);

        var chassis = Assert.Single(snapshot.Entities);
        Assert.Equal(("LAB-24P", "LAB0001"), (chassis.Model, chassis.Serial));

        Assert.Equal(3, snapshot.PoePorts.Count);
        var powered = snapshot.PoePorts[0];
        Assert.Equal((true, 3, 4, 15_400L, 11_200L), (powered.AdminEnabled!.Value, powered.Detection, powered.Classification, powered.AllocatedMilliwatts, powered.ConsumptionMilliwatts));
        Assert.False(snapshot.PoePorts[1].HasVendorPower);
        Assert.Equal((370L, 18L, 80), (snapshot.PoeSupplies[0].BudgetWatts, snapshot.PoeSupplies[0].ConsumptionWatts, snapshot.PoeSupplies[0].ThresholdPercent));

        // Only reading requests were sent.
        Assert.All(agent.PduTypes, type => Assert.Contains(type, new[] { BerTag.GetRequest, BerTag.GetNextRequest, BerTag.GetBulkRequest }));
    }

    [Fact]
    public async Task A_device_with_only_the_system_group_has_empty_sections_and_nothing_invented()
    {
        await using var agent = new FakeSnmpAgent();

        var snapshot = await Collect(agent);

        Assert.All(snapshot.Sections, s => Assert.Equal(SectionState.Empty, s.State));
        Assert.Empty(snapshot.Interfaces);
        Assert.Empty(snapshot.ForwardingTable);
        Assert.Null(snapshot.BridgeAddress);
    }

    [Fact]
    public async Task Only_the_requested_sections_are_read()
    {
        await using var agent = LabNetwork.AccessSwitch();

        var snapshot = await Collect(agent, options: new CollectionOptions { Sections = new HashSet<CollectionSection> { CollectionSection.Poe } });

        Assert.Equal(SectionState.Collected, snapshot.Section(CollectionSection.Poe).State);
        Assert.Equal(SectionState.NotCollected, snapshot.Section(CollectionSection.Interfaces).State);
        Assert.Empty(snapshot.Interfaces);
    }

    [Fact]
    public async Task A_cut_off_table_is_reported_as_partial()
    {
        await using var agent = LabNetwork.AccessSwitch();

        var snapshot = await Collect(agent, options: new CollectionOptions { MaxRows = 3 });

        var table = snapshot.Section(CollectionSection.ForwardingTable);
        Assert.Equal(SectionState.Partial, table.State);
        Assert.False(table.IsComplete);
        Assert.Contains("row limit", table.Detail);
    }

    [Fact]
    public async Task A_silent_device_and_a_wrong_community_give_no_snapshot()
    {
        await using var agent = LabNetwork.AccessSwitch();
        var options = LabNetwork.To(agent) with { Timeout = TimeSpan.FromMilliseconds(200), Retries = 0 };

        var result = await new SwitchCollector(new SnmpClient()).CollectAsync(options, new SnmpCredential { Community = "wrong" }, null, null, Ct);

        Assert.Equal(SnmpFailure.NoAnswer, result.Failure);
        Assert.Null(result.Snapshot);
    }

    [Theory]
    [InlineData(SnmpVersion.V2c)]
    [InlineData(SnmpVersion.V3)]
    public async Task Bridge_tables_can_be_read_per_VLAN(SnmpVersion version)
    {
        await using var agent = new FakeSnmpAgent();
        var main = new MibTree(agent.Values);
        main.Interface(1, "Gi0/1").Interface(2, "Gi0/2");
        main.Number("1.3.6.1.4.1.9.9.46.1.3.1.1.2.1.10", 1).Number("1.3.6.1.4.1.9.9.46.1.3.1.1.2.1.20", 1)
            .Number("1.3.6.1.4.1.9.9.46.1.3.1.1.2.1.1002", 1);
        foreach (var (vlan, mac, port, ifIndex) in new[] { (10, LabNetwork.Camera1, 49, 1), (20, LabNetwork.Phone, 50, 2) })
        {
            var tree = new Dictionary<string, (byte Tag, byte[] Content)>();
            new MibTree(tree).Learned(mac, port).BridgePort(port, ifIndex);
            agent.Contexts[version == SnmpVersion.V3 ? $"vlan-{vlan}" : $"{vlan}"] = tree;
        }

        var credential = version == SnmpVersion.V3 ? agent.UserCredential() : FakeSnmpAgent.CommunityCredential;
        var snapshot = await Collect(agent, credential, new CollectionOptions { PerVlanBridge = true });

        Assert.Equal([10, 20], snapshot.Vlans.Select(v => v.Id));
        Assert.Equal(2, snapshot.ForwardingTable.Count);
        var phone = snapshot.ForwardingTable.Single(e => e.Mac == MacAddress.Parse(LabNetwork.Phone));
        Assert.Equal((20, 50, FdbSource.BridgeMibPerVlan), (phone.Vlan!.Value, phone.BridgePort, phone.Source));
        Assert.Equal(2, snapshot.IfIndexOfBridgePort(50, 20));
        Assert.Equal(SectionState.Collected, snapshot.Section(CollectionSection.ForwardingTable).State);
    }

    [Fact]
    public async Task A_shared_filtering_database_does_not_name_a_VLAN()
    {
        await using var agent = new FakeSnmpAgent();
        new MibTree(agent.Values).Vlan(10, 7, "A").Vlan(20, 7, "B").VlanLearned(7, LabNetwork.Camera1, 1);

        var snapshot = await Collect(agent);

        var entry = Assert.Single(snapshot.ForwardingTable);
        Assert.Null(entry.Vlan);
        Assert.Equal(7, entry.FdbId);
    }

    [Fact]
    public async Task Reading_can_be_cancelled()
    {
        await using var agent = LabNetwork.AccessSwitch();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var progress = new CancelOn(stop);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SwitchCollector(new SnmpClient())
            .CollectAsync(LabNetwork.To(agent), FakeSnmpAgent.CommunityCredential, null, progress, stop.Token));
    }

    [Fact]
    public void Definitions_name_and_format_values()
    {
        var mib = SnmpMib.BuiltIn;

        Assert.Equal("ifOperStatus.3", mib.Name("1.3.6.1.2.1.2.2.1.8.3"));
        Assert.Equal("1.3.6.1.4.1.99999.1", mib.Name("1.3.6.1.4.1.99999.1"));
        Assert.Equal("1.3.6.1.2.1.1.5.0", mib.Resolve("sysName.0"));
        Assert.Equal("1.3.6.1.2.1.1", mib.Resolve(".1.3.6.1.2.1.1"));
        Assert.Null(mib.Resolve("noSuchName"));
        Assert.Equal("down (2)", mib.Format(new SnmpVarBind("1.3.6.1.2.1.2.2.1.8.3", BerTag.Integer, [2])));
        Assert.Equal("00:11:22:33:44:01", mib.Format(new SnmpVarBind("1.3.6.1.2.1.2.2.1.6.1", BerTag.OctetString, MibTree.MacBytes(LabNetwork.Camera1))));
        Assert.Equal("00:FF:10", mib.Format(new SnmpVarBind("1.3.6.1.4.1.99999.1", BerTag.OctetString, [0, 255, 16])));
        Assert.Equal("1d 00:00:01 (8640100)", mib.Format(new SnmpVarBind("1.3.6.1.2.1.1.3.0", BerTag.TimeTicks, [0x00, 0x83, 0xD6, 0x64])));
        Assert.Equal("10.0.0.1", mib.Format(new SnmpVarBind("1.3.6.1.4.1.99999.2", BerTag.IpAddress, [10, 0, 0, 1])));
        Assert.Equal("noSuchObject", mib.Format(new SnmpVarBind("1.3.6.1.4.1.99999.3", BerTag.NoSuchObject, [])));
        Assert.Contains(mib.Profiles, p => p.Id == "lldp" && p.Ru.Length > 0);
        Assert.All(mib.Profiles.SelectMany(p => p.Roots), root => Assert.NotNull(Oid.Parse(root)));
    }

    [Fact]
    public void A_user_file_extends_the_definitions_and_a_broken_one_is_reported()
    {
        using var folder = new TempDirectory();
        var file = Path.Combine(folder.Path, "snmp-mibs.json");
        File.WriteAllText(file, """
            { "version": 1,
              "objects": [ { "oid": "1.3.6.1.4.1.99999.1", "name": "acmeFanState", "module": "ACME-MIB", "values": { "1": "ok" } } ],
              "profiles": [ { "id": "acme", "en": "Acme fans", "roots": [ "1.3.6.1.4.1.99999" ] } ] }
            """);

        var extended = SnmpMib.Load(file);

        Assert.Null(extended.UserFileProblem);
        Assert.Equal("ok (1)", extended.Format(new SnmpVarBind("1.3.6.1.4.1.99999.1.0", BerTag.Integer, [1])));
        Assert.Contains(extended.Profiles, p => p.Id == "acme" && p.Ru == "Acme fans");
        Assert.Contains(extended.Profiles, p => p.Id == "system");

        File.WriteAllText(file, """{ "version": 1, "objects": [ { "oid": "not a number", "name": "x" } ] }""");
        var broken = SnmpMib.Load(file);
        Assert.NotNull(broken.UserFileProblem);
        Assert.Equal("sysName.0", broken.Name("1.3.6.1.2.1.1.5.0"));
    }

    private sealed class CancelOn(CancellationTokenSource source) : IProgress<CollectionProgress>
    {
        public void Report(CollectionProgress value) => source.Cancel();
    }
}
