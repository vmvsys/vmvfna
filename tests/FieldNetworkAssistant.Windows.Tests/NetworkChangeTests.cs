using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Windows.Elevation;

namespace FieldNetworkAssistant.Windows.Tests;

/// <summary>Real changes to the DHCP-configured Ethernet adapter of a disposable test machine.</summary>
public class SecondaryAddressTests(ITestOutputHelper output)
{
    private static readonly Ipv4Address First = Ipv4Address.Parse("172.31.254.249");
    private static readonly Ipv4Address Second = Ipv4Address.Parse("192.168.254.249");
    private static readonly TimeSpan Dad = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (WindowsNetworkEnvironment Environment, AdapterSnapshot Adapter, AddressBroker Broker, TestStore Store) Arrange()
    {
        var log = new OutputLog(output);
        var environment = new WindowsNetworkEnvironment(log);
        var adapter = environment.Capture().Adapters.First(a => a.IsEligibleForConfiguration && a.IsLinkUp && a.DhcpEnabled && a.Gateways.Count > 0);
        var store = new TestStore();
        return (environment, adapter, new AddressBroker(environment, new WindowsUnicastAddressApi(), store, log), store);
    }

    [Fact]
    public async Task Adding_and_removing_preserves_DHCP_gateway_DNS_and_stored_configuration()
    {
        Require.NetworkChanges();
        var (environment, adapter, broker, store) = Arrange();
        using (environment)
        using (store)
        {
            var before = WitnessState.Read(adapter);
            output.WriteLine($"before: {before}");
            Assert.Equal("Enabled", before.Dhcp);
            Assert.Equal("1", before.RegistryDhcp);
            var changes = 0;
            environment.Changed += (_, _) => Interlocked.Increment(ref changes);
            try
            {
                var clock = Stopwatch.StartNew();
                var started = DateTimeOffset.UtcNow;
                var first = await broker.AddAsync(adapter.Id, First, 24, Dad, Ct);
                output.WriteLine($"first add: {first} in {clock.ElapsedMilliseconds} ms");
                Assert.True(first.IsSuccess, first.Message);
                var second = await broker.AddAsync(adapter.Id, Second, 24, Dad, Ct);
                Assert.True(second.IsSuccess, second.Message);

                var during = WitnessState.Read(adapter, First, Second);
                output.WriteLine($"during: {during}");
                Assert.Equal(before, during);

                var added = PowerShell.Lines($"Get-NetIPAddress -InterfaceIndex {adapter.Index} -AddressFamily IPv4 | Where-Object IPAddress -in '{First}','{Second}' | ForEach-Object {{ \"$($_.IPAddress)|$($_.PrefixLength)|$($_.PrefixOrigin)|$($_.AddressState)|$($_.SkipAsSource)\" }}");
                Assert.Equal([$"{First}|24|Manual|Preferred|False", $"{Second}|24|Manual|Preferred|False"], added.Order(StringComparer.Ordinal));
                Assert.Equal(string.Empty, PowerShell.Run($"(Get-NetIPAddress -PolicyStore PersistentStore -ErrorAction SilentlyContinue | Where-Object IPAddress -in '{First}','{Second}').IPAddress"));

                // The creation timestamp identifies "our" object; it must be a FILETIME close to the time of creation.
                var live = new WindowsUnicastAddressApi().Get(adapter.Luid, First)!;
                var created = DateTimeOffset.FromFileTime(live.CreationTimestamp);
                output.WriteLine($"creation timestamp {live.CreationTimestamp} = {created:O}, add started {started:O}");
                Assert.InRange(created, started.AddSeconds(-5), started.AddSeconds(30));
                Assert.Equal(live.CreationTimestamp, store.Load().Single(o => o.Address == First).CreationTimestamp);

                Assert.True((await new WindowsPingService().PingAsync(First, First, 1000, Ct)).Success);
                var routes = environment.Capture().Routes;
                Assert.Contains(routes, r => r.Destination == new Ipv4Subnet(First, 24) && r.InterfaceIndex == adapter.Index);
                Assert.Single(routes, r => r.Destination.PrefixLength == 0 && r.InterfaceIndex == adapter.Index);
                Assert.True(changes > 0, "No change notification arrived.");

                // A new broker (application restart) recognises and removes what it owns.
                var restarted = new AddressBroker(environment, new WindowsUnicastAddressApi(), store);
                var removed = await restarted.RemoveAllAsync(Ct);
                Assert.True(removed.IsSuccess, removed.Message);
                Assert.Empty(store.Load());
                Assert.Equal(before, WitnessState.Read(adapter));
            }
            finally
            {
                var api = new WindowsUnicastAddressApi();
                api.Delete(adapter.Luid, First);
                api.Delete(adapter.Luid, Second);
            }
        }
    }

