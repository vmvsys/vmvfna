using System.Runtime.InteropServices;

namespace FieldNetworkAssistant.Windows.Wireless;

/// <summary>
/// The Native Wifi functions in use. Besides reading the state, they act only on an explicit request of the user:
/// scanning, connecting through a saved profile, disconnecting, and reading, saving and deleting single profiles.
/// The application has no means to change adapter settings, radio state, profile order or permissions. A test
/// enforces this list.
/// </summary>
internal static class WlanNative
{
    public const uint ClientVersion = 2;
    public const uint SourceNone = 0;
    public const uint SourceAcm = 0x08;
    public const uint SourceMsm = 0x10;

    public const int OpcodeRadioState = 4;
    public const int OpcodeCurrentConnection = 7;
    public const int OpcodeChannelNumber = 8;
    public const int OpcodeRealtimeConnectionQuality = 19;
    public const int OpcodeRssi = 0x10000102;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void NotificationCallback(IntPtr data, IntPtr context);

    [DllImport("wlanapi.dll")]
    public static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr handle);

    [DllImport("wlanapi.dll")]
    public static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    public static extern int WlanQueryInterface(IntPtr handle, in Guid interfaceId, int opcode, IntPtr reserved, out uint size, out IntPtr data, IntPtr valueType);

    /// <summary>Returns the list Windows already has; it does not start a scan.</summary>
    [DllImport("wlanapi.dll")]
    public static extern int WlanGetNetworkBssList(IntPtr handle, in Guid interfaceId, IntPtr ssid, int bssType, int securityEnabled, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll")]
    public static extern int WlanRegisterNotification(IntPtr handle, uint source, int ignoreDuplicate, NotificationCallback? callback, IntPtr context, IntPtr reserved, out uint previousSource);

    /// <summary>Asks the adapter to look for networks. The connection stays.</summary>
    [DllImport("wlanapi.dll")]
    public static extern int WlanScan(IntPtr handle, in Guid interfaceId, IntPtr ssid, IntPtr informationElement, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanGetAvailableNetworkList(IntPtr handle, in Guid interfaceId, uint flags, IntPtr reserved, out IntPtr list);

    /// <summary>Used only with the profile mode, so that Windows connects exactly as it is already set up to.</summary>
    [DllImport("wlanapi.dll")]
    public static extern int WlanConnect(IntPtr handle, in Guid interfaceId, in ConnectionParameters parameters, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanDisconnect(IntPtr handle, in Guid interfaceId, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanGetProfileList(IntPtr handle, in Guid interfaceId, IntPtr reserved, out IntPtr list);

    /// <param name="flags">In: whether the key is wanted readable. Out: the scope of the profile.</param>
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    public static extern int WlanGetProfile(IntPtr handle, in Guid interfaceId, string name, IntPtr reserved, out IntPtr xml, ref uint flags, out uint grantedAccess);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    public static extern int WlanSetProfile(IntPtr handle, in Guid interfaceId, uint flags, string xml, string? allUserSecurity, int overwrite, IntPtr reserved, out uint reasonCode);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    public static extern int WlanDeleteProfile(IntPtr handle, in Guid interfaceId, string name, IntPtr reserved);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    public static extern int WlanReasonCodeToString(uint reasonCode, uint bufferLength, [Out] char[] buffer, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern void WlanFreeMemory(IntPtr memory);

    /// <summary>WLAN_CONNECTION_PARAMETERS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ConnectionParameters
    {
        public int ConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Profile;
        public IntPtr Ssid;
        public IntPtr DesiredBssidList;
        public int BssType;
        public uint Flags;
    }

    /// <summary>WLAN_NOTIFICATION_DATA.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Notification
    {
        public uint Source;
        public uint Code;
        public Guid InterfaceId;
        public uint DataSize;
        public IntPtr Data;
    }
}
