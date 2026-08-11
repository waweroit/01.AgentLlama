using LlamaAgent.Application.Agent;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Runtime;

public interface ITaskRunner
{
    Task RunAsync(string taskRunId, CancellationToken cancellationToken);
}

public sealed class TaskRunner(PlanExecutionLoop loop) : ITaskRunner
{
    public Task RunAsync(string taskRunId, CancellationToken cancellationToken)
        => loop.RunAsync(taskRunId, cancellationToken);
}

public sealed record PlanExecutionLoopCallbacks(
    Func<ActiveTaskState, CancellationToken, Task<bool>> AdvanceRollingHorizonAsync,
    Func<ActiveTaskState, string, CancellationToken, Task> CompleteTaskAsync,
    Func<ActiveTaskState, PlanStep, IReadOnlyList<McpToolDescriptor>, CancellationToken, Task<bool>> ExecuteStepAndReturnTaskEndedAsync,
    Action<TaskExecutionUpdate> Publish);

public sealed class PlanExecutionLoop(
    IAgentStateStore stateStore,
    IMcpToolService mcpToolService,
    LlamaAgentSettings settings,
    PlanExecutionLoopCallbacks callbacks)
{
    public async Task RunAsync(string taskRunId, CancellationToken cancellationToken)
    {
        var tools = await mcpToolService.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException($"Active state for task '{taskRunId}' is missing.");
            if (state.Task.Status is TaskRunStatus.Paused or TaskRunStatus.PausedNeedsReview)
            {
                callbacks.Publish(new TaskExecutionUpdate(
                    taskRunId,
                    state.Task.Status,
                    state.Task.Status == TaskRunStatus.PausedNeedsReview
                        ? "Execution stopped because the task requires review."
                        : "Execution stopped at pause boundary.",
                    state));
                return;
            }
            if (state.Task.Status is TaskRunStatus.Cancelled or TaskRunStatus.Completed or TaskRunStatus.Failed)
            {
                return;
            }

            var currentStep = state.Steps.FirstOrDefault(step =>
                step.Status is PlanStepStatus.Ready or PlanStepStatus.Running or PlanStepStatus.Pending);
            if (currentStep is null)
            {
                if (settings.Agent.PlanningMode == PlanningMode.RollingHorizon)
                {
                    var taskEnded = await callbacks.AdvanceRollingHorizonAsync(state, cancellationToken)
                        .ConfigureAwait(false);
                    if (taskEnded)
                    {
                        return;
                    }
                    continue;
                }

                await callbacks.CompleteTaskAsync(state, "All plan steps are complete.", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            if (currentStep.Status != PlanStepStatus.Running)
            {
                await stateStore.SetStepRunningAsync(taskRunId, currentStep.Id, cancellationToken).ConfigureAwait(false);
                state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Task disappeared after starting a step.");
                currentStep = state.Steps.Single(step => step.Id == currentStep.Id);
            }

            callbacks.Publish(new TaskExecutionUpdate(
                taskRunId,
                TaskRunStatus.Running,
                $"Executing step {currentStep.Sequence}: {currentStep.Title}",
                state,
                currentStep.Id));
            var stepEndedTask = await callbacks.ExecuteStepAndReturnTaskEndedAsync(
                    state,
                    currentStep,
                    tools,
                    cancellationToken)
                .ConfigureAwait(false);
            if (stepEndedTask)
            {
                return;
            }
        }
    }
}
