using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FieldNetworkAssistant.Core.Net;
using Microsoft.Win32.SafeHandles;

[assembly: SupportedOSPlatform("windows")]

// All native libraries used here are part of Windows; never load a same-named file from the application folder.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace FieldNetworkAssistant.Windows;

/// <summary>
/// IP Helper structures. Offsets are those of the 64-bit Windows ABI (identical on x64 and ARM64); the integration
/// tests check them against live data.
/// </summary>
internal static class Native
{
    public const ushort AfInet = 2;
    public const int ErrorIoPending = 997;

    /// <summary>MIB_UNICASTIPADDRESS_ROW.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 80)]
    public struct UnicastRow
    {
        [FieldOffset(0)]
        public ushort Family;

        [FieldOffset(4)]
        public uint Address;

        [FieldOffset(32)]
        public ulong InterfaceLuid;

        [FieldOffset(40)]
        public uint InterfaceIndex;

        [FieldOffset(44)]
        public int PrefixOrigin;

        [FieldOffset(48)]
        public int SuffixOrigin;

        [FieldOffset(52)]
        public uint ValidLifetime;

        [FieldOffset(56)]
        public uint PreferredLifetime;

        [FieldOffset(60)]
        public byte OnLinkPrefixLength;

        [FieldOffset(61)]
        public byte SkipAsSource;

        [FieldOffset(64)]
        public int DadState;

        [FieldOffset(68)]
        public uint ScopeId;

        [FieldOffset(72)]
        public long CreationTimeStamp;
    }

    /// <summary>MIB_IPNET_ROW2.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    public struct NeighborRow
    {
        [FieldOffset(0)]
        public ushort Family;

        [FieldOffset(4)]
        public uint Address;

        [FieldOffset(28)]
        public uint InterfaceIndex;

        [FieldOffset(32)]
        public ulong InterfaceLuid;

        [FieldOffset(40)]
        public ulong PhysicalAddress;

        [FieldOffset(72)]
        public uint PhysicalAddressLength;

        [FieldOffset(76)]
        public int State;
    }

    /// <summary>The parts of MIB_IPFORWARD_ROW2 that are used.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    public struct ForwardRow
    {
        [FieldOffset(8)]
        public uint InterfaceIndex;

        [FieldOffset(16)]
        public uint Destination;

        [FieldOffset(40)]
        public byte PrefixLength;

        [FieldOffset(48)]
        public uint NextHop;

        [FieldOffset(84)]
        public uint Metric;

        [FieldOffset(88)]
        public int Protocol;

        [FieldOffset(92)]
        public byte Loopback;

        [FieldOffset(100)]
        public int Origin;
    }

    /// <summary>The parts of MIB_IF_ROW2 that are used.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    public struct InterfaceRow
    {
        [FieldOffset(0)]
        public ulong InterfaceLuid;

        [FieldOffset(8)]
        public uint InterfaceIndex;

        [FieldOffset(12)]
        public Guid InterfaceGuid;

        [FieldOffset(1128)]
        public uint Type;

        [FieldOffset(1140)]
        public int PhysicalMediumType;

        [FieldOffset(1152)]
        public byte Flags;

        [FieldOffset(1156)]
        public int OperStatus;

        [FieldOffset(1160)]
        public int AdminStatus;

        [FieldOffset(1164)]
        public int MediaConnectState;

        [FieldOffset(1192)]
        public ulong TransmitLinkSpeed;
    }

    /// <summary>The parts of MIB_IPINTERFACE_ROW that are used.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    public struct IpInterfaceRow
    {
        [FieldOffset(0)]
        public ushort Family;

        [FieldOffset(8)]
        public ulong InterfaceLuid;

        [FieldOffset(16)]
        public uint InterfaceIndex;

        [FieldOffset(56)]
        public uint DadTransmits;

        [FieldOffset(148)]
        public uint Metric;
    }

    /// <summary>Converts between host order and the in-memory network order used by IN_ADDR.</summary>
    public static uint ToNative(Ipv4Address address) =>
        BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(address.Value) : address.Value;

    public static Ipv4Address FromNative(uint value) =>
        new(BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value);

    [DllImport("iphlpapi.dll")]
    public static extern void InitializeUnicastIpAddressEntry(out UnicastRow row);

    [DllImport("iphlpapi.dll")]
    public static extern int CreateUnicastIpAddressEntry(in UnicastRow row);

