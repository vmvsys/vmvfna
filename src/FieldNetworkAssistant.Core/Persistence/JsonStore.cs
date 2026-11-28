using System.Text.Json;
using System.Text.Json.Serialization;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.Core.Persistence;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };
}

/// <summary>A single JSON document on disk, written atomically with a one-generation backup.</summary>
public sealed class JsonStore<T>
    where T : class
{
    private readonly Lock _gate = new();
    private readonly Func<T> _createDefault;
    private readonly IAppLog _log;

    public JsonStore(string path, Func<T> createDefault, IAppLog? log = null)
    {
        FilePath = path;
        _createDefault = createDefault;
        _log = log ?? NullLog.Instance;
    }

    private const int ReadAttempts = 5;

    private enum ReadResult
    {
        Ok,
        Missing,

        /// <summary>The content is not a valid document.</summary>
        Damaged,

        /// <summary>The file could not be opened (locked or access denied); its content is unknown.</summary>
        Unreadable,
    }

    // Set when existing data could not be read: saving would replace it with something that does not contain it.
    private bool _protectExisting;

    public string FilePath { get; }

    private string BackupPath => FilePath + ".bak";

    /// <summary>Description of the last load problem, so the UI can tell the user that data was not read.</summary>
    public string? LoadWarning { get; private set; }

    public T Load()
    {
        lock (_gate)
        {
            LoadWarning = null;
            _protectExisting = false;
            if (!File.Exists(FilePath) && !File.Exists(BackupPath))
            {
                return _createDefault();
            }

            var main = TryRead(FilePath, out var value);
            if (main == ReadResult.Ok)
            {
                return value;
            }

            if (main == ReadResult.Unreadable)
            {
                // Not damaged as far as anyone knows (antivirus, another program): leave it exactly where it is.
                return Protect(TryRead(BackupPath, out var fallback) == ReadResult.Ok ? fallback : _createDefault());
            }

            // Keep the damaged file for manual recovery instead of overwriting it on the next save.
            var quarantine = $"{FilePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            if (main == ReadResult.Damaged)
            {
                try
                {
                    File.Move(FilePath, quarantine, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Error("The damaged data file could not be set aside", ex, ("path", FilePath));
                    return Protect(TryRead(BackupPath, out var fallback) == ReadResult.Ok ? fallback : _createDefault());
                }
            }

            var spare = TryRead(BackupPath, out var backup);
            if (spare == ReadResult.Ok)
            {
                LoadWarning = L.F("{0} was damaged; the backup copy was restored.", Path.GetFileName(FilePath));
                _log.Warn("Data file restored from its backup", ("path", FilePath));
                return backup;
            }

            if (spare == ReadResult.Unreadable)
            {
                return Protect(_createDefault());
            }

            LoadWarning = L.F("{0} was damaged and has been reset. The damaged file was kept as {1}.", Path.GetFileName(FilePath), Path.GetFileName(quarantine));
            _log.Warn("Data file was damaged and has been reset", ("path", FilePath));
            return _createDefault();
        }
    }

    public void Save(T value)
    {
        lock (_gate)
        {
            if (_protectExisting)
            {
                throw new IOException(L.F("{0} could not be read when the program started, so it is not overwritten. Close the program that is using it and restart.", Path.GetFileName(FilePath)));
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(FilePath))!;
            Directory.CreateDirectory(directory);
            var temp = FilePath + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, JsonDefaults.Options);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(FilePath))
            {
                File.Copy(FilePath, BackupPath, overwrite: true);
            }

            File.Move(temp, FilePath, overwrite: true);
        }
    }

    private T Protect(T value)
    {
        _protectExisting = true;
        LoadWarning = L.F("{0} could not be read. It was left unchanged and will not be overwritten until the program is restarted.", Path.GetFileName(FilePath));
        _log.Warn("Data file could not be read; saving is disabled", ("path", FilePath));
        return value;
    }

    private ReadResult TryRead(string path, out T value)
    {
        value = null!;
        for (var attempt = 1; ; attempt++)
        {
            if (!File.Exists(path))
            {
                return ReadResult.Missing;
            }

            try
            {
                using var stream = File.OpenRead(path);
                var result = JsonSerializer.Deserialize<T>(stream, JsonDefaults.Options);
                if (result is null)
                {
                    return ReadResult.Damaged;
                }

                value = result;
                return ReadResult.Ok;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                _log.Error("Could not read data file", ex, ("path", path));
                return ReadResult.Damaged;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= ReadAttempts)
                {
                    _log.Error("Could not open data file", ex, ("path", path));
                    return ReadResult.Unreadable;
                }

                Thread.Sleep(50 * attempt);
            }
        }
    }
}
