using System.Security;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Localization;
using Microsoft.Win32;

namespace FieldNetworkAssistant.Windows;

/// <summary>Per-user Run key; needs no administrator rights and the program starts unelevated.</summary>
public sealed class StartupRegistration : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = BuildInfo.ProductName;

    public string? Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
            {
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\"");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            return L.F("The sign-in setting could not be changed: {0}", ex.Message);
        }
    }
}
