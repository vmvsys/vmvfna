using System.Globalization;
using System.Text;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>A note with the files attached to it.</summary>
public sealed record ChatMessage(string Id, DateTimeOffset Time, string Text, IReadOnlyList<LibraryEntry> Attachments, bool IsEdited);

/// <summary>
/// The notes of a profile, written like messages to oneself. Each note is a text file named after its time; its
/// attachments are in a folder of the same name. Everything can be read without the program.
/// </summary>
public sealed class ProfileChat(string folder, IAppLog? log = null)
{
    public const int MaxTextLength = 20000;
    private const string TimeFormat = "yyyy-MM-dd HH-mm-ss";
    private const string AttachmentsSuffix = " files";

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public string Folder { get; } = Path.GetFullPath(folder);

    /// <summary>Oldest first, as in a conversation.</summary>
    public IReadOnlyList<ChatMessage> Messages()
    {
        if (!Directory.Exists(Folder))
        {
            return [];
        }

        try
        {
            var ids = Directory.GetFiles(Folder, "*.txt").Select(f => Path.GetFileNameWithoutExtension(f))
                .Concat(Directory.GetDirectories(Folder).Select(d => Path.GetFileName(d))
                    .Where(d => d.EndsWith(AttachmentsSuffix, StringComparison.Ordinal))
                    .Select(d => d[..^AttachmentsSuffix.Length]))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var messages = new List<ChatMessage>();
            foreach (var id in ids)
            {
                var path = TextPath(id);
                var text = File.Exists(path) ? File.ReadAllText(path).TrimEnd() : string.Empty;
                var attachments = new FileLibrary(AttachmentsPath(id), _log).List();
                if (text.Length == 0 && attachments.Count == 0)
                {
                    continue;
                }

                var created = TimeOf(id) ?? new DateTimeOffset(File.GetLastWriteTime(path));
                var edited = File.Exists(path) && File.GetLastWriteTime(path) - created.LocalDateTime > TimeSpan.FromMinutes(1);
                messages.Add(new ChatMessage(id, created, text, attachments, edited));
            }

            return messages.OrderBy(m => m.Time).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn("The notes could not be read", ("reason", ex.Message));
            return [];
        }
    }

    /// <summary>Adds a note; the files are copied next to it.</summary>
    public (string? Id, string? Error) Post(string text, IReadOnlyList<string>? files = null, DateTimeOffset? time = null)
    {
        text = text.Trim();
        files ??= [];
        if (text.Length == 0 && files.Count == 0)
        {
            return (null, L.T("Write a note or attach a file."));
        }

        if (text.Length > MaxTextLength)
        {
            return (null, L.F("The note is longer than {0} characters.", MaxTextLength));
        }

        try
        {
            Directory.CreateDirectory(Folder);
            var stamp = (time ?? DateTimeOffset.Now).LocalDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
            var id = stamp;
            for (var i = 2; File.Exists(TextPath(id)) || Directory.Exists(AttachmentsPath(id)); i++)
            {
                id = $"{stamp} ({i})";
            }

            string? error = null;
            if (files.Count > 0)
            {
                var (added, problem) = new FileLibrary(AttachmentsPath(id), _log).Add(string.Empty, files);
                error = problem;
                if (added == 0 && text.Length == 0)
                {
                    return (null, error);
                }
            }

            if (text.Length > 0)
            {
                Write(TextPath(id), text);
            }

            return (id, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Failure(ex));
        }
    }

    public string? Edit(string id, string text)
    {
        if (!IsMessage(id))
        {
            return L.T("The note no longer exists.");
        }

        text = text.Trim();
        if (text.Length > MaxTextLength)
        {
            return L.F("The note is longer than {0} characters.", MaxTextLength);
        }

        try
        {
            if (text.Length == 0)
            {
                if (!Directory.Exists(AttachmentsPath(id)))
                {
                    return L.T("A note without files cannot be empty; delete it instead.");
                }

                File.Delete(TextPath(id));
            }
            else
            {
                Write(TextPath(id), text);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }
    }

    /// <summary>Removes a note together with its attachments.</summary>
    public string? Delete(string id)
    {
        if (!IsMessage(id))
        {
            return L.T("The note no longer exists.");
        }

        try
        {
            File.Delete(TextPath(id));
            ProfileFolders.Delete(AttachmentsPath(id));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(ex);
        }
    }

    public string AttachmentsPath(string id) => Path.Combine(Folder, id + AttachmentsSuffix);

    private string TextPath(string id) => Path.Combine(Folder, id + ".txt");

    private bool IsMessage(string id) =>
        id.Length > 0 && id == Path.GetFileName(id) && (File.Exists(TextPath(id)) || Directory.Exists(AttachmentsPath(id)));

    private static DateTimeOffset? TimeOf(string id) =>
        id.Length >= TimeFormat.Length && DateTime.TryParseExact(id[..TimeFormat.Length], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)
            ? new DateTimeOffset(time)
            : null;

    private static void Write(string path, string text) =>
        File.WriteAllText(path, text.ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    private string Failure(Exception ex)
    {
        _log.Error("A note could not be saved", ex);
        return L.F("Could not save: {0}", ex.Message);
    }
}