    [Fact]
    public async Task The_address_and_its_ownership_survive_a_DHCP_renewal()
    {
        Require.NetworkChanges();
        var (environment, adapter, broker, store) = Arrange();
        using (environment)
        using (store)
        {
            var before = WitnessState.Read(adapter);
            try
            {
                Assert.True((await broker.AddAsync(adapter.Id, First, 24, Dad, Ct)).IsSuccess);
                var api = new WindowsUnicastAddressApi();
                var timestamp = api.Get(adapter.Luid, First)!.CreationTimestamp;

                output.WriteLine(PowerShell.Run($"ipconfig /renew \"{adapter.Name}\" | Out-String"));
                await Task.Delay(3000, Ct);

                var live = api.Get(adapter.Luid, First);
                Assert.NotNull(live);
                Assert.Equal(DadState.Preferred, live.State);
                Assert.Equal(timestamp, live.CreationTimestamp);
                Assert.Equal(before, WitnessState.Read(adapter, First));
                var removed = await broker.RemoveAsync(adapter.Id, First, Ct);
                Assert.True(removed.IsSuccess, removed.Message);
            }
            finally
            {
                new WindowsUnicastAddressApi().Delete(adapter.Luid, First);
            }
        }
    }

    [Fact]
    public async Task An_address_created_by_someone_else_is_never_removed()
    {
        Require.NetworkChanges();
        var (environment, adapter, broker, store) = Arrange();
        using (environment)
        using (store)
        {
            var api = new WindowsUnicastAddressApi();
            try
            {
                Assert.Equal(0, api.Create(adapter.Luid, First, 24));
                await Task.Delay(4000, Ct);

                Assert.Equal(BrokerStatus.AlreadyExists, (await broker.AddAsync(adapter.Id, First, 24, Dad, Ct)).Status);
                Assert.Equal(BrokerStatus.NotOwned, (await broker.RemoveAsync(adapter.Id, First, Ct)).Status);
                Assert.True((await broker.RemoveAllAsync(Ct)).IsSuccess);
                Assert.NotNull(api.Get(adapter.Luid, First));

                // The same address re-created after our record must be left alone too.
                api.Delete(adapter.Luid, First);
                Assert.True((await broker.AddAsync(adapter.Id, First, 24, Dad, Ct)).IsSuccess);
                api.Delete(adapter.Luid, First);
                Assert.Equal(0, api.Create(adapter.Luid, First, 24));
                Assert.Equal(BrokerStatus.NotOwned, (await broker.RemoveAsync(adapter.Id, First, Ct)).Status);
                Assert.NotNull(api.Get(adapter.Luid, First));
            }
            finally
            {
                api.Delete(adapter.Luid, First);
            }
        }
    }

