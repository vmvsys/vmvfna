using System.Reflection;
using System.Runtime.InteropServices;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Wireless;
using FieldNetworkAssistant.Windows.Wireless;

namespace FieldNetworkAssistant.Windows.Tests;

public class WirelessApiTests(ITestOutputHelper output)
{
    [Fact]
    public void No_function_that_changes_profiles_or_settings_of_Wi_Fi_is_used()
    {
        var imports = typeof(WindowsWirelessInfoProvider).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Select(m => (Method: m.Name, Import: m.GetCustomAttribute<DllImportAttribute>()))
            .Where(m => m.Import?.Value.Equals("wlanapi.dll", StringComparison.OrdinalIgnoreCase) == true)
            .Select(m => m.Import!.EntryPoint ?? m.Method)
            .Order(StringComparer.Ordinal)
            .ToList();

        // Scanning, connecting, disconnecting and single saved profiles, each only on request. No WlanSetInterface,
        // WlanSetProfileList, WlanSetProfilePosition, WlanSetSecuritySettings, WlanSaveTemporaryProfile or similar.
        Assert.Equal(
            ["WlanCloseHandle", "WlanConnect", "WlanDeleteProfile", "WlanDisconnect", "WlanEnumInterfaces", "WlanFreeMemory", "WlanGetAvailableNetworkList", "WlanGetNetworkBssList", "WlanGetProfile", "WlanGetProfileList", "WlanOpenHandle", "WlanQueryInterface", "WlanReasonCodeToString", "WlanRegisterNotification", "WlanScan", "WlanSetProfile"],
            imports.Distinct(StringComparer.Ordinal));
    }

    /// <summary>Written at once, unlike test output, so that a call that never returns can be named.</summary>
    private static void Step(string text)
    {
        if (Environment.GetEnvironmentVariable("FNA_TRACE") is { Length: > 0 } path)
        {
            lock (typeof(WirelessApiTests))
            {
                File.AppendAllText(path, $"{DateTime.UtcNow:HH:mm:ss.fff} {text}{Environment.NewLine}");
            }
        }
    }

    [Fact]
    public void Connection_parameters_have_the_native_layout()
    {
        var parameters = typeof(WindowsWirelessScanner).Assembly.GetType("FieldNetworkAssistant.Windows.Wireless.WlanNative+ConnectionParameters", throwOnError: true)!;
        var notification = typeof(WindowsWirelessScanner).Assembly.GetType("FieldNetworkAssistant.Windows.Wireless.WlanNative+Notification", throwOnError: true)!;

        // Sizes of WLAN_CONNECTION_PARAMETERS and WLAN_NOTIFICATION_DATA in a 64-bit process.
        Assert.Equal(40, Marshal.SizeOf(parameters));
        Assert.Equal(40, Marshal.SizeOf(notification));
    }

    [Fact]
    public async Task A_scan_of_an_adapter_without_Wi_Fi_explains_why_it_found_nothing()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var scanner = new WindowsWirelessScanner(new OutputLog(output)) { Trace = Step };

        foreach (var adapter in environment.Capture().Adapters.Where(a => a.Category != InterfaceCategory.WiFi))
        {
            Step($"scan {adapter.Name}");
            var result = await scanner.ScanAsync(adapter.Id, TestContext.Current.CancellationToken);
            output.WriteLine($"{adapter.Name}: {result.Problem} location={result.LocationDenied} found={result.AccessPoints.Count}");
            Assert.Empty(result.AccessPoints);
            Assert.False(result.Succeeded);
        }

