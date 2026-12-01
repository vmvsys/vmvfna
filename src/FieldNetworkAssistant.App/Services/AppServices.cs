using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Fingerprinting;
using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Onvif;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Snmp;
using FieldNetworkAssistant.Core.Ssdp;
using FieldNetworkAssistant.Core.Sites;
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
    bool SystemLanguageIsRussian = false)
{
    public IDhcpInfoProvider DhcpInfo { get; init; } = NoDiagnostics.Instance;

    /// <summary>Asks UDP ports; tests replace it so that nothing is sent.</summary>
    public IUdpPortProbe Udp { get; init; } = new UdpPortProbe();

    public IWirelessScanner WifiScanner { get; init; } = NoWirelessScanner.Instance;

    public IRouteTableProvider Routes { get; init; } = NoDiagnostics.Instance;

    public ITtlProbe TtlProbe { get; init; } = NoDiagnostics.Instance;

    public ICredentialStore Credentials { get; init; } = NoCredentialStore.Instance;

    /// <summary>Whether the packet monitor of Windows is there.</summary>
    public bool HasPacketMonitor { get; init; }

    /// <summary>The capture library the user installed (Npcap), or null.</summary>
    public Func<PcapLibrary?>? CaptureLibrary { get; init; }

    /// <summary>The ways of capturing; null means those above. Tests supply simulated ones.</summary>
    public IReadOnlyList<ICaptureBackend>? CaptureBackends { get; init; }

    /// <summary>Where ONVIF probes go; null is the standard multicast group. Tests point it at a local responder.</summary>
    public System.Net.IPEndPoint? DiscoveryDestination { get; init; }

    /// <summary>Where SSDP searches go; null is the standard multicast group. Tests point it at a local responder.</summary>
    public System.Net.IPEndPoint? SsdpDestination { get; init; }
}

/// <summary>Stands in where the operating system offers no diagnostics (design time and tests that need none).</summary>
public sealed class NoDiagnostics : IDhcpInfoProvider, IRouteTableProvider, ITtlProbe
{
    public static readonly NoDiagnostics Instance = new();

    DhcpLeaseDetails? IDhcpInfoProvider.Read(AdapterSnapshot adapter) => null;

    IReadOnlyList<RouteRecord> IRouteTableProvider.Read() => [];

    public Task<HopReply> ProbeAsync(Ipv4Address target, Ipv4Address? source, int ttl, int timeoutMs, CancellationToken cancellationToken = default) =>
        Task.FromResult(new HopReply(HopStatus.Error, null, 0, "Not available"));
}

/// <summary>The answer to a question with two choices and a way back.</summary>
public enum DialogAnswer
{
    Yes,
    No,
    Cancel,
}

/// <summary>Things the view models need from the window system.</summary>
public interface IUserInterface
{
    /// <summary>Two different actions, or cancelling both.</summary>
    Task<DialogAnswer> AskAsync(string title, string message, string yesText, string noText);

    /// <summary>Asks for one line of text; null when the user cancelled.</summary>
    Task<string?> PromptAsync(string title, string message, string confirmText, string initial);

    /// <summary>Asks for files to read; empty when the user cancelled.</summary>
    Task<IReadOnlyList<string>> PickFilesAsync(string title);

    /// <summary>Asks for a folder; null when the user cancelled.</summary>
    Task<string?> PickFolderAsync(string title);

    /// <summary>Closes the program without questions.</summary>
    void CloseApplication();

    Task<bool> ConfirmAsync(string title, string message, string confirmText);

    Task SetClipboardAsync(string text);

    Task<IReadOnlyList<string>> PickCsvFilesAsync();

    /// <summary>Asks where to write a file; null when the user cancelled.</summary>
    Task<string?> PickSaveFileAsync(string title, string suggestedName, string typeName, string extension);

    /// <summary>Asks for one file to read; null when the user cancelled.</summary>
    Task<string?> PickOpenFileAsync(string title, string typeName, string extension);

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
        Sites = new SiteManager(dataDirectory, Settings, log);
        Inventory = new DeviceInventory(Sites.DevicesPath(Sites.Active.Id), () => Settings.Current.RememberDiscoveredDevices, log);
        Sites.Attach(Inventory);
        Fingerprint = new FingerprintEngine(FingerprintRuleSet.Load(Path.Combine(dataDirectory, FingerprintRuleSet.FileName), log));
        Inventory.Classify = record => Fingerprint.Evaluate(record, Gateways());
        Snmp = new SnmpClient(log);
        Identifier = new DeviceIdentifier(platform.Tcp, log, platform.Udp);
        Traceroute = new TracerouteRunner(platform.TtlProbe, platform.Names);
        PathMonitor = new PathMonitor(platform.TtlProbe, platform.Names);
        Discovery = new OnvifDiscovery(log);
        Onvif = new OnvifClient(log);
        Rtsp = new RtspTester(log);
        Infrastructure = new InfrastructureStore(() => Sites.InfrastructurePath(Sites.Active.Id), log);
        Sites.Switched += (_, _) => Infrastructure.Reload();
        SnmpProfiles = new SnmpProfiles(Sites, platform.Credentials);
        Switches = new SwitchCollector(Snmp, log: log);
        Mib = SnmpMib.Load(Path.Combine(dataDirectory, "snmp-mibs.json"));
        RtspPaths = RtspLibrary.Load(Path.Combine(dataDirectory, "rtsp-paths.json"));
        RtspSearch = new RtspPathSearch(Rtsp);
        CaptureBackends = platform.CaptureBackends
            ?? [new PktmonBackend(platform.Broker, () => platform.HasPacketMonitor, log), new NpcapBackend(platform.CaptureLibrary ?? (() => null), log)];
        Ssdp = new SsdpDiscovery(log);
        UpnpDescriptions = new UpnpDescriptionClient(log);
        Configuration = new AutoConfigurationService(platform.Environment, platform.Broker, platform.Arp, Settings, log, configurationOptions, platform.Wireless);
        Scanner = new SubnetScanner(platform.Ping, platform.Arp, platform.Tcp, platform.Names, VendorName, log, platform.Udp);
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
    private NetworkSnapshot RecentSnapshot()
    {
        lock (_snapshotGate)
        {
            if (Environment.TickCount64 - 1000 > _recent.Read)
            {
                _recent = (Environment.TickCount64, Platform.Environment.Capture());
            }

            return _recent.Snapshot;
        }
    }

