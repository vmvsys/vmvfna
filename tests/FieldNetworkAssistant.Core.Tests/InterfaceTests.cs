using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using static FieldNetworkAssistant.Core.Tests.FakeNetwork;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class InterfaceClassificationTests
{
    [Theory]
    [InlineData(AdapterKind.Ethernet, true, false, "Intel(R) Ethernet Connection I219-LM", InterfaceCategory.Ethernet)]
    [InlineData(AdapterKind.Ethernet, true, true, "Realtek USB GbE Family Controller", InterfaceCategory.UsbEthernet)]
    [InlineData(AdapterKind.Wireless, true, false, "Intel(R) Wi-Fi 6E AX211 160MHz", InterfaceCategory.WiFi)]
    [InlineData(AdapterKind.Wireless, true, true, "TP-Link Wireless USB Adapter", InterfaceCategory.WiFi)]
    [InlineData(AdapterKind.Ethernet, false, false, "Hyper-V Virtual Ethernet Adapter", InterfaceCategory.Virtual)]
    [InlineData(AdapterKind.Ethernet, false, false, "VirtualBox Host-Only Ethernet Adapter", InterfaceCategory.Virtual)]
    [InlineData(AdapterKind.Ethernet, false, false, "VMware Virtual Ethernet Adapter for VMnet8", InterfaceCategory.Virtual)]
    [InlineData(AdapterKind.Ethernet, false, false, "TAP-Windows Adapter V9", InterfaceCategory.Vpn)]
    [InlineData(AdapterKind.Ethernet, false, false, "Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter", InterfaceCategory.Vpn)]
    [InlineData(AdapterKind.Ethernet, false, false, "Fortinet SSL VPN Virtual Ethernet Adapter", InterfaceCategory.Vpn)]
    [InlineData(AdapterKind.Other, false, false, "WireGuard Tunnel", InterfaceCategory.Vpn)]
    [InlineData(AdapterKind.Tunnel, false, false, "WAN Miniport (IKEv2)", InterfaceCategory.Vpn)]
    [InlineData(AdapterKind.Wireless, false, false, "Microsoft Wi-Fi Direct Virtual Adapter #2", InterfaceCategory.Other)]
    [InlineData(AdapterKind.Ethernet, false, false, "Bluetooth Device (Personal Area Network)", InterfaceCategory.Other)]
    [InlineData(AdapterKind.Loopback, false, false, "Software Loopback Interface 1", InterfaceCategory.Loopback)]
    public void Classifies_adapters(AdapterKind kind, bool physical, bool usb, string description, InterfaceCategory expected) =>
        Assert.Equal(expected, InterfaceClassifier.Classify(kind, physical, usb, description));

    [Theory]
    [InlineData(@"USB\VID_0BDA&PID_8153\000001", true)]
    [InlineData(@"usb\vid_2357&pid_0601\1", true)]
    [InlineData(@"PCI\VEN_8086&DEV_15FB\3&11583659&0&FE", false)]
    [InlineData(null, false)]
    public void Recognises_USB_instances(string? id, bool expected) => Assert.Equal(expected, InterfaceClassifier.IsUsbDevice(id));

    [Fact]
    public void Policy_allows_physical_interfaces_virtual_only_on_request_and_VPN_never()
    {
        var virtualAdapter = Ethernet() with { IsPhysical = false, Description = "Hyper-V Virtual Ethernet Adapter" };
        var usb = Ethernet() with { IsUsb = true };
        foreach (var policy in new[] { AdapterPolicy.Default, new AdapterPolicy(true) })
        {
            Assert.True(policy.CanConfigure(Ethernet()));
            Assert.True(policy.CanConfigure(usb));
            Assert.True(policy.CanConfigure(Wifi()));
            Assert.False(policy.CanConfigure(Vpn()));
            Assert.Equal(policy.AllowVirtual, policy.CanConfigure(virtualAdapter));
        }

        Assert.Contains("Settings", AdapterPolicy.Default.Refusal(virtualAdapter));
        Assert.Contains("never", AdapterPolicy.Default.Refusal(Vpn()));
        Assert.Null(AdapterPolicy.Default.Refusal(Wifi()));
    }
}