    [Fact]
    public void The_registry_folder_is_writable_by_administrators_only_even_if_someone_created_it_first()
    {
        Require.NetworkChanges();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FNA-it-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A folder owned by an ordinary principal, with a planted file.
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "owned-addresses.json"), "planted");
            PowerShell.Run($"icacls '{path}' /setowner '*S-1-5-32-545' | Out-Null");

            SecureStorage.EnsureProtected(path);

            Assert.False(File.Exists(Path.Combine(path, "owned-addresses.json")));
            var security = new DirectoryInfo(path).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected);
            Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), security.GetOwner(typeof(SecurityIdentifier)));
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            const FileSystemRights Write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                output.WriteLine($"{rule.IdentityReference} {rule.FileSystemRights}");
                if (rule.IdentityReference.Equals(users))
                {
                    Assert.Equal((FileSystemRights)0, rule.FileSystemRights & Write);
                }
            }

            // A second call keeps the content.
            File.WriteAllText(Path.Combine(path, "owned-addresses.json"), "ours");
            SecureStorage.EnsureProtected(path);
            Assert.Equal("ours", File.ReadAllText(Path.Combine(path, "owned-addresses.json")));
        }
        finally
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
    }
}

/// <summary>A virtual switch adapter without a DHCP server: APIPA, disable/enable.</summary>
public class IsolatedAdapterTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Configures_without_DHCP_server_and_restores_after_the_adapter_is_reset()
    {
        var name = Require.Variable("FNA_IT_ISOLATED_ADAPTER");
        var log = new OutputLog(output);
        using var environment = new WindowsNetworkEnvironment(log);
        using var arp = new WindowsArpService(log, workers: 4);
        using var store = new TestStore();
        var directory = Directory.CreateTempSubdirectory("fna-it-settings-").FullName;
        var settings = new SettingsService(Path.Combine(directory, "settings.json"));
        var subnet = Ipv4Subnet.Parse("172.31.252.0/24");
        settings.Update(s =>
        {
            s.Profiles = [new SubnetProfile { Subnet = subnet, Enabled = true }];
            s.DhcpWaitSeconds = 15;
        });

        var virtualAdapter = environment.Capture().Adapters.Single(a => a.Name == name);
        output.WriteLine($"{virtualAdapter}");

        // Test-only: the shipped application never touches virtual adapters, so this one is presented as physical.
        var view = new PretendPhysical(environment, name);
        var viewBroker = new AddressBroker(view, new WindowsUnicastAddressApi(), store, log);
        await using var service = new AutoConfigurationService(view, viewBroker, arp, settings, log, new AutoConfigurationOptions { PollInterval = TimeSpan.FromSeconds(1) });
        var expected = Ipv4Address.Parse("172.31.252.249");
        bool Present() => environment.Capture().Adapters.Any(a => a.Name == name && a.Addresses.Any(x => x.Address == expected && x.State == DadState.Preferred));
        try
        {
            var clock = Stopwatch.StartNew();
            Assert.True((await service.StartAsync(virtualAdapter.Id, Ct)).IsSuccess);
            await WaitAsync(Present, 90, () => $"{service.Status.Link} {service.Status.Message} {string.Join(';', service.Status.Profiles)}");
            output.WriteLine($"added after {clock.Elapsed.TotalSeconds:0.0} s in state {service.Status.Link}");
            Assert.Contains(service.Status.Link, new[] { LinkState.Apipa, LinkState.NoDhcpLease });
            Assert.True(environment.Capture().Adapters.Single(a => a.Name == name).DhcpEnabled);

            PowerShell.Run($"Disable-NetAdapter -Name '{name}' -Confirm:$false");
            await WaitAsync(() => environment.Capture().Adapters.All(a => a.Name != name || !a.IsLinkUp), 30, () => "adapter still up");
            await Task.Delay(3000, Ct);
            output.WriteLine($"disabled: {service.Status.Link}");

            PowerShell.Run($"Enable-NetAdapter -Name '{name}' -Confirm:$false");
            await WaitAsync(Present, 120, () => $"{service.Status.Link} {service.Status.Message} {string.Join(';', service.Status.Profiles)} {service.Status.Error}");
            output.WriteLine($"restored: {service.Status.Link}");

            var stop = await service.StopAsync(removeAddresses: true, Ct);
            Assert.True(stop.IsSuccess, stop.Message);
            Assert.False(Present());
            Assert.Empty(store.Load());
        }
        finally
        {
            PowerShell.Run($"Enable-NetAdapter -Name '{name}' -Confirm:$false");
            await viewBroker.RemoveAllAsync(CancellationToken.None);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WaitAsync(Func<bool> condition, int seconds, Func<string> describe)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, "Timed out: " + describe());
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }
    }

    private sealed class PretendPhysical(INetworkEnvironment inner, string name) : INetworkEnvironment
    {
        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public NetworkSnapshot Capture()
        {
            var snapshot = inner.Capture();
            return snapshot with { Adapters = snapshot.Adapters.Select(a => a.Name == name ? a with { IsPhysical = true, Kind = AdapterKind.Ethernet } : a).ToList() };
        }
    }
}

