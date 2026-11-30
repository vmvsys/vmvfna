using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record FileRow(LibraryEntry Entry)
{
    public string Name => Entry.Name;

    public bool IsFolder => Entry.IsFolder;

    public string Kind => Entry.IsFolder ? L.T("Folder") : L.T("File");

    public string Size => Entry.IsFolder ? string.Empty : SizeText(Entry.Size);

    public long SizeSort => Entry.Size;

    public string Modified => ReportBuilder.Time(Entry.Modified);

    public string Comment => Entry.Comment.ReplaceLineEndings(" ");

    public static string SizeText(long bytes) => bytes switch
    {
        < 1024 => L.F("{0} B", bytes),
        < 1024 * 1024 => L.F("{0:0.#} KB", bytes / 1024.0),
        < 1024L * 1024 * 1024 => L.F("{0:0.#} MB", bytes / (1024.0 * 1024)),
        _ => L.F("{0:0.##} GB", bytes / (1024.0 * 1024 * 1024)),
    };
}

/// <summary>Opening a stored file: programs and scripts run only after the user has confirmed it.</summary>
public static class StoredFiles
{
    private static readonly string[] Runnable =
        [".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".scr", ".pif", ".hta", ".cpl", ".msc", ".jar", ".reg", ".lnk"];

    public static async Task<string?> OpenAsync(IUserInterface ui, string path)
    {
        if (File.Exists(path) && Runnable.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
            && !await ui.ConfirmAsync(L.T("Run a stored file"), L.F("'{0}' is a program or script. Opening it runs it on this computer. Continue?", Path.GetFileName(path)), L.T("Run")))
        {
            return null;
        }

        return ui.Open(path);
    }
}

/// <summary>The file manager of a profile: folders, files and their comments, kept as ordinary files.</summary>
public sealed partial class ProfileFilesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly Action<string?> _report;
    private readonly Action _changed;
    private FileLibrary? _library;
    private string? _profileId;

    [ObservableProperty]
    private IReadOnlyList<FileRow> _rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private FileRow? _selected;

    [ObservableProperty]
    private string _location = string.Empty;

    [ObservableProperty]
    private bool _canGoUp;

    [ObservableProperty]
    private string _comment = string.Empty;

    /// <summary>Given to the files added next.</summary>
    [ObservableProperty]
    private string _newComment = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public ProfileFilesViewModel(AppServices services, IUserInterface ui, Action<string?> report, Action changed)
    {
        _services = services;
        _ui = ui;
        _report = report;
        _changed = changed;
    }

    public bool HasSelection => Selected is not null;

    /// <summary>The folder shown, relative to the files of the profile.</summary>
    public string Folder { get; private set; } = string.Empty;

    public void Show(string? profileId)
    {
        if (profileId != _profileId)
        {
            _profileId = profileId;
            Folder = string.Empty;
            NewComment = string.Empty;
            _library = profileId is null
                ? null
                : new FileLibrary(Path.Combine(_services.Sites.ContentDirectory(profileId), ProfileFolders.Files), _services.Log);
        }
        else if (profileId is not null)
        {
            // The folder of a profile is renamed with the profile.
            var root = Path.GetFullPath(Path.Combine(_services.Sites.ContentDirectory(profileId), ProfileFolders.Files));
            if (_library?.Root != root)
            {
                _library = new FileLibrary(root, _services.Log);
            }
        }

        Reload();
    }

    public void Reload()
    {
        var keep = Selected?.Entry.RelativePath;
        if (_library is null)
        {
            Rows = [];
            Location = string.Empty;
            CanGoUp = false;
            return;
        }

        if (Folder.Length > 0 && (_library.Resolve(Folder) is not { } path || !Directory.Exists(path)))
        {
            Folder = string.Empty;
        }

        Rows = _library.List(Folder).Select(e => new FileRow(e)).ToList();
        Location = _library.Resolve(Folder) ?? _library.Root;
        CanGoUp = Folder.Length > 0;
        Selected = Rows.FirstOrDefault(r => r.Entry.RelativePath == keep);
    }

