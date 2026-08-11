using LlamaAgent.Application.Agent;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;

namespace LlamaAgent.Application.Runtime;

public interface ITaskCompletionService
{
    Task<TaskExecutionUpdate> CompleteAsync(
        ActiveTaskState state,
        string message,
        CancellationToken cancellationToken);
}

public sealed class TaskCompletionService(
    IAgentStateStore stateStore,
    IAppLogger logger) : ITaskCompletionService
{
    public async Task<TaskExecutionUpdate> CompleteAsync(
        ActiveTaskState state,
        string message,
        CancellationToken cancellationToken)
    {
        await stateStore.SetTaskStatusAsync(state.Task.Id, TaskRunStatus.Completed, null, cancellationToken)
            .ConfigureAwait(false);
        await stateStore.CreateCheckpointAsync(
            state.Task.Id,
            state.SessionId,
            state.Plan.Id,
            null,
            CheckpointKind.TaskCompleted,
            new { message },
            0,
            null,
            cancellationToken).ConfigureAwait(false);

        var completedState = await stateStore.LoadActiveTaskAsync(state.Task.Id, cancellationToken)
            .ConfigureAwait(false) ?? state;
        var planHistory = await stateStore.LoadPlanHistoryAsync(state.Task.Id, cancellationToken)
            .ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Information,
            "AGENT",
            TaskResultFormatter.BuildCompletionLogSummary(completedState, message, planHistory),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new TaskExecutionUpdate(
            state.Task.Id,
            TaskRunStatus.Completed,
            message,
            completedState);
    }
}