/// <summary>A second host on the same segment (a Windows container behind a virtual switch).</summary>
public class NeighbourHostTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_occupied_address_is_detected_by_Windows_duplicate_address_detection()
    {
        var peer = Ipv4Address.Parse(Require.Variable("FNA_IT_PEER_ADDRESS"));
        var name = Require.Variable("FNA_IT_PEER_ADAPTER");
        var log = new OutputLog(output);
        using var environment = new WindowsNetworkEnvironment(log);
        using var arp = new WindowsArpService(log, workers: 4);
        using var store = new TestStore();
        var adapter = environment.Capture().Adapters.Single(a => a.Name == name);
        output.WriteLine($"{adapter}");
        var broker = new AddressBroker(environment, new WindowsUnicastAddressApi(), store, log, new AddressBrokerOptions { IsAdapterAllowed = a => a.Name == name });
        var own = adapter.Addresses.First(a => !a.IsLinkLocal);

        var mac = await arp.ResolveAsync(peer, own.Address, Ct);
        output.WriteLine($"peer {peer} has MAC {mac}; host address {own.Address}/{own.PrefixLength}");
        Assert.NotNull(mac);

        var clock = Stopwatch.StartNew();
        var result = await broker.AddAsync(adapter.Id, peer, own.PrefixLength is >= 8 and <= 30 ? own.PrefixLength : 24, TimeSpan.FromSeconds(10), Ct);
        output.WriteLine($"adding the occupied address: {result} after {clock.ElapsedMilliseconds} ms");

        Assert.Equal(BrokerStatus.Conflict, result.Status);
        Assert.DoesNotContain(environment.Capture().Adapters.Single(a => a.Name == name).Addresses, a => a.Address == peer);
        Assert.Empty(store.Load());
        Assert.NotNull(await arp.ResolveAsync(peer, own.Address, Ct));
    }

    [Fact]
    public async Task The_scanner_finds_the_neighbour_through_ARP()
    {
        var peer = Ipv4Address.Parse(Require.Variable("FNA_IT_PEER_ADDRESS"));
        var name = Require.Variable("FNA_IT_PEER_ADAPTER");
        var log = new OutputLog(output);
        using var environment = new WindowsNetworkEnvironment(log);
        using var arp = new WindowsArpService(log);
        var snapshot = environment.Capture();
        var adapter = snapshot.Adapters.Single(a => a.Name == name);
        var subnet = new Ipv4Subnet(peer, 24);
        Assert.True(SubnetScanner.TryCreateRequest(snapshot, adapter.Id, subnet, out var request, out var error), error);
        var results = new System.Collections.Concurrent.ConcurrentDictionary<Ipv4Address, HostResult>();
        var scanner = new SubnetScanner(new WindowsPingService(), arp, new TcpPortProbe(), new DnsHostNameResolver(), log: log);

        var summary = await scanner.ScanAsync(request!, r => results[r.Address] = r, cancellationToken: Ct);

        var found = results[peer];
        output.WriteLine($"{summary}\n{found}");
        Assert.True(found.IsPresent);
        Assert.Equal(ArpEvidence.Fresh, found.Arp);
        Assert.NotNull(found.Mac);
    }
}