    partial void OnSelectedChanged(FileRow? value) => Comment = value?.Entry.Comment ?? string.Empty;

    [RelayCommand]
    private void Up()
    {
        Folder = Path.GetDirectoryName(Folder) ?? string.Empty;
        Selected = null;
        Reload();
    }

    [RelayCommand]
    public async Task OpenAsync()
    {
        if (Selected is not { } row)
        {
            return;
        }

        if (row.IsFolder)
        {
            Folder = row.Entry.RelativePath;
            Selected = null;
            Reload();
        }
        else
        {
            _report(await StoredFiles.OpenAsync(_ui, row.Entry.FullPath));
        }
    }

    [RelayCommand]
    private async Task NewFolderAsync()
    {
        if (_library is null || await _ui.PromptAsync(L.T("New folder"), L.T("Name of the folder:"), L.T("Create"), string.Empty) is not { } name)
        {
            return;
        }

        var (path, error) = _library.CreateFolder(Folder, name);
        _report(error);
        Reload();
        Selected = Rows.FirstOrDefault(r => r.Entry.RelativePath == path);
    }

    [RelayCommand]
    private async Task AddFilesAsync() => await AddAsync(await _ui.PickFilesAsync(L.T("Add files to the profile")));

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        if (await _ui.PickFolderAsync(L.T("Add a folder to the profile")) is { } folder)
        {
            await AddAsync([folder]);
        }
    }

    /// <summary>Copies files and folders into the folder shown; used by the buttons and by dragging.</summary>
    public async Task AddAsync(IReadOnlyList<string> sources)
    {
        if (_library is not { } library || sources.Count == 0 || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var (folder, comment) = (Folder, NewComment);

            // Firmware images take a while.
            var (added, error) = await Task.Run(() => library.Add(folder, sources, comment));
            if (added > 0)
            {
                NewComment = string.Empty;
                ProfileLog.Add(Path.GetDirectoryName(library.Root)!, L.F("Files added: {0}.", string.Join(", ", sources.Select(s => Path.GetFileName(s.TrimEnd('/', '\\'))))));
            }

            _report(error);
        }
        finally
        {
            IsBusy = false;
            Reload();
            _changed();
        }
    }

    [RelayCommand]
    private void SaveComment()
    {
        if (_library is null || Selected is not { } row)
        {
            return;
        }

        _report(_library.SetComment(row.Entry.RelativePath, Comment));
        Reload();
        _changed();
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (_library is null || Selected is not { } row
            || await _ui.PromptAsync(L.T("Rename"), L.T("New name:"), L.T("Rename"), row.Name) is not { } name)
        {
            return;
        }

        _report(_library.Rename(row.Entry.RelativePath, name));
        Reload();
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (_library is null || Selected is not { } row
            || !await _ui.ConfirmAsync(
                L.T("Delete"),
                row.IsFolder ? L.F("Delete the folder '{0}' with everything in it? This cannot be undone.", row.Name) : L.F("Delete the file '{0}'? This cannot be undone.", row.Name),
                L.T("Delete")))
        {
            return;
        }

        var error = _library.Delete(row.Entry.RelativePath);
        if (error is null)
        {
            ProfileLog.Add(Path.GetDirectoryName(_library.Root)!, L.F("Deleted: {0}.", row.Entry.RelativePath));
        }

        _report(error);
        Selected = null;
        Reload();
        _changed();
    }

    /// <summary>The full path, ready to paste into the file dialog of a device's restore page.</summary>
    [RelayCommand]
    private async Task CopyPathAsync()
    {
        if (_library is not null)
        {
            await _ui.SetClipboardAsync(Selected?.Entry.FullPath ?? _library.Resolve(Folder) ?? _library.Root);
        }
    }

    [RelayCommand]
    private void ShowFolder()
    {
        if (_library is null || _library.Resolve(Folder) is not { } path)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _report(ex.Message);
            return;
        }

        _report(_ui.Open(path));
    }

    public void Relocalize() => Reload();
}
