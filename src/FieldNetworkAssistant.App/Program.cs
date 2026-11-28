using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using FieldNetworkAssistant.App.Diagnostics;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Windows.Elevation;

namespace FieldNetworkAssistant.App;

[SupportedOSPlatform("windows")]
public static class Program
{
    // The installer waits for this name before replacing or removing the program.
    private const string InstanceName = @"Local\VMVFNA.SingleInstance";

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            Console.Error.WriteLine($"{BuildInfo.ProductName} requires Windows 10 version 2004 or Windows 11.");
            return 1;
        }

        // The elevated helper and the command line tools never load the user interface.
        if (args.Contains(HelperArguments.Switch))
        {
            return HelperArguments.Parse(args) is { } helper ? HelperHost.RunAsync(helper).GetAwaiter().GetResult() : 64;
        }

        if (args.Length > 0 && CommandLine.TryRun(args, out var exitCode))
        {
            return exitCode;
        }

        var uiCheck = CommandLine.Value(args, "--ui-check");
        using var instance = new Mutex(initiallyOwned: true, InstanceName, out var first);
        if (!first)
        {
            NativeMessage($"{BuildInfo.ProductName} is already running.");
            return 0;
        }

        var dataDirectory = uiCheck is null ? AppPaths.DataDirectory : Path.Combine(Path.GetFullPath(uiCheck), "data");
        var log = new JsonFileLog(Path.Combine(dataDirectory, "logs", "app.log"));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Error("Fatal error", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.Error("Unobserved background error", e.Exception);
            e.SetObserved();
        };

        UiCheck? check = uiCheck is null ? null : new UiCheck(Path.GetFullPath(uiCheck));
        App.ServicesFactory = () => WindowsPlatform.Create(dataDirectory);
        App.AfterStartup = check is null ? null : check.RunAsync;
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
        }
        catch (Exception ex)
        {
            log.Error("The application stopped unexpectedly", ex);
            check?.Abort(ex);
            if (check is null)
            {
                NativeMessage($"{BuildInfo.ProductName} stopped unexpectedly:\n{ex.Message}\n\nSee the log in {dataDirectory}.");
            }

            return 1;
        }

        return check?.ExitCode ?? 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();

    private static void NativeMessage(string text) => MessageBoxW(IntPtr.Zero, text, BuildInfo.ProductName, 0x40);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
