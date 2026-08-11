using System.Diagnostics;
using System.Threading;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Runtime;

public sealed class TaskExecutionBudgetExceededException(
    TaskExecutionBudgetSnapshot snapshot)
    : InvalidOperationException(snapshot.ExceededReason ?? "Task execution budget was exceeded.")
{
    public TaskExecutionBudgetSnapshot Snapshot { get; } = snapshot;
}

public sealed class TaskExecutionBudgetScope : IDisposable
{
    private static readonly AsyncLocal<BudgetScopeState?> CurrentSlot = new();
    private readonly BudgetScopeState? _previous;
    private bool _disposed;

    private TaskExecutionBudgetScope(BudgetScopeState state)
    {
        _previous = CurrentSlot.Value;
        CurrentSlot.Value = state;
        State = state;
    }

    internal BudgetScopeState State { get; }
    public int PendingLlmCalls => State.PendingLlmCalls;
    public int PendingToolCalls => State.PendingToolCalls;

    public static TaskExecutionBudgetScope BeginPending()
        => new(new BudgetScopeState(null, DateTimeOffset.UtcNow, null));

    public static TaskExecutionBudgetScope BeginTask(string taskRunId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        return new TaskExecutionBudgetScope(new BudgetScopeState(taskRunId, DateTimeOffset.UtcNow, null));
    }

    public static TaskExecutionBudgetScope BeginStep(string stepId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        var current = CurrentSlot.Value
            ?? throw new InvalidOperationException("A task execution budget scope is required before entering a step scope.");
        return new TaskExecutionBudgetScope(new BudgetScopeState(
            current.TaskRunId,
            current.EnteredAt,
            stepId)
        {
            PendingLlmCalls = current.PendingLlmCalls,
            PendingToolCalls = current.PendingToolCalls
        });
    }

    internal static BudgetScopeState? Current => CurrentSlot.Value;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        CurrentSlot.Value = _previous;
        _disposed = true;
    }

    internal sealed class BudgetScopeState(
        string? taskRunId,
        DateTimeOffset enteredAt,
        string? stepId)
    {
        public string? TaskRunId { get; } = taskRunId;
        public DateTimeOffset EnteredAt { get; } = enteredAt;
        public string? StepId { get; } = stepId;
        public int PendingLlmCalls { get; set; }
        public int PendingToolCalls { get; set; }
    }
}

