using System.Runtime.InteropServices;
using System.Security;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using Microsoft.Win32;

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// Lease details through GetAdaptersInfo, completed with the values the DHCP client keeps in the registry (renewal
/// and rebinding times, domain). Both are readable without administrator rights.
/// </summary>
public sealed class WindowsDhcpInfoProvider(IAppLog? log = null) : IDhcpInfoProvider
{
    private const int ErrorBufferOverflow = 111;
    private const int ErrorNoData = 232;

    // Offsets in IP_ADAPTER_INFO for the 64-bit ABI; checked against Windows by an integration test.
    private const int NameOffset = 12;
    private const int DhcpEnabledOffset = 424;
    private const int DhcpServerOffset = 536 + 8;
    private const int LeaseObtainedOffset = 688;
    private const int LeaseExpiresOffset = 696;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public DhcpLeaseDetails? Read(AdapterSnapshot adapter)
    {
        var fromApi = ReadApi(adapter.Id);
        var (fromRegistry, leaseSeconds) = ReadRegistry(adapter.Id);
        if (fromApi is null)
        {
            return fromRegistry?.Normalize(leaseSeconds);
        }

        return (fromApi with
        {
            Server = fromApi.Server ?? fromRegistry?.Server,
            Obtained = fromApi.Obtained ?? fromRegistry?.Obtained,
            Expires = fromApi.Expires ?? fromRegistry?.Expires,
            Renewal = fromRegistry?.Renewal,
            Rebinding = fromRegistry?.Rebinding,
            DomainName = fromRegistry?.DomainName,
        }).Normalize(leaseSeconds);
    }

    internal DhcpLeaseDetails? ReadApi(string adapterId)
    {
        uint size = 0;
        var status = Native.GetAdaptersInfo(IntPtr.Zero, ref size);
        for (var attempt = 0; status == ErrorBufferOverflow && attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                status = Native.GetAdaptersInfo(buffer, ref size);
                if (status != 0)
                {
                    continue;
                }

                for (var item = buffer; item != IntPtr.Zero; item = Marshal.ReadIntPtr(item))
                {
                    if (!string.Equals(Marshal.PtrToStringAnsi(item + NameOffset), adapterId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (Marshal.ReadInt32(item, DhcpEnabledOffset) == 0)
                    {
                        return null;
                    }

                    return new DhcpLeaseDetails
                    {
                        Server = Address(Marshal.PtrToStringAnsi(item + DhcpServerOffset)),
                        Obtained = UnixTime(Marshal.ReadInt64(item, LeaseObtainedOffset)),
                        Expires = UnixTime(Marshal.ReadInt64(item, LeaseExpiresOffset)),
                    };
                }

                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        if (status is not (0 or ErrorNoData))
        {
            _log.Warn("GetAdaptersInfo failed", ("error", status));
        }

        return null;
    }

    private (DhcpLeaseDetails? Details, uint? LeaseSeconds) ReadRegistry(string adapterId)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{adapterId}");
            if (key is null)
            {
                return (null, null);
            }

            DateTimeOffset? Time(string name) => key.GetValue(name) is int value ? UnixTime(unchecked((uint)value)) : null;
            var details = new DhcpLeaseDetails
            {
                Server = Address(key.GetValue("DhcpServer") as string),
                Obtained = Time("LeaseObtainedTime"),
                Expires = Time("LeaseTerminatesTime"),
                Renewal = Time("T1"),
                Rebinding = Time("T2"),
                DomainName = key.GetValue("DhcpDomain") is string { Length: > 0 } domain ? domain : null,
            };
            return (details, key.GetValue("Lease") is int lease ? unchecked((uint)lease) : null);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            _log.Warn("DHCP lease values could not be read from the registry", ("reason", ex.Message));
            return (null, null);
        }
    }

    private static Ipv4Address? Address(string? text) =>
        Ipv4Address.TryParse(text, out var address) && address != Ipv4Address.Any && address.Value != uint.MaxValue ? address : null;

    private static DateTimeOffset? UnixTime(long seconds) =>
        seconds > 0 && seconds < 253_402_300_800 ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime() : null;
}

/// <summary>IpRenewAddress for a single interface, as "ipconfig /renew" does. Needs administrator rights.</summary>
public sealed class WindowsDhcpRenewer : IDhcpRenewer
{
    private const int ErrorInsufficientBuffer = 122;

    // IP_ADAPTER_INDEX_MAP: ULONG Index followed by WCHAR Name[128].
    private const int MapSize = 4 + (128 * 2);

    public int Renew(AdapterSnapshot adapter)
    {
        uint size = 0;
        var status = Native.GetInterfaceInfo(IntPtr.Zero, ref size);
        if (status != ErrorInsufficientBuffer)
        {
            return status == 0 ? Win32Error.NotFound : status;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            status = Native.GetInterfaceInfo(buffer, ref size);
            if (status != 0)
            {
                return status;
            }

            var count = Marshal.ReadInt32(buffer);
            for (var i = 0; i < count; i++)
            {
                var entry = buffer + 4 + (i * MapSize);
                if (Marshal.ReadInt32(entry) == adapter.Index)
                {
                    return Native.IpRenewAddress(entry);
                }
            }

            return Win32Error.NotFound;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