public class SourceChoiceTests
{
    private static SourceChoice Choose(FakeNetwork network, string id, string target) => SourceChoice.For(network.Capture(), id, A(target));

    [Fact]
    public void Two_interfaces_in_one_subnet_each_send_from_their_own_address()
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        Assert.Equal(A("192.168.1.50"), Choose(network, EthId, "192.168.1.20").Source);
        Assert.Equal(A("192.168.1.60"), Choose(network, WifiId, "192.168.1.20").Source);
        Assert.True(Choose(network, WifiId, "192.168.1.20").OnLink);
    }

    [Fact]
    public void The_default_route_is_not_assumed()
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        network.RouteInterface = 10;
        var remote = Choose(network, WifiId, "10.99.0.1");
        Assert.Equal((A("192.168.1.60"), false), (remote.Source, remote.OnLink));
    }

    [Fact]
    public void An_additional_address_is_used_for_its_own_subnet()
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        network.Update(WifiId, a => a with { Addresses = [.. a.Addresses, Address("172.16.10.249/24")] });
        Assert.Equal(A("172.16.10.249"), Choose(network, WifiId, "172.16.10.20").Source);
    }

    [Fact]
    public void Says_why_nothing_can_be_sent()
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        Assert.Equal(SourceProblem.InterfaceMissing, Choose(network, "{x}", "10.0.0.1").Problem);
        network.Update(WifiId, a => a with { Gateways = [] });
        Assert.Equal(SourceProblem.NotReachable, Choose(network, WifiId, "10.0.0.1").Problem);
        network.Update(WifiId, a => a with { Addresses = [] });
        Assert.Equal(SourceProblem.NoAddress, Choose(network, WifiId, "192.168.1.20").Problem);
        network.Update(WifiId, a => a with { MediaConnected = false });
        var down = Choose(network, WifiId, "192.168.1.20");
        Assert.Equal(SourceProblem.LinkDown, down.Problem);
        Assert.Contains("Wi-Fi", down.Message);
    }
}

public sealed class MultiInterfaceConfigurationTests : IAsyncDisposable
{
    private readonly TempDirectory _dir = new();
    private readonly FakeNetwork _network = FakeNetwork.WithEthernetAndWifi();
    private readonly FakeWireless _wireless = new();
    private readonly MemoryOwnedStore _store = new();
    private readonly SettingsService _settings;
    private readonly AddressBroker _broker;
    private readonly AutoConfigurationService _service;

