namespace LlamaAgent.Core.Logging;

public enum AppLogLevel
{
    Trace,
    Debug,
    Information,
    Warning,
    Error,
    Critical
}

public sealed record AppLogEntry(
    DateTimeOffset Timestamp,
    AppLogLevel Level,
    string Category,
    string Message,
    string? TaskRunId = null,
    string? SessionId = null,
    string? TurnId = null,
    string? StepId = null,
    string? ToolCallId = null,
    Exception? Exception = null);

public interface IAppLogger
{
    ValueTask WriteAsync(
        AppLogLevel level,
        string category,
        string message,
        Exception? exception = null,
        CancellationToken cancellationToken = default);
}

public interface ILogEventSource
{
    event EventHandler<AppLogEntry>? EntryWritten;
}
