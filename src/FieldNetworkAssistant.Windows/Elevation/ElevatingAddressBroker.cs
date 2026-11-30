using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Windows.Elevation;

/// <summary>
/// The broker used by the application. When the program itself runs elevated it works directly; otherwise it starts
/// the elevated helper, and only when the user asks for something that needs it.
/// </summary>
public sealed class ElevatingAddressBroker : IAddressBroker, IBrokerLifetime, IAsyncDisposable
{
    private const int ErrorCancelled = 1223;
    private static string HelperGone => L.T("The elevated helper is no longer running. Press Start to run it again.");

    private readonly IAppLog _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AddressBroker? _local;
    private readonly PacketMonitorController? _monitor;
    private RemoteAddressBroker? _remote;
    private BrokerSettings _settings = new();

    public ElevatingAddressBroker(INetworkEnvironment environment, IAppLog? log = null, bool? runDirectly = null)
    {
        _log = log ?? NullLog.Instance;
        if (runDirectly ?? Elevation.IsElevated)
        {
            _monitor = WindowsPacketMonitor.Create(Elevation.CurrentUserSid, _log);
            _local = new AddressBroker(environment, new WindowsUnicastAddressApi(), new FileOwnedAddressStore(SecureStorage.RegistryPath, _log), _log, new AddressBrokerOptions { Dhcp = new WindowsDhcpRenewer(), Configurator = new WindowsIpConfigurator(_log), WifiProfiles = new Wireless.WindowsWirelessScanner(_log), PacketMonitor = _monitor });
        }
    }

    /// <summary>True once changes can be made without another elevation prompt.</summary>
    public bool IsReady => _local is not null || _remote is { IsConnected: true };

    public bool UsesHelper => _local is null;

    public async Task ConfigureAsync(BrokerSettings settings)
    {
        _settings = settings;
        if (_local is not null)
        {
            _local.Policy = new AdapterPolicy(settings.AllowVirtualAdapters);
        }

        if (_remote is { IsConnected: true } remote)
        {
            await remote.SetOptionsAsync(settings).ConfigureAwait(false);
        }
    }

