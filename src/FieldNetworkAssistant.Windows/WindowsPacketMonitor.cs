using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Windows.Elevation;

namespace FieldNetworkAssistant.Windows;

/// <summary>"pktmon.exe" of Windows, and the folder its captures are written to.</summary>
public static class WindowsPacketMonitor
{
    /// <summary>Taken from the system directory only, never searched for.</summary>
    public static string Executable => Path.Combine(Environment.SystemDirectory, "pktmon.exe");

    public static bool IsAvailable => File.Exists(Executable);

    public static string CaptureFolder => Path.Combine(SecureStorage.Directory, "captures");

    /// <param name="userSid">The user who asked for the capture and may read the result.</param>
    public static PacketMonitorController Create(string userSid, IAppLog? log = null) =>
        new(RunAsync, CaptureFolder, folder => Prepare(folder, userSid), log, () => WindowsLivePackets.TryStart(log ?? NullLog.Instance));

    public static async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("pktmon did not start.");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false) + await error.ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return (-1, "pktmon did not finish in time.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>
    /// Captured traffic is private: only administrators and the user who asked may read it, and nobody else may put
    /// files there.
    /// </summary>
    private static void Prepare(string folder, string userSid)
    {
        SecureStorage.EnsureProtected();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new(administrators, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(userSid), FileSystemRights.ReadAndExecute, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(administrators);
        var info = new DirectoryInfo(folder);
        if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            info.Delete();
            info.Refresh();
        }

        if (info.Exists)
        {
            info.SetAccessControl(security);
        }
        else
        {
            info.Create(security);
        }
    }
}