    public MultiInterfaceConfigurationTests()
    {
        _settings = new SettingsService(_dir.File("settings.json"));
        _settings.Update(s => s.Profiles = [new SubnetProfile { Subnet = S("172.16.10.0/24"), Enabled = true }]);
        _broker = new AddressBroker(_network, _network, _store, options: new AddressBrokerOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
        _service = new AutoConfigurationService(
            _network, _broker, _network, _settings,
            options: new AutoConfigurationOptions { Debounce = TimeSpan.FromMilliseconds(10), PollInterval = TimeSpan.FromMilliseconds(50) },
            wireless: _wireless);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AdapterSnapshot Adapter(string id) => _network.Capture().FindAdapter(id)!;

    private bool Has(string id, string address) => Adapter(id).Addresses.Any(a => a.Address == A(address));

    private long Stamp(string id, string address) => Adapter(id).Addresses.FirstOrDefault(a => a.Address == A(address))?.CreationTimestamp ?? 0;

    public async ValueTask DisposeAsync()
    {
        await _service.DisposeAsync();
        _dir.Dispose();
    }

    private async Task StartAsync(string id)
    {
        Assert.True((await _service.StartAsync(id, Ct)).IsSuccess);
        await Until(() => Has(id, "172.16.10.249") && !_service.Status.Busy);
        await Task.Delay(150, Ct);
    }

    [Theory]
    [InlineData(WifiId, EthId)]
    [InlineData(EthId, WifiId)]
    public async Task Configures_only_the_selected_interface_and_preserves_DHCP_on_both(string selected, string other)
    {
        var before = (Selected: Adapter(selected), Other: Adapter(other));

        await StartAsync(selected);

        Assert.False(Has(other, "172.16.10.249"));
        Assert.Equal(before.Other.Addresses, Adapter(other).Addresses);
        var after = Adapter(selected);
        Assert.True(after.DhcpEnabled);
        Assert.Contains(before.Selected.Addresses[0], after.Addresses);
        Assert.Equal(before.Selected.Gateways, after.Gateways);
        Assert.Equal(before.Selected.DnsServers, after.DnsServers);

        await _service.StopAsync(removeAddresses: true, Ct);
        Assert.Equal(before.Selected.Addresses, Adapter(selected).Addresses);
    }

    [Fact]
    public async Task A_subnet_in_use_on_the_other_interface_is_not_added()
    {
        _settings.Update(s => s.Profiles = [new SubnetProfile { Subnet = S("10.5.0.0/24"), Enabled = true }]);
        _network.Update(EthId, a => a with { Addresses = [.. a.Addresses, Address("10.5.0.9/24")] });

        await _service.StartAsync(WifiId, Ct);
        await Until(() => _service.Status.Profiles.Any(p => p.State == ProfileState.Blocked));

        Assert.Contains("Ethernet", _service.Status.Profiles[0].Detail);
        Assert.Empty(_network.Created);
    }

    [Fact]
    public async Task Changes_on_another_interface_do_not_disturb_the_configured_one()
    {
        await StartAsync(WifiId);
        var stamp = Stamp(WifiId, "172.16.10.249");

        _network.Update(EthId, a => a with { MediaConnected = false });
        await Task.Delay(300, Ct);
        _network.Update(EthId, a => a with { MediaConnected = true, Gateways = [A("192.168.1.254")] });
        await Task.Delay(300, Ct);

        Assert.Equal(stamp, Stamp(WifiId, "172.16.10.249"));
        Assert.Single(_network.Created);
    }

    [Fact]
    public async Task Wifi_disconnection_removes_the_address_and_reconnection_restores_it()
    {
        await StartAsync(WifiId);

        _network.Update(WifiId, a => a with { MediaConnected = false });
        await Until(() => !Has(WifiId, "172.16.10.249") && _service.Status.Link == LinkState.Disconnected);
        _network.Update(WifiId, a => a with { MediaConnected = true });

        await Until(() => Has(WifiId, "172.16.10.249"));
    }

    [Theory]
    [InlineData("gateway")]
    [InlineData("reconnect")]
    [InlineData("ssid")]
    public async Task Moving_to_another_network_re_adds_the_address_with_a_new_conflict_check(string how)
    {
        _settings.Update(s => s.ReadWirelessNetworkName = true);
        await StartAsync(WifiId);
        var stamp = Stamp(WifiId, "172.16.10.249");

        // The link never goes down in any of these cases.
        switch (how)
        {
            case "gateway":
                _network.Update(WifiId, a => a with { Gateways = [A("192.168.1.2")] });
                break;
            case "reconnect":
                _wireless.Reconnect();
                break;
            default:
                _wireless.Ssid = "Another-Site";
                _wireless.RaiseChanged();
                break;
        }

        await Until(() => Stamp(WifiId, "172.16.10.249") is var now && now != 0 && now != stamp);
        await Task.Delay(300, Ct);
        Assert.Equal(2, _network.Created.Count);
        Assert.Single(_store.Load());
    }

    [Fact]
    public async Task A_gateway_that_appears_after_the_lease_is_not_a_new_network()
    {
        _network.Update(WifiId, a => a with { Gateways = [] });
        await StartAsync(WifiId);
        _network.Update(WifiId, a => a with { Gateways = [A("192.168.1.1")] });
        await Task.Delay(300, Ct);
        _network.Update(WifiId, a => a with { Gateways = [] });
        await Task.Delay(200, Ct);
        _network.Update(WifiId, a => a with { Gateways = [A("192.168.1.1")] });
        await Task.Delay(300, Ct);
        Assert.Single(_network.Created);
        Assert.Empty(_network.Deleted);
    }

    [Fact]
    public async Task Roaming_within_the_same_network_keeps_the_address()
    {
        _settings.Update(s => s.ReadWirelessNetworkName = true);
        await StartAsync(WifiId);

        _wireless.Bssid = MacAddress.Parse("00:11:22:33:44:02");
        _wireless.RaiseChanged();
        _network.Update(WifiId, a => a with { Addresses = [.. a.Addresses] });
        await Task.Delay(400, Ct);

        Assert.Single(_network.Created);
        Assert.Empty(_network.Deleted);
    }

    [Fact]
    public async Task Works_when_Wifi_information_is_unavailable_and_never_asks_for_names_unprompted()
    {
        _wireless.Available = false;
        await StartAsync(WifiId);
        Assert.Equal(0, _wireless.NameRequests);
    }

    [Fact]
    public async Task A_failing_wireless_driver_does_not_stop_configuration()
    {
        _wireless.Throw = true;
        _settings.Update(s => s.ReadWirelessNetworkName = true);
        await StartAsync(WifiId);
        Assert.Null(_service.Status.Error);
    }

    [Fact]
    public async Task A_virtual_adapter_needs_the_setting()
    {
        _network.Update(WifiId, a => a with { Kind = AdapterKind.Ethernet, IsPhysical = false, Description = "Hyper-V Virtual Ethernet Adapter" });
        await _service.StartAsync(WifiId, Ct);
        await Until(() => _service.Status.Link == LinkState.NotEligible);
        Assert.Empty(_network.Created);

        _broker.Policy = new AdapterPolicy(AllowVirtual: true);
        _settings.Update(s => s.AllowVirtualAdapters = true);
        await Until(() => Has(WifiId, "172.16.10.249"));
    }

    [Fact]
    public async Task The_broker_refuses_a_VPN_even_when_virtual_adapters_are_allowed()
    {
        _network.Put(Vpn(Address("10.8.0.2/24")));
        _broker.Policy = new AdapterPolicy(AllowVirtual: true);
        var result = await _broker.AddAsync(VpnId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(1), Ct);
        Assert.Equal(BrokerStatus.Rejected, result.Status);
        Assert.Empty(_network.Created);
    }

    [Fact]
    public async Task An_owned_address_can_be_removed_after_virtual_adapters_are_disallowed_again()
    {
        _network.Update(WifiId, a => a with { Kind = AdapterKind.Ethernet, IsPhysical = false, Description = "Hyper-V Virtual Ethernet Adapter" });
        _broker.Policy = new AdapterPolicy(AllowVirtual: true);
        Assert.True((await _broker.AddAsync(WifiId, A("172.16.10.249"), 24, TimeSpan.FromSeconds(1), Ct)).IsSuccess);
        _broker.Policy = AdapterPolicy.Default;
        Assert.True((await _broker.RemoveAllAsync(Ct)).IsSuccess);
        Assert.False(Has(WifiId, "172.16.10.249"));
    }
}

public class InterfaceBindingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(EthId, "192.168.1.50", 10)]
    [InlineData(WifiId, "192.168.1.60", 20)]
    public async Task Every_probe_of_a_scan_uses_the_selected_interface(string id, string source, int index)
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        network.RouteInterface = 10;
        var ping = new FakePing();
        var tcp = new FakeTcp();
        ping.Responders[A("192.168.1.20")] = 1;
        Assert.True(SubnetScanner.TryCreateRequest(network.Capture(), id, S("192.168.1.0/24"), out var request, out var error), error);