        Step("connect, not an adapter");
        Assert.NotNull(await scanner.ConnectAsync("not an adapter", "profile", TestContext.Current.CancellationToken));
        Step("scan test done");
    }

    [Fact]
    public async Task Profile_requests_for_an_adapter_that_does_not_exist_fail_with_a_message()
    {
        Require.Windows();
        var scanner = new WindowsWirelessScanner(new OutputLog(output)) { Trace = Step };
        var token = TestContext.Current.CancellationToken;
        var nowhere = Guid.NewGuid().ToString("B");

        // Where the component exists and its service runs, this calls the real functions and so checks their
        // declarations; elsewhere only the refusal is checked. The output tells which of the two happened.
        Step("ListProfilesAsync");
        var list = await scanner.ListProfilesAsync(nowhere, token);
        Step("ReadProfileAsync");
        var read = await scanner.ReadProfileAsync(nowhere, "VMVFNA test", withKey: true, token);
        Step("SaveProfileAsync");
        var saved = await scanner.SaveProfileAsync(nowhere, "<WLANProfile/>", WifiProfileScope.CurrentUser, overwrite: false, token);
        Step("DeleteProfileAsync");
        var removed = await scanner.DeleteProfileAsync(nowhere, "VMVFNA test", token);
        Step("ConnectAsync");
        var connected = await scanner.ConnectAsync(nowhere, "VMVFNA test", token);
        Step("DisconnectAsync");
        var disconnected = await scanner.DisconnectAsync(nowhere, token);
        Step("ScanAsync");
        var scanned = await scanner.ScanAsync(nowhere, token);

        Step("profile test done");
        output.WriteLine($"list: {list.Problem}");
        output.WriteLine($"read: {read.Result.Status} {read.Result.Message}");
        output.WriteLine($"save: {saved.Status} {saved.Message}");
        output.WriteLine($"delete: {removed.Status} {removed.Message}");
        output.WriteLine($"connect: {connected}");
        output.WriteLine($"disconnect: {disconnected}");
        output.WriteLine($"scan: {scanned.Problem} location denied={scanned.LocationDenied}");
        Assert.NotNull(connected);
        Assert.NotNull(disconnected);
        Assert.False(scanned.Succeeded);
        Assert.Empty(list.Profiles);
        Assert.NotNull(list.Problem);
        Assert.False(read.Result.IsDone);
        Assert.Null(read.Xml);
        Assert.False(saved.IsDone);
        Assert.False(removed.IsDone);
    }

    [Fact]
    public void Wireless_information_is_optional_on_this_machine()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        using var provider = new WindowsWirelessInfoProvider(new OutputLog(output));
        provider.Changed += (_, _) => { };

        foreach (var adapter in environment.Capture().Adapters)
        {
            foreach (var includeName in new[] { false, true })
            {
                var info = provider.Query(adapter.Id, includeName);
                output.WriteLine($"{adapter.Name} ({adapter.Category}) names={includeName}: available={info.IsAvailable} {info.UnavailableReason} state={info.State} access={info.NameAccess}");
                if (adapter.Category != InterfaceCategory.WiFi)
                {
                    Assert.False(info.IsAvailable);
                    Assert.False(string.IsNullOrEmpty(info.UnavailableReason));
                }
            }

            Assert.Empty(provider.History(adapter.Id));
            Assert.Equal(0, provider.ConnectionCount(adapter.Id));
        }

        provider.Dispose();
        Assert.False(provider.Query("{00000000-0000-0000-0000-000000000000}", false).IsAvailable);
    }
}

public class InterfaceEnumerationTests(ITestOutputHelper output)
{
    [Fact]
    public void Interface_categories_agree_with_Windows()
    {
        Require.Windows();
        using var environment = new WindowsNetworkEnvironment(new OutputLog(output));
        var snapshot = environment.Capture();
        var lines = PowerShell.Lines("Get-NetAdapter | ForEach-Object { \"$($_.ifIndex)|$($_.HardwareInterface)|$($_.NdisPhysicalMedium)|$($_.PnPDeviceID)|$($_.InterfaceDescription)\" }");
        foreach (var line in lines)
        {
            output.WriteLine(line);
            var parts = line.Split('|');
            if (snapshot.Adapters.FirstOrDefault(a => a.Index == int.Parse(parts[0])) is not { } ours)
            {
                continue;
            }

            output.WriteLine($"  -> {ours.Category} usb={ours.IsUsb}");
            Assert.Equal(parts[3].StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase), ours.IsUsb);
            var hardware = bool.Parse(parts[1]);
            if (hardware)
            {
                Assert.Contains(ours.Category, new[] { InterfaceCategory.Ethernet, InterfaceCategory.UsbEthernet, InterfaceCategory.WiFi });
            }
            else if (parts[4].StartsWith("Hyper-V Virtual", StringComparison.Ordinal))
            {
                Assert.Equal(InterfaceCategory.Virtual, ours.Category);
            }
        }

