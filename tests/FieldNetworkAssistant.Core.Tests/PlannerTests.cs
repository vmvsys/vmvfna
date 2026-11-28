using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Net;
using static FieldNetworkAssistant.Core.Tests.FakeNetwork;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class DhcpStateTests
{
    private static LinkState Evaluate(AdapterSnapshot? adapter, double seconds = 0) =>
        DhcpStateEvaluator.Evaluate(adapter, adapter?.Addresses.ToList() ?? [], TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(20));

    [Fact]
    public void Lease_present() => Assert.Equal(LinkState.DhcpReady, Evaluate(Ethernet(Dhcp("192.168.1.50/24"))));

    [Fact]
    public void No_address_yet_is_still_waiting() => Assert.Equal(LinkState.WaitingForDhcp, Evaluate(Ethernet(), 19));

    [Fact]
    public void Tentative_lease_is_still_waiting() =>
        Assert.Equal(LinkState.WaitingForDhcp, Evaluate(Ethernet(Address("192.168.1.50/24", AddressOrigin.Dhcp, DadState.Tentative))));

    [Fact]
    public void Gives_up_after_the_wait() => Assert.Equal(LinkState.NoDhcpLease, Evaluate(Ethernet(), 20));

    [Fact]
    public void APIPA_is_recognised_immediately() =>
        Assert.Equal(LinkState.Apipa, Evaluate(Ethernet(Address("169.254.3.4/16", AddressOrigin.LinkLocal))));

    [Fact]
    public void A_manual_address_next_to_pending_DHCP_does_not_count_as_a_lease() =>
        Assert.Equal(LinkState.WaitingForDhcp, Evaluate(Ethernet(Address("10.0.0.5/24"))));

    [Fact]
    public void Static_adapter() =>
        Assert.Equal(LinkState.StaticAddress, Evaluate(Ethernet(Address("10.0.0.5/24")) with { DhcpEnabled = false }));

    [Fact]
    public void Static_adapter_without_address() =>
        Assert.Equal(LinkState.StaticUnconfigured, Evaluate(Ethernet() with { DhcpEnabled = false }));

    [Fact]
    public void Cable_out() => Assert.Equal(LinkState.Disconnected, Evaluate(Ethernet() with { MediaConnected = false }));

    [Fact]
    public void Missing() => Assert.Equal(LinkState.AdapterMissing, Evaluate(null));

    [Theory]
    [InlineData(AdapterKind.Tunnel, false)]
    [InlineData(AdapterKind.Ethernet, false)]
    [InlineData(AdapterKind.Wireless, false)]
    public void Software_interfaces_are_not_eligible_by_default(AdapterKind kind, bool physical) =>
        Assert.Equal(LinkState.NotEligible, Evaluate(Ethernet() with { Kind = kind, IsPhysical = physical }));

    [Fact]
    public void Wifi_DHCP_is_evaluated_like_any_other() => Assert.Equal(LinkState.DhcpReady, Evaluate(Wifi(Dhcp("192.168.1.60/24"))));
}

public class PlannerTests
{
    private static SubnetProfile Profile(string cidr, bool enabled = true) =>
        new() { Subnet = S(cidr), Enabled = enabled };

    private static Plan Run(FakeNetwork network, IReadOnlyList<SubnetProfile> profiles, IReadOnlyList<OwnedAddress>? owned = null, double linkUp = 60, Dictionary<SubnetProfile, string>? failures = null) =>
        ConfigurationPlanner.Create(new PlanInput
        {
            Snapshot = network.Capture(),
            AdapterId = EthId,
            Profiles = profiles,
            Owned = owned ?? [],
            LinkUpFor = TimeSpan.FromSeconds(linkUp),
            Failures = failures ?? [],
        });

    private static OwnedAddress Owned(string address, long timestamp = 77) =>
        new(EthId, A(address), 24, timestamp, DateTimeOffset.UtcNow);

