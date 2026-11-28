using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.Views;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.App;

public sealed class App : Application
{
    /// <summary>Set by the entry point before the framework starts. Tests build windows themselves.</summary>
    public static Func<AppServices>? ServicesFactory { get; set; }

    /// <summary>Runs after the main window is shown (used by the built-in UI check).</summary>
    public static Func<MainWindow, Task>? AfterStartup { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && ServicesFactory is { } factory)
        {
            var services = factory();
            var window = new MainWindow(services);
            desktop.MainWindow = window;

            // An unexpected error must not close the tool in the middle of field work.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                services.Log.Write(Core.Logging.LogLevel.Error, "Unhandled error in the user interface", e.Exception);
                window.ReportError(L.F("Unexpected error: {0} (details are in the log).", e.Exception.Message));
                e.Handled = true;
            };

            window.Opened += async (_, _) =>
            {
                await window.InitializeAsync();
                if (AfterStartup is { } after)
                {
                    await after(window);
                }
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
