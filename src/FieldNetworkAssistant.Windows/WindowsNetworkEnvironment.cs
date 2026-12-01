using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using Microsoft.Win32;

namespace FieldNetworkAssistant.Windows;

/// <summary>Adapter, address and route information from IP Helper, with change notifications.</summary>
public sealed class WindowsNetworkEnvironment : INetworkEnvironment, IDisposable
{
    private const uint IfTypeEthernet = 6;
    private const uint IfTypePpp = 23;
    private const uint IfTypeLoopback = 24;
    private const uint IfTypePropVirtual = 53;
    private const uint IfTypeWifi = 71;
    private const uint IfTypeTunnel = 131;

    // NDIS_PHYSICAL_MEDIUM values that are radio or infrared links even when the interface type says Ethernet.
    private static readonly int[] WirelessMedia = [1, 8, 9, 10, 12, 13, 16];

    private readonly IAppLog _log;
    private readonly Lock _gate = new();
    private readonly List<IntPtr> _subscriptions = [];

    // Kept in a field so the delegate outlives the native registrations.
    private readonly Native.ChangeCallback _callback;
    private EventHandler? _changed;
    private bool _disposed;

    public WindowsNetworkEnvironment(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;
        _callback = (_, _, _) => ThreadPool.QueueUserWorkItem(_ => _changed?.Invoke(this, EventArgs.Empty));
    }

    public event EventHandler? Changed
    {
        add
        {
            lock (_gate)
            {
                Subscribe();
                _changed += value;
            }
        }

        remove
        {
            lock (_gate)
            {
                _changed -= value;
            }
        }
    }

