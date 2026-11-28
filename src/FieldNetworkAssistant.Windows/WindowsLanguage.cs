using System.Runtime.InteropServices;

namespace FieldNetworkAssistant.Windows;

public static class WindowsLanguage
{
    private const int PrimaryLanguageMask = 0x3FF;
    private const int Russian = 0x19;

    /// <summary>
    /// True when the Windows display language of the user is Russian. Asked from Windows directly because the
    /// application runs without culture data.
    /// </summary>
    public static bool IsRussian => (GetUserDefaultUILanguage() & PrimaryLanguageMask) == Russian;

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();
}
