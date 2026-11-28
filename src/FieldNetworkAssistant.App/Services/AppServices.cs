using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Monitoring;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Vendors;
using FieldNetworkAssistant.Core.Wireless;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.Services;

/// <summary>Everything that depends on the operating system. Tests supply a simulated implementation.</summary>
public sealed record PlatformServices(
    INetworkEnvironment Environment,
    IAddressBroker Broker,
    IArpService Arp,
    IPingService Ping,
    ITcpPortProbe Tcp,
    IHostNameResolver Names,
    IStartupRegistration Startup,
    IWirelessInfoProvider Wireless,
    bool SystemLanguageIsRussian = false);

/// <summary>Things the view models need from the window system.</summary>
public interface IUserInterface
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText);

    Task SetClipboardAsync(string text);

    Task<IReadOnlyList<string>> PickCsvFilesAsync();

    /// <summary>Opens a web page or a local folder with the shell. Returns an error message on failure.</summary>
    string? Open(string target);
}

public static class AppPaths
{
    /// <summary>Per-user data. The VMVFNA_DATA_DIR environment variable overrides it (portable or test use).</summary>
    public static string DataDirectory =>
        Environment.GetEnvironmentVariable("VMVFNA_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), BuildInfo.ProductName);
}

/// <summary>Composition root: creates and owns the application services.</summary>
public sealed class AppServices : IAsyncDisposable
{
    public AppServices(string dataDirectory, PlatformServices platform, IAppLog log, AutoConfigurationOptions? configurationOptions = null)
    {
        DataDirectory = dataDirectory;
        Platform = platform;
        Log = log;
        Settings = new SettingsService(Path.Combine(dataDirectory, "settings.json"), log);
        ApplyLanguage();
        Vendors = new VendorService(Path.Combine(dataDirectory, "oui.tsv.gz"), log);
        Inventory = new DeviceInventory(Path.Combine(dataDirectory, "devices.json"), () => Settings.Current.RememberDiscoveredDevices, log);
        Configuration = new AutoConfigurationService(platform.Environment, platform.Broker, platform.Arp, Settings, log, configurationOptions, platform.Wireless);
        Scanner = new SubnetScanner(platform.Ping, platform.Arp, platform.Tcp, platform.Names, VendorName, log);
        Monitor = new DeviceMonitor(platform.Ping, platform.Tcp, log, SelectMonitorSource);
        Settings.Changed += (_, _) =>
        {
            ApplyLanguage();
            _ = ApplyBrokerSettingsAsync();
        };
        _ = ApplyBrokerSettingsAsync();
    }

    private readonly Lock _snapshotGate = new();
    private (long Read, NetworkSnapshot Snapshot) _recent = (long.MinValue, NetworkSnapshot.Empty);

    /// <summary>A snapshot at most one second old, so that many monitored devices do not each read the whole stack.</summary>
    private SourceChoice SelectMonitorSource(MonitorTarget target)
    {
        NetworkSnapshot snapshot;
        lock (_snapshotGate)
        {
            if (Environment.TickCount64 - 1000 > _recent.Read)
            {
                _recent = (Environment.TickCount64, Platform.Environment.Capture());
            }

            snapshot = _recent.Snapshot;
        }

        return SourceChoice.For(snapshot, target.AdapterId, target.Address);
    }

    /// <summary>Takes effect immediately: the language is observed by everything that shows text.</summary>
    private void ApplyLanguage() => L.Apply(Settings.Current.Language, Platform.SystemLanguageIsRussian);

    /// <summary>Tells the component that changes addresses what the user has chosen.</summary>
    private async Task ApplyBrokerSettingsAsync()
    {
        var current = Settings.Current;
        try
        {
            if (Platform.Broker is IBrokerLifetime lifetime)
            {
                await lifetime.ConfigureAsync(new BrokerSettings(current.Startup.RemoveAddressesOnExit, current.AllowVirtualAdapters, L.IsRussian)).ConfigureAwait(false);
            }
            else if (Platform.Broker is AddressBroker local)
            {
                local.Policy = new AdapterPolicy(current.AllowVirtualAdapters);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Log.Error("The settings could not be passed to the helper", ex);
        }
    }

    public string DataDirectory { get; }

    public PlatformServices Platform { get; }

    public IAppLog Log { get; }

    public SettingsService Settings { get; }

    public VendorService Vendors { get; }

    public DeviceInventory Inventory { get; }

    public AutoConfigurationService Configuration { get; }

    public SubnetScanner Scanner { get; }

    public DeviceMonitor Monitor { get; }

    public string? VendorName(MacAddress mac) => Vendors.Lookup(mac).Display;

    /// <summary>Stops all network activity and saves data. Returns problems the user should know about.</summary>
    public async Task<string?> ShutdownAsync()
    {
        var problems = new List<string>();
        await Monitor.StopAsync().ConfigureAwait(false);
        var remove = Settings.Current.Startup.RemoveAddressesOnExit;
        await Configuration.StopAsync(removeAddresses: false).ConfigureAwait(false);

        BrokerResult result = BrokerResult.Ok;
        if (Platform.Broker is IBrokerLifetime lifetime)
        {
            result = await lifetime.ShutdownAsync(remove).ConfigureAwait(false);
        }
        else if (remove)
        {
            result = await Platform.Broker.RemoveAllAsync().ConfigureAwait(false);
        }

        if (!result.IsSuccess)
        {
            problems.Add(result.Message);
        }

        if (Inventory.Save() is { } error)
        {
            problems.Add(error);
        }

        return problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    public async ValueTask DisposeAsync()
    {
        await Monitor.DisposeAsync().ConfigureAwait(false);
        await Configuration.DisposeAsync().ConfigureAwait(false);
    }
}
