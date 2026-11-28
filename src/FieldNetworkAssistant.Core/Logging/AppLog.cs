using System.Text;
using System.Text.Json;

namespace FieldNetworkAssistant.Core.Logging;

public enum LogLevel
{
    Info,
    Warning,
    Error,
}

public interface IAppLog
{
    void Write(LogLevel level, string message, Exception? exception = null, params (string Key, object? Value)[] properties);
}

public static class AppLogExtensions
{
    public static void Info(this IAppLog log, string message, params (string Key, object? Value)[] properties) =>
        log.Write(LogLevel.Info, message, null, properties);

    public static void Warn(this IAppLog log, string message, params (string Key, object? Value)[] properties) =>
        log.Write(LogLevel.Warning, message, null, properties);

    public static void Error(this IAppLog log, string message, Exception? exception = null, params (string Key, object? Value)[] properties) =>
        log.Write(LogLevel.Error, message, exception, properties);
}

public sealed class NullLog : IAppLog
{
    public static readonly NullLog Instance = new();

    public void Write(LogLevel level, string message, Exception? exception = null, params (string Key, object? Value)[] properties)
    {
    }
}

/// <summary>Structured log: one JSON object per line, with size-based rotation.</summary>
public sealed class JsonFileLog : IAppLog
{
    private const int RetainedFiles = 3;

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly long _maxBytes;

    public JsonFileLog(string path, long maxBytes = 2 * 1024 * 1024)
    {
        _path = path;
        _maxBytes = maxBytes;
    }

    public void Write(LogLevel level, string message, Exception? exception = null, params (string Key, object? Value)[] properties)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("ts", DateTimeOffset.Now);
            json.WriteString("level", level.ToString());
            json.WriteString("msg", message);
            foreach (var (key, value) in properties)
            {
                json.WriteString(key, value?.ToString());
            }

            if (exception is not null)
            {
                json.WriteString("exception", exception.ToString());
            }

            json.WriteEndObject();
        }

        var line = Encoding.UTF8.GetString(buffer.ToArray()) + Environment.NewLine;
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
                Rotate();
                File.AppendAllText(_path, line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the application down; report to the debugger output only.
                System.Diagnostics.Trace.WriteLine($"Log write failed: {ex.Message}");
            }
        }
    }

    private void Rotate()
    {
        var file = new FileInfo(_path);
        if (!file.Exists || file.Length < _maxBytes)
        {
            return;
        }

        for (var i = RetainedFiles - 1; i >= 1; i--)
        {
            var source = $"{_path}.{i}";
            if (File.Exists(source))
            {
                File.Move(source, $"{_path}.{i + 1}", overwrite: true);
            }
        }

        File.Move(_path, $"{_path}.1", overwrite: true);
    }
}