    [Fact]
    public void Adds_missing_subnets_and_skips_the_one_DHCP_already_provides()
    {
        var profiles = new[] { Profile("192.168.1.0/24"), Profile("172.16.10.0/24"), Profile("10.0.0.0/24", enabled: false) };
        var plan = Run(FakeNetwork.WithDhcpLan(), profiles);
        Assert.Equal([profiles[1]], plan.Additions);
        Assert.Equal([ProfileState.Covered, ProfileState.Pending, ProfileState.Disabled], plan.Profiles.Select(p => p.State));
        Assert.Empty(plan.Removals);
    }

    [Fact]
    public void Waits_while_DHCP_is_in_progress()
    {
        var network = new FakeNetwork();
        network.Put(Ethernet());
        var plan = Run(network, [Profile("172.16.10.0/24")], linkUp: 2);
        Assert.Equal(LinkState.WaitingForDhcp, plan.Link);
        Assert.Empty(plan.Additions);
        Assert.Equal(ProfileState.Waiting, plan.Profiles[0].State);
    }

    [Fact]
    public void Applies_profiles_with_only_an_APIPA_address()
    {
        var network = new FakeNetwork();
        network.Put(Ethernet(Address("169.254.10.20/16", AddressOrigin.LinkLocal)));
        var plan = Run(network, [Profile("192.168.1.0/24")], linkUp: 1);
        Assert.Equal(LinkState.Apipa, plan.Link);
        Assert.Single(plan.Additions);
    }

