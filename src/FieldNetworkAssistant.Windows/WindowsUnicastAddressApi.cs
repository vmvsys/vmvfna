using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// Secondary addresses through CreateUnicastIpAddressEntry. Unlike netsh or New-NetIPAddress, this changes only the
/// active stack: nothing is written to the adapter's stored configuration, DHCP stays enabled, and the address
/// disappears on reboot or adapter reset.
/// </summary>
public sealed class WindowsUnicastAddressApi : IUnicastAddressApi
{
    private const int OriginManual = 1;

    public int Create(ulong interfaceLuid, Ipv4Address address, int prefixLength)
    {
        Native.InitializeUnicastIpAddressEntry(out var row);
        row.Family = Native.AfInet;
        row.Address = Native.ToNative(address);
        row.InterfaceLuid = interfaceLuid;
        row.PrefixOrigin = OriginManual;
        row.SuffixOrigin = OriginManual;
        row.OnLinkPrefixLength = (byte)prefixLength;

        // The address must be usable as a source, otherwise programs such as a web browser could not reach the subnet.
        row.SkipAsSource = 0;
        return Native.CreateUnicastIpAddressEntry(in row);
    }

    public int Delete(ulong interfaceLuid, Ipv4Address address)
    {
        var row = Key(interfaceLuid, address);
        return Native.DeleteUnicastIpAddressEntry(in row);
    }

    public AdapterAddress? Get(ulong interfaceLuid, Ipv4Address address)
    {
        var row = Key(interfaceLuid, address);
        var status = Native.GetUnicastIpAddressEntry(ref row);
        return status switch
        {
            Win32Error.Success => WindowsNetworkEnvironment.ToAddress(row),
            Win32Error.NotFound => null,
            _ => throw new IOException($"GetUnicastIpAddressEntry failed with Windows error {status}."),
        };
    }

    private static Native.UnicastRow Key(ulong interfaceLuid, Ipv4Address address)
    {
        Native.InitializeUnicastIpAddressEntry(out var row);
        row.Family = Native.AfInet;
        row.Address = Native.ToNative(address);
        row.InterfaceLuid = interfaceLuid;
        return row;
    }
}
