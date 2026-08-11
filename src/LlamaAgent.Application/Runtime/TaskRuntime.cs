using LlamaAgent.Core.Agent;
using LlamaAgent.Application.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Runtime;

public interface ITaskRuntimeFacade
{
    Task<ActiveTaskState> StartTaskAsync(
        string title,
        string goal,
        string workspacePath,
        CancellationToken cancellationToken);

    Task PauseTaskAsync(string taskRunId, CancellationToken cancellationToken);

    Task ResumeTaskAsync(string taskRunId, CancellationToken cancellationToken);

    Task CancelTaskAsync(string taskRunId, CancellationToken cancellationToken);

    Task<ActiveTaskState?> LoadTaskAsync(string taskRunId, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlanSegmentHistory>> LoadPlanHistoryAsync(
        string taskRunId,
        CancellationToken cancellationToken);

    event EventHandler<TaskExecutionUpdate>? Updated;
}

public sealed class TaskRuntime(TaskExecutionCoordinator coordinator) : ITaskRuntimeFacade
{
    public event EventHandler<TaskExecutionUpdate>? Updated
    {
        add => coordinator.Updated += value;
        remove => coordinator.Updated -= value;
    }

    public Task<ActiveTaskState> StartTaskAsync(
        string title,
        string goal,
        string workspacePath,
        CancellationToken cancellationToken)
        => coordinator.StartTaskAsync(title, goal, workspacePath, cancellationToken);

    public Task PauseTaskAsync(string taskRunId, CancellationToken cancellationToken)
        => coordinator.PauseTaskAsync(taskRunId, cancellationToken);

    public Task ResumeTaskAsync(string taskRunId, CancellationToken cancellationToken)
        => coordinator.ResumeTaskAsync(taskRunId, cancellationToken);

    public Task CancelTaskAsync(string taskRunId, CancellationToken cancellationToken)
        => coordinator.CancelTaskAsync(taskRunId, cancellationToken);

    public Task<ActiveTaskState?> LoadTaskAsync(string taskRunId, CancellationToken cancellationToken)
        => coordinator.LoadTaskAsync(taskRunId, cancellationToken);

    public Task<IReadOnlyList<PlanSegmentHistory>> LoadPlanHistoryAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => coordinator.LoadPlanHistoryAsync(taskRunId, cancellationToken);
}