    public async Task<BrokerResult> PrepareAsync(CancellationToken cancellationToken = default)
    {
        if (_local is not null)
        {
            return PrepareLocal();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_remote is { IsConnected: true })
            {
                return BrokerResult.Ok;
            }

            if (_remote is not null)
            {
                await _remote.DisposeAsync().ConfigureAwait(false);
                _remote = null;
            }

            return await StartHelperAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrokerResult> AddAsync(string adapterId, Ipv4Address address, int prefixLength, TimeSpan dadTimeout, CancellationToken cancellationToken = default)
    {
        if (_local is not null)
        {
            var ready = PrepareLocal();
            return ready.IsSuccess
                ? await _local.AddAsync(adapterId, address, prefixLength, dadTimeout, cancellationToken).ConfigureAwait(false)
                : ready;
        }

        // Never show an elevation prompt from the background: only PrepareAsync and explicit clean-up do that.
        return _remote is { IsConnected: true } remote
            ? await remote.AddAsync(adapterId, address, prefixLength, dadTimeout, cancellationToken).ConfigureAwait(false)
            : new(BrokerStatus.AccessDenied, HelperGone);
    }

    /// <summary>A user action, so it may show the elevation prompt.</summary>
    public async Task<BrokerResult> RenewDhcpAsync(string adapterId, CancellationToken cancellationToken = default)
    {
        var ready = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        if (!ready.IsSuccess)
        {
            return ready;
        }

        return await ((IAddressBroker?)_local ?? _remote!).RenewDhcpAsync(adapterId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A user action, so it may show the elevation prompt.</summary>
    public async Task<BrokerResult> SetIpv4Async(string adapterId, Ipv4Configuration configuration, CancellationToken cancellationToken = default)
    {
        var ready = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        if (!ready.IsSuccess)
        {
            return ready;
        }

        return await ((IAddressBroker?)_local ?? _remote!).SetIpv4Async(adapterId, configuration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A user action, so it may show the elevation prompt.</summary>
    public async Task<(BrokerResult Result, string? Key)> ReadWifiKeyAsync(string adapterId, string profile, CancellationToken cancellationToken = default)
    {
        var ready = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        return ready.IsSuccess
            ? await ((IAddressBroker?)_local ?? _remote!).ReadWifiKeyAsync(adapterId, profile, cancellationToken).ConfigureAwait(false)
            : (ready, null);
    }

    /// <summary>A user action, so it may show the elevation prompt.</summary>
    public async Task<BrokerResult> DeleteWifiProfileAsync(string adapterId, string profile, CancellationToken cancellationToken = default)
    {
        var ready = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        return ready.IsSuccess
            ? await ((IAddressBroker?)_local ?? _remote!).DeleteWifiProfileAsync(adapterId, profile, cancellationToken).ConfigureAwait(false)
            : ready;
    }

    /// <summary>Starting is a user action and may show the elevation prompt; the rest needs a helper that runs.</summary>
    public async Task<(BrokerResult Result, MonitorCaptureState? State)> PacketMonitorAsync(PacketMonitorAction action, MonitorCaptureRequest? request, CancellationToken cancellationToken = default)
    {
        if (action == PacketMonitorAction.Start)
        {
            var ready = await PrepareAsync(cancellationToken).ConfigureAwait(false);
            if (!ready.IsSuccess)
            {
                return (ready, null);
            }
        }

        IAddressBroker? target = (IAddressBroker?)_local ?? (_remote is { IsConnected: true } remote ? remote : null);
        return target is not null
            ? await target.PacketMonitorAsync(action, request, cancellationToken).ConfigureAwait(false)
            : (new(BrokerStatus.AccessDenied, HelperGone), null);
    }

    public async Task<BrokerResult> RemoveAsync(string adapterId, Ipv4Address address, CancellationToken cancellationToken = default)
    {
        if (_local is not null)
        {
            var ready = PrepareLocal();
            return ready.IsSuccess ? await _local.RemoveAsync(adapterId, address, cancellationToken).ConfigureAwait(false) : ready;
        }

        return _remote is { IsConnected: true } remote
            ? await remote.RemoveAsync(adapterId, address, cancellationToken).ConfigureAwait(false)
            : new(BrokerStatus.AccessDenied, HelperGone);
    }

    public async Task<BrokerResult> RemoveAllAsync(CancellationToken cancellationToken = default)
    {
        if (_local is null && (await GetOwnedAsync(cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return BrokerResult.Ok;
        }

        var ready = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        if (!ready.IsSuccess)
        {
            return ready;
        }

        return await ((IAddressBroker?)_local ?? _remote!).RemoveAllAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OwnedAddress>> GetOwnedAsync(CancellationToken cancellationToken = default) =>
        // Reading needs no rights, and so works before the helper exists (recovery after a restart).
        _local is not null && File.Exists(SecureStorage.RegistryPath)
            ? await _local.GetOwnedAsync(cancellationToken).ConfigureAwait(false)
            : OwnedRegistryReader.Read(SecureStorage.RegistryPath, _log);

    /// <summary>Ends the helper, removing addresses first if requested.</summary>
    public async Task<BrokerResult> ShutdownAsync(bool removeAddresses)
    {
        if (_local is not null)
        {
            if (_monitor is not null)
            {
                await _monitor.DisposeAsync().ConfigureAwait(false);
            }

            return removeAddresses && (await GetOwnedAsync().ConfigureAwait(false)).Count > 0
                ? await RemoveAllAsync().ConfigureAwait(false)
                : BrokerResult.Ok;
        }

        if (_remote is not { IsConnected: true } remote)
        {
            return BrokerResult.Ok;
        }

        var result = await remote.ShutdownAsync(removeAddresses).ConfigureAwait(false);
        await remote.DisposeAsync().ConfigureAwait(false);
        _remote = null;
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (_remote is not null)
        {
            // The helper sees the disconnect and applies the clean-up option it was given.
            await _remote.DisposeAsync().ConfigureAwait(false);
            _remote = null;
        }
    }

    private BrokerResult PrepareLocal()
    {
        try
        {
            SecureStorage.EnsureProtected();
            return BrokerResult.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error("The protected data folder could not be prepared", ex);
            return new(BrokerStatus.AccessDenied, L.F("The protected data folder could not be prepared: {0}", ex.Message));
        }
    }

    private async Task<BrokerResult> StartHelperAsync(CancellationToken cancellationToken)
    {
        var arguments = new HelperArguments($"{BuildInfo.ProductName}-{Guid.NewGuid():N}", Environment.ProcessId, Elevation.CurrentUserSid);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (var argument in arguments.ToCommandLine())
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            // ShellExecute waits for the user to answer the prompt.
            process = await Task.Run(() => Process.Start(start)!, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return new(BrokerStatus.ElevationDeclined, L.T("Administrator permission was not granted, so IP addresses cannot be changed."));
        }
        catch (Win32Exception ex)
        {
            _log.Error("The elevated helper could not be started", ex);
            return new(BrokerStatus.AccessDenied, L.F("The elevated helper could not be started: {0}", ex.Message));
        }

        using (process)
        {
            var pipe = new NamedPipeClientStream(".", arguments.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                var elapsed = Stopwatch.StartNew();
                while (!pipe.IsConnected)
                {
                    try
                    {
                        await pipe.ConnectAsync(500, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException) when (elapsed.Elapsed < TimeSpan.FromSeconds(30) && !process.HasExited)
                    {
                        // The helper is still starting.
                    }
                }

                if (!Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != process.Id)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    return new(BrokerStatus.AccessDenied, L.T("The helper connection failed a security check."));
                }

                _remote = new RemoteAddressBroker(pipe);
                var options = await _remote.SetOptionsAsync(_settings, cancellationToken).ConfigureAwait(false);
                return options.IsSuccess ? BrokerResult.Ok : new(BrokerStatus.AccessDenied, options.Message);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                _log.Error("No connection to the elevated helper", ex);
                return new(BrokerStatus.AccessDenied, L.F("The elevated helper did not respond. See helper.log in {0}.", SecureStorage.Directory));
            }
        }
    }
}
