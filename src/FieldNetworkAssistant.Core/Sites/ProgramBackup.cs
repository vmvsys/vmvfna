using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>What a backup file says about itself.</summary>
public sealed record BackupManifest
{
    public const string FormatName = "vmvfna-backup";

    public string Format { get; init; } = string.Empty;

    public int Version { get; init; } = 1;

    public string Program { get; init; } = string.Empty;

    public DateTimeOffset Created { get; init; }

    public int Profiles { get; init; }
}

/// <summary>
/// One zip file with everything the user has: program settings, every profile with its notes, files and history, and
/// the user's own definitions. Passwords are kept by Windows for the account and are not part of it.
/// </summary>
public static class ProgramBackup
{
    public const string ManifestName = "vmvfna-backup.json";

    private static readonly string[] Files =
        ["settings.json", "window.json", "fingerprint-rules.json", "snmp-mibs.json", "rtsp-paths.json", "oui.tsv.gz"];

    private const string Profiles = "Profiles";

    // Room for firmware images, but not for a file built to fill the disk.
    private const long MaxRestoredBytes = 100L * 1024 * 1024 * 1024;

    public static string? Create(string dataDirectory, string zipPath, string program, IAppLog? log = null, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var data = Path.GetFullPath(dataDirectory);
        var target = Path.GetFullPath(zipPath);
        if (target.StartsWith(Path.Combine(data, Profiles) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return L.T("Save the backup outside the profile folders.");
        }

        var temp = target + ".tmp";
        try
        {
            var entries = Files.Select(f => Path.Combine(data, f)).Where(File.Exists).ToList();
            var profiles = Path.Combine(data, Profiles);
            var folders = new List<string>();
            if (Directory.Exists(profiles))
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                entries.AddRange(Directory.EnumerateFiles(profiles, "*", options));

                // Empty folders the user made are part of the hierarchy.
                folders.AddRange(Directory.EnumerateDirectories(profiles, "*", options).Where(d => !Directory.EnumerateFileSystemEntries(d).Any()));
            }

            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var manifest = new BackupManifest
                {
                    Format = BackupManifest.FormatName,
                    Program = program,
                    Created = DateTimeOffset.Now,
                    Profiles = Directory.Exists(profiles) ? Directory.GetDirectories(profiles).Length : 0,
                };
                using (var stream = archive.CreateEntry(ManifestName).Open())
                {
                    JsonSerializer.Serialize(stream, manifest, JsonDefaults.Options);
                }

                foreach (var folder in folders)
                {
                    archive.CreateEntry(Name(data, folder) + "/");
                }

                for (var i = 0; i < entries.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(entries[i], Name(data, entries[i]), CompressionLevel.Optimal);
                    progress?.Report((i + 1) * 100 / entries.Count);
                }
            }

            File.Move(temp, target, overwrite: true);
            return null;
        }
        catch (OperationCanceledException)
        {
            return L.T("Cancelled.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            (log ?? NullLog.Instance).Error("The backup could not be written", ex);
            return L.F("The backup could not be written: {0}", ex.Message);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover partial file does no harm.
            }
        }
    }

    public static (BackupManifest? Manifest, string? Error) Inspect(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            if (archive.GetEntry(ManifestName) is not { Length: < 1_000_000 } entry)
            {
                return (null, L.T("The file is not a backup of this program."));
            }

            using var stream = entry.Open();
            var manifest = JsonSerializer.Deserialize<BackupManifest>(stream, JsonDefaults.Options);
            return manifest is not { Format: BackupManifest.FormatName }
                ? (null, L.T("The file is not a backup of this program."))
                : manifest.Version > 1
                    ? (null, L.T("The file was written by a newer version of the program."))
                    : (manifest, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException or ArgumentException)
        {
            return (null, L.F("The backup could not be read: {0}", ex.Message));
        }
    }

    /// <summary>
    /// Puts the content of a backup in place of the current profiles and settings. What was there is moved to a folder
    /// "Before restore ..." and stays on disk. The program has to be restarted afterwards.
    /// </summary>
    /// <returns>Where the previous data is, or why nothing was changed.</returns>
    public static (string? Previous, string? Error) Restore(string dataDirectory, string zipPath, IAppLog? log = null, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var (_, problem) = Inspect(zipPath);
        if (problem is not null)
        {
            return (null, problem);
        }

        var data = Path.GetFullPath(dataDirectory);
        var staging = Path.Combine(data, "Restore.tmp");
        try
        {
            ProfileFolders.Delete(staging);
            Directory.CreateDirectory(staging);
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                if (archive.Entries.Sum(e => e.Length) > MaxRestoredBytes)
                {
                    return (null, L.T("The backup is too large."));
                }

                var done = 0;
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.FullName != ManifestName)
                    {
                        var parts = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

                        // Only what a backup contains, and nothing that points elsewhere.
                        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Contains(':'))
                            || !(parts[0] == Profiles || (parts.Length == 1 && Files.Contains(parts[0]))))
                        {
                            return (null, L.T("The backup contains entries that do not belong to it; nothing was changed."));
                        }

                        var path = Path.GetFullPath(Path.Combine([staging, .. parts]));
                        if (!path.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                        {
                            return (null, L.T("The backup contains entries that do not belong to it; nothing was changed."));
                        }

                        if (entry.FullName.EndsWith('/'))
                        {
                            Directory.CreateDirectory(path);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            entry.ExtractToFile(path, overwrite: false);
                        }
                    }

                    progress?.Report(++done * 100 / Math.Max(1, archive.Entries.Count));
                }
            }

            var previous = Path.Combine(data, ProfileFolders.FreeName(data, "Before restore " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)));
            Directory.CreateDirectory(previous);

            // The working copy belongs to the data being replaced.
            foreach (var folder in new[] { Profiles, "Session", "Guest" })
            {
                var current = Path.Combine(data, folder);
                if (Directory.Exists(current))
                {
                    Directory.Move(current, Path.Combine(previous, folder));
                }
            }

            foreach (var name in Files)
            {
                var current = Path.Combine(data, name);
                var restored = Path.Combine(staging, name);
                if (File.Exists(current) && File.Exists(restored))
                {
                    File.Move(current, Path.Combine(previous, name));
                }

                if (File.Exists(restored))
                {
                    File.Move(restored, current);
                }
            }

            var profiles = Path.Combine(staging, Profiles);
            Directory.CreateDirectory(profiles);

            // Sites of earlier versions on this computer must not be copied in a second time.
            File.WriteAllText(Path.Combine(profiles, ".migrated"), string.Empty);
            Directory.Move(profiles, Path.Combine(data, Profiles));
            return (previous, null);
        }
        catch (OperationCanceledException)
        {
            return (null, L.T("Cancelled."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            (log ?? NullLog.Instance).Error("The backup could not be restored", ex);
            return (null, L.F("The backup could not be restored: {0}", ex.Message));
        }
        finally
        {
            try
            {
                ProfileFolders.Delete(staging);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Removed at the next restore.
            }
        }
    }

    private static string Name(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
