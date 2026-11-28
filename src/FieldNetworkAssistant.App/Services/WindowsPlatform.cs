using System.Runtime.Versioning;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Windows;
using FieldNetworkAssistant.Windows.Elevation;
using FieldNetworkAssistant.Windows.Wireless;

namespace FieldNetworkAssistant.App.Services;

[SupportedOSPlatform("windows")]
public static class WindowsPlatform
{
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
            new WindowsWirelessInfoProvider(log));
        var services = new AppServices(dataDirectory, platform, log);
        log.Info("Application started", ("version", BuildInfo.Version), ("os", Environment.OSVersion), ("elevated", Elevation.IsElevated));
        return services;
    }
}
