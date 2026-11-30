using System.Runtime.Versioning;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Windows;
using FieldNetworkAssistant.Windows.Elevation;
using FieldNetworkAssistant.Windows.Wireless;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.Services;

[SupportedOSPlatform("windows")]
public static class WindowsPlatform
{
    /// <summary>Selects the language for messages shown before the application services exist.</summary>
    public static void ApplyLanguage(string dataDirectory) =>
        L.Apply(new SettingsService(Path.Combine(dataDirectory, "settings.json")).Current.Language, WindowsLanguage.IsRussian);

    public static AppServices Create(string dataDirectory, bool? runBrokerDirectly = null)
    {
        var log = new JsonFileLog(Path.Combine(dataDirectory, "logs", "app.log"));
        var environment = new WindowsNetworkEnvironment(log);
        var platform = new PlatformServices(
            environment,
            new ElevatingAddressBroker(environment, log, runDirectly: runBrokerDirectly),
            new WindowsArpService(log),
            new WindowsPingService(),
            new TcpPortProbe(),
            new DnsHostNameResolver(),
            new StartupRegistration(),
            new WindowsWirelessInfoProvider(log),
            WindowsLanguage.IsRussian)
        {
            WifiScanner = new WindowsWirelessScanner(log),
            DhcpInfo = new WindowsDhcpInfoProvider(log),
            Routes = new WindowsRouteTable(),
            TtlProbe = new WindowsPingService(),
            Credentials = new WindowsCredentialStore(log),
            HasPacketMonitor = WindowsPacketMonitor.IsAvailable,
            CaptureLibrary = PcapLibrary.LoadNpcap,
        };
        var services = new AppServices(dataDirectory, platform, log);
        log.Info("Application started", ("version", BuildInfo.Version), ("os", Environment.OSVersion), ("elevated", Elevation.IsElevated));
        return services;
    }
}