        await new SubnetScanner(ping, network, tcp, new FakeNames()).ScanAsync(request! with { Ports = [80] }, _ => { }, cancellationToken: Ct);

        Assert.Equal(index, request!.InterfaceIndex);
        Assert.All(ping.Calls, c => Assert.Equal(A(source), c.Source));
        Assert.All(network.ArpRequests, c => Assert.Equal(A(source), c.Source));
        Assert.All(network.NeighborInterfaces, i => Assert.Equal(index, i));
        Assert.Equal(A(source), Assert.Single(tcp.Calls, c => c.Target == A("192.168.1.20")).Source);
    }

    [Fact]
    public async Task Monitoring_is_bound_to_an_interface_and_pauses_while_it_is_down()
    {
        var network = FakeNetwork.WithEthernetAndWifi();
        var ping = new FakePing();
        ping.Responders[A("192.168.1.20")] = 1;
        await using var monitor = new DeviceMonitor(ping, new FakeTcp(), selectSource: t => SourceChoice.For(network.Capture(), t.AdapterId, t.Address));
        var wired = new MonitorTarget(A("192.168.1.20"), AdapterId: EthId, InterfaceName: "Ethernet");
        var wireless = new MonitorTarget(A("192.168.1.20"), AdapterId: WifiId, InterfaceName: "Wi-Fi");
        Assert.True(monitor.Add(wired));
        Assert.True(monitor.Add(wireless));
        Assert.False(monitor.Add(wired));

        monitor.Start(new MonitorOptions(TimeSpan.FromMilliseconds(15), 100));
        await Until(() => monitor.Stats.All(s => s.Sent >= 2));
        Assert.Equal(
            [A("192.168.1.50"), A("192.168.1.60")],
            ping.Calls.Select(c => c.Source!.Value).Distinct().Order());

        network.Update(WifiId, a => a with { MediaConnected = false });
        MonitorStats Wireless() => monitor.Stats.Single(s => s.Target.AdapterId == WifiId);
        await Until(() => Wireless().State == MonitorState.Unavailable);
        var sent = Wireless().Sent;
        await Task.Delay(120, Ct);

        // Nothing is counted against the device while the interface cannot be used.
        Assert.Equal(sent, Wireless().Sent);
        Assert.Contains("not connected", Wireless().Detail);
        Assert.Equal(MonitorState.Online, monitor.Stats.Single(s => s.Target.AdapterId == EthId).State);

        network.Update(WifiId, a => a with { MediaConnected = true });
        await Until(() => Wireless() is { State: MonitorState.Online } w && w.Sent > sent);
        Assert.Empty(Wireless().Detail);
    }
}

