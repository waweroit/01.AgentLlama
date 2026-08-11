using System.Text.Json;
using LlamaAgent.Core.Logging;

namespace LlamaAgent.Infrastructure.Logging;

public sealed class FileAppLogger : IAppLogger, ILogEventSource, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string _textLogPath;
    private readonly string _jsonLogPath;
    private bool _disposed;

    public FileAppLogger(string logDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        Directory.CreateDirectory(logDirectory);
        var date = DateTime.Now.ToString("yyyyMMdd");
        _textLogPath = Path.Combine(logDirectory, $"llama-agent-{date}.log");
        _jsonLogPath = Path.Combine(logDirectory, $"llama-agent-{date}.jsonl");
    }

    public event EventHandler<AppLogEntry>? EntryWritten;

    public async ValueTask WriteAsync(
        AppLogLevel level,
        string category,
        string message,
        Exception? exception = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var safeMessage = Redact(message);
        var entry = new AppLogEntry(
            DateTimeOffset.Now,
            level,
            category,
            safeMessage,
            Exception: exception);

        var textLine = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}] [{entry.Level}] [{entry.Category}] {entry.Message}";
        if (exception is not null)
        {
            textLine += Environment.NewLine + Redact(exception.ToString());
        }

        var jsonLine = JsonSerializer.Serialize(new
        {
            timestamp = entry.Timestamp,
            level = entry.Level.ToString(),
            entry.Category,
            entry.Message,
            exception = exception is null ? null : Redact(exception.ToString())
        }, JsonOptions);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_textLogPath, textLine + Environment.NewLine, cancellationToken).ConfigureAwait(false);
            await File.AppendAllTextAsync(_jsonLogPath, jsonLine + Environment.NewLine, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        EntryWritten?.Invoke(this, entry);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writeGate.Dispose();
    }

    private static string Redact(string value)
    {
        var result = value;
        foreach (var marker in new[] { "api_key", "apikey", "authorization", "bearer " })
        {
            var index = result.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                var lineEnd = result.IndexOfAny(['\r', '\n'], index);
                lineEnd = lineEnd < 0 ? result.Length : lineEnd;
                result = result[..index] + marker + "=[REDACTED]" + result[lineEnd..];
            }
        }
        return result;
    }
}
