using System.Collections.Concurrent;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Wireless;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>An in-memory Windows network stack: adapters, the unicast address table, DAD and ARP.</summary>
public sealed class FakeNetwork : INetworkEnvironment, IUnicastAddressApi, IArpService
{
    public const string EthId = "{11111111-1111-1111-1111-111111111111}";
    public const string WifiId = "{22222222-2222-2222-2222-222222222222}";
    public const string VpnId = "{33333333-3333-3333-3333-333333333333}";

    private readonly Lock _gate = new();
    private readonly List<AdapterSnapshot> _adapters = [];
    private long _timestamp = DateTime.UtcNow.ToFileTimeUtc();

    public event EventHandler? Changed;

    public List<RouteEntry> Routes { get; } = [];

    /// <summary>Addresses that another station on the segment owns: duplicate address detection fails for them.</summary>
    public HashSet<Ipv4Address> OccupiedOnWire { get; } = [];

    public Dictionary<Ipv4Address, NeighborEntry> Neighbors { get; } = [];

    /// <summary>Hosts that answer ARP now.</summary>
    public Dictionary<Ipv4Address, MacAddress> ArpResponders { get; } = [];

    public int CreateError { get; set; }

    public bool CreateDisablesDhcp { get; set; }

    /// <summary>Windows drops the 169.254 address once a manual address is configured.</summary>
    public bool ManualAddressReplacesApipa { get; set; } = true;

    /// <summary>When true, added addresses stay tentative forever.</summary>
    public bool DadNeverCompletes { get; set; }

    public List<Ipv4Address> Created { get; } = [];

    public List<Ipv4Address> Deleted { get; } = [];

    /// <summary>Which interface and source address each ARP request used.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<(Ipv4Address Target, Ipv4Address Source)> ArpRequests { get; } = new();

    public System.Collections.Concurrent.ConcurrentQueue<int> NeighborInterfaces { get; } = new();

    /// <summary>Interface index the system routing table would pick; null derives it from the adapters.</summary>
    public int? RouteInterface { get; set; }

    public static AdapterSnapshot Ethernet(params AdapterAddress[] addresses) => new()
    {
        Id = EthId,
        Luid = 100,
        Index = 10,
        Name = "Ethernet",
        Description = "Test Gigabit Controller",
        Kind = AdapterKind.Ethernet,
        IsPhysical = true,
        IsUp = true,
        MediaConnected = true,
        DhcpEnabled = true,
        Mac = MacAddress.Parse("02:00:00:00:00:10"),
        Addresses = addresses,
    };

    public static AdapterSnapshot Wifi(params AdapterAddress[] addresses) => new()
    {
        Id = WifiId,
        Luid = 200,
        Index = 20,
        Name = "Wi-Fi",
        Description = "Test Wireless 802.11ax Adapter",
        Kind = AdapterKind.Wireless,
        IsPhysical = true,
        IsUp = true,
        MediaConnected = true,
        DhcpEnabled = true,
        Mac = MacAddress.Parse("02:00:00:00:00:20"),
        Addresses = addresses,
    };

    public static AdapterSnapshot Vpn(params AdapterAddress[] addresses) => new()
    {
        Id = VpnId,
        Luid = 300,
        Index = 30,
        Name = "Corporate VPN",
        Description = "TAP-Windows Adapter V9",
        Kind = AdapterKind.Ethernet,
        IsPhysical = false,
        IsUp = true,
        MediaConnected = true,
        Addresses = addresses,
    };

    /// <summary>Ethernet and Wi-Fi connected to the same router at once, the usual state of a laptop.</summary>
    public static FakeNetwork WithEthernetAndWifi()
    {
        var network = WithDhcpLan();
        network.Put(Wifi(Dhcp("192.168.1.60/24")) with
        {
            Gateways = [Ipv4Address.Parse("192.168.1.1")],
            DnsServers = [Ipv4Address.Parse("192.168.1.1")],
        });
        return network;
    }

