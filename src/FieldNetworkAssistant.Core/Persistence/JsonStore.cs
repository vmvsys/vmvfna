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

    public string FilePath { get; }

    private string BackupPath => FilePath + ".bak";

    /// <summary>Description of the last load problem, so the UI can tell the user that data was not read.</summary>
    public string? LoadWarning { get; private set; }

    public T Load()
    {
        lock (_gate)
        {
            LoadWarning = null;
            if (!File.Exists(FilePath) && !File.Exists(BackupPath))
            {
                return _createDefault();
            }

            if (TryRead(FilePath, out var value))
            {
                return value;
            }

            // Keep the damaged file for manual recovery instead of overwriting it on the next save.
            var quarantine = $"{FilePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            if (File.Exists(FilePath))
            {
                File.Move(FilePath, quarantine, overwrite: true);
            }

            if (TryRead(BackupPath, out var backup))
            {
                LoadWarning = L.F("{0} was damaged; the backup copy was restored.", Path.GetFileName(FilePath));
                _log.Warn(LoadWarning, ("path", FilePath));
                return backup;
            }

            LoadWarning = L.F("{0} was damaged and has been reset. The damaged file was kept as {1}.", Path.GetFileName(FilePath), Path.GetFileName(quarantine));
            _log.Warn(LoadWarning, ("path", FilePath));
            return _createDefault();
        }
    }

    public void Save(T value)
    {
        lock (_gate)
        {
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

    private bool TryRead(string path, out T value)
    {
        value = null!;
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var result = JsonSerializer.Deserialize<T>(stream, JsonDefaults.Options);
            if (result is null)
            {
                return false;
            }

            value = result;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.Error("Could not read data file", ex, ("path", path));
            return false;
        }
    }
}