        Assert.Contains(snapshot.Adapters, a => a.Category == InterfaceCategory.Loopback);
    }
}

/// <summary>
/// Two real interfaces with an address in the same subnet. Windows routing prefers the one without the target host, so
/// success is only possible if probes really leave through the interface that was chosen.
/// </summary>
public class InterfaceBindingTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Probes_and_scans_leave_through_the_selected_interface()
    {
        var peer = Ipv4Address.Parse(Require.Variable("FNA_IT_PEER_ADDRESS"));
        var withPeer = Require.Variable("FNA_IT_PEER_ADAPTER");
        var without = Require.Variable("FNA_IT_ISOLATED_ADAPTER");
        var log = new OutputLog(output);
        using var environment = new WindowsNetworkEnvironment(log);
        using var arp = new WindowsArpService(log, workers: 16);
        var api = new WindowsUnicastAddressApi();
        var snapshot = environment.Capture();
        var right = snapshot.Adapters.Single(a => a.Name == withPeer);
        var wrong = snapshot.Adapters.Single(a => a.Name == without);
        var rightSource = right.Addresses.First(a => a.Subnet.Contains(peer)).Address;
        var subnet = new Ipv4Subnet(peer, 24);
        var wrongSource = new[] { 201u, 202u, 203u }.Select(h => new Ipv4Address(subnet.Network.Value + h)).First(a => a != peer && a != rightSource);
        try
        {
            Assert.Equal(0, api.Create(wrong.Luid, wrongSource, 24));
            await WaitForAsync(() => api.Get(wrong.Luid, wrongSource)?.State == DadState.Preferred);

            // The /24 on the other adapter is more specific than the peer's network, so routing picks the wrong one.
            var routed = environment.FindRouteInterface(peer);
            output.WriteLine($"peer {peer}: routing picks interface {routed}; right {right.Index} from {rightSource}, wrong {wrong.Index} from {wrongSource}");
            Assert.Equal(wrong.Index, routed);

            var ping = new WindowsPingService();
            var viaRight = await ping.PingAsync(peer, rightSource, 2000, Ct);
            var viaWrong = await ping.PingAsync(peer, wrongSource, 2000, Ct);
            output.WriteLine($"ping right {viaRight}; wrong {viaWrong}");
            Assert.True(viaRight.Success, viaRight.Error);
            Assert.False(viaWrong.Success);

            var macRight = await arp.ResolveAsync(peer, rightSource, Ct);
            var macWrong = await arp.ResolveAsync(peer, wrongSource, Ct);
            output.WriteLine($"ARP right {macRight}; wrong {macWrong}");
            Assert.NotNull(macRight);
            Assert.Null(macWrong);

            var tcp = new TcpPortProbe();
            var portRight = await tcp.ProbeAsync(peer, 445, rightSource, 3000, false, Ct);
            var portWrong = await tcp.ProbeAsync(peer, 445, wrongSource, 3000, false, Ct);
            output.WriteLine($"TCP right {portRight}; wrong {portWrong}");
            Assert.DoesNotContain(portWrong.Status, new[] { PortStatus.Open, PortStatus.Closed });

            var scanner = new SubnetScanner(ping, arp, tcp, new DnsHostNameResolver(), log: log);
            foreach (var (adapter, source, expected) in new[] { (right, rightSource, true), (wrong, wrongSource, false) })
            {
                Assert.True(SubnetScanner.TryCreateRequest(environment.Capture(), adapter.Id, subnet, out var request, out var error), error);
                Assert.Equal((adapter.Index, source), (request!.InterfaceIndex, request.Source));
                HostResult? found = null;
                await scanner.ScanAsync(request with { Targets = [peer] }, r => found = r, cancellationToken: Ct);
                output.WriteLine($"scan on {adapter.Name}: {found}");
                Assert.Equal(expected, found!.IsPresent);
            }
        }
        finally
        {
            api.Delete(wrong.Luid, wrongSource);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(200, Ct);
        }

        Assert.True(condition());
    }
}