    public NetworkSnapshot Capture()
    {
        var addresses = Native.ReadTable<Native.UnicastRow>(
                Native.GetUnicastIpAddressTable(Native.AfInet, out var addressTable), addressTable, "GetUnicastIpAddressTable")
            .ToLookup(r => r.InterfaceLuid);

        var adapters = new List<AdapterSnapshot>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (Describe(nic, addresses) is { } adapter)
                {
                    adapters.Add(adapter);
                }
            }
            catch (Exception ex) when (ex is NetworkInformationException or IOException)
            {
                // An adapter can vanish while it is being read (USB unplugged, VPN closing).
                _log.Warn("An adapter could not be read", ("name", nic.Name), ("reason", ex.Message));
            }
        }

        var routes = Native.ReadTable<Native.ForwardRow>(
                Native.GetIpForwardTable2(Native.AfInet, out var routeTable), routeTable, "GetIpForwardTable2")
            .Select(r => new RouteEntry((int)r.InterfaceIndex, new Ipv4Subnet(Native.FromNative(r.Destination), r.PrefixLength), Native.FromNative(r.NextHop)))
            .ToList();

        return new NetworkSnapshot(adapters, routes);
    }

    public IReadOnlyDictionary<string, TrafficCounters> ReadTraffic()
    {
        var counters = new Dictionary<string, TrafficCounters>(StringComparer.OrdinalIgnoreCase);
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var statistics = nic.GetIPStatistics();
                counters[nic.Id] = new TrafficCounters(statistics.BytesReceived, statistics.BytesSent);
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
                // An adapter that is going away, or one without counters.
            }
        }

        return counters;
    }

    public int? FindRouteInterface(Ipv4Address destination)
    {
        var target = new Native.SocketAddress { Family = Native.AfInet, Address = Native.ToNative(destination) };
        return Native.GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, in target, 0, out var route, out _) == 0
            ? (int)route.InterfaceIndex
            : null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _changed = null;
            foreach (var handle in _subscriptions)
            {
                Native.CancelMibChangeNotify2(handle);
            }

            _subscriptions.Clear();
        }
    }

    private static AdapterSnapshot? Describe(NetworkInterface nic, ILookup<ulong, Native.UnicastRow> addresses)
    {
        if (!nic.Supports(NetworkInterfaceComponent.IPv4))
        {
            return null;
        }

        var properties = nic.GetIPProperties();
        var ipv4 = properties.GetIPv4Properties();
        if (ipv4 is null)
        {
            return null;
        }

        var row = new Native.InterfaceRow { InterfaceIndex = (uint)ipv4.Index };
        var status = Native.GetIfEntry2(ref row);
        if (status != 0)
        {
            throw new IOException($"GetIfEntry2 failed with Windows error {status}.");
        }

        var ipInterface = new Native.IpInterfaceRow { Family = Native.AfInet, InterfaceLuid = row.InterfaceLuid };
        int? dadTransmits = Native.GetIpInterfaceEntry(ref ipInterface) == 0 ? (int)ipInterface.DadTransmits : null;

        var mac = nic.GetPhysicalAddress().GetAddressBytes();
        return new AdapterSnapshot
        {
            Id = nic.Id,
            Luid = row.InterfaceLuid,
            Index = ipv4.Index,
            Name = nic.Name,
            Description = nic.Description,
            Kind = Classify(row),
            IsPhysical = (row.Flags & 0x01) != 0,
            IsUp = row.OperStatus == 1,
            MediaConnected = row.MediaConnectState == 1,
            DhcpEnabled = ipv4.IsDhcpEnabled,
            Mac = mac.Length == 6 ? MacAddress.FromBytes(mac) : null,
            LinkSpeedBitsPerSecond = row.TransmitLinkSpeed is > 0 and < long.MaxValue ? (long)row.TransmitLinkSpeed : 0,
            DadTransmits = dadTransmits,
            IsUsb = InterfaceClassifier.IsUsbDevice(PnpInstanceId(nic.Id)),
            Addresses = addresses[row.InterfaceLuid].Select(ToAddress).OrderBy(a => a.Origin != AddressOrigin.Dhcp).ThenBy(a => a.CreationTimestamp).ToList(),
            Gateways = Ipv4Only(properties.GatewayAddresses.Select(g => g.Address)),
            DnsServers = Ipv4Only(properties.DnsAddresses),
            DhcpServers = Ipv4Only(properties.DhcpServerAddresses),
        };
    }

    /// <summary>Plug and Play identifier of a network connection; readable without administrator rights.</summary>
    private static string? PnpInstanceId(string adapterId)
    {
        const string Connections = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{Connections}\{adapterId}\Connection");
            return key?.GetValue("PnPInstanceId") as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Only used to label USB adapters.
            return null;
        }
    }

    internal static AdapterAddress ToAddress(Native.UnicastRow row)
    {
        var address = Native.FromNative(row.Address);

        // NL_PREFIX_ORIGIN: 1 manual, 3 DHCP.
        var origin = address.IsLinkLocal ? AddressOrigin.LinkLocal
            : row.PrefixOrigin switch { 1 => AddressOrigin.Manual, 3 => AddressOrigin.Dhcp, _ => AddressOrigin.Other };
        return new AdapterAddress(address, row.OnLinkPrefixLength, origin, (DadState)row.DadState, row.CreationTimeStamp);
    }

    private static AdapterKind Classify(Native.InterfaceRow row) => row.Type switch
    {
        IfTypeLoopback => AdapterKind.Loopback,
        IfTypeWifi => AdapterKind.Wireless,
        IfTypeTunnel or IfTypePpp or IfTypePropVirtual => AdapterKind.Tunnel,
        IfTypeEthernet => WirelessMedia.Contains(row.PhysicalMediumType) ? AdapterKind.Wireless : AdapterKind.Ethernet,
        _ => AdapterKind.Other,
    };

    private static List<Ipv4Address> Ipv4Only(IEnumerable<System.Net.IPAddress> addresses) =>
        addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Select(Ipv4Address.FromIPAddress)
            .Where(a => a != Ipv4Address.Any)
            .ToList();

    private void Subscribe()
    {
        if (_disposed || _subscriptions.Count > 0)
        {
            return;
        }

        Register("NotifyIpInterfaceChange", (out IntPtr h) => Native.NotifyIpInterfaceChange(Native.AfInet, _callback, IntPtr.Zero, 0, out h));
        Register("NotifyUnicastIpAddressChange", (out IntPtr h) => Native.NotifyUnicastIpAddressChange(Native.AfInet, _callback, IntPtr.Zero, 0, out h));
        Register("NotifyRouteChange2", (out IntPtr h) => Native.NotifyRouteChange2(Native.AfInet, _callback, IntPtr.Zero, 0, out h));
    }

    private delegate int Registration(out IntPtr handle);

    private void Register(string name, Registration register)
    {
        var status = register(out var handle);
        if (status == 0)
        {
            _subscriptions.Add(handle);
        }
        else
        {
            // Periodic re-checks still work without notifications.
            _log.Warn("Change notification could not be registered", ("function", name), ("error", status));
        }
    }
}
