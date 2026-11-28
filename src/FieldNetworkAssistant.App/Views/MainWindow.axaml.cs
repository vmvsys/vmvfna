using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using Avalonia.Threading;

namespace FieldNetworkAssistant.App.Views;

public sealed partial class MainWindow : Window, IUserInterface
{
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(30);

    private readonly AppServices? _services;
    private bool _shuttingDown;
    private bool _shutdownComplete;

    /// <summary>For the XAML previewer only.</summary>
    public MainWindow() => AvaloniaXamlLoader.Load(this);

    /// <param name="ui">Replaces the window as the provider of dialogs; used by tests.</param>
    public MainWindow(AppServices services, IUserInterface? ui = null)
        : this()
    {
        _services = services;
        ViewModel = new MainViewModel(services, ui ?? this);
        DataContext = ViewModel;
        L.Changed += OnLanguageChanged;
        Closed += (_, _) => L.Changed -= OnLanguageChanged;
    }

    // Posted, so that the control which caused the change has finished handling it.
    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() => ViewModel?.Relocalize());

    public MainViewModel? ViewModel { get; }

    public AppServices? Services => _services;

    /// <summary>Completes when shutdown has finished, with a description of anything that failed.</summary>
    public string? ShutdownProblems { get; private set; }

    public Task InitializeAsync() => ViewModel?.InitializeAsync() ?? Task.CompletedTask;

    public void ReportError(string message) => ViewModel?.Network.Warn(message);

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
        await ShowDialogAsync(title, message, confirmText, L.T("Cancel"));

    public async Task SetClipboardAsync(string text)
    {
        if (Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    public async Task<IReadOnlyList<string>> PickCsvFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Select IEEE registry CSV files"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(L.T("IEEE registry (CSV)")) { Patterns = ["*.csv"] }],
        });
        return files.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName, string typeName, string extension)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = extension,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(typeName) { Patterns = [$"*.{extension}"] }],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickOpenFileAsync(string title, string typeName, string extension)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(typeName) { Patterns = [$"*.{extension}"] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public string? Open(string target)
    {
        try
        {
            // If the application itself runs elevated, hand the target to Explorer so the browser does not.
            var start = OperatingSystem.IsWindows() && Windows.Elevation.Elevation.IsElevated
                ? new ProcessStartInfo("explorer.exe") { ArgumentList = { target } }
                : new ProcessStartInfo(target) { UseShellExecute = true };
            Process.Start(start)?.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            _services?.Log.Error("Could not open target", ex, ("target", target));
            return L.F("Could not open {0}: {1}", target, ex.Message);
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // Windows shutting down must not be blocked; the helper still cleans up when this process ends.
        if (_shutdownComplete || _services is null || e.CloseReason == WindowCloseReason.OSShutdown)
        {
            return;
        }

        e.Cancel = true;
        if (!_shuttingDown)
        {
            _shuttingDown = true;
            _ = ShutdownThenCloseAsync();
        }
    }

    private async Task ShutdownThenCloseAsync()
    {
        ViewModel!.IsClosing = true;
        try
        {
            if (ViewModel.Scanner.CancelCommand.CanExecute(null))
            {
                ViewModel.Scanner.CancelCommand.Execute(null);
            }

            var shutdown = Task.Run(_services!.ShutdownAsync);
            ShutdownProblems = await Task.WhenAny(shutdown, Task.Delay(ShutdownLimit)) == shutdown
                ? await shutdown
                : L.T("Clean-up did not finish in time.");
        }
        catch (Exception ex)
        {
            // Closing must always be possible.
            _services!.Log.Error("Shutdown failed", ex);
            ShutdownProblems = ex.Message;
        }

        if (ShutdownProblems is { } problems)
        {
            _services!.Log.Warn("Shutdown finished with problems", ("problems", problems));
            await ShowDialogAsync(L.T("Clean-up incomplete"), problems + Environment.NewLine + Environment.NewLine
                + L.T("Added addresses disappear when Windows restarts. They can also be removed from the Network page."), L.T("Close"), null);
        }

        _shutdownComplete = true;
        Close();
    }

    private async Task<bool> ShowDialogAsync(string title, string message, string confirmText, string? cancelText) =>
        await BuildDialog(title, message, confirmText, cancelText).ShowDialog<bool>(this);

    public Window BuildDialog(string title, string message, string confirmText, string? cancelText)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = Icon,
        };
        var confirm = new Button { Content = confirmText, Classes = { "accent" }, MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center };
        confirm.Click += (_, _) => dialog.Close(true);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { confirm } };
        if (cancelText is not null)
        {
            var cancel = new Button { Content = cancelText, MinWidth = 100, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancel.Click += (_, _) => dialog.Close(false);
            buttons.Children.Add(cancel);
        }

        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Spacing = 20,
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, buttons },
        };
        return dialog;
    }
}
