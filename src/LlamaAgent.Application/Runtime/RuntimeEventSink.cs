using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Runtime;

public interface IRuntimeEventSink
{
    Task RecordAsync(TaskRuntimeEvent runtimeEvent, CancellationToken cancellationToken);

    Task<IReadOnlyList<TaskRuntimeEvent>> LoadTaskEventsAsync(
        string taskRunId,
        CancellationToken cancellationToken);
}

public sealed class NullRuntimeEventSink : IRuntimeEventSink
{
    public static NullRuntimeEventSink Instance { get; } = new();

    public Task RecordAsync(TaskRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task<IReadOnlyList<TaskRuntimeEvent>> LoadTaskEventsAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TaskRuntimeEvent>>([]);
}

public sealed class AgentStateRuntimeEventSink(
    IAgentStateStore stateStore,
    IAppLogger logger) : IRuntimeEventSink
{
    public async Task RecordAsync(TaskRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtimeEvent);
        var materialized = runtimeEvent with { CreatedAt = runtimeEvent.CreatedAt ?? DateTimeOffset.UtcNow };
        try
        {
            await stateStore.AppendTaskRuntimeEventAsync(
                    materialized.TaskRunId,
                    materialized.Type.ToString(),
                    JsonSerializer.Serialize(materialized, AgentJson.Options),
                    materialized.CreatedAt!.Value,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "TRACE",
                $"Could not persist runtime event {materialized.Type} for task {materialized.TaskRunId}: {ex.Message}",
                ex,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<TaskRuntimeEvent>> LoadTaskEventsAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        var rows = await stateStore.LoadTaskRuntimeEventJsonAsync(taskRunId, cancellationToken).ConfigureAwait(false);
        var events = new List<TaskRuntimeEvent>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                var runtimeEvent = JsonSerializer.Deserialize<TaskRuntimeEvent>(row, AgentJson.Options);
                if (runtimeEvent is not null)
                {
                    events.Add(runtimeEvent);
                }
            }
            catch (JsonException ex)
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "TRACE",
                    $"Skipped malformed runtime event for task {taskRunId}: {ex.Message}",
                    ex,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        return events;
    }
}
