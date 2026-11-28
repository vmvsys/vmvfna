using System.Runtime.Versioning;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Windows;
using FieldNetworkAssistant.Windows.Elevation;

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
            new StartupRegistration());
        var services = new AppServices(dataDirectory, platform, log);

        // The helper must know the user's choice before it is first asked to do anything.
        _ = ((ElevatingAddressBroker)platform.Broker).SetCleanupOnExitAsync(services.Settings.Current.Startup.RemoveAddressesOnExit);
        log.Info("Application started", ("version", BuildInfo.Version), ("os", Environment.OSVersion), ("elevated", Elevation.IsElevated));
        return services;
    }
}