    public System.Collections.Concurrent.ConcurrentDictionary<string, TrafficCounters> Traffic { get; } = new();

    public IReadOnlyDictionary<string, TrafficCounters> ReadTraffic() => new Dictionary<string, TrafficCounters>(Traffic);

    public int? FindRouteInterface(Ipv4Address destination) =>
        RouteInterface ?? Capture().Adapters.Where(a => a.IsLinkUp).OrderBy(a => a.Index)
            .FirstOrDefault(a => a.Addresses.Any(x => x.Subnet.Contains(destination)) || a.Gateways.Count > 0)?.Index;

    public static AdapterAddress Dhcp(string cidr) => Address(cidr, AddressOrigin.Dhcp);

    public static AdapterAddress Address(string cidr, AddressOrigin origin = AddressOrigin.Manual, DadState state = DadState.Preferred, long timestamp = 1)
    {
        var parts = cidr.Split('/');
        return new AdapterAddress(Ipv4Address.Parse(parts[0]), int.Parse(parts[1]), origin, state, timestamp);
    }

    /// <summary>A laptop with a DHCP lease in 192.168.1.0/24.</summary>
    public static FakeNetwork WithDhcpLan()
    {
        var network = new FakeNetwork();
        network.Put(Ethernet(Dhcp("192.168.1.50/24")) with
        {
            Gateways = [Ipv4Address.Parse("192.168.1.1")],
            DnsServers = [Ipv4Address.Parse("192.168.1.1")],
            DhcpServers = [Ipv4Address.Parse("192.168.1.1")],
        });
        return network;
    }

    public NetworkSnapshot Capture()
    {
        lock (_gate)
        {
            return new NetworkSnapshot([.. _adapters], [.. Routes]);
        }
    }

    public AdapterSnapshot Eth => Capture().FindAdapter(EthId)!;