public class ScanLimitationTests
{
    private static readonly MacAddress Mac = MacAddress.Parse("00:11:22:33:44:55");

    private static HostResult Host(string ip, HostState state = HostState.Responded, MacAddress? mac = null, bool local = false) =>
        new() { Address = A(ip), State = state, Mac = mac, IsLocal = local, Arp = ArpEvidence.Fresh };

    private static string Notes(bool wireless, bool primary, params HostResult[] hosts) => string.Join(
        '\n', ScanLimitations.Describe(hosts, new ScanContext(S("192.168.1.0/24"), wireless, [A("192.168.1.1")], primary)));

    [Fact]
    public void Explains_an_empty_additional_subnet_without_promising_routing()
    {
        var notes = Notes(false, primary: false, Host("192.168.1.249", local: true));
        Assert.Contains("does not give access to another VLAN", notes);
        Assert.DoesNotContain("Wi-Fi", notes);
    }

    [Fact]
    public void Mentions_wireless_causes_only_on_Wifi()
    {
        Assert.Contains("client isolation", Notes(true, false));
        var onlyGateway = Notes(true, true, Host("192.168.1.1"));
        Assert.Contains("isolation", onlyGateway);
        Assert.Contains("cannot be proven", onlyGateway);
        Assert.Empty(Notes(false, true, Host("192.168.1.1")));
    }

    [Fact]
    public void Explains_devices_that_answer_ARP_only()
    {
        var notes = Notes(false, true, Host("192.168.1.1"), Host("192.168.1.5", HostState.ArpOnly, Mac));
        Assert.Contains("firewall", notes);
    }
}