    [DllImport("iphlpapi.dll")]
    public static extern int DeleteUnicastIpAddressEntry(in UnicastRow row);

    [DllImport("iphlpapi.dll")]
    public static extern int GetUnicastIpAddressEntry(ref UnicastRow row);

    [DllImport("iphlpapi.dll")]
    public static extern int GetUnicastIpAddressTable(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    public static extern int GetIpNetTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    public static extern int GetIpNetEntry2(ref NeighborRow row);

    [DllImport("iphlpapi.dll")]
    public static extern int GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    public static extern int GetIfEntry2(ref InterfaceRow row);

    [DllImport("iphlpapi.dll")]
    public static extern int GetIpInterfaceEntry(ref IpInterfaceRow row);

    /// <summary>SOCKADDR_INET holding an IPv4 address.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    public struct SocketAddress
    {
        [FieldOffset(0)]
        public ushort Family;

        [FieldOffset(4)]
        public uint Address;
    }

    [DllImport("iphlpapi.dll")]
    public static extern int GetBestRoute2(
        IntPtr interfaceLuid,
        uint interfaceIndex,
        IntPtr sourceAddress,
        in SocketAddress destinationAddress,
        uint addressSortOptions,
        out ForwardRow bestRoute,
        out SocketAddress bestSourceAddress);

    [DllImport("iphlpapi.dll")]
    public static extern void FreeMibTable(IntPtr memory);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void ChangeCallback(IntPtr callerContext, IntPtr row, int notificationType);

    [DllImport("iphlpapi.dll")]
    public static extern int NotifyIpInterfaceChange(ushort family, ChangeCallback callback, IntPtr context, byte initialNotification, out IntPtr handle);

    [DllImport("iphlpapi.dll")]
    public static extern int NotifyUnicastIpAddressChange(ushort family, ChangeCallback callback, IntPtr context, byte initialNotification, out IntPtr handle);

    [DllImport("iphlpapi.dll")]
    public static extern int NotifyRouteChange2(ushort family, ChangeCallback callback, IntPtr context, byte initialNotification, out IntPtr handle);

    [DllImport("iphlpapi.dll")]
    public static extern int CancelMibChangeNotify2(IntPtr handle);

    [DllImport("iphlpapi.dll")]
    public static extern int SendARP(uint destination, uint source, [Out] byte[] mac, ref int macLength);

    public sealed class IcmpHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public IcmpHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => IcmpCloseHandle(handle);
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern IcmpHandle IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IcmpCloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern uint IcmpSendEcho2Ex(
        IcmpHandle icmp,
        SafeWaitHandle completion,
        IntPtr apcRoutine,
        IntPtr apcContext,
        uint source,
        uint destination,
        IntPtr requestData,
        ushort requestSize,
        IntPtr requestOptions,
        IntPtr replyBuffer,
        uint replySize,
        uint timeout);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern uint IcmpParseReplies(IntPtr replyBuffer, uint replySize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    /// <summary>IP_OPTION_INFORMATION.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IpOptions
    {
        public byte Ttl;
        public byte Tos;
        public byte Flags;
        public byte OptionsSize;
        public IntPtr OptionsData;
    }

    [DllImport("iphlpapi.dll")]
    public static extern int GetAdaptersInfo(IntPtr buffer, ref uint size);

    [DllImport("iphlpapi.dll")]
    public static extern int GetInterfaceInfo(IntPtr table, ref uint size);

    [DllImport("iphlpapi.dll")]
    public static extern int IpRenewAddress(IntPtr adapterInfo);

    /// <summary>Reads the rows of a MIB table (ULONG count followed by 8-byte aligned rows) and frees it.</summary>
    public static List<T> ReadTable<T>(int status, IntPtr table, string operation)
        where T : unmanaged
    {
        // An empty table is reported as "not found" by the *Table2 functions.
        if (status == 1168)
        {
            return [];
        }

        if (status != 0)
        {
            throw new IOException($"{operation} failed with Windows error {status}.");
        }

        try
        {
            var count = Marshal.ReadInt32(table);
            var rows = new List<T>(count);
            var size = Unsafe.SizeOf<T>();
            for (var i = 0; i < count; i++)
            {
                rows.Add(Marshal.PtrToStructure<T>(table + 8 + (i * size)));
            }

            return rows;
        }
        finally
        {
            FreeMibTable(table);
        }
    }
}