    public void Put(AdapterSnapshot adapter)
    {
        lock (_gate)
        {
            _adapters.RemoveAll(a => a.Id == adapter.Id);
            _adapters.Add(adapter);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(string id, Func<AdapterSnapshot, AdapterSnapshot> change)
    {
        lock (_gate)
        {
            var index = _adapters.FindIndex(a => a.Id == id);
            _adapters[index] = change(_adapters[index]);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveAdapter(string id)
    {
        lock (_gate)
        {
            _adapters.RemoveAll(a => a.Id == id);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public int Create(ulong interfaceLuid, Ipv4Address address, int prefixLength)
    {
        if (CreateError != 0)
        {
            return CreateError;
        }

        var result = Win32Error.Success;
        var id = Capture().Adapters.Single(a => a.Luid == interfaceLuid).Id;
        Update(id, adapter =>
        {
            if (adapter.Addresses.Any(a => a.Address == address))
            {
                result = Win32Error.ObjectAlreadyExists;
                return adapter;
            }

            Created.Add(address);
            var row = new AdapterAddress(address, prefixLength, AddressOrigin.Manual, DadState.Tentative, Interlocked.Add(ref _timestamp, 1));
            return adapter with
            {
                Addresses = [.. adapter.Addresses.Where(a => !(ManualAddressReplacesApipa && a.IsLinkLocal)), row],
                DhcpEnabled = adapter.DhcpEnabled && !CreateDisablesDhcp,
            };
        });
        return result;
    }

    public int Delete(ulong interfaceLuid, Ipv4Address address)
    {
        var adapter = Capture().Adapters.Single(a => a.Luid == interfaceLuid);
        if (adapter.Addresses.All(a => a.Address != address))
        {
            return Win32Error.NotFound;
        }

        Deleted.Add(address);
        Update(adapter.Id, a => a with { Addresses = a.Addresses.Where(x => x.Address != address).ToList() });
        return Win32Error.Success;
    }

    /// <summary>Reading a tentative row completes duplicate address detection, as time would on a real host.</summary>
    public AdapterAddress? Get(ulong interfaceLuid, Ipv4Address address)
    {
        var adapter = Capture().Adapters.SingleOrDefault(a => a.Luid == interfaceLuid);
        var row = adapter?.Addresses.FirstOrDefault(a => a.Address == address);
        if (row is not { State: DadState.Tentative } || DadNeverCompletes)
        {
            return row;
        }

        var resolved = row with { State = OccupiedOnWire.Contains(address) ? DadState.Duplicate : DadState.Preferred };
        Update(adapter!.Id, a => a with { Addresses = a.Addresses.Select(x => x.Address == address ? resolved : x).ToList() });
        return resolved;
    }

    public Task<MacAddress?> ResolveAsync(Ipv4Address target, Ipv4Address source, CancellationToken cancellationToken = default)
    {
        ArpRequests.Enqueue((target, source));
        return Task.FromResult(ArpResponders.TryGetValue(target, out var mac) ? mac : (MacAddress?)null);
    }

    public IReadOnlyList<NeighborEntry> GetNeighbors(int interfaceIndex) => [.. Neighbors.Values];

    public NeighborEntry? GetNeighbor(int interfaceIndex, Ipv4Address address)
    {
        NeighborInterfaces.Enqueue(interfaceIndex);
        return Neighbors.GetValueOrDefault(address);
    }
}

public sealed class FakeWireless : IWirelessInfoProvider
{
    private readonly WirelessHistory _history = new();

    public event EventHandler? Changed;

    public bool Available { get; set; } = true;

    public bool LocationAllowed { get; set; } = true;

    public string Ssid { get; set; } = "Site-Office";

    public MacAddress Bssid { get; set; } = MacAddress.Parse("00:11:22:33:44:01");

    public long Connections { get; set; } = 1;

    /// <summary>Requests that asked for the network name, which on Windows needs Location access.</summary>
    public int NameRequests { get; private set; }

    public bool Throw { get; set; }

    public WirelessInfo Query(string adapterId, bool includeNetworkName)
    {
        if (Throw)
        {
            throw new InvalidOperationException("driver failure");
        }

        if (!Available || adapterId != FakeNetwork.WifiId)
        {
            return WirelessInfo.Unavailable(adapterId, "The wireless driver does not provide information.");
        }

        var info = new WirelessInfo
        {
            AdapterId = adapterId,
            IsAvailable = true,
            State = WirelessState.Connected,
            RadioOn = true,
            SignalPercent = 78,
            RssiDbm = -56,
            Channel = 36,
            FrequencyMhz = 5180,
            Standard = "802.11ax (Wi-Fi 6)",
            ReceiveKbps = 573500,
            TransmitKbps = 480000,
        };
        if (includeNetworkName)
        {
            NameRequests++;
            info = LocationAllowed
                ? info with { NameAccess = NetworkNameAccess.Granted, Ssid = Ssid, Bssid = Bssid, Security = "WPA2-Personal" }
                : info with { NameAccess = NetworkNameAccess.Denied };
        }

        _history.Observe(info);
        return info;
    }

    public IReadOnlyList<WirelessEvent> History(string adapterId) => _history.Get(adapterId);

    public long ConnectionCount(string adapterId) => Connections;

    public void Reconnect()
    {
        Connections++;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

public sealed class MemoryOwnedStore : IOwnedAddressStore
{
    private List<OwnedAddress> _entries = [];

    public bool FailWrites { get; set; }

    public IReadOnlyList<OwnedAddress> Load() => [.. _entries];

    public void Save(IReadOnlyList<OwnedAddress> addresses)
    {
        if (FailWrites)
        {
            throw new UnauthorizedAccessException("read only");
        }

        _entries = [.. addresses];
    }
}

public sealed class FakePing : IPingService
{
    private int _active;
    private int _maxActive;

    public ConcurrentDictionary<Ipv4Address, long> Responders { get; } = new();

    public ConcurrentQueue<(Ipv4Address Target, Ipv4Address? Source)> Calls { get; } = new();

    public TimeSpan Delay { get; set; }

    public int MaxActive => Volatile.Read(ref _maxActive);

    public async Task<PingReply> PingAsync(Ipv4Address target, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((target, source));
        var now = Interlocked.Increment(ref _active);
        int seen;
        while ((seen = Volatile.Read(ref _maxActive)) < now && Interlocked.CompareExchange(ref _maxActive, now, seen) != seen)
        {
        }

        try
        {
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            return Responders.TryGetValue(target, out var ms) ? new PingReply(true, ms) : new PingReply(false, 0, "Timed out");
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

public sealed class FakeTcp : ITcpPortProbe
{
    public HashSet<(Ipv4Address, int)> Open { get; } = [];

    public ConcurrentQueue<(Ipv4Address Target, int Port, Ipv4Address? Source)> Calls { get; } = new();

    public Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, bool identify, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((target, port, source));
        return Task.FromResult(new PortResult(port, Open.Contains((target, port)) ? PortStatus.Open : PortStatus.Closed, 3));
    }
}

/// <summary>UDP ports of a simulated network: the listed ones answer. Nothing is sent.</summary>
public sealed class FakeUdp : IUdpPortProbe
{
    public HashSet<(Ipv4Address, int)> Open { get; } = [];

    public ConcurrentQueue<(Ipv4Address Target, int Port)> Calls { get; } = new();

    public Task<PortResult> ProbeAsync(Ipv4Address target, int port, Ipv4Address? source, int timeoutMs, CancellationToken cancellationToken = default)
    {
        Calls.Enqueue((target, port));
        return Task.FromResult(new PortResult(port, Open.Contains((target, port)) ? PortStatus.Open : PortStatus.TimedOut, 2, PortCatalog.UsualService(port, PortProtocol.Udp)));
    }
}

public sealed class FakeNames : IHostNameResolver
{
    public Task<string?> ResolveAsync(Ipv4Address address, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>($"host-{address.Value & 255}");
}

public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("fna-test-").FullName;

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        // On Windows a file just written can stay open for a moment, for example in a virus scanner.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 50 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}

public static class Ip
{
    public static Ipv4Address A(string text) => Ipv4Address.Parse(text);

    public static Ipv4Subnet S(string text) => Ipv4Subnet.Parse(text);

    public static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not reached.");
            }

            await Task.Delay(10);
        }
    }
}

/// <summary>Applies IP settings to the simulated network the way Windows does.</summary>
public sealed class FakeConfigurator(FakeNetwork network) : Core.Broker.IIpConfigurator
{
    public List<(string AdapterId, Core.Broker.Ipv4Configuration Configuration)> Applied { get; } = [];

    public (int Code, string Detail) Result { get; set; }

    /// <summary>The state Windows reports for a new static address.</summary>
    public DadState NewAddressState { get; set; } = DadState.Preferred;

    public Task<(int Code, string Detail)> ApplyAsync(AdapterSnapshot adapter, Core.Broker.Ipv4Configuration configuration, CancellationToken cancellationToken)
    {
        Applied.Add((adapter.Id, configuration));
        if (Result.Code == 0)
        {
            var current = network.Capture().FindAdapter(adapter.Id)!;
            network.Put(configuration.Dhcp
                ? current with
                {
                    DhcpEnabled = true,
                    Addresses = [FakeNetwork.Dhcp("192.168.1.77/24")],
                    Gateways = [Ipv4Address.Parse("192.168.1.1")],
                    DnsServers = [Ipv4Address.Parse("192.168.1.1")],
                }
                : current with
                {
                    DhcpEnabled = false,
                    Addresses = [FakeNetwork.Address($"{configuration.Address}/{configuration.PrefixLength}", AddressOrigin.Manual) with { State = NewAddressState }],
                    Gateways = configuration.Gateway is { } gateway ? [gateway] : [],
                    DnsServers = configuration.DnsServers,
                });
        }

        return Task.FromResult(Result);
    }
}
