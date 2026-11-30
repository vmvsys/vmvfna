using System.Text;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>
/// The folder of a profile and what is in it. Everything is plain files, so it can be used without the program.
/// </summary>
public static class ProfileFolders
{
    /// <summary>Settings and the data read by the tools.</summary>
    public const string Settings = "Settings";

    public const string Logs = "Logs";

    /// <summary>Notes of the user, one file each, with their attachments.</summary>
    public const string Chat = "Chat";

    /// <summary>Files the user keeps with the site.</summary>
    public const string Files = "Files";

    public const string ProfileFile = "profile.json";
    public const int MaxFolderName = 80;

    private static readonly string[] Reserved =
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

    // The characters Windows does not allow in names, on every system, so that a folder can be moved to Windows.
    private const string Forbidden = "<>:\"/\\|?*";

    /// <summary>A name that Windows accepts for a file or folder, as close to the given one as possible.</summary>
    public static string SafeName(string? name, string fallback = "Profile", int maxLength = MaxFolderName)
    {
        var builder = new StringBuilder();
        foreach (var c in name ?? string.Empty)
        {
            builder.Append(char.IsControl(c) || Forbidden.Contains(c) ? '_' : c);
        }

        var result = builder.ToString().Trim();
        if (result.Length > maxLength)
        {
            result = result[..maxLength];
        }

        result = result.TrimEnd(' ', '.').TrimStart(' ');
        if (result.Length == 0 || result is "." or "..")
        {
            return fallback;
        }

        var stem = result.Split('.')[0].TrimEnd();
        return Reserved.Contains(stem, StringComparer.OrdinalIgnoreCase) ? "_" + result : result;
    }

    /// <summary>A name that is free in the folder: the wanted one, or it with a number.</summary>
    public static string FreeName(string folder, string wanted)
    {
        var extension = Path.GetExtension(wanted);
        var stem = Path.GetFileNameWithoutExtension(wanted);
        var candidate = wanted;
        for (var i = 2; Path.Exists(Path.Combine(folder, candidate)); i++)
        {
            candidate = $"{stem} ({i}){extension}";
        }

        return candidate;
    }

    public static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var folder in Directory.GetDirectories(source))
        {
            // A link would make the copy follow it out of the profile.
            if (new DirectoryInfo(folder).LinkTarget is null)
            {
                Copy(folder, Path.Combine(target, Path.GetFileName(folder)));
            }
        }
    }

    /// <summary>
    /// Replaces a folder with a copy of another. The old content stays until the new one is complete, and comes back
    /// if putting the new one in place fails.
    /// </summary>
    public static void Replace(string source, string target)
    {
        var fresh = target + ".new";
        var old = target + ".old";
        Delete(fresh);
        Delete(old);
        Directory.CreateDirectory(source);
        Copy(source, fresh);
        if (Directory.Exists(target))
        {
            Directory.Move(target, old);
        }

        try
        {
            Directory.Move(fresh, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(old))
            {
                Directory.Move(old, target);
            }

            throw;
        }

        Delete(old);
    }

    public static void Delete(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Whether a folder holds at least one file.</summary>
    public static bool HasFiles(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any();
}

/// <summary>The readable history of a profile: one line per event.</summary>
public static class ProfileLog
{
    public const string FileName = "history.log";

    private static readonly Lock Gate = new();

    public static string PathIn(string contentDirectory) => Path.Combine(contentDirectory, ProfileFolders.Logs, FileName);

    /// <summary>Adds an event. A history that cannot be written must never stop the work.</summary>
    public static void Add(string contentDirectory, string text, DateTimeOffset? time = null)
    {
        var line = FormattableString.Invariant($"{(time ?? DateTimeOffset.Now):yyyy-MM-dd HH:mm:ss}  {text.ReplaceLineEndings(" ")}{Environment.NewLine}");
        try
        {
            lock (Gate)
            {
                var path = PathIn(contentDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing to do: the history is a convenience.
        }
    }

    /// <summary>The latest events, newest first.</summary>
    public static IReadOnlyList<string> Read(string contentDirectory, int count = 500)
    {
        try
        {
            var path = PathIn(contentDirectory);
            return File.Exists(path) ? [.. File.ReadLines(path).TakeLast(count).Reverse()] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