    [Theory]
    [InlineData("Wireless", "10.0.0.15/24", "10.0.0.0/24")]
    [InlineData("VPN", "10.8.0.2/16", "10.8.1.0/24")]
    public void Never_overlaps_another_adapter(string name, string address, string subnet)
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Put(new AdapterSnapshot { Id = WifiId, Luid = 200, Index = 20, Name = name, Kind = AdapterKind.Wireless, IsUp = true, MediaConnected = true, Addresses = [Dhcp(address)] });
        var plan = Run(network, [Profile(subnet)]);
        Assert.Empty(plan.Additions);
        Assert.Equal(ProfileState.Blocked, plan.Profiles[0].State);
        Assert.Contains(name, plan.Profiles[0].Detail);
    }

    [Fact]
    public void Never_shadows_a_route_through_another_interface()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Routes.Add(new RouteEntry(30, S("10.0.0.0/8"), A("10.255.0.1")));
        Assert.Equal(ProfileState.Blocked, Run(network, [Profile("10.1.1.0/24")]).Profiles[0].State);
    }

    [Fact]
    public void Never_shadows_a_static_route_through_the_ethernet_gateway()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Routes.Add(new RouteEntry(10, S("172.16.10.0/24"), A("192.168.1.254")));
        Assert.Equal(ProfileState.Blocked, Run(network, [Profile("172.16.10.0/24")]).Profiles[0].State);
    }

    [Fact]
    public void Default_and_multicast_routes_do_not_block()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Routes.AddRange(
        [
            new RouteEntry(30, S("0.0.0.0/0"), A("10.255.0.1")),
            new RouteEntry(30, S("0.0.0.0/1"), A("10.255.0.1")),
            new RouteEntry(30, S("128.0.0.0/1"), A("10.255.0.1")),
            new RouteEntry(30, S("224.0.0.0/4"), Ipv4Address.Any),
        ]);
        Assert.Single(Run(network, [Profile("172.16.10.0/24")]).Additions);
    }

    [Fact]
    public void Never_captures_a_remote_DNS_server()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { DnsServers = [A("10.10.0.53")] });
        var plan = Run(network, [Profile("10.10.0.0/24")]);
        Assert.Equal(ProfileState.Blocked, plan.Profiles[0].State);
        Assert.Contains("DNS", plan.Profiles[0].Detail);
    }

    [Fact]
    public void Overlapping_profiles_are_added_once()
    {
        var plan = Run(FakeNetwork.WithDhcpLan(), [Profile("172.16.0.0/16"), Profile("172.16.10.0/24")]);
        Assert.Single(plan.Additions);
        Assert.Equal(ProfileState.Covered, plan.Profiles[1].State);
    }

    [Fact]
    public void Keeps_an_active_owned_address()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("172.16.10.249/24", timestamp: 77)] });
        var plan = Run(network, [Profile("172.16.10.0/24")], [Owned("172.16.10.249")]);
        Assert.Empty(plan.Additions);
        Assert.Empty(plan.Removals);
        Assert.Equal(ProfileState.Active, plan.Profiles[0].State);
    }

    [Theory]
    [InlineData(false, RemovalReason.ProfileDisabled)]
    [InlineData(true, null)]
    public void Removes_owned_addresses_of_disabled_profiles(bool enabled, RemovalReason? reason)
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("172.16.10.249/24", timestamp: 77)] });
        var plan = Run(network, [Profile("172.16.10.0/24", enabled)], [Owned("172.16.10.249")]);
        Assert.Equal(reason, plan.Removals.SingleOrDefault()?.Reason);
    }

    [Fact]
    public void Removes_an_owned_address_once_DHCP_provides_that_subnet()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("192.168.1.249/24", timestamp: 77)] });
        var plan = Run(network, [Profile("192.168.1.0/24")], [Owned("192.168.1.249")]);
        Assert.Equal(RemovalReason.Redundant, Assert.Single(plan.Removals).Reason);
        Assert.Equal(ProfileState.Covered, plan.Profiles[0].State);
    }

    [Fact]
    public void Removes_owned_addresses_when_the_cable_is_pulled()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { MediaConnected = false, Addresses = [Address("172.16.10.249/24", state: DadState.Tentative, timestamp: 77)] });
        var plan = Run(network, [Profile("172.16.10.0/24")], [Owned("172.16.10.249")]);
        Assert.Equal(RemovalReason.LinkDown, Assert.Single(plan.Removals).Reason);
        Assert.Empty(plan.Additions);
    }

    [Fact]
    public void A_duplicate_owned_address_is_replaced()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("172.16.10.249/24", state: DadState.Duplicate, timestamp: 77)] });
        var plan = Run(network, [Profile("172.16.10.0/24")], [Owned("172.16.10.249")]);
        Assert.Equal(RemovalReason.Conflict, Assert.Single(plan.Removals).Reason);
    }

    [Fact]
    public void A_user_address_that_only_looks_like_ours_is_never_removed()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("172.16.10.249/24", timestamp: 999)] });
        var plan = Run(network, [Profile("172.16.10.0/24", enabled: false)], [Owned("172.16.10.249", timestamp: 77)]);
        Assert.Empty(plan.Removals);
    }

    [Fact]
    public void Removes_addresses_left_on_a_previously_selected_adapter()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Put(Ethernet(Address("172.16.10.249/24", timestamp: 77)) with { Id = WifiId, Luid = 300, Index = 30, Name = "Ethernet 2" });
        var owned = new OwnedAddress(WifiId, A("172.16.10.249"), 24, 77, DateTimeOffset.UtcNow);
        var plan = Run(network, [Profile("172.16.10.0/24")], [owned]);
        Assert.Equal(RemovalReason.AdapterDeselected, Assert.Single(plan.Removals).Reason);
    }

    [Fact]
    public void Failed_profiles_are_not_retried_until_edited()
    {
        var profile = Profile("172.16.10.0/24");
        var failures = new Dictionary<SubnetProfile, string> { [profile] = "No free address" };
        Assert.Equal(ProfileState.Failed, Run(FakeNetwork.WithDhcpLan(), [profile], failures: failures).Profiles[0].State);
        Assert.Single(Run(FakeNetwork.WithDhcpLan(), [profile with { PreferredHostOffset = 10 }], failures: failures).Additions);
    }

    [Fact]
    public void A_VPN_adapter_is_never_configured()
    {
        var network = FakeNetwork.WithDhcpLan();
        network.Update(EthId, a => a with { IsPhysical = false, Description = "TAP-Windows Adapter V9" });
        var plan = ConfigurationPlanner.Create(new PlanInput
        {
            Snapshot = network.Capture(),
            AdapterId = EthId,
            Profiles = [Profile("172.16.10.0/24")],
            Policy = new AdapterPolicy(AllowVirtual: true),
            LinkUpFor = TimeSpan.FromMinutes(1),
        });
        Assert.Equal(LinkState.NotEligible, plan.Link);
        Assert.Empty(plan.Additions);
    }
}
