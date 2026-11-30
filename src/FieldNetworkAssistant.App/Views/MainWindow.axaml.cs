using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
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
    private bool _asking;
    private bool _shutdownComplete;
    private readonly WindowPlacementStore? _placements;

    // Size and position while the window is neither maximized nor minimized.
    private PixelPoint? _normalPosition;
    private Size _normalSize;
    private bool _wasMaximized;

    /// <summary>For the XAML previewer only.</summary>
    public MainWindow() => AvaloniaXamlLoader.Load(this);

    /// <param name="ui">Replaces the window as the provider of dialogs; used by tests.</param>
    public MainWindow(AppServices services, IUserInterface? ui = null)
        : this()
    {
        _services = services;
        _placements = new WindowPlacementStore(services.DataDirectory, services.Log);
        ViewModel = new MainViewModel(services, ui ?? this);
        DataContext = ViewModel;
        RestorePlacement();
        PositionChanged += (_, _) => RememberNormalPlacement();
        SizeChanged += (_, _) => RememberNormalPlacement();
        Opened += (_, _) => RememberNormalPlacement();
        L.Changed += OnLanguageChanged;
        Closed += (_, _) => L.Changed -= OnLanguageChanged;
    }

    // Posted, so that the control which caused the change has finished handling it.
    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        ViewModel?.Relocalize();
        Dispatcher.UIThread.Post(LayOutAgain, DispatcherPriority.Background);
    });

    /// <summary>
    /// Texts change their length with the language. Some panels (tab headers among them) keep the old places of
    /// their children, so everything on screen is laid out again.
    /// </summary>
    private void LayOutAgain()
    {
        foreach (var control in this.GetVisualDescendants().OfType<Layoutable>())
        {
            control.InvalidateMeasure();
            control.InvalidateArrange();
        }
    }

    public MainViewModel? ViewModel { get; }

    public AppServices? Services => _services;

    /// <summary>
    /// Closes without asking about the profile: for the built-in interface check, where there is nobody to answer.
    /// What was not saved is given up.
    /// </summary>
    public bool SkipProfileQuestion { get; set; }

    /// <summary>Completes when shutdown has finished, with a description of anything that failed.</summary>
    public string? ShutdownProblems { get; private set; }

    public Task InitializeAsync() => ViewModel?.InitializeAsync() ?? Task.CompletedTask;

    public void ReportError(string message) => ViewModel?.Network.Warn(message);

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
        await ShowDialogAsync(title, message, confirmText, L.T("Cancel"));

    public async Task<DialogAnswer> AskAsync(string title, string message, string yesText, string noText) =>
        await BuildQuestion(title, message, yesText, noText).ShowDialog<DialogAnswer?>(this) ?? DialogAnswer.Cancel;

    public async Task<string?> PromptAsync(string title, string message, string confirmText, string initial) =>
        await BuildPrompt(title, message, confirmText, initial).ShowDialog<string?>(this);

    public async Task<IReadOnlyList<string>> PickFilesAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true });
        return files.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    public void CloseApplication() => Close();

    public Window BuildQuestion(string title, string message, string yesText, string noText)
    {
        var dialog = EmptyDialog(title);
        Button Choice(string text, DialogAnswer answer, bool accent = false)
        {
            var button = new Button { Content = text, MinWidth = 100, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = answer == DialogAnswer.Cancel };
            if (accent)
            {
                button.Classes.Add("accent");
            }

            button.Click += (_, _) => dialog.Close(answer);
            return button;
        }

        dialog.Content = DialogBody(
            new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            Choice(yesText, DialogAnswer.Yes, accent: true), Choice(noText, DialogAnswer.No), Choice(L.T("Cancel"), DialogAnswer.Cancel));
        return dialog;
    }

    public Window BuildPrompt(string title, string message, string confirmText, string initial)
    {
        var dialog = EmptyDialog(title);
        var input = new TextBox { Text = initial, MaxLength = 200 };
        var confirm = new Button { Content = confirmText, Classes = { "accent" }, MinWidth = 100, IsDefault = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        confirm.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(input.Text))
            {
                dialog.Close(input.Text.Trim());
            }
        };
        var cancel = new Button { Content = L.T("Cancel"), MinWidth = 100, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Content = DialogBody(
            new StackPanel { Spacing = 8, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, input } },
            confirm, cancel);
        dialog.Opened += (_, _) => input.Focus();
        return dialog;
    }

    private Window EmptyDialog(string title) => new()
    {
        Title = title,
        Width = 500,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        ShowInTaskbar = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Icon = Icon,
    };

    private static StackPanel DialogBody(Control content, params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.AddRange(buttons);
        return new StackPanel { Margin = new Avalonia.Thickness(20), Spacing = 20, Children = { content, row } };
    }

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

    /// <summary>
    /// Puts the window where it was: the same size and position, and maximized if it was. A position that is no
    /// longer on any screen is ignored, so the window cannot open out of sight.
    /// </summary>
    private void RestorePlacement()
    {
        if (_placements?.Load() is not { } saved)
        {
            return;
        }

        Width = Math.Max(saved.Width, MinWidth);
        Height = Math.Max(saved.Height, MinHeight);
        _normalSize = new Size(Width, Height);
        if (saved is { X: { } x, Y: { } y } && IsOnScreen(new PixelPoint(x, y), Width))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
            _normalPosition = Position;
        }

        if (saved.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>True when enough of the title bar is on a screen to take hold of the window.</summary>
    private bool IsOnScreen(PixelPoint position, double width)
    {
        var screens = Screens.All;
        if (screens.Count == 0)
        {
            return true;
        }

        return screens.Any(screen =>
        {
            var title = new PixelRect(position, new PixelSize((int)(width * screen.Scaling), (int)(32 * screen.Scaling)));
            var visible = screen.WorkingArea.Intersect(title);
            return visible.Width >= 100 * screen.Scaling && visible.Height >= 16 * screen.Scaling;
        });
    }

    // Posted: while a window is being maximized, position and size change before the state says so.
    private void RememberNormalPlacement() => Dispatcher.UIThread.Post(
        () =>
        {
            if (WindowState != WindowState.Normal || !IsVisible || Bounds.Width <= 0)
            {
                return;
            }

            _normalSize = Bounds.Size;
            _normalPosition = Position;
        },
        DispatcherPriority.Background);

    /// <summary>Saves the placement for the next start.</summary>
    private void SavePlacement()
    {
        if (_placements is null)
        {
            return;
        }

        var normal = WindowState == WindowState.Normal && Bounds.Width > 0;
        var size = normal ? Bounds.Size : _normalSize;
        var position = normal ? Position : _normalPosition;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        _placements.Save(new WindowPlacement
        {
            X = position?.X,
            Y = position?.Y,
            Width = size.Width,
            Height = size.Height,

            // Closed while minimized, it opens as it was before that.
            Maximized = WindowState == WindowState.Maximized || (WindowState == WindowState.Minimized && _wasMaximized),
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && WindowState != WindowState.Minimized)
        {
            _wasMaximized = WindowState == WindowState.Maximized;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!_shuttingDown && _services?.DataReplaced != true)
        {
            SavePlacement();
        }

        // Windows shutting down must not be blocked; the helper still cleans up when this process ends.
        if (_shutdownComplete || _services is null || e.CloseReason == WindowCloseReason.OSShutdown)
        {
            return;
        }

        e.Cancel = true;
        if (!_shuttingDown && !_asking)
        {
            _ = AskThenCloseAsync();
        }
    }

    // The question about the profile comes first: cancelling it keeps the program open and everything running.
    private async Task AskThenCloseAsync()
    {
        _asking = true;
        try
        {
            // After restoring a backup there is nothing left to ask about.
            if (!_services!.DataReplaced)
            {
                // What running tools found belongs to the profile; they end before it is settled.
                await ViewModel!.FinishToolsAsync();
                if (!SkipProfileQuestion && !await ViewModel.ResolveChangesAsync(L.T("Close the program")))
                {
                    return;
                }

                _services.EndSessionOnShutdown = true;
            }
        }
        catch (Exception ex)
        {
            // Closing must always be possible; the working copy then stays for the next start.
            _services!.Log.Error("The profile could not be settled", ex);
        }
        finally
        {
            _asking = false;
        }

        _shuttingDown = true;
        ViewModel!.StopWatching();
        await ShutdownThenCloseAsync();
    }

    private async Task ShutdownThenCloseAsync()
    {
        ViewModel!.IsClosing = true;
        try
        {
            ViewModel.CancelOperations();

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