    private SourceChoice SelectMonitorSource(MonitorTarget target) =>
        SourceChoice.For(RecentSnapshot(), target.AdapterId, target.Address);

    /// <summary>Gateways of the local interfaces, which help to recognise a router.</summary>
    public IReadOnlySet<Ipv4Address> Gateways() => RecentSnapshot().Adapters.SelectMany(a => a.Gateways).ToHashSet();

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

    public SiteManager Sites { get; }

    public FingerprintEngine Fingerprint { get; }

    public DeviceIdentifier Identifier { get; }

    public TracerouteRunner Traceroute { get; }

    public PathMonitor PathMonitor { get; }

    public OnvifDiscovery Discovery { get; }

    public OnvifClient Onvif { get; }

    public RtspTester Rtsp { get; }

    public SnmpClient Snmp { get; }

    public SsdpDiscovery Ssdp { get; }

    /// <summary>The switches of the active site and the tables read from them.</summary>
    public InfrastructureStore Infrastructure { get; }

    public SnmpProfiles SnmpProfiles { get; }

    public SwitchCollector Switches { get; }

    /// <summary>Object names, with the user's additions from "snmp-mibs.json" in the data folder.</summary>
    public SnmpMib Mib { get; }

    /// <summary>Documented RTSP paths, with the user's additions from "rtsp-paths.json" in the data folder.</summary>
    public RtspLibrary RtspPaths { get; }

    public RtspPathSearch RtspSearch { get; }

    public IReadOnlyList<ICaptureBackend> CaptureBackends { get; }

    public UpnpDescriptionClient UpnpDescriptions { get; }

    /// <summary>Results of this session that a report can include.</summary>
    public TraceResult? LastTrace { get; set; }

    public List<RtspTestResult> RtspResults { get; } = [];

    /// <summary>The Wi-Fi networks heard since the program started or the site changed. Never written to disk.</summary>
    public WifiSurvey WifiSurvey { get; } = new();

    /// <summary>Set by the monitor page so that the list can be stored with the site.</summary>
    public Func<IReadOnlyList<MonitorEntry>>? MonitorList { get; set; }

    /// <summary>What the tools found, kept with the open profile.</summary>
    public ResultHistory Results => new(Path.Combine(Sites.SettingsDirectory(Sites.Active.Id), "results"), Log);

    /// <summary>A tool added a result.</summary>
    public event EventHandler? ResultsChanged;

    /// <summary>Keeps what one run of a tool found. Never stops the tool: a failure is only written to the log.</summary>
    public void KeepResult(ToolResult result)
    {
        if (Results.Add(result) is { } error)
        {
            Log.Write(Core.Logging.LogLevel.Warning, error);
            return;
        }

        ResultsChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool EndSessionOnShutdown { get; set; }

    /// <summary>The files on disk were replaced by a backup: nothing held in memory may be written over them.</summary>
    public bool DataReplaced { get; set; }

    /// <summary>Stores the live settings and the monitored devices with the active site.</summary>
    public string? SaveActiveSite() => Sites.CaptureActive(MonitorList?.Invoke());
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

        if (!DataReplaced)
        {
            if (Inventory.Save() is { } error)
            {
                problems.Add(error);
            }

            if (SaveActiveSite() is { } siteError)
            {
                problems.Add(siteError);
            }

            // Set once the user has saved or given up the changes. Otherwise, as when Windows shuts down, the
            // working copy stays and is offered again at the next start.
            if (EndSessionOnShutdown && problems.Count == 0)
            {
                Sites.EndSession();
            }
        }

        return problems.Count == 0 ? null : string.Join(Environment.NewLine, problems);
    }

    public async ValueTask DisposeAsync()
    {
        await Monitor.DisposeAsync().ConfigureAwait(false);
        await Configuration.DisposeAsync().ConfigureAwait(false);
    }
}
