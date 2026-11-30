using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Windows.Elevation;

public sealed record HelperArguments(string PipeName, int ParentProcessId, string UserSid)
{
    public const string Switch = "--helper";

    public IEnumerable<string> ToCommandLine() =>
        [Switch, "--pipe", PipeName, "--parent", ParentProcessId.ToString(CultureInfo.InvariantCulture), "--user", UserSid];

    public static HelperArguments? Parse(IReadOnlyList<string> args)
    {
        string? Value(string name)
        {
            for (var i = 0; i < args.Count - 1; i++)
            {
                if (args[i] == name)
                {
                    return args[i + 1];
                }
            }

            return null;
        }

        var pipe = Value("--pipe");
        var user = Value("--user");
        return pipe is not null
               && Regex.IsMatch(pipe, $"^{BuildInfo.ProductName}-[0-9a-f]{{32}}$")
               && int.TryParse(Value("--parent"), NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
               && user is not null
               && Regex.IsMatch(user, "^S-1-[0-9-]{1,180}$")
            ? new HelperArguments(pipe, parent, user)
            : null;
    }
}

/// <summary>
/// The elevated process. It has no user interface, accepts a single connection from the process that started it and
/// offers nothing but the address broker. It ends when that process ends.
/// </summary>
public static class HelperHost
{
    public static async Task<int> RunAsync(HelperArguments arguments, IAppLog? log = null)
    {
        if (!Elevation.IsElevated)
        {
            return 2;
        }

        SecureStorage.EnsureProtected();
        log ??= new JsonFileLog(SecureStorage.HelperLogPath);

        using var parent = OpenParent(arguments.ParentProcessId, log);
        if (parent is null)
        {
            return 3;
        }

        using var environment = new WindowsNetworkEnvironment(log);
        await using var monitor = WindowsPacketMonitor.Create(arguments.UserSid, log);
        var broker = new AddressBroker(environment, new WindowsUnicastAddressApi(), new FileOwnedAddressStore(SecureStorage.RegistryPath, log), log, new AddressBrokerOptions { Dhcp = new WindowsDhcpRenewer(), Configurator = new WindowsIpConfigurator(log), WifiProfiles = new Wireless.WindowsWirelessScanner(log), PacketMonitor = monitor });
        var server = new BrokerServer(broker, log, settings =>
        {
            broker.Policy = new AdapterPolicy(settings.AllowVirtualAdapters);
            L.Use(settings.Russian);
        });

        await using var pipe = CreatePipe(arguments);
        using (var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            try
            {
                await pipe.WaitForConnectionAsync(connectTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log.Warn("No connection from the user interface; helper exiting");
                return 4;
            }
        }

        if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != arguments.ParentProcessId)
        {
            log.Error("Rejected a connection from an unexpected process", null, ("process", client));
            return 5;
        }

        log.Info("Helper connected", ("parent", arguments.ParentProcessId));
        using var parentExit = new CancellationTokenSource();
        var serving = server.RunAsync(pipe, parentExit.Token);
        var exited = parent.WaitForExitAsync(parentExit.Token);
        await Task.WhenAny(serving, exited).ConfigureAwait(false);
        await parentExit.CancelAsync().ConfigureAwait(false);
        await serving.ConfigureAwait(false);

        // Covers a user interface that crashed or was killed. A normal shutdown has already done this.
        if (server.CleanupOnExit)
        {
            var result = await broker.RemoveAllAsync().ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                log.Error("Cleanup on exit failed", null, ("reason", result.Message));
                return 6;
            }
        }

        log.Info("Helper exiting");
        return 0;
    }

    /// <summary>Only another instance of this very program may drive the helper.</summary>
    private static Process? OpenParent(int processId, IAppLog log)
    {
        try
        {
            var parent = Process.GetProcessById(processId);
            var path = parent.MainModule?.FileName;
            if (string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                return parent;
            }

            log.Error("The calling process is not this application", null, ("path", path));
            parent.Dispose();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.Error("The calling process cannot be inspected", ex);
        }

        return null;
    }

    private static NamedPipeServerStream CreatePipe(HelperArguments arguments)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(new SecurityIdentifier(arguments.UserSid), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            arguments.PipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            inBufferSize: 4096,
            outBufferSize: 4096,
            security);
    }
}

public static class Elevation
{
    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public static string CurrentUserSid
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? throw new InvalidOperationException("The current user has no SID.");
        }
    }
}
