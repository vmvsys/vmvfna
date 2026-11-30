using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed record NoteFile(LibraryEntry Entry)
{
    public string Name => Entry.Name;

    public string Size => FileRow.SizeText(Entry.Size);
}

public sealed record NoteRow(ChatMessage Message)
{
    public string When => Message.IsEdited ? L.F("{0}, edited", ReportBuilder.Time(Message.Time)) : ReportBuilder.Time(Message.Time);

    public string Text => Message.Text;

    public bool HasText => Message.Text.Length > 0;

    public IReadOnlyList<NoteFile> Files { get; } = Message.Attachments.Select(a => new NoteFile(a)).ToList();
}

/// <summary>Notes about a site, written like messages to oneself, with files attached.</summary>
public sealed partial class ProfileNotesViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly IUserInterface _ui;
    private readonly Action<string?> _report;
    private readonly Action _changed;
    private ProfileChat? _chat;
    private string? _profileId;
    private string? _editing;

    [ObservableProperty]
    private IReadOnlyList<NoteRow> _notes = [];

    [ObservableProperty]
    private string _draft = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachments))]
    [NotifyPropertyChangedFor(nameof(AttachmentsText))]
    private IReadOnlyList<string> _attachments = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SendText))]
    private bool _isEditing;

    [ObservableProperty]
    private bool _isBusy;

    public ProfileNotesViewModel(AppServices services, IUserInterface ui, Action<string?> report, Action changed)
    {
        _services = services;
        _ui = ui;
        _report = report;
        _changed = changed;
    }

    public bool HasAttachments => Attachments.Count > 0;

    public string AttachmentsText => L.F("Attached: {0}", string.Join(", ", Attachments.Select(a => Path.GetFileName(a.TrimEnd('/', '\\')))));

    public string SendText => IsEditing ? L.T("Save the note") : L.T("Add the note");

    public void Show(string? profileId)
    {
        var other = profileId != _profileId;
        _profileId = profileId;
        _chat = profileId is null
            ? null
            : new ProfileChat(Path.Combine(_services.Sites.ContentDirectory(profileId), ProfileFolders.Chat), _services.Log);
        if (other)
        {
            // A draft belongs to the profile it was typed in.
            ForgetDraft();
        }

        Reload();
    }

    private void Reload() => Notes = _chat?.Messages().Select(m => new NoteRow(m)).ToList() ?? [];

    private void ForgetDraft()
    {
        Draft = string.Empty;
        Attachments = [];
        _editing = null;
        IsEditing = false;
    }

    [RelayCommand]
    private async Task AttachAsync() => Attach(await _ui.PickFilesAsync(L.T("Attach files to the note")));

    /// <summary>Files chosen or dragged onto the note being written.</summary>
    public void Attach(IReadOnlyList<string> files)
    {
        if (!IsEditing)
        {
            Attachments = [.. Attachments.Concat(files).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
    }

    [RelayCommand]
    private void ClearAttachments() => Attachments = [];

    [RelayCommand]
    private async Task SendAsync()
    {
        if (_chat is not { } chat || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (_editing is { } id)
            {
                var problem = chat.Edit(id, Draft);
                _report(problem);
                if (problem is null)
                {
                    ForgetDraft();
                }
            }
            else
            {
                var (text, files) = (Draft, Attachments);
                var (posted, error) = await Task.Run(() => chat.Post(text, files));
                _report(error);
                if (posted is not null)
                {
                    ProfileLog.Add(Path.GetDirectoryName(chat.Folder)!, files.Count > 0 ? L.F("Note added with {0} file(s).", files.Count) : L.T("Note added."));
                    ForgetDraft();
                }
            }
        }
        finally
        {
            IsBusy = false;
            Reload();
            _changed();
        }
    }

    [RelayCommand]
    private void Edit(NoteRow? note)
    {
        if (note is null)
        {
            return;
        }

        _editing = note.Message.Id;
        IsEditing = true;
        Attachments = [];
        Draft = note.Message.Text;
    }

    [RelayCommand]
    private void CancelEdit() => ForgetDraft();

    [RelayCommand]
    private async Task DeleteAsync(NoteRow? note)
    {
        if (_chat is null || note is null
            || !await _ui.ConfirmAsync(L.T("Delete note"), L.F("Delete the note of {0} with its files? This cannot be undone.", note.When), L.T("Delete")))
        {
            return;
        }

        _report(_chat.Delete(note.Message.Id));
        ForgetDraft();
        Reload();
        _changed();
    }

    [RelayCommand]
    private async Task OpenFileAsync(NoteFile? file)
    {
        if (file is not null)
        {
            _report(await StoredFiles.OpenAsync(_ui, file.Entry.FullPath));
        }
    }

    [RelayCommand]
    private async Task CopyFilePathAsync(NoteFile? file)
    {
        if (file is not null)
        {
            await _ui.SetClipboardAsync(file.Entry.FullPath);
        }
    }

    [RelayCommand]
    private Task CopyTextAsync(NoteRow? note) => note is null ? Task.CompletedTask : _ui.SetClipboardAsync(note.Text);

    public void Relocalize()
    {
        OnPropertyChanged(nameof(SendText));
        OnPropertyChanged(nameof(AttachmentsText));
        Reload();
    }
}
