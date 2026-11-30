using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Sites;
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

        if (Value(args, "--check-data") is { } report)
        {
            exitCode = CheckData(Path.GetFullPath(report));
            return true;
        }

        if (Value(args, "--verify-hold") is { } hold)
        {
            exitCode = SelfTest.HoldAsync(hold, Value(args, "--adapter") ?? string.Empty, args.Contains("--direct")).GetAwaiter().GetResult();
            return true;
        }

        return false;
    }

    /// <summary>
    /// <c>--check-data &lt;file&gt;</c>: reads the settings, profiles, devices and saved scans of this user and writes
    /// what was found. Works on a copy, so nothing is changed; used to confirm that data survived an upgrade.
    /// </summary>
    private static int CheckData(string reportPath)
    {
        var log = Core.Logging.NullLog.Instance;
        var original = AppPaths.DataDirectory;
        var lines = new List<string> { $"{BuildInfo.Display} data check", $"Folder: {original}" };
        var data = Directory.CreateTempSubdirectory("vmvfna-check-").FullName;
        Core.Sites.ProfileFolders.Copy(original, data);
        var settings = new SettingsService(Path.Combine(data, "settings.json"), log);
        var sites = new SiteManager(data, settings, log);
        var problems = new List<string?> { settings.LoadWarning }.Concat(sites.Warnings).Where(w => w is not null).ToList();
        lines.Add($"Subnet profiles: {settings.Current.Profiles.Count} (selected: {settings.Current.Profiles.Count(p => p.Enabled)})");
        foreach (var site in sites.Sites)
        {
            var inventory = new Core.Inventory.DeviceInventory(sites.DevicesPath(site.Id), log: log);
            if (inventory.LoadWarning is { } warning)
            {
                problems.Add(warning);
            }

            lines.Add($"Profile '{site.Name}': devices={inventory.Records.Count} favorites={inventory.Records.Count(r => r.IsFavorite)} scans={sites.Scans(site.Id).LoadAll().Count}");
        }

        lines.AddRange(problems.Select(p => "Problem: " + p));
        lines.Add(problems.Count == 0 ? "RESULT: data read" : "RESULT: problems");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        File.WriteAllLines(reportPath, lines);
        try
        {
            Directory.Delete(data, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy left in the temporary folder does not change the result.
        }

        return problems.Count == 0 ? 0 : 1;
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