public sealed class BudgetedLlmAgentService(
    ILlmAgentService inner,
    IAgentStateStore stateStore,
    LlamaAgentSettings settings,
    IRuntimeEventSink? runtimeEventSink = null) : ILlmAgentService
{
    public Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        CancellationToken cancellationToken)
        => CompleteAsync(messages, tools, requireJsonObject, LlmCallPurpose.General, cancellationToken);

    public async Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        LlmCallPurpose purpose,
        CancellationToken cancellationToken)
    {
        var scope = TaskExecutionBudgetScope.Current;
        if (scope is not null)
        {
            if (scope.TaskRunId is null)
            {
                scope.PendingLlmCalls++;
                EnsurePendingBudget(
                    scope.PendingLlmCalls,
                    settings.Agent.MaxTaskLlmCalls,
                    settings.Agent.MaxTaskDurationMinutes,
                    TaskExecutionBudgetKind.LlmCall,
                    scope);
            }
            else
            {
                var snapshot = await stateStore.TryConsumeTaskExecutionBudgetAsync(
                        scope.TaskRunId,
                        TaskExecutionBudgetKind.LlmCall,
                        settings.Agent.MaxTaskLlmCalls,
                        settings.Agent.MaxTaskDurationMinutes,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!snapshot.Allowed)
                {
                    throw new TaskExecutionBudgetExceededException(snapshot);
                }
            }
        }

        var sink = runtimeEventSink ?? NullRuntimeEventSink.Instance;
        if (scope?.TaskRunId is not null)
        {
            await sink.RecordAsync(new TaskRuntimeEvent(
                TaskRuntimeEventType.LlmRequested,
                scope.TaskRunId,
                StepId: scope.StepId,
                Decision: purpose.ToString()), cancellationToken).ConfigureAwait(false);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await inner.CompleteAsync(
                    messages,
                    tools,
                    requireJsonObject,
                    purpose,
                    cancellationToken)
                .ConfigureAwait(false);
            stopwatch.Stop();
            if (scope?.TaskRunId is not null)
            {
                await sink.RecordAsync(new TaskRuntimeEvent(
                    TaskRuntimeEventType.LlmCompleted,
                    scope.TaskRunId,
                    StepId: scope.StepId,
                    Decision: purpose.ToString(),
                    PromptTokens: result.PromptTokens,
                    CompletionTokens: result.CompletionTokens,
                    DurationMilliseconds: stopwatch.ElapsedMilliseconds), cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            if (scope?.TaskRunId is not null)
            {
                await sink.RecordAsync(new TaskRuntimeEvent(
                    TaskRuntimeEventType.LlmCompleted,
                    scope.TaskRunId,
                    StepId: scope.StepId,
                    Decision: purpose.ToString(),
                    DurationMilliseconds: stopwatch.ElapsedMilliseconds,
                    ErrorCode: ex.GetType().Name,
                    Message: ex.Message), cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    private static void EnsurePendingBudget(
        int currentCount,
        int maximumCount,
        int maximumDurationMinutes,
        TaskExecutionBudgetKind kind,
        TaskExecutionBudgetScope.BudgetScopeState scope)
    {
        var durationExceeded = DateTimeOffset.UtcNow - scope.EnteredAt >= TimeSpan.FromMinutes(maximumDurationMinutes);
        if (currentCount <= maximumCount && !durationExceeded)
        {
            return;
        }

        throw new TaskExecutionBudgetExceededException(new TaskExecutionBudgetSnapshot(
            false,
            durationExceeded ? null : kind,
            durationExceeded
                ? "Initial task planning exceeded the task duration budget."
                : $"Initial task planning exceeded the {kind} budget of {maximumCount}.",
            scope.PendingLlmCalls,
            scope.PendingToolCalls,
            0,
            null,
            scope.EnteredAt));
    }
}

public sealed class PurposeBoundLlmAgentService(
    ILlmAgentService inner,
    LlmCallPurpose purpose) : ILlmAgentService
{
    public Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        CancellationToken cancellationToken)
        => inner.CompleteAsync(messages, tools, requireJsonObject, purpose, cancellationToken);

    public Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        LlmCallPurpose requestedPurpose,
        CancellationToken cancellationToken)
        => inner.CompleteAsync(messages, tools, requireJsonObject, requestedPurpose, cancellationToken);
}

public sealed class BudgetedMcpToolService(
    IMcpToolService inner,
    IAgentStateStore stateStore,
    LlamaAgentSettings settings,
    IRuntimeEventSink? runtimeEventSink = null) : IMcpToolService, IMcpCatalogSnapshotProvider
{
    public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
        => inner.ListToolsAsync(cancellationToken);

    public async Task<McpToolResult> CallToolAsync(
        string stableToolName,
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        var scope = TaskExecutionBudgetScope.Current;
        if (scope is not null)
        {
            if (scope.TaskRunId is null)
            {
                scope.PendingToolCalls++;
                var durationExceeded = DateTimeOffset.UtcNow - scope.EnteredAt
                    >= TimeSpan.FromMinutes(settings.Agent.MaxTaskDurationMinutes);
                if (scope.PendingToolCalls > settings.Agent.MaxTaskToolCalls || durationExceeded)
                {
                    throw new TaskExecutionBudgetExceededException(new TaskExecutionBudgetSnapshot(
                        false,
                        durationExceeded ? null : TaskExecutionBudgetKind.ToolCall,
                        durationExceeded
                            ? "Initial task setup exceeded the task duration budget."
                            : $"Initial task setup exceeded the tool-call budget of {settings.Agent.MaxTaskToolCalls}.",
                        scope.PendingLlmCalls,
                        scope.PendingToolCalls,
                        0,
                        null,
                        scope.EnteredAt));
                }
            }
            else
            {
                var snapshot = await stateStore.TryConsumeTaskExecutionBudgetAsync(
                        scope.TaskRunId,
                        TaskExecutionBudgetKind.ToolCall,
                        settings.Agent.MaxTaskToolCalls,
                        settings.Agent.MaxTaskDurationMinutes,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!snapshot.Allowed)
                {
                    throw new TaskExecutionBudgetExceededException(snapshot);
                }
            }
        }

        var sink = runtimeEventSink ?? NullRuntimeEventSink.Instance;
        if (scope?.TaskRunId is not null)
        {
            await sink.RecordAsync(new TaskRuntimeEvent(
                TaskRuntimeEventType.ToolRequested,
                scope.TaskRunId,
                StepId: scope.StepId,
                ToolName: stableToolName), cancellationToken).ConfigureAwait(false);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await inner.CallToolAsync(stableToolName, argumentsJson, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            if (scope?.TaskRunId is not null)
            {
                await sink.RecordAsync(new TaskRuntimeEvent(
                    TaskRuntimeEventType.ToolCompleted,
                    scope.TaskRunId,
                    StepId: scope.StepId,
                    ToolName: stableToolName,
                    EvidenceTrustLevel: result.IsError ? null : EvidenceTrustLevel.Observed,
                    DurationMilliseconds: stopwatch.ElapsedMilliseconds,
                    ErrorCode: result.IsError ? "MCP_TOOL_ERROR" : null,
                    Message: result.IsError ? result.ResultForContext : null), cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopwatch.Stop();
            if (scope?.TaskRunId is not null)
            {
                await sink.RecordAsync(new TaskRuntimeEvent(
                    TaskRuntimeEventType.ToolCompleted,
                    scope.TaskRunId,
                    StepId: scope.StepId,
                    ToolName: stableToolName,
                    DurationMilliseconds: stopwatch.ElapsedMilliseconds,
                    ErrorCode: ex.GetType().Name,
                    Message: ex.Message), cancellationToken).ConfigureAwait(false);
            }
            throw;
        }
    }

    public Task<IReadOnlyList<McpServerCatalogSnapshot>> GetCatalogSnapshotsAsync(
        CancellationToken cancellationToken)
        => inner is IMcpCatalogSnapshotProvider snapshotProvider
            ? snapshotProvider.GetCatalogSnapshotsAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<McpServerCatalogSnapshot>>([]);
}
