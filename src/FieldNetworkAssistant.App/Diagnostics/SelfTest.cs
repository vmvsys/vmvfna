using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Windows.Elevation;

namespace FieldNetworkAssistant.App.Diagnostics;

/// <summary>
/// <c>--verify &lt;folder&gt;</c>: exercises the shipped program against the real network stack of this computer and
/// writes verify.txt. It adds temporary addresses from two test subnets to one adapter (wired if present, otherwise
/// Wi-Fi, or the one named with --adapter) and removes them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class SelfTest(string directory, string? adapterName, bool forceHelper)
{
    private static readonly Ipv4Subnet[] TestSubnets = [Ipv4Subnet.Parse("172.31.253.0/24"), Ipv4Subnet.Parse("192.168.253.0/24")];

    private readonly VerificationReport _report = new(Path.Combine(directory, "verify.txt"));

    public async Task<int> RunAsync()
    {
        _report.Line($"{Core.BuildInfo.Display} self-test, {DateTimeOffset.Now:O}");
        _report.Line($"OS {Environment.OSVersion}, process {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, elevated {Elevation.IsElevated}, helper forced {forceHelper}");
        var data = Path.Combine(directory, "selftest-data");
        if (Directory.Exists(data))
        {
            Directory.Delete(data, recursive: true);
        }

        await using var services = WindowsPlatform.Create(data, runBrokerDirectly: forceHelper ? false : null);

        // The report is read by support, so it is always in English.
        services.Settings.Update(s => s.Language = Core.Localization.UiLanguage.English);
        try
        {
            await RunChecksAsync(services);
        }
        catch (Exception ex)
        {
            _report.Check("Self-test ran to completion", false, ex.ToString());
        }
        finally
        {
            // Never leave test addresses behind, whatever happened.
            await services.Configuration.StopAsync(removeAddresses: true);
            var problems = await services.ShutdownAsync();
            _report.Check("Shutdown completed without problems", problems is null, problems ?? string.Empty);
        }

        return _report.Finish();
    }

    /// <summary>
    /// Child process for crash tests: adds one address, then waits to be killed. Through the helper the address must
    /// disappear with this process; added directly it stays behind, for testing recovery and uninstallation.
    /// </summary>
    public static async Task<int> HoldAsync(string addressText, string adapterId, bool direct)
    {
        await using var services = WindowsPlatform.Create(Path.Combine(Path.GetTempPath(), "vmvfna-hold"), runBrokerDirectly: direct);
        var prepared = await services.Platform.Broker.PrepareAsync();
        if (!prepared.IsSuccess)
        {
            return 2;
        }

        var added = await services.Platform.Broker.AddAsync(adapterId, Ipv4Address.Parse(addressText), 24, TimeSpan.FromSeconds(10));
        if (!added.IsSuccess)
        {
            return 3;
        }

        await Task.Delay(TimeSpan.FromMinutes(2));
        return 4;
    }

    private async Task RunChecksAsync(AppServices services)
    {
        var environment = services.Platform.Environment;
        var snapshot = environment.Capture();
        _report.Line(string.Empty);
        _report.Line("Adapters:");
        foreach (var a in snapshot.Adapters)
        {
            _report.Line($"  {a.Name} | {a.Description} | {a.Category} ({a.Kind}) physical={a.IsPhysical} usb={a.IsUsb} up={a.IsUp} media={a.MediaConnected} dhcp={a.DhcpEnabled} dad={a.DadTransmits} mac={a.Mac}");
            foreach (var x in a.Addresses)
            {
                _report.Line($"      {x.Address}/{x.PrefixLength} {x.Origin} {x.State} created={x.CreationTimestamp}");
            }

            _report.Line($"      gateway={string.Join(',', a.Gateways)} dns={string.Join(',', a.DnsServers)} dhcpserver={string.Join(',', a.DhcpServers)}");
        }

        ReportWireless(services, snapshot);
        await ReportWirelessScanAsync(services, snapshot);
        var policy = AdapterPolicy.Default;
        var adapter = adapterName is null
            ? snapshot.Adapters.Where(a => policy.CanConfigure(a) && a.IsLinkUp).OrderBy(a => a.Category).FirstOrDefault()
            : snapshot.Adapters.FirstOrDefault(a => string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase));
        if (!_report.Check("A connected adapter that can be configured is detected", adapter is { IsLinkUp: true } && policy.CanConfigure(adapter), adapter is null ? "none" : $"{adapter.Name}, {adapter.Category}"))
        {
            return;
        }

        var original = adapter!;
        var primary = original.Addresses.FirstOrDefault(a => a.Origin == AddressOrigin.Dhcp);
        _report.Check("DHCP configuration is read", original.DhcpEnabled && primary is not null, primary is null ? "no DHCP address" : $"{primary.Address}/{primary.PrefixLength}");
        _report.Check("A default gateway is read", original.Gateways.Count > 0, string.Join(',', original.Gateways));
        var internetSource = RouteSource("1.1.1.1");
        _report.Line($"Source address used towards the internet before: {internetSource}");

        // --- Additional addresses -------------------------------------------------------------------------------
        services.Settings.Update(s => s.Profiles = TestSubnets.Select(n => new SubnetProfile { Subnet = n, Enabled = true, Description = "self-test" }).ToList());
        var start = await services.Configuration.StartAsync(original.Id);
        if (!_report.Check("Automatic configuration starts", start.IsSuccess, start.Message))
        {
            return;
        }

        var timer = Stopwatch.StartNew();
        var active = await WaitAsync(() => services.Configuration.Status.Profiles.Count(p => p.State == ProfileState.Active) == TestSubnets.Length, 45);
        _report.Check(
            "Additional IPv4 addresses are added after duplicate address detection",
            active,
            $"{timer.Elapsed.TotalSeconds:0.0} s; " + string.Join("; ", services.Configuration.Status.Profiles.Select(p => $"{p.State} {p.Address} {p.Detail}")) + $" {services.Configuration.Status.Error}");
        if (!active)
        {
            return;
        }

        var configured = environment.Capture().FindAdapter(original.Id)!;
        var added = configured.Addresses.Where(a => TestSubnets.Any(n => n.Contains(a.Address))).ToList();
        _report.Check("Added addresses are preferred and use host .249", added.Count == 2 && added.All(a => a.State == DadState.Preferred && (a.Address.Value & 255) == 249), string.Join(", ", added.Select(a => $"{a.Address} {a.State} {a.Origin}")));
        CheckPreserved("with additional addresses", original, configured);
        _report.Check("Internet traffic still uses the DHCP address", RouteSource("1.1.1.1") == internetSource, RouteSource("1.1.1.1"));
        _report.Check("Ownership registry lists exactly the added addresses", (await services.Platform.Broker.GetOwnedAsync()).Count == 2);

        var duplicate = await services.Platform.Broker.AddAsync(original.Id, added[0].Address, 24, TimeSpan.FromSeconds(8));
        _report.Check("An existing address is not added twice", duplicate.Status == BrokerStatus.AlreadyExists, duplicate.Status.ToString());
        var foreign = await services.Platform.Broker.RemoveAsync(original.Id, primary!.Address);
        _report.Check("Removing the DHCP address is refused", foreign.Status == BrokerStatus.NotOwned, foreign.Status.ToString());

        // --- Scanner --------------------------------------------------------------------------------------------
        await ScanAsync(services, original.Id, added[0]);
        await ScanLocalAsync(services, original.Id, primary);

        // --- Diagnostic tools and reports (read only) -----------------------------------------------------------
        await DiagnosticsAsync(services, original, added);

        // --- Vendor lookup --------------------------------------------------------------------------------------
        var vendor = original.Mac is { } mac ? services.Vendors.Lookup(mac) : null;
        _report.Line($"Adapter MAC vendor: {original.Mac} -> {vendor?.Display}");
        _report.Check("Vendor database is loaded", services.Vendors.Database.Count > 50000, $"{services.Vendors.Database.Count} entries");

        // --- Monitoring -----------------------------------------------------------------------------------------
        MonitorTarget Target(Ipv4Address address, string name) => new(address, name, AdapterId: original.Id, InterfaceName: original.Name);
        services.Monitor.Add(Target(added[0].Address, "own secondary"));
        services.Monitor.Add(Target(added[1].Address, "own secondary 2"));
        services.Monitor.Add(Target(Ipv4Address.Parse("172.31.253.77"), "absent"));
        services.Monitor.Start(new MonitorOptions(TimeSpan.FromSeconds(1), 700));
        await Task.Delay(TimeSpan.FromSeconds(5));
        await services.Monitor.StopAsync();
        var stats = services.Monitor.Stats;
        _report.Check(
            "Monitoring reports online and offline devices",
            stats.Count(s => s.State == MonitorState.Online && s.Sent >= 3) == 2 && stats.Single(s => s.Target.Name == "absent").State == MonitorState.Offline,
            string.Join("; ", stats.Select(s => $"{s.Target.Address} {s.State} {s.Received}/{s.Sent}")));

        // --- Removal --------------------------------------------------------------------------------------------
        var stop = await services.Configuration.StopAsync(removeAddresses: true);
        var cleaned = environment.Capture().FindAdapter(original.Id)!;
        _report.Check("Added addresses are removed on stop", stop.IsSuccess && cleaned.Addresses.All(a => TestSubnets.All(n => !n.Contains(a.Address))), stop.Message);
        _report.Check("Ownership registry is empty after removal", (await services.Platform.Broker.GetOwnedAsync()).Count == 0);
        CheckPreserved("after removal", original, cleaned);

        // --- Recovery -------------------------------------------------------------------------------------------
        if (forceHelper)
        {
            await CrashRecoveryAsync(services, original);
        }
    }

    /// <summary>Wi-Fi details are optional; asking for them must never fail. Network names are not requested.</summary>
    private void ReportWireless(AppServices services, NetworkSnapshot snapshot)
    {
        var failures = new List<string>();
        foreach (var a in snapshot.Adapters.Where(a => a.Category != InterfaceCategory.Loopback))
        {
            try
            {
                var info = services.Platform.Wireless.Query(a.Id, includeNetworkName: false);
                if (a.Category == InterfaceCategory.WiFi || info.IsAvailable)
                {
                    _report.Line($"Wi-Fi {a.Name}: available={info.IsAvailable} {info.UnavailableReason} state={info.State} signal={info.SignalPercent}% rssi={info.RssiDbm} channel={info.Channel} frequency={info.FrequencyMhz} standard={info.Standard} rx={info.ReceiveKbps} tx={info.TransmitKbps}");
                }
                else
                {
                    _report.Line($"Wi-Fi information for {a.Name}: {info.UnavailableReason}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{a.Name}: {ex.Message}");
            }
        }

        _report.Check("Wi-Fi information can be requested without errors", failures.Count == 0, string.Join("; ", failures));
    }

    /// <summary>
    /// A scan of an adapter without Wi-Fi must explain itself instead of failing. Real Wi-Fi adapters are not
    /// scanned here: that reads names of nearby networks and happens only when the user asks.
    /// </summary>
    private async Task ReportWirelessScanAsync(AppServices services, NetworkSnapshot snapshot)
    {
        if (snapshot.Adapters.FirstOrDefault(a => a.Category is not (InterfaceCategory.WiFi or InterfaceCategory.Loopback)) is not { } wired)
        {
            return;
        }

        try
        {
            var result = await services.Platform.WifiScanner.ScanAsync(wired.Id);
            _report.Check(
                "A Wi-Fi scan of a wired adapter reports that it cannot be scanned",
                !result.Succeeded && result.AccessPoints.Count == 0,
                result.LocationDenied ? "Location access denied" : result.Problem ?? "no problem reported");
        }
        catch (Exception ex)
        {
            _report.Check("A Wi-Fi scan of a wired adapter reports that it cannot be scanned", false, ex.Message);
        }
    }

    private void CheckPreserved(string when, AdapterSnapshot before, AdapterSnapshot after)
    {
        _report.Check($"DHCP remains enabled ({when})", after.DhcpEnabled);
        _report.Check(
            $"Original addresses are intact ({when})",
            before.Addresses.All(b => after.Addresses.Any(a => a.Address == b.Address && a.PrefixLength == b.PrefixLength && a.Origin == b.Origin)),
            string.Join(", ", after.Addresses.Select(a => $"{a.Address}/{a.PrefixLength} {a.Origin}")));
        _report.Check($"Gateway is unchanged ({when})", before.Gateways.SequenceEqual(after.Gateways), string.Join(',', after.Gateways));
        _report.Check($"DNS servers are unchanged ({when})", before.DnsServers.SequenceEqual(after.DnsServers), string.Join(',', after.DnsServers));
    }

    private async Task ScanAsync(AppServices services, string adapterId, AdapterAddress added)
    {
        var subnet = added.Subnet;
        if (!SubnetScanner.TryCreateRequest(services.Platform.Environment.Capture(), adapterId, subnet, out var request, out var error))
        {
            _report.Check("Scan of an added subnet can start", false, error);
            return;
        }

        // A listener on our own secondary address gives the TCP scanner a known open port.
        var listener = new TcpListener(added.Address.ToIPAddress(), 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var results = new System.Collections.Concurrent.ConcurrentDictionary<Ipv4Address, HostResult>();
            var summary = await services.Scanner.ScanAsync(
                request! with { Ports = [port, port == 65535 ? port - 1 : port + 1], Concurrency = 64, IcmpTimeoutMs = 700 },
                r => results[r.Address] = r);
            _report.Check("Subnet scan covers all 254 hosts", summary.Total == 254 && results.Count == 254, $"{summary.Duration.TotalSeconds:0.0} s, green {summary.Responded}, yellow {summary.ArpOnly}, gray {summary.NoResponse}");
            var self = results[added.Address];
            _report.Check("TCP scan reports the listening port open and the other not", self.OpenPorts.Select(p => p.Port).SequenceEqual([port]), string.Join(", ", self.Ports.Select(p => $"{p.Port}={p.Status} {p.ElapsedMs}ms")));
            _report.Check("Silent addresses are shown as no response", summary.NoResponse >= 240, $"{summary.NoResponse}");
        }
        finally
        {
            listener.Stop();
        }

        await UdpAsync(services, added.Address);
    }

    private async Task UdpAsync(AppServices services, Ipv4Address own)
    {
        int port;
        using (var service = new UdpClient(new IPEndPoint(own.ToIPAddress(), 0)))
        {
            port = ((IPEndPoint)service.Client.LocalEndPoint!).Port;
            var answering = Task.Run(async () =>
            {
                var question = await service.ReceiveAsync();
                await service.SendAsync(new byte[] { 1 }, question.RemoteEndPoint);
            });
            var open = await services.Platform.Udp.ProbeAsync(own, port, own, 2000);
            _report.Check("A UDP port that answers is reported open", open.Status == PortStatus.Open, $"{open.Status} {open.Error}");
            await Task.WhenAny(answering, Task.Delay(1000));
        }

        var closed = await services.Platform.Udp.ProbeAsync(own, port, own, 2000);
        _report.Check("A UDP port with nothing behind it is not reported open", closed.Status != PortStatus.Open, $"{closed.Status} {closed.Error}");
    }

    private async Task ScanLocalAsync(AppServices services, string adapterId, AdapterAddress primary)
    {
        var subnet = new Ipv4Subnet(primary.Address, Math.Max(24, primary.PrefixLength));
        if (!SubnetScanner.TryCreateRequest(services.Platform.Environment.Capture(), adapterId, subnet, out var request, out var error))
        {
            _report.Check("Scan of the DHCP subnet can start", false, error);
            return;
        }

        var results = new System.Collections.Concurrent.ConcurrentDictionary<Ipv4Address, HostResult>();
        var summary = await services.Scanner.ScanAsync(request! with { Mode = ScanMode.Detailed, Concurrency = 64, IcmpTimeoutMs = 700, Ports = [53, 80, 443] }, r => results[r.Address] = r);
        _report.Line($"DHCP subnet {subnet}: green {summary.Responded}, yellow {summary.ArpOnly}, gray {summary.NoResponse}, {summary.Duration.TotalSeconds:0.0} s");
        foreach (var r in results.Values.Where(r => r.IsPresent).OrderBy(r => r.Address).Take(15))
        {
            _report.Line($"  {r.Address} {r.State} ping={r.PingMs} arp={r.Arp}/{r.NeighborState} mac={r.Mac} {r.Vendor} open={string.Join(',', r.OpenPorts.Select(p => p.Port))}");
        }

        var gateway = services.Platform.Environment.Capture().FindAdapter(adapterId)!.Gateways.FirstOrDefault();
        if (subnet.Contains(gateway))
        {
            _report.Check(
                "The gateway is detected through ARP or ICMP and has a MAC address",
                results.TryGetValue(gateway, out var g) && g.IsPresent && g.Mac is not null,
                results.TryGetValue(gateway, out var seen) ? $"{seen.State} {seen.Mac} {seen.Arp}" : "not scanned");
        }
    }

    private async Task CrashRecoveryAsync(AppServices services, AdapterSnapshot adapter)
    {
        var address = Ipv4Address.Parse("172.31.253.201");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var argument in new[] { "--verify-hold", address.ToString(), "--adapter", adapter.Id })
        {
            start.ArgumentList.Add(argument);
        }

        using var child = Process.Start(start)!;
        AdapterAddress? Find() => services.Platform.Environment.Capture().FindAdapter(adapter.Id)!.Addresses.FirstOrDefault(a => a.Address == address);
        bool Present() => Find() is not null;
        var appeared = await WaitAsync(() => Find() is { State: DadState.Preferred }, 30);

        // Let the helper finish the request, so that what is tested is the removal of an established address.
        await Task.Delay(TimeSpan.FromSeconds(3));
        _report.Check("A second process adds an address through its helper", appeared && Present() && !child.HasExited, child.HasExited ? $"exit {child.ExitCode}" : $"{Find()?.State}, process running");
        child.Kill();
        await child.WaitForExitAsync();
        var removed = await WaitAsync(() => !Present(), 20);
        _report.Check("The helper removes its addresses when the application is killed", appeared && removed);
        CheckPreserved("after the crash test", adapter, services.Platform.Environment.Capture().FindAdapter(adapter.Id)!);
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, int seconds)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed.TotalSeconds > seconds)
            {
                return false;
            }

            await Task.Delay(250);
        }

        return true;
    }

    /// <summary>The source address Windows would choose for a destination (no packet is sent).</summary>
    private static string RouteSource(string destination)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(IPAddress.Parse(destination), 53);
            return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode.ToString();
        }
    }
}
