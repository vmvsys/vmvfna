using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Windows;
using FieldNetworkAssistant.Windows.Elevation;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App.Diagnostics;

[SupportedOSPlatform("windows")]
public static class CommandLine
{
    public static string? Value(IReadOnlyList<string> args, string name)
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

    /// <summary>Runs a command line tool when one was requested.</summary>
    public static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Contains("--cleanup"))
        {
            exitCode = CleanupAsync(args.Contains("--quiet")).GetAwaiter().GetResult();
            return true;
        }

        if (Value(args, "--verify") is { } directory)
        {
            exitCode = new SelfTest(Path.GetFullPath(directory), Value(args, "--adapter"), args.Contains("--force-helper"))
                .RunAsync().GetAwaiter().GetResult();
            return true;
        }

        if (Value(args, "--verify-hold") is { } hold)
        {
            exitCode = SelfTest.HoldAsync(hold, Value(args, "--adapter") ?? string.Empty, args.Contains("--direct")).GetAwaiter().GetResult();
            return true;
        }

        return false;
    }

    /// <summary>Removes every address the application added. Useful if the user interface cannot be started.</summary>
    private static async Task<int> CleanupAsync(bool quiet)
    {
        var log = new JsonFileLog(Path.Combine(AppPaths.DataDirectory, "logs", "app.log"));
        using var environment = new WindowsNetworkEnvironment(log);
        await using var broker = new ElevatingAddressBroker(environment, log);
        WindowsPlatform.ApplyLanguage(AppPaths.DataDirectory);
        var result = await broker.RemoveAllAsync();
        if (broker.UsesHelper)
        {
            await broker.ShutdownAsync(removeAddresses: false);
        }

        var text = result.IsSuccess ? L.F("All addresses added by {0} have been removed.", BuildInfo.ProductName) : result.Message;
        log.Info("Command line clean-up", ("result", result.Status), ("message", text));
        if (!quiet)
        {
            MessageBoxW(IntPtr.Zero, text, BuildInfo.ProductName, result.IsSuccess ? 0x40u : 0x30u);
        }

        return result.IsSuccess ? 0 : 1;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
