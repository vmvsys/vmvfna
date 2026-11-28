using System.Runtime.InteropServices;

namespace FieldNetworkAssistant.Windows.Wireless;

/// <summary>
/// The Native Wifi functions in use. Deliberately only functions that read: the application has no means to connect,
/// disconnect, scan, or change profiles and settings. A test enforces this list.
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

    [DllImport("wlanapi.dll")]
    public static extern void WlanFreeMemory(IntPtr memory);
}
