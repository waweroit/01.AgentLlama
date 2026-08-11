using System.Collections.Concurrent;
using System.Text.Json;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Processes;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Application.Steps;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Agent;

public sealed record TaskExecutionUpdate(
    string TaskRunId,
    TaskRunStatus TaskStatus,
    string Message,
    ActiveTaskState? State = null,
    string? StepId = null,
    string? ToolCallId = null,
    int? CurrentInputTokens = null,
    int? MaximumInputTokens = null);

public sealed class TaskExecutionCoordinator(
    IAgentStateStore stateStore,
    ILlmAgentService llmAgentService,
    IMcpToolService mcpToolService,
    ITokenCounter tokenCounter,
    IToolPermissionService permissionService,
    PromptCatalog prompts,
    LlamaAgentSettings settings,
    IAppLogger logger,
    ISemanticMemoryStore? semanticMemoryStore = null,
    ITaskRequirementExtractor? requirementExtractor = null,
    IRequirementConstraintValidator? requirementConstraintValidator = null,
    IEvidencePolicy? evidencePolicy = null,
    IDependencyResearchPolicy? dependencyResearchPolicy = null,
    IRuntimeEventSink? runtimeEventSink = null,
    ILlmExecutionSettingsScope? llmExecutionSettingsScope = null,
    IGoalNormalizationService? goalNormalizationService = null)
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new();
    private readonly SemaphoreSlim _agentGate = new(1, 1);
    private readonly IRuntimeEventSink _runtimeEventSink = runtimeEventSink ?? NullRuntimeEventSink.Instance;
    private readonly ITaskRequirementExtractor _requirementExtractor = requirementExtractor ?? new TaskRequirementExtractor();
    private readonly IRequirementService _requirementService = new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor());
    private readonly IPlanningService _planningService = new PlanningService();
    private readonly ITaskWorkflowRouter _workflowRouter = new TaskWorkflowRouter();
    private readonly IGoalNormalizationService _goalNormalizationService = goalNormalizationService
        ?? new GoalNormalizationService(
            new BudgetedLlmAgentService(
                llmAgentService,
                stateStore,
                settings,
                runtimeEventSink ?? NullRuntimeEventSink.Instance),
            prompts,
            logger);
    private readonly IPlanResponseRepairer _planResponseRepairer = new PlanResponseRepairer(
        new PurposeBoundLlmAgentService(
            new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
            LlmCallPurpose.StructuredRepair),
        prompts,
        new PlanningService());
    private readonly IPlannerCapabilitySummarizer _plannerCapabilitySummarizer = new PlannerCapabilitySummarizer(mcpToolService, logger);
    private readonly IProgressSnapshotService _progressSnapshotService = new ProgressSnapshotService(
        stateStore,
        new ArtifactRegistry(stateStore),
        new EvidenceLedgerBuilder(evidencePolicy ?? new EvidencePolicy()));
    private readonly IRollingPlanSegmentGenerator _rollingPlanSegmentGenerator = new RollingPlanSegmentGenerator(
        new PurposeBoundLlmAgentService(
            new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
            LlmCallPurpose.Planner),
        tokenCounter,
        prompts,
        settings,
        logger,
        new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor()),
        new PlannerCapabilitySummarizer(mcpToolService, logger),
        new ProgressSnapshotService(
            stateStore,
            new ArtifactRegistry(stateStore),
            new EvidenceLedgerBuilder(evidencePolicy ?? new EvidencePolicy())),
        new ContextWindowManager(settings),
        new PlanResponseRepairer(
            new PurposeBoundLlmAgentService(
                new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
                LlmCallPurpose.StructuredRepair),
            prompts,
            new PlanningService()));
    private readonly IFinalGoalAuditRunner _finalGoalAuditRunner = new FinalGoalAuditRunner(
        new PurposeBoundLlmAgentService(
            new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
            LlmCallPurpose.FinalAudit),
        tokenCounter,
        prompts,
        settings,
        logger,
        new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor()),
        new ProgressSnapshotService(
            stateStore,
            new ArtifactRegistry(stateStore),
            new EvidenceLedgerBuilder(evidencePolicy ?? new EvidencePolicy())),
        new ContextWindowManager(settings),
        new FinalGoalAuditor(
            new PurposeBoundLlmAgentService(
                new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
                LlmCallPurpose.StructuredRepair),
            prompts));
    private readonly IRecoveryManager _recoveryManager = new RecoveryManager();
    private readonly ITaskCompletionService _taskCompletionService = new TaskCompletionService(stateStore, logger);
    private readonly IContextWindowManager _contextWindowManager = new ContextWindowManager(settings);

    public event EventHandler<TaskExecutionUpdate>? Updated;

    public async Task<ActiveTaskState> StartTaskAsync(
        string title,
        string goal,
        string workspacePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);

        var fullWorkspace = Path.GetFullPath(workspacePath);
        if (!Directory.Exists(fullWorkspace))
        {
            throw new DirectoryNotFoundException($"Workspace does not exist: {fullWorkspace}");
        }

        await logger.WriteAsync(
            AppLogLevel.Information,
            "PLAN",
            $"Waiting for the single-agent slot to plan '{title}'.",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await _agentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        ActiveTaskState state;
        try
        {
            using var initialBudgetScope = TaskExecutionBudgetScope.BeginPending();
            await logger.WriteAsync(
                AppLogLevel.Information,
                "PLAN",
                $"Generating plan for '{title}'.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var normalizedInputGoal = await _goalNormalizationService
                .NormalizeAsync(goal, cancellationToken)
                .ConfigureAwait(false);
            await logger.WriteAsync(
                AppLogLevel.Information,
                "PLAN",
                $"Normalized task goal for '{title}' into canonical English before routing and requirement extraction.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var preliminaryRequirementContract = _requirementExtractor.Extract(normalizedInputGoal);
            var workflowRoute = _workflowRouter.Route(normalizedInputGoal);
            var plan = await CreateInitialPlanForRouteAsync(
                    title.Trim(),
                    normalizedInputGoal,
                    fullWorkspace,
                    preliminaryRequirementContract,
                    workflowRoute,
                    cancellationToken)
                .ConfigureAwait(false);
            var operatingGoal = SelectOperatingGoal(normalizedInputGoal, plan.Goal);
            var requirementContract = _requirementExtractor.Extract(operatingGoal);
            plan = plan with { Goal = operatingGoal };
            var settingsJson = JsonSerializer.Serialize(settings, AgentJson.Options);
            state = await stateStore.CreateTaskWithPlanAsync(
                title.Trim(),
                goal.Trim(),
                fullWorkspace,
                plan,
                settingsJson,
                cancellationToken,
                normalizedGoal: operatingGoal).ConfigureAwait(false);
            await stateStore.InitializeTaskExecutionBudgetAsync(
                state.Task.Id,
                initialBudgetScope.PendingLlmCalls,
                initialBudgetScope.PendingToolCalls,
                cancellationToken).ConfigureAwait(false);
            await stateStore.SaveTaskRequirementContractAsync(
                state.Task.Id,
                requirementContract,
                cancellationToken).ConfigureAwait(false);
            await _runtimeEventSink.RecordAsync(new TaskRuntimeEvent(
                TaskRuntimeEventType.TaskStarted,
                state.Task.Id,
                Phase: TaskRuntimePhase.Planning,
                Message: title.Trim(),
                WorkflowKind: workflowRoute.Kind.ToString()), cancellationToken).ConfigureAwait(false);
            await _runtimeEventSink.RecordAsync(new TaskRuntimeEvent(
                TaskRuntimeEventType.PlanGenerated,
                state.Task.Id,
                Phase: TaskRuntimePhase.Planning,
                Message: plan.PlanningSummary,
                ProgressFingerprint: state.Plan.Fingerprint,
                WorkflowKind: workflowRoute.Kind.ToString()), cancellationToken).ConfigureAwait(false);
            try
            {
                await CaptureMcpSnapshotsAsync(state.SessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "MCP",
                    $"Initial MCP catalog snapshot failed for task {state.Task.Id}: {ex.Message}. Task execution will continue and retry catalog access inside the autonomous runtime.",
                    ex,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _agentGate.Release();
        }
        Publish(state.Task.Id, state.Task.Status, "Plan created. Starting task.", state);
        _ = RunTaskOwnedAsync(state.Task.Id);
        return state;
    }

    public async Task ResumeTaskAsync(string taskRunId, CancellationToken cancellationToken)
    {
        var state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Task '{taskRunId}' was not found.");
        if (state.Task.Status is TaskRunStatus.Completed or TaskRunStatus.Cancelled)
        {
            throw new InvalidOperationException($"Task in state {state.Task.Status} cannot be resumed.");
        }
        await stateStore.SetTaskStatusAsync(taskRunId, TaskRunStatus.Running, null, cancellationToken).ConfigureAwait(false);
        Publish(taskRunId, TaskRunStatus.Running, "Task resumed.", state);
        _ = RunTaskOwnedAsync(taskRunId);
    }

    public Task<TaskReviewRequest?> LoadOpenReviewRequestAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => stateStore.LoadOpenTaskReviewRequestAsync(taskRunId, cancellationToken);

    public async Task SubmitReviewAndResumeAsync(
        string taskRunId,
        TaskReviewAction selectedAction,
        string userMessage,
        CancellationToken cancellationToken)
    {
        var state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Task '{taskRunId}' was not found.");
        if (state.Task.Status != TaskRunStatus.PausedNeedsReview)
        {
            throw new InvalidOperationException($"Task in state {state.Task.Status} does not have an active review gate.");
        }

        var review = await stateStore.LoadOpenTaskReviewRequestAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The task has no open review request.");
        if (!review.AvailableActions.Contains(selectedAction))
        {
            throw new InvalidOperationException($"Review action '{selectedAction}' is not available.");
        }
        if (review.RequiredInput
            && selectedAction is TaskReviewAction.ApplyGuidanceAndResume or TaskReviewAction.RevisePlanWithGuidance
            && string.IsNullOrWhiteSpace(userMessage))
        {
            throw new InvalidOperationException("Enter guidance before resuming this task.");
        }

        if (selectedAction == TaskReviewAction.CancelTask)
        {
            await stateStore.ResolveTaskReviewRequestAsync(
                review.Id,
                taskRunId,
                selectedAction,
                userMessage,
                cancellationToken).ConfigureAwait(false);
            await CancelTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false);
            return;
        }

        await stateStore.ResetTaskExecutionLimitsAsync(
                taskRunId,
                review.StepId ?? AutomaticRecoveryService.FindRecoveryStep(state)?.Id,
                cancellationToken)
            .ConfigureAwait(false);
        var originalGuidance = string.IsNullOrWhiteSpace(userMessage)
            ? "Resume unchanged. Reuse persisted evidence and do not repeat completed no-progress operations."
            : userMessage.Trim();
        var guidance = string.IsNullOrWhiteSpace(userMessage)
            ? originalGuidance
            : await _goalNormalizationService
                .NormalizeAsync(originalGuidance, cancellationToken)
                .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userMessage))
        {
            await logger.WriteAsync(
                AppLogLevel.Information,
                "REVIEW",
                $"Normalized user review guidance for task {taskRunId} into canonical English before replanning or resuming execution.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        if (selectedAction == TaskReviewAction.RevisePlanWithGuidance)
        {
            var history = await stateStore.LoadPlanHistoryAsync(taskRunId, cancellationToken).ConfigureAwait(false);
            var snapshot = await _progressSnapshotService.BuildAsync(
                    state.Task,
                    history,
                    state.Plan.SegmentNumber,
                    cancellationToken)
                .ConfigureAwait(false);
            var hint = $"""
                USER REVIEW RESOLVED.
                The user explicitly requested a plan revision.
                Review reason: {review.Summary}
                User guidance: {guidance}
                Preserve valid completed work and current artifacts. Do not recreate the canonical project, reinstall existing packages, or repeat current exact API grounding unless newer compiler evidence invalidated it.
                """;
            var revisedPlan = await GenerateNextPlanSegmentAsync(
                    state,
                    snapshot,
                    hint,
                    state.Plan.SegmentNumber,
                    cancellationToken)
                .ConfigureAwait(false);
            var currentArtifacts = await stateStore.LoadCurrentArtifactsAsync(taskRunId, cancellationToken).ConfigureAwait(false);
            var projectState = await new ArtifactRegistry(stateStore)
                .LoadDotNetProjectStateAsync(taskRunId, cancellationToken)
                .ConfigureAwait(false);
            revisedPlan = RecoverySegmentPolicy.ApplyPersistedInvariants(
                revisedPlan,
                RecoverySegmentPolicy.BuildStateInvariants(projectState, currentArtifacts, RecoveryCause.Unknown));
            state = await stateStore.RevisePlanAsync(
                    taskRunId,
                    revisedPlan,
                    "Plan revised from explicit user review guidance.",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await stateStore.ResetTaskExecutionLimitsAsync(
                taskRunId,
                AutomaticRecoveryService.FindRecoveryStep(state)?.Id,
                cancellationToken)
            .ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Information,
            "REVIEW",
            $"User review reset execution limits for task {taskRunId}; LLM/tool-call counters, duration window, recovery counters, step attempts, and rollover counters start fresh.",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var packet = _contextWindowManager.SerializeBoundedContinuationPacket(
            new
            {
                kind = "user-review",
                taskRunId,
                reviewRequestId = review.Id,
                action = selectedAction.ToString(),
                reason = TruncateForContext(review.Summary, 3000),
                guidance = TruncateForContext(guidance, 6000),
                planVersion = state.Plan.Version,
                segmentNumber = state.Plan.SegmentNumber,
                currentStepId = AutomaticRecoveryService.FindRecoveryStep(state)?.Id
            },
            new
            {
                kind = "user-review-compact",
                taskRunId,
                reviewRequestId = review.Id,
                action = selectedAction.ToString(),
                guidance = TruncateForContext(guidance, 3000),
                currentStepId = AutomaticRecoveryService.FindRecoveryStep(state)?.Id
            },
            "user review");
        var summary = JsonSerializer.Serialize(new
        {
            kind = "user-review-summary",
            action = selectedAction.ToString(),
            guidance = TruncateForContext(guidance, 3000),
            reviewRequestId = review.Id
        }, AgentJson.Options);
        state = await stateStore.RolloverSessionAsync(
                taskRunId,
                packet,
                summary,
                state.RecentMessages.Sum(message => message.TokenCount ?? 0),
                "UserReview",
                cancellationToken)
            .ConfigureAwait(false);
        await stateStore.AppendAgentMessageAsync(
            taskRunId,
            state.SessionId,
            MessageRole.User,
            $"USER REVIEW RESPONSE\nAction: {selectedAction}\nGuidance: {guidance}",
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        var activeStep = AutomaticRecoveryService.FindRecoveryStep(state);
        if (activeStep is not null)
        {
            await stateStore.SetStepRunningAsync(taskRunId, activeStep.Id, cancellationToken).ConfigureAwait(false);
        }
        await stateStore.ResolveTaskReviewRequestAsync(
            review.Id,
            taskRunId,
            selectedAction,
            originalGuidance,
            cancellationToken).ConfigureAwait(false);
        await CaptureMcpSnapshotsAsync(state.SessionId, cancellationToken).ConfigureAwait(false);
        state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Task disappeared after resolving user review.");
        Publish(taskRunId, TaskRunStatus.Running, "User review applied; task resumed in a new session.", state, activeStep?.Id);
        _ = RunTaskOwnedAsync(taskRunId);
    }

    public async Task PauseTaskAsync(string taskRunId, CancellationToken cancellationToken)
    {
        await stateStore.SetTaskStatusAsync(taskRunId, TaskRunStatus.Paused, null, cancellationToken).ConfigureAwait(false);
        if (_activeRuns.TryRemove(taskRunId, out var source))
        {
            source.Cancel();
            source.Dispose();
        }
        Publish(taskRunId, TaskRunStatus.Paused, "Task paused.");
    }

    public async Task CancelTaskAsync(string taskRunId, CancellationToken cancellationToken)
    {
        await stateStore.SetTaskStatusAsync(taskRunId, TaskRunStatus.Cancelled, "Cancelled by user.", cancellationToken)
            .ConfigureAwait(false);
        if (_activeRuns.TryRemove(taskRunId, out var source))
        {
            source.Cancel();
            source.Dispose();
        }
        Publish(taskRunId, TaskRunStatus.Cancelled, "Task cancelled.");
    }

    public async Task RecoverAtStartupAsync(CancellationToken cancellationToken)
    {
        var tasks = await stateStore.ListTasksAsync(cancellationToken).ConfigureAwait(false);
        var normallyRecoverableTasks = tasks
            .Where(task => task.Status is TaskRunStatus.Running
                or TaskRunStatus.Recovering
                or TaskRunStatus.Blocked
                or TaskRunStatus.Failed)
            .ToArray();
        var capabilityPausedTasks = tasks
            .Where(ProcessExecutionPolicy.IsPausedForProcessInputCapability)
            .ToArray();
        if (normallyRecoverableTasks.Length == 0 && capabilityPausedTasks.Length == 0)
        {
            return;
        }

        IReadOnlyList<McpToolDescriptor> catalog;
        try
        {
            catalog = await mcpToolService.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "RECOVERY",
                $"MCP catalog unavailable during startup recovery: {ex.Message}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            catalog = [];
        }

        var processInputCapabilityAvailable = catalog.Any(tool => ProcessExecutionPolicy.IsProcessInputToolName(tool.StableName));
        var recoverableTasks = processInputCapabilityAvailable
            ? normallyRecoverableTasks
                .Concat(capabilityPausedTasks)
                .DistinctBy(task => task.Id, StringComparer.Ordinal)
                .ToArray()
            : normallyRecoverableTasks;
        if (recoverableTasks.Length == 0)
        {
            return;
        }

        foreach (var task in recoverableTasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var executionBudgetScope = TaskExecutionBudgetScope.BeginTask(task.Id);
            Publish(task.Id, TaskRunStatus.Recovering, "Recovering task after application restart.");
            var unknownCalls = await stateStore.PrepareRecoveryAsync(task.Id, cancellationToken).ConfigureAwait(false);
            var recoveryStateJson = JsonSerializer.Serialize(new
            {
                taskRunId = task.Id,
                recoveredAt = DateTimeOffset.UtcNow,
                unknownToolCalls = unknownCalls,
                policy = "Retry only read-only or idempotent calls; block unknown write effects."
            }, AgentJson.Options);
            var state = await stateStore.StartRecoverySessionAsync(task.Id, recoveryStateJson, cancellationToken)
                .ConfigureAwait(false);
            await CaptureMcpSnapshotsAsync(state.SessionId, cancellationToken).ConfigureAwait(false);

            var unsafeCall = unknownCalls.FirstOrDefault(call => !call.IsReadOnly && !call.IsIdempotent);
            if (unsafeCall is not null)
            {
                var reason = $"Tool '{unsafeCall.StableToolName}' may have modified external state before restart. Its outcome is unknown, so execution is paused for an explicit user decision instead of repeating the write.";
                await stateStore.SetTaskStatusAsync(task.Id, TaskRunStatus.Paused, reason, cancellationToken)
                    .ConfigureAwait(false);
                await stateStore.SetTaskRuntimePhaseAsync(task.Id, TaskRuntimePhase.WaitingForUser, reason, cancellationToken)
                    .ConfigureAwait(false);
                await stateStore.CreateCheckpointAsync(
                    task.Id,
                    state.SessionId,
                    state.Plan.Id,
                    unsafeCall.StepId,
                    CheckpointKind.Recovery,
                    new { waitingForUser = true, reason, unsafeCall },
                    0,
                    unsafeCall.Id,
                    cancellationToken).ConfigureAwait(false);
                Publish(task.Id, TaskRunStatus.Paused, reason, state, unsafeCall.StepId, unsafeCall.Id);
                continue;
            }

            var recoveryFailed = false;
            var pausedNeedsReview = false;
            foreach (var call in unknownCalls)
            {
                var descriptor = catalog.FirstOrDefault(tool =>
                    string.Equals(tool.StableName, call.StableToolName, StringComparison.Ordinal));
                if (descriptor is null)
                {
                    var reason = $"Recovery cannot find MCP tool '{call.StableToolName}'.";
                    await stateStore.BlockStepAsync(task.Id, call.StepId, reason, cancellationToken).ConfigureAwait(false);
                    Publish(task.Id, TaskRunStatus.Blocked, reason, state, call.StepId, call.Id);
                    recoveryFailed = true;
                    break;
                }

                try
                {
                    await stateStore.MarkToolCallDispatchedAsync(call.Id, cancellationToken).ConfigureAwait(false);
                    var result = await new BudgetedMcpToolService(mcpToolService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance).CallToolAsync(
                        descriptor.StableName,
                        call.ArgumentsJson,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.CompleteToolCallAsync(call.Id, result, cancellationToken).ConfigureAwait(false);
                    await stateStore.AppendAgentMessageAsync(
                        task.Id,
                        state.SessionId,
                        MessageRole.Tool,
                        $"RECOVERY RETRY RESULT\nEvidenceId: {call.Id}\n{result.ResultForContext}",
                        JsonSerializer.Serialize(new { call.ExternalCallId, call.Id, recovered = true }, AgentJson.Options),
                        null,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.CreateCheckpointAsync(
                        task.Id,
                        state.SessionId,
                        state.Plan.Id,
                        call.StepId,
                        CheckpointKind.Recovery,
                        new { retried = true, call.Id, result.IsError, result.DurationMilliseconds },
                        0,
                        call.Id,
                        cancellationToken).ConfigureAwait(false);
                    Publish(task.Id, TaskRunStatus.Recovering, $"Recovered tool call: {call.StableToolName}", state, call.StepId, call.Id);
                }
                catch (TaskExecutionBudgetExceededException budgetError)
                {
                    await stateStore.FailToolCallAsync(call.Id, budgetError.Message, cancellationToken).ConfigureAwait(false);
                    await PauseForReviewAsync(task.Id, budgetError.Message, state, cancellationToken).ConfigureAwait(false);
                    pausedNeedsReview = true;
                    break;
                }
                catch (Exception ex)
                {
                    await stateStore.FailToolCallAsync(call.Id, ex.Message, cancellationToken).ConfigureAwait(false);
                    var reason = $"Recovery retry failed for '{call.StableToolName}': {ex.Message}";
                    await stateStore.BlockStepAsync(task.Id, call.StepId, reason, cancellationToken).ConfigureAwait(false);
                    Publish(task.Id, TaskRunStatus.Blocked, reason, state, call.StepId, call.Id);
                    recoveryFailed = true;
                    break;
                }
            }

            if (pausedNeedsReview)
            {
                continue;
            }

            if (recoveryFailed)
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "RECOVERY",
                    $"Startup recovery for task {task.Id} could not restore every interrupted tool call. The autonomous runtime will replan or retry without requiring Resume.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (settings.Agent.AutomaticRecoveryEnabled
                || (settings.Agent.AutoResume && !settings.Agent.ResumeRequiresConfirmation))
            {
                await stateStore.SetTaskStatusAsync(task.Id, TaskRunStatus.Running, null, cancellationToken).ConfigureAwait(false);
                Publish(task.Id, TaskRunStatus.Running, "Recovery completed; task is resuming automatically.", state);
                _ = RunTaskOwnedAsync(task.Id);
            }
            else
            {
                await stateStore.SetTaskStatusAsync(task.Id, TaskRunStatus.Paused, null, cancellationToken).ConfigureAwait(false);
                Publish(task.Id, TaskRunStatus.Paused, "Recovery completed; manual resume is required.", state);
            }
        }
    }

    public Task<IReadOnlyList<TaskRun>> ListTasksAsync(CancellationToken cancellationToken)
        => stateStore.ListTasksAsync(cancellationToken);

    public Task<ActiveTaskState?> LoadTaskAsync(string taskRunId, CancellationToken cancellationToken)
        => stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken);

    public async Task<LlamaAgentSettings?> LoadTaskSettingsSnapshotAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        var json = await stateStore.LoadTaskSettingsSnapshotJsonAsync(taskRunId, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<LlamaAgentSettings>(json, AgentJson.Options);
    }

    public Task<IReadOnlyList<PlanSegmentHistory>> LoadPlanHistoryAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => stateStore.LoadPlanHistoryAsync(taskRunId, cancellationToken);

    private async Task RunTaskOwnedAsync(string taskRunId)
    {
        var cancellation = new CancellationTokenSource();
        if (!_activeRuns.TryAdd(taskRunId, cancellation))
        {
            cancellation.Dispose();
            return;
        }

        using var taskLlmSettingsScope = await BeginTaskLlmSettingsScopeAsync(
                taskRunId,
                cancellation.Token)
            .ConfigureAwait(false);
        using var executionBudgetScope = TaskExecutionBudgetScope.BeginTask(taskRunId);
        var enteredAgentGate = false;
        try
        {
            Publish(taskRunId, TaskRunStatus.Running, "Task is waiting for the single-agent execution slot.");
            await _agentGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            enteredAgentGate = true;

            while (!cancellation.Token.IsCancellationRequested)
            {
                ActiveTaskState? state = null;
                Exception? recoveryCause = null;
                try
                {
                    state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellation.Token).ConfigureAwait(false)
                        ?? throw new InvalidDataException($"Active state for task '{taskRunId}' is missing.");
                    if (HasExceededTaskDuration(state.Task))
                    {
                        await PauseForReviewAsync(
                            taskRunId,
                            $"Task duration budget of {settings.Agent.MaxTaskDurationMinutes} minute(s) was reached.",
                            state,
                            cancellation.Token).ConfigureAwait(false);
                        return;
                    }
                    if (state.Task.Status is TaskRunStatus.Completed or TaskRunStatus.Cancelled)
                    {
                        return;
                    }
                    if (state.Task.Status is TaskRunStatus.Paused or TaskRunStatus.PausedNeedsReview)
                    {
                        Publish(taskRunId, state.Task.Status, state.Task.Status == TaskRunStatus.PausedNeedsReview
                            ? "Execution is paused because the task requires review."
                            : "Execution remains paused by the user.", state);
                        return;
                    }

                    var recoveryStep = AutomaticRecoveryService.FindRecoveryStep(state);
                    if (state.Task.Status is TaskRunStatus.Blocked or TaskRunStatus.Failed or TaskRunStatus.Recovering
                        || recoveryStep?.Status is PlanStepStatus.Blocked or PlanStepStatus.Failed)
                    {
                        recoveryCause = new AutomaticRecoveryException(
                            state.Task.FailureReason ?? recoveryStep?.LastError ?? "Persisted task state requires automatic recovery.",
                            recoveryStep?.Id,
                            forceReplan: recoveryStep is null);
                    }
                    else
                    {
                        await RunLoopAsync(taskRunId, cancellation.Token).ConfigureAwait(false);
                        state = await stateStore.LoadActiveTaskAsync(taskRunId, cancellation.Token).ConfigureAwait(false)
                            ?? throw new InvalidDataException($"Active state for task '{taskRunId}' disappeared after execution.");
                        if (state.Task.Status is TaskRunStatus.Completed or TaskRunStatus.Cancelled)
                        {
                            return;
                        }
                        if (state.Task.Status is TaskRunStatus.Paused or TaskRunStatus.PausedNeedsReview)
                        {
                            return;
                        }

                        recoveryStep = AutomaticRecoveryService.FindRecoveryStep(state);
                        recoveryCause = new AutomaticRecoveryException(
                            state.Task.FailureReason ?? recoveryStep?.LastError ?? "Execution loop returned without completing the task.",
                            recoveryStep?.Id,
                            forceReplan: recoveryStep is null);
                    }
                }
                catch (TaskExecutionBudgetExceededException budgetError)
                {
                    await PauseForReviewAsync(taskRunId, budgetError.Message, state, cancellation.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    recoveryCause = ex;
                }

                if (!settings.Agent.AutomaticRecoveryEnabled)
                {
                    state ??= await stateStore.LoadActiveTaskAsync(taskRunId, CancellationToken.None).ConfigureAwait(false);
                    var message = recoveryCause?.Message ?? state?.Task.FailureReason ?? "Task execution stopped without a terminal result.";
                    if (state?.Task.Status is TaskRunStatus.Blocked or TaskRunStatus.Failed)
                    {
                        Publish(taskRunId, state.Task.Status, message, state, AutomaticRecoveryService.FindRecoveryStep(state)?.Id);
                        return;
                    }

                    await stateStore.SetTaskStatusAsync(taskRunId, TaskRunStatus.Failed, message, CancellationToken.None)
                        .ConfigureAwait(false);
                    await logger.WriteAsync(AppLogLevel.Error, "AGENT", $"Task {taskRunId} failed and automatic recovery is disabled.", recoveryCause)
                        .ConfigureAwait(false);
                    Publish(taskRunId, TaskRunStatus.Failed, message, state);
                    return;
                }

                state ??= await stateStore.LoadActiveTaskAsync(taskRunId, cancellation.Token).ConfigureAwait(false);
                var progressKey = state is null
                    ? null
                    : await CreateAutomaticRecoveryService().BuildProgressKeyAsync(state, cancellation.Token).ConfigureAwait(false);
                var recoveryProgress = await stateStore.RegisterRecoveryAttemptAsync(
                        taskRunId,
                        progressKey ?? "no-progress-state",
                        cancellation.Token)
                    .ConfigureAwait(false);
                var recoveryAttempt = recoveryProgress.ConsecutiveAttempts;
                if (recoveryAttempt > settings.Agent.MaxRecoveryAttemptsWithoutProgress)
                {
                    var reviewReason = $"Automatic recovery made no durable progress for {settings.Agent.MaxRecoveryAttemptsWithoutProgress} consecutive attempts. Manual review is required before continuing.";
                    await PauseForReviewAsync(taskRunId, reviewReason, state, cancellation.Token).ConfigureAwait(false);
                    return;
                }

                var reason = recoveryCause?.Message ?? "Unknown runtime condition.";
                var classifiedRecoveryCause = recoveryCause is null
                    ? new RecoveryCauseClassifier().Classify(reason)
                    : new RecoveryCauseClassifier().Classify(recoveryCause);
                await _runtimeEventSink.RecordAsync(new TaskRuntimeEvent(
                    TaskRuntimeEventType.RecoveryStarted,
                    taskRunId,
                    StepId: state is null ? null : AutomaticRecoveryService.FindRecoveryStep(state)?.Id,
                    Phase: RecoveryCauseClassifier.MapToPhase(classifiedRecoveryCause),
                    Message: reason,
                    RecoveryCause: classifiedRecoveryCause,
                    ProgressFingerprint: progressKey), cancellation.Token).ConfigureAwait(false);
                await stateStore.SetTaskStatusAsync(
                        taskRunId,
                        TaskRunStatus.Recovering,
                        reason,
                        cancellation.Token)
                    .ConfigureAwait(false);
                Publish(
                    taskRunId,
                    TaskRunStatus.Recovering,
                    $"Automatic recovery attempt {recoveryAttempt}: {reason}",
                    state,
                    state is null ? null : AutomaticRecoveryService.FindRecoveryStep(state)?.Id);
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "RECOVERY",
                    $"Task {taskRunId} entered automatic recovery attempt {recoveryAttempt}. Cause: {reason}",
                    recoveryCause,
                    cancellation.Token).ConfigureAwait(false);

                var delay = GetAutomaticRecoveryDelay(recoveryAttempt);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
                }

                try
                {
                    await RecoverAutomaticallyAsync(
                            taskRunId,
                            recoveryCause,
                            recoveryAttempt,
                            cancellation.Token)
                        .ConfigureAwait(false);
                }
                catch (TaskExecutionBudgetExceededException budgetError)
                {
                    await PauseForReviewAsync(taskRunId, budgetError.Message, state, cancellation.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception recoveryError)
                {
                    await logger.WriteAsync(
                        AppLogLevel.Error,
                        "RECOVERY",
                        $"Automatic recovery attempt {recoveryAttempt} for task {taskRunId} did not complete. The runtime will retry without user interaction.",
                        recoveryError,
                        cancellation.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await logger.WriteAsync(AppLogLevel.Information, "AGENT", $"Execution of {taskRunId} stopped by cancellation.")
                .ConfigureAwait(false);
        }
        finally
        {
            if (enteredAgentGate)
            {
                _agentGate.Release();
            }
            if (_activeRuns.TryRemove(taskRunId, out var owned))
            {
                owned.Dispose();
            }
        }
    }

    private async Task RecoverAutomaticallyAsync(
        string taskRunId,
        Exception? cause,
        int recoveryAttempt,
        CancellationToken cancellationToken)
    {
        var explicitRecovery = cause as AutomaticRecoveryException;
        var request = new AutomaticRecoveryRequest(
            taskRunId,
            cause?.Message ?? "Unknown runtime condition.",
            explicitRecovery?.StepId,
            explicitRecovery?.ForceReplan == true,
            recoveryAttempt);
        await CreateAutomaticRecoveryService()
            .RecoverAsync(request, cancellationToken)
            .ConfigureAwait(false);
    }

    private TimeSpan GetAutomaticRecoveryDelay(int recoveryAttempt)
    {
        var initialSeconds = settings.Agent.AutomaticRecoveryInitialDelaySeconds;
        if (initialSeconds <= 0)
        {
            return TimeSpan.Zero;
        }

        var exponent = Math.Clamp(recoveryAttempt - 1, 0, 20);
        var seconds = initialSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, settings.Agent.AutomaticRecoveryMaxDelaySeconds));
    }

    private IAutomaticRecoveryService CreateAutomaticRecoveryService()
        => new AutomaticRecoveryService(
            stateStore,
            settings,
            logger,
            _recoveryManager,
            _progressSnapshotService,
            _contextWindowManager,
            new AutomaticRecoveryCallbacks(
                GenerateNextPlanSegmentAsync,
                GenerateFullRecoveryPlanAsync,
                CaptureMcpSnapshotsAsync,
                Publish));

    private async Task<PlanDraft> GenerateFullRecoveryPlanAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
    {
        var requirementContract = await LoadRequirementContractAsync(state, cancellationToken).ConfigureAwait(false);
        return await GeneratePlanAsync(
                state.Task.NormalizedGoal,
                state.Task.WorkspacePath,
                requirementContract,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RunLoopAsync(string taskRunId, CancellationToken cancellationToken)
        => await new PlanExecutionLoop(
                stateStore,
                mcpToolService,
                settings,
                new PlanExecutionLoopCallbacks(
                    AdvanceRollingHorizonAsync,
                    CompleteTaskAsync,
                    async (state, step, tools, token) =>
                    {
                        var outcome = await ExecuteStepAsync(state, step, tools, token).ConfigureAwait(false);
                        return outcome == StepLoopOutcome.TaskEnded;
                    },
                    Publish))
            .RunAsync(taskRunId, cancellationToken)
            .ConfigureAwait(false);

    private IRollingHorizonAdvancer CreateRollingHorizonAdvancer()
        => new RollingHorizonAdvancer(
            stateStore,
            settings,
            logger,
            _progressSnapshotService,
            _contextWindowManager,
            new PlanAntiLoopGuard(),
            new RollingHorizonAdvancerCallbacks(
                GenerateNextPlanSegmentAsync,
                (state, snapshot, token) => _finalGoalAuditRunner.RunAsync(state, snapshot, token),
                CompleteTaskAsync,
                CaptureMcpSnapshotsAsync,
                Publish));

    private async Task<bool> AdvanceRollingHorizonAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
        => await CreateRollingHorizonAdvancer()
            .AdvanceAsync(state, cancellationToken)
            .ConfigureAwait(false);

    private async Task<PlanDraft> GenerateNextPlanSegmentAsync(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        string? nextPlanningHint,
        int segmentNumber,
        CancellationToken cancellationToken)
        => await _rollingPlanSegmentGenerator.GenerateAsync(
                state,
                snapshot,
                nextPlanningHint,
                segmentNumber,
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<StepLoopOutcome> ExecuteStepAsync(
        ActiveTaskState initialState,
        PlanStep currentStep,
        IReadOnlyList<McpToolDescriptor> tools,
        CancellationToken cancellationToken)
        => await new StepExecutor(
                stateStore,
                new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
                tokenCounter,
                permissionService,
                new BudgetedMcpToolService(mcpToolService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance),
                prompts,
                settings,
                logger,
                Publish,
                Publish,
                CaptureMcpSnapshotsAsync,
                semanticMemoryStore,
                requirementExtractor,
                requirementConstraintValidator,
                evidencePolicy,
                dependencyResearchPolicy)
            .ExecuteAsync(initialState, currentStep, tools, cancellationToken)
            .ConfigureAwait(false);

    private async Task<PlanDraft> CreateInitialPlanForRouteAsync(
        string title,
        string goal,
        string workspace,
        TaskRequirementContract requirementContract,
        TaskWorkflowRoute route,
        CancellationToken cancellationToken)
    {
        if (route.DeterministicPlan is not null)
        {
            try
            {
                var prepared = PreparePlanDraft(
                    route.DeterministicPlan,
                    expectedSegmentNumber: 1,
                    progressSnapshotJson: null);
                var constraintError = _planningService.GetConstraintValidationError(requirementContract, prepared);
                if (constraintError is null)
                {
                    await logger.WriteAsync(
                        AppLogLevel.Information,
                        "PLAN",
                        $"Selected {route.Kind} for '{title}' without an LLM planning call. Reason: {route.Reason}",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return prepared;
                }

                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "PLAN",
                    $"Deterministic {route.Kind} was rejected by requirement validation: {constraintError} Falling back to AgenticWorkflow.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not TaskExecutionBudgetExceededException)
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "PLAN",
                    $"Deterministic {route.Kind} could not be prepared: {ex.Message}. Falling back to AgenticWorkflow.",
                    ex,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await logger.WriteAsync(
                AppLogLevel.Information,
                "PLAN",
                $"Selected AgenticWorkflow for '{title}'. Reason: {route.Reason}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return await GenerateInitialPlanWithRetryAsync(
                title,
                goal,
                workspace,
                requirementContract,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PlanDraft> GenerateInitialPlanWithRetryAsync(
        string title,
        string goal,
        string workspace,
        TaskRequirementContract requirementContract,
        CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await GeneratePlanAsync(goal, workspace, requirementContract, cancellationToken).ConfigureAwait(false);
            }
            catch (TaskExecutionBudgetExceededException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (settings.Agent.AutomaticRecoveryEnabled)
            {
                attempt++;
                var delay = GetAutomaticRecoveryDelay(attempt);
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "RECOVERY",
                    $"Initial planning attempt {attempt} for '{title}' failed: {ex.Message}. Retrying automatically in {delay.TotalSeconds:0.###} s.",
                    ex,
                    cancellationToken).ConfigureAwait(false);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<PlanDraft> GeneratePlanAsync(
        string goal,
        string workspace,
        TaskRequirementContract requirementContract,
        CancellationToken cancellationToken)
    {
        var modeInstruction = settings.Agent.PlanningMode == PlanningMode.RollingHorizon
            ? $"""
              Planning mode: RollingHorizon.
              Generate only the nearest useful segment, not the whole roadmap.
              Use 1-3 steps for a simple goal and no more than {settings.Agent.RollingHorizonMaxSteps} steps for a larger segment.
              Set isFinalSegment=true only when these steps can fully satisfy and verify the original goal.
              Otherwise set isFinalSegment=false and provide nextPlanningHint for the next planning boundary.
              This is segmentNumber=1.
              """
            : "Planning mode: FullPlan. Generate the complete plan and set isFinalSegment=true, segmentNumber=1.";
        var capabilitySummary = await _plannerCapabilitySummarizer.BuildAsync(goal, cancellationToken).ConfigureAwait(false);
        var request = new List<ChatMessage>
        {
            new("system", prompts.Read("planner.txt")),
            new("system", capabilitySummary),
            new("system", modeInstruction),
            new("system", _requirementService.BuildInstruction(requirementContract)),
            new("user", $"Goal:\n{goal}\n\nWorkspace:\n{workspace}")
        };
        var response = await new BudgetedLlmAgentService(llmAgentService, stateStore, settings, runtimeEventSink ?? NullRuntimeEventSink.Instance)
            .CompleteAsync(request, [], true, LlmCallPurpose.Planner, cancellationToken).ConfigureAwait(false);
        return await _planResponseRepairer.ParseWithRepairAsync(
                response.Content,
                expectedSegmentNumber: 1,
                progressSnapshotJson: null,
                "initial task plan",
                settings.Agent.PlanningMode,
                settings.Agent.RollingHorizonMaxSteps,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private PlanDraft PreparePlanDraft(
        PlanDraft draft,
        int expectedSegmentNumber,
        string? progressSnapshotJson)
        => _planningService.PreparePlanDraft(
            draft,
            expectedSegmentNumber,
            progressSnapshotJson,
            settings.Agent.PlanningMode,
            settings.Agent.RollingHorizonMaxSteps);

    private async Task<TaskRequirementContract> LoadRequirementContractAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
        => await _requirementService.LoadOrExtractAsync(state, cancellationToken).ConfigureAwait(false);

    private static string SelectOperatingGoal(string originalGoal, string plannerGoal)
    {
        var original = originalGoal.Trim();
        var candidate = plannerGoal.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return original;
        }
        if (original.Any(character => character > 127))
        {
            return candidate;
        }
        if (IsLikelyVagueNormalizedGoal(original, candidate))
        {
            return original;
        }
        return candidate;
    }

    private static bool IsLikelyVagueNormalizedGoal(string originalGoal, string candidateGoal)
    {
        if (candidateGoal.Length >= originalGoal.Length * 0.65)
        {
            return false;
        }
        var normalizedCandidate = candidateGoal.ToLowerInvariant();
        if (ContainsAny(
                normalizedCandidate,
                "execute the requested task",
                "complete the requested task",
                "perform the requested task",
                "do the requested task"))
        {
            return true;
        }

        var originalTokens = ExtractMeaningfulGoalTokens(originalGoal).ToArray();
        if (originalTokens.Length < 4)
        {
            return false;
        }
        var candidateTokens = ExtractMeaningfulGoalTokens(candidateGoal).ToHashSet(StringComparer.Ordinal);
        var overlap = originalTokens.Count(candidateTokens.Contains);
        return overlap < Math.Min(3, Math.Max(1, originalTokens.Length / 3));
    }

    private static IEnumerable<string> ExtractMeaningfulGoalTokens(string value)
    {
        foreach (var token in value
                     .Split([' ', '\t', '\r', '\n', '.', ',', ':', ';', '/', '\\', '-', '_', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
                     .Select(word => word.ToLowerInvariant())
                     .Where(word => word.Length >= 4))
        {
            if (ContainsAny(token, "the", "and", "with", "that", "this", "then"))
            {
                continue;
            }
            yield return token;
        }
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private bool HasExceededTaskDuration(TaskRun task)
        => task.StartedAt.HasValue
           && DateTimeOffset.UtcNow - task.StartedAt.Value
           >= TimeSpan.FromMinutes(settings.Agent.MaxTaskDurationMinutes);

    private async Task<IDisposable?> BeginTaskLlmSettingsScopeAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        if (llmExecutionSettingsScope is null)
        {
            return null;
        }

        try
        {
            var snapshot = await LoadTaskSettingsSnapshotAsync(taskRunId, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                return null;
            }

            await logger.WriteAsync(
                AppLogLevel.Information,
                "LLM",
                $"Task {taskRunId} activated its persisted LLM settings snapshot: model={snapshot.Llm.Model}, baseUrl={snapshot.Llm.BaseUrl}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return llmExecutionSettingsScope.Push(snapshot.Llm);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "LLM",
                $"Task {taskRunId} settings snapshot could not be activated: {ex.Message}. Active runtime LLM settings will be used.",
                ex,
                cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private async Task PauseForReviewAsync(
        string taskRunId,
        string reason,
        ActiveTaskState? state,
        CancellationToken cancellationToken)
    {
        state ??= await stateStore.LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false);
        var reasonCode = new RecoveryCauseClassifier().Classify(reason).ToString();
        var recommendedAction = reasonCode is nameof(RecoveryCause.RepeatedStrategyFailure)
            or nameof(RecoveryCause.DependencyApiMismatch)
            ? TaskReviewAction.RevisePlanWithGuidance
            : TaskReviewAction.ApplyGuidanceAndResume;
        var reviewRequest = await stateStore.CreateTaskReviewRequestAsync(
                taskRunId,
                state is null ? null : AutomaticRecoveryService.FindRecoveryStep(state)?.Id,
                reasonCode,
                reason,
                recommendedAction,
                [
                    TaskReviewAction.ApplyGuidanceAndResume,
                    TaskReviewAction.RevisePlanWithGuidance,
                    TaskReviewAction.ResumeUnchanged,
                    TaskReviewAction.CancelTask
                ],
                requiredInput: true,
                cancellationToken)
            .ConfigureAwait(false);
        await stateStore.SetTaskStatusAsync(
                taskRunId,
                TaskRunStatus.PausedNeedsReview,
                reason,
                cancellationToken)
            .ConfigureAwait(false);
        await stateStore.SetTaskRuntimePhaseAsync(
                taskRunId,
                TaskRuntimePhase.WaitingForUser,
                reason,
                cancellationToken)
            .ConfigureAwait(false);
        if (state is not null)
        {
            await stateStore.CreateCheckpointAsync(
                taskRunId,
                state.SessionId,
                state.Plan.Id,
                AutomaticRecoveryService.FindRecoveryStep(state)?.Id,
                CheckpointKind.TaskPaused,
                new { pausedNeedsReview = true, reason, reviewRequestId = reviewRequest.Id, recommendedAction = reviewRequest.RecommendedAction.ToString() },
                0,
                null,
                cancellationToken).ConfigureAwait(false);
        }
        await logger.WriteAsync(
            AppLogLevel.Warning,
            "BUDGET",
            $"Task {taskRunId} entered PausedNeedsReview: {reason}",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        Publish(taskRunId, TaskRunStatus.PausedNeedsReview, reason, state);
    }

    private async Task CompleteTaskAsync(
        ActiveTaskState state,
        string message,
        CancellationToken cancellationToken)
    {
        var update = await _taskCompletionService.CompleteAsync(state, message, cancellationToken).ConfigureAwait(false);
        await _runtimeEventSink.RecordAsync(new TaskRuntimeEvent(
            TaskRuntimeEventType.TaskCompleted,
            state.Task.Id,
            Phase: TaskRuntimePhase.Completed,
            Message: message), cancellationToken).ConfigureAwait(false);
        Publish(update);
    }

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }
        return value[..maximumLength] + " [truncated]";
    }

    private async Task CaptureMcpSnapshotsAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (mcpToolService is not IMcpCatalogSnapshotProvider snapshotProvider)
        {
            return;
        }

        try
        {
            var snapshots = await snapshotProvider.GetCatalogSnapshotsAsync(cancellationToken)
                .ConfigureAwait(false);
            await stateStore.SaveMcpServerSnapshotsAsync(sessionId, snapshots, cancellationToken)
                .ConfigureAwait(false);
            await logger.WriteAsync(
                AppLogLevel.Information,
                "MCP",
                $"Persisted {snapshots.Count} MCP server catalog snapshot(s) for session {sessionId}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "MCP",
                $"MCP catalog snapshot failed for session {sessionId}: {ex.Message}. This auxiliary failure does not stop task execution.",
                ex,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void Publish(
        string taskRunId,
        TaskRunStatus status,
        string message,
        ActiveTaskState? state = null,
        string? stepId = null,
        string? toolCallId = null,
        int? currentInputTokens = null,
        int? maximumInputTokens = null)
    {
        if (settings.Agent.AutomaticRecoveryEnabled
            && status is TaskRunStatus.Blocked or TaskRunStatus.Failed)
        {
            status = TaskRunStatus.Recovering;
            message = "Automatic recovery queued: " + message;
        }

        Updated?.Invoke(this, new TaskExecutionUpdate(
            taskRunId,
            status,
            message,
            state,
            stepId,
            toolCallId,
            currentInputTokens,
            maximumInputTokens));
    }

    private void Publish(TaskExecutionUpdate update)
        => Updated?.Invoke(this, update);

    private sealed class AutomaticRecoveryException(
        string message,
        string? stepId = null,
        bool forceReplan = false,
        Exception? innerException = null)
        : Exception(message, innerException)
    {
        public string? StepId { get; } = stepId;
        public bool ForceReplan { get; } = forceReplan;
    }

}




