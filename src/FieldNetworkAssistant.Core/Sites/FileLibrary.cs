using System.Text;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>A file or folder of the library, with the comment kept beside it.</summary>
public sealed record LibraryEntry(string Name, string RelativePath, string FullPath, bool IsFolder, long Size, DateTimeOffset Modified, string Comment);

/// <summary>
/// The files a user keeps with a profile: plain folders and files, usable without the program. Windows has no comment
/// property for files of any kind, so the comment of "name.ext" is a text file "name.ext.txt" beside it.
/// </summary>
public sealed class FileLibrary(string root, IAppLog? log = null)
{
    public const string CommentSuffix = ".txt";
    public const int MaxCommentLength = 8000;
    private const int MaxNameLength = 180;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>The folder itself and everything below it, folders first. Comment files are not listed.</summary>
    public IReadOnlyList<LibraryEntry> List(string folder = "")
    {
        if (Resolve(folder) is not { } path || !Directory.Exists(path))
        {
            return [];
        }

        try
        {
            var directory = new DirectoryInfo(path);
            var all = directory.GetFileSystemInfos();
            var names = all.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return all
                .Where(i => !IsComment(i.Name, names) && (i.Attributes & FileAttributes.Hidden) == 0)
                .Select(i => new LibraryEntry(
                    i.Name,
                    Path.GetRelativePath(Root, i.FullName),
                    i.FullName,
                    i is DirectoryInfo,
                    i is FileInfo file ? file.Length : 0,
                    new DateTimeOffset(i.LastWriteTime),
                    ReadComment(i.FullName)))
                .OrderByDescending(e => e.IsFolder)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn("A folder of the library could not be read", ("path", path), ("reason", ex.Message));
            return [];
        }
    }

    public (string? RelativePath, string? Error) CreateFolder(string parent, string name)
    {
        if (Resolve(parent) is not { } directory)
        {
            return (null, L.T("The folder is outside the profile."));
        }

        var safe = ProfileFolders.SafeName(name, string.Empty, MaxNameLength);
        if (safe.Length == 0)
        {
            return (null, L.T("Enter a name for the folder."));
        }

        var path = Path.Combine(directory, safe);
        if (Path.Exists(path))
        {
            return (null, L.T("A file or folder with this name already exists."));
        }

        return Run(() => Directory.CreateDirectory(path)) is { } error ? (null, error) : (Path.GetRelativePath(Root, path), null);
    }

    /// <summary>
    /// Copies files and folders into a folder of the library; the originals stay. A name that is taken gets a number,
    /// so nothing is overwritten.
    /// </summary>
    public (int Added, string? Error) Add(string folder, IEnumerable<string> sources, string comment = "")
    {
        if (Resolve(folder) is not { } directory)
        {
            return (0, L.T("The folder is outside the profile."));
        }

        var added = 0;
        var problems = new List<string>();
        foreach (var source in sources)
        {
            var full = Path.GetFullPath(source);
            var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            // Copying a folder into itself would never end.
            if (Directory.Exists(full) && (directory + Path.DirectorySeparatorChar).StartsWith(full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(L.F("{0} cannot be copied into itself.", name));
                continue;
            }

            var error = Run(() =>
            {
                Directory.CreateDirectory(directory);
                var target = Path.Combine(directory, ProfileFolders.FreeName(directory, ProfileFolders.SafeName(name, "file", MaxNameLength)));
                if (Directory.Exists(full))
                {
                    ProfileFolders.Copy(full, target);
                }
                else
                {
                    File.Copy(full, target);
                }

                // A comment that came with the file comes along.
                if (File.Exists(full + CommentSuffix) && comment.Length == 0)
                {
                    File.Copy(full + CommentSuffix, target + CommentSuffix, overwrite: false);
                }
                else if (comment.Length > 0)
                {
                    WriteComment(target, comment);
                }

                added++;
            });
            if (error is not null)
            {
                problems.Add($"{name}: {error}");
            }
        }

        return (added, problems.Count == 0 ? null : string.Join(Environment.NewLine, problems));
    }

    public string ReadComment(string fullPath)
    {
        try
        {
            var file = new FileInfo(fullPath + CommentSuffix);
            if (!file.Exists || file.Length > MaxCommentLength * 4)
            {
                return string.Empty;
            }

            return File.ReadAllText(file.FullName).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>Sets or, with an empty text, removes the comment of a file or folder.</summary>
    public string? SetComment(string relativePath, string comment)
    {
        if (Resolve(relativePath) is not { } path || path == Root || !Path.Exists(path))
        {
            return L.T("The file no longer exists.");
        }

        return Run(() => WriteComment(path, comment));
    }

    public string? Rename(string relativePath, string newName)
    {
        if (Resolve(relativePath) is not { } path || path == Root || !Path.Exists(path))
        {
            return L.T("The file no longer exists.");
        }

        var safe = ProfileFolders.SafeName(newName, string.Empty, MaxNameLength);
        if (safe.Length == 0)
        {
            return L.T("Enter a new name.");
        }

        var target = Path.Combine(Path.GetDirectoryName(path)!, safe);
        if (string.Equals(target, path, StringComparison.Ordinal))
        {
            return null;
        }

        if (Path.Exists(target) && !string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
        {
            return L.T("A file or folder with this name already exists.");
        }

        return Run(() =>
        {
            Move(path, target);
            if (File.Exists(path + CommentSuffix))
            {
                Move(path + CommentSuffix, target + CommentSuffix);
            }
        });
    }

    public string? Delete(string relativePath)
    {
        if (Resolve(relativePath) is not { } path || path == Root)
        {
            return L.T("The file no longer exists.");
        }

        return Run(() =>
        {
            if (Directory.Exists(path))
            {
                ProfileFolders.Delete(path);
            }
            else
            {
                File.Delete(path);
            }

            File.Delete(path + CommentSuffix);
        });
    }

    /// <summary>The full path of something in the library, or null when the text points outside it.</summary>
    public string? Resolve(string relativePath)
    {
        var path = Path.GetFullPath(Path.Combine(Root, relativePath));
        return path == Root || path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : null;
    }

    private static bool IsComment(string name, HashSet<string> names) =>
        name.EndsWith(CommentSuffix, StringComparison.OrdinalIgnoreCase) && names.Contains(name[..^CommentSuffix.Length]);

    private static void WriteComment(string path, string comment)
    {
        var text = comment.Trim();
        if (text.Length > MaxCommentLength)
        {
            text = text[..MaxCommentLength];
        }

        if (text.Length == 0)
        {
            File.Delete(path + CommentSuffix);
        }
        else
        {
            // With a byte order mark, so that every Windows editor shows the letters correctly.
            File.WriteAllText(path + CommentSuffix, text.ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
    }

    private static void Move(string source, string target)
    {
        if (Directory.Exists(source))
        {
            Directory.Move(source, target);
        }
        else
        {
            File.Move(source, target);
        }
    }

    private string? Run(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _log.Warn("A file operation in the library failed", ("reason", ex.Message));
            return L.F("The file operation failed: {0}", ex.Message);
        }
    }
}
