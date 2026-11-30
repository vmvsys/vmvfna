using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

public class PortMapperTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MacAddress Mac(string text) => MacAddress.Parse(text);

    private static async Task<SwitchSnapshot> AccessSnapshot()
    {
        await using var agent = LabNetwork.AccessSwitch();
        var result = await new SwitchCollector(new SnmpClient()).CollectAsync(LabNetwork.To(agent), FakeSnmpAgent.CommunityCredential, null, null, Ct);
        return result.Snapshot!;
    }

    /// <summary>A switch built by hand: ports 1-8, bridge port equals ifIndex.</summary>
    private static SwitchSnapshot Switch(string name, string address, params (string Mac, int Port)[] learned) => new()
    {
        Address = address,
        CollectedAt = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero),
        System = new SnmpSystemInfo { Name = name },
        Sections = [.. Enum.GetValues<CollectionSection>().Select(s => new SectionResult(s, SectionState.Collected))],
        Interfaces = [.. Enumerable.Range(1, 8).Select(i => new SwitchInterface { Index = i, Name = $"Gi0/{i}" })],
        BridgePorts = [.. Enumerable.Range(1, 8).Select(i => new BridgePortMap(i, i))],
        ForwardingTable = [.. learned.Select(l => new FdbEntry(Mac(l.Mac), l.Port, FdbEntry.Learned, FdbSource.BridgeMib))],
    };

    [Fact]
    public async Task A_single_address_on_an_access_port_is_found_with_high_confidence()
    {
        var snapshot = await AccessSnapshot();

        var mapping = PortMapper.Find(Mac(LabNetwork.Camera1), [snapshot]);

        var best = mapping.Best!;
        Assert.Equal(("Gi1/0/1", 1, 1, PortConfidence.High, 1), (best.PortName, best.IfIndex!.Value, best.BridgePort!.Value, best.Confidence, best.AddressesOnPort));
        Assert.Equal([10], best.Vlans);
        Assert.Equal("Entrance camera", best.Interface!.Alias);
        Assert.Contains(best.Evidence, e => e.Contains("VLAN 10 (Q-BRIDGE-MIB)", StringComparison.Ordinal));
        Assert.Contains(best.Evidence, e => e.Contains("Bridge port 1 is interface Gi1/0/1", StringComparison.Ordinal));
        Assert.Empty(mapping.Notes);
    }

    [Fact]
    public async Task A_telephone_with_a_computer_behind_it_is_not_an_uplink()
    {
        var snapshot = await AccessSnapshot();

        var computer = PortMapper.Find(Mac(LabNetwork.Computer), [snapshot]).Best!;
        Assert.Equal(("Gi1/0/2", PortConfidence.Medium), (computer.PortName, computer.Confidence));
        Assert.Contains(computer.Evidence, e => e.Contains("telephone", StringComparison.Ordinal));

        var phone = PortMapper.Find(Mac(LabNetwork.Phone), [snapshot]).Best!;
        Assert.Equal(("Gi1/0/2", PortConfidence.Confirmed), (phone.PortName, phone.Confidence));
    }

    [Fact]
    public async Task An_address_behind_an_uplink_or_aggregation_is_never_given_as_the_port()
    {
        var snapshot = await AccessSnapshot();

        var uplink = PortMapper.Find(Mac(LabNetwork.Camera2), [snapshot]);
        Assert.Null(uplink.Best);
        var candidate = Assert.Single(uplink.Candidates);
        Assert.Equal(("Gi1/0/24", PortConfidence.Low, "sw-core"), (candidate.PortName, candidate.Confidence, candidate.Beyond!.DisplayName));
        Assert.Contains(uplink.Notes, n => n.Contains("ports that lead further", StringComparison.Ordinal));

        var aggregated = PortMapper.Find(Mac(LabNetwork.BehindLag), [snapshot]).Candidates.Single();
        Assert.Equal("Po1", aggregated.PortName);
        Assert.Equal(["Gi1/0/25", "Gi1/0/26"], aggregated.Members);
        Assert.Equal(PortConfidence.Medium, aggregated.Confidence);
    }

    [Fact]
    public async Task The_neighbour_protocol_names_a_device_by_its_management_address()
    {
        var snapshot = await AccessSnapshot();

        var mapping = PortMapper.Find(Mac("02:99:00:00:00:99"), [snapshot], Ipv4Address.Parse(LabNetwork.CoreAddress));

        var best = mapping.Best!;
        Assert.Equal(("Gi1/0/24", PortConfidence.Confirmed), (best.PortName, best.Confidence));
        Assert.Null(best.BridgePort);
    }

    [Fact]
    public void The_edge_port_wins_over_the_uplink_across_several_switches()
    {
        var core = Switch("core", "10.0.0.1", (LabNetwork.Camera1, 1)) with
        {
            LldpNeighbors = [new LldpNeighbor { LocalPort = 1, LocalIfIndex = 1, LocalSource = LocalPortSource.Matched, SystemName = "edge", Capabilities = ["bridge"] }],
        };
        var edge = Switch("edge", "10.0.0.2", (LabNetwork.Camera1, 5), (LabNetwork.Camera2, 8));

        var mapping = PortMapper.Find(Mac(LabNetwork.Camera1), [core, edge]);

        Assert.Equal(("edge", "Gi0/5"), (mapping.Best!.Switch.DisplayName, mapping.Best.PortName));
        Assert.Equal(2, mapping.Candidates.Count);
        Assert.Equal(PortConfidence.Low, mapping.Candidates[1].Confidence);
    }

    [Fact]
    public void An_address_on_two_edge_ports_is_reported_as_contradictory()
    {
        var first = Switch("a", "10.0.0.1", (LabNetwork.Camera1, 1));
        var second = Switch("b", "10.0.0.2", (LabNetwork.Camera1, 2));

        var mapping = PortMapper.Find(Mac(LabNetwork.Camera1), [first, second]);

        Assert.Null(mapping.Best);
        Assert.Equal(2, mapping.Candidates.Count);
        Assert.Contains(mapping.Notes, n => n.Contains("several ports", StringComparison.Ordinal));
    }

    [Fact]
    public void Many_addresses_make_a_port_a_poor_answer()
    {
        var snapshot = Switch("a", "10.0.0.1",
            (LabNetwork.Camera1, 3), (LabNetwork.Camera2, 3), (LabNetwork.Phone, 3), (LabNetwork.Computer, 3));

        var mapping = PortMapper.Find(Mac(LabNetwork.Camera1), [snapshot]);

        Assert.Null(mapping.Best);
        Assert.Equal((PortConfidence.Low, 4), (mapping.Candidates[0].Confidence, mapping.Candidates[0].AddressesOnPort));
    }

    [Fact]
    public void An_incomplete_table_lowers_confidence_and_a_missing_port_map_is_said()
    {
        var partial = Switch("a", "10.0.0.1", (LabNetwork.Camera1, 3)) with
        {
            Sections = [new SectionResult(CollectionSection.ForwardingTable, SectionState.Partial)],
        };
        Assert.Equal(PortConfidence.Medium, PortMapper.Find(Mac(LabNetwork.Camera1), [partial]).Candidates[0].Confidence);

        var unmapped = Switch("a", "10.0.0.1", (LabNetwork.Camera1, 40));
        var candidate = PortMapper.Find(Mac(LabNetwork.Camera1), [unmapped]).Candidates[0];
        Assert.Equal((PortConfidence.Low, (int?)null, "bridge port 40"), (candidate.Confidence, candidate.IfIndex, candidate.PortName));
    }

    [Fact]
    public void A_missing_address_is_explained()
    {
        var none = PortMapper.Find(Mac(LabNetwork.Camera1), []);
        Assert.Empty(none.Candidates);
        Assert.Single(none.Notes);

        var empty = Switch("quiet", "10.0.0.3") with { Sections = [new SectionResult(CollectionSection.ForwardingTable, SectionState.Empty)] };
        var missing = PortMapper.Find(Mac(LabNetwork.Camera1), [empty]);
        Assert.Contains(missing.Notes, n => n.StartsWith("quiet returned no forwarding table", StringComparison.Ordinal));
        Assert.Contains(missing.Notes, n => n.Contains("forget silent devices", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_switch_itself_and_invalid_entries_are_not_ports()
    {
        var snapshot = await AccessSnapshot();
        var own = PortMapper.Find(Mac(LabNetwork.AccessMac), [snapshot]);
        Assert.Empty(own.Candidates);
        Assert.Contains(own.Notes, n => n.Contains("sw-access itself", StringComparison.Ordinal));

        var invalid = Switch("a", "10.0.0.1") with { ForwardingTable = [new FdbEntry(Mac(LabNetwork.Camera1), 1, 2, FdbSource.BridgeMib)] };
        Assert.Empty(PortMapper.Find(Mac(LabNetwork.Camera1), [invalid]).Candidates);
    }
}
