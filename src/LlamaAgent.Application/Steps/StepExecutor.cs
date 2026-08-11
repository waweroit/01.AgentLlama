using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Decisions;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Processes;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Context;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Steps;

public delegate void StepExecutionPublisher(
    string taskRunId,
    TaskRunStatus status,
    string message,
    ActiveTaskState? state = null,
    string? stepId = null,
    string? toolCallId = null,
    int? currentInputTokens = null,
    int? maximumInputTokens = null);

public sealed class StepExecutor(
    IAgentStateStore stateStore,
    ILlmAgentService llmAgentService,
    ITokenCounter tokenCounter,
    IToolPermissionService permissionService,
    IMcpToolService mcpToolService,
    PromptCatalog prompts,
    LlamaAgentSettings settings,
    IAppLogger logger,
    StepExecutionPublisher publish,
    Action<TaskExecutionUpdate> publishUpdate,
    Func<string, CancellationToken, Task> captureMcpSnapshotsAsync,
    ISemanticMemoryStore? semanticMemoryStore = null,
    ITaskRequirementExtractor? requirementExtractor = null,
    IRequirementConstraintValidator? requirementConstraintValidator = null,
    IEvidencePolicy? evidencePolicy = null,
    IDependencyResearchPolicy? dependencyResearchPolicy = null)
{
    private readonly ContextBudgetCalculator _budgetCalculator = new(settings.Context);
    private readonly IRequirementService _requirementService = new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor());
    private readonly IContextWindowManager _contextWindowManager = new ContextWindowManager(settings);
    private readonly IStepPromptBuilder _stepPromptBuilder = new StepPromptBuilder(
        prompts,
        settings,
        stateStore,
        new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor()),
        new ArtifactRegistry(stateStore),
        new EvidenceLedgerBuilder(evidencePolicy ?? new EvidencePolicy()),
        new StepInstructionCatalog(),
        dependencyResearchPolicy ?? new DependencyResearchPolicy(),
        logger,
        semanticMemoryStore);
    private readonly IToolSelector _toolSelector = new ToolSelector();
    private readonly IToolCallArgumentAdapter _toolCallArgumentAdapter = new ToolCallArgumentAdapter();
    private readonly IToolCallGuardrailEvaluator _toolCallGuardrailEvaluator = new ToolCallGuardrailEvaluator(
        new ToolPolicyEngine(dependencyResearchPolicy ?? new DependencyResearchPolicy()),
        dependencyResearchPolicy ?? new DependencyResearchPolicy());
    private readonly IStrategyFailureTracker _strategyFailureTracker = new StrategyFailureTracker();
    private readonly IToolCallPipeline _toolCallPipeline = new ToolCallPipeline(
        stateStore,
        mcpToolService,
        evidencePolicy ?? new EvidencePolicy(),
        requirementConstraintValidator ?? new RequirementConstraintValidator(),
        new ArtifactRegistry(stateStore));
    private readonly IToolResultContextFormatter _toolResultContextFormatter = new ToolResultContextFormatter();
    private readonly INarratedToolCallRepair _narratedToolCallRepair = new NarratedToolCallRepair();
    private readonly IToolPermissionCoordinator _toolPermissionCoordinator = new ToolPermissionCoordinator(permissionService);
    private readonly IStructuredDecisionRepairer _structuredDecisionRepairer = new StructuredDecisionRepairer(
        new PurposeBoundLlmAgentService(llmAgentService, LlmCallPurpose.StructuredRepair),
        prompts,
        logger,
        settings.Agent.StructuredDecisionRepairAttempts,
        DecisionJsonSchemaInstruction);
    private readonly ICompletionEvidenceValidator _completionEvidenceValidator = new CompletionEvidenceValidator(
        stateStore,
        new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor()),
        dependencyResearchPolicy ?? new DependencyResearchPolicy());
    private readonly IDecisionRepairPromptBuilder _decisionRepairPromptBuilder = new DecisionRepairPromptBuilder();
    private readonly IDecisionStateTransitionHandler _decisionStateTransitionHandler = new DecisionStateTransitionHandler(
        stateStore,
        settings,
        logger,
        new PlanningService(),
        new BlockerValidator(),
        new CompletionEvidenceValidator(
            stateStore,
            new RequirementService(stateStore, requirementExtractor ?? new TaskRequirementExtractor()),
            dependencyResearchPolicy ?? new DependencyResearchPolicy()),
        new DecisionRepairPromptBuilder(),
        new NarratedToolCallRepair(),
        new TaskCompletionService(stateStore, logger));

    private const string DecisionJsonSchemaInstruction = """
        Return exactly one JSON object with this shape:
        {
          "decision": "continue|complete_step|revise_plan|blocked|complete_task|fail_task",
          "message": "non-empty string",
          "stepResult": null or {
            "summary": "non-empty string",
            "successCriteriaMet": true or false,
            "evidenceRefs": ["exact persisted evidence ID or no-tool:reason"]
          },
          "planRevision": null or {
            "goal": "non-empty string",
            "planningSummary": "optional string",
            "segmentGoal": "non-empty string",
            "isFinalSegment": true or false,
            "nextPlanningHint": "string or null",
            "segmentNumber": 1,
            "steps": [
              {
                "kind": "Generic|ScaffoldProject|AddDependency|DependencyResearch|ApiGrounding|Implement|Build|RuntimeVerify|ArtifactInspect|Cleanup|FinalReport|WebResearch",
                "title": "non-empty string",
                "objective": "non-empty string",
                "successCriteria": ["at least one criterion"],
                "allowedToolPhases": ["optional phase labels"]
              }
            ]
          },
          "blocker": null or {
            "type": "permission_denied|external_input_required|missing_dependency|unavailable_tool|external_service_unavailable",
            "evidenceRefs": ["exact persisted evidence ID"],
            "attemptedAlternatives": ["concrete alternative already attempted"]
          },
          "memoryCandidates": [
            {
              "scope": "Global|Workspace|Task",
              "category": "Fact|Decision|Constraint|UserPreference|Environment|Artifact|Lesson|FailurePattern|OpenIssue",
              "memoryKey": "stable.deduplication.key",
              "content": "durable reusable information",
              "tags": ["optional", "tags"],
              "importance": 0,
              "confidence": 0.0
            }
          ]
        }
        The properties decision and message are always required. For decision=revise_plan, planRevision must be a complete non-null replacement plan object. For decision=blocked or fail_task, blocker must be complete and evidence-backed. For all other decisions, planRevision and blocker should be null. Use an empty memoryCandidates array unless the completed step produced durable reusable information; never store transient progress, raw logs, secrets, or speculation. Do not return Markdown, commentary, a plan object by itself, or a tool call in this response.
        """;

    public async Task<StepLoopOutcome> ExecuteAsync(
        ActiveTaskState initialState,
        PlanStep currentStep,
        IReadOnlyList<McpToolDescriptor> tools,
        CancellationToken cancellationToken)
    {
        using var stepBudgetScope = TaskExecutionBudgetScope.BeginStep(currentStep.Id);
        var state = initialState;
        var unavailableDeclaredTool = PlanToolAvailabilityPolicy.FindUnavailableToolReference(currentStep, tools);
        if (unavailableDeclaredTool is not null)
        {
            var blockReason =
                $"Plan references unavailable tool '{unavailableDeclaredTool}'. The current MCP catalog does not contain this exact stable tool name. Replace the active plan with an executable strategy using the listed capabilities; do not spend executor turns attempting or narrating the missing tool.";
            await stateStore.BlockStepAsync(
                state.Task.Id,
                currentStep.Id,
                blockReason,
                cancellationToken).ConfigureAwait(false);
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "PLAN",
                blockReason,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
            return StepLoopOutcome.TaskEnded;
        }

        var activeTools = _toolSelector.SelectRelevantTools(state, currentStep, tools);
        var emergencyContextMode = false;
        var toolDefinitions = activeTools
            .Select(_toolCallArgumentAdapter.BuildAgentFacingDefinition)
            .ToArray();
        var messages = await BuildStepMessagesAsync(
                state,
                currentStep,
                activeTools,
                cancellationToken,
                emergencyContextMode)
            .ConfigureAwait(false);
        var persistedEvidence = await stateStore.LoadKnownEvidenceIdsAsync(
            state.Task.Id,
            currentStep.Id,
            cancellationToken).ConfigureAwait(false);
        var taskOutcomes = await stateStore.LoadToolOutcomesAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var taskWideEvidence = SelectReusableTaskEvidence(currentStep, taskOutcomes);
        var evidence = taskWideEvidence
            .Concat(persistedEvidence)
            .Distinct(StringComparer.Ordinal)
            .TakeLast(40)
            .ToList();
        var requirementContract = await LoadRequirementContractAsync(state, cancellationToken).ConfigureAwait(false);
        var runtimeArtifactRegistry = new ArtifactRegistry(stateStore);
        var projectArtifactState = await runtimeArtifactRegistry.LoadDotNetProjectStateAsync(
                state.Task.Id,
                cancellationToken)
            .ConfigureAwait(false);
        var invalidStructuredDecisionRounds = 0;
        var invalidPrimaryResponseRounds = 0;
        var persistedToolAttempts = await stateStore.LoadToolAttemptsAsync(
            state.Task.Id,
            currentStep.Id,
            cancellationToken).ConfigureAwait(false);
        var reusableTaskAttempts = new PlanStepKindClassifier().Classify(currentStep) == PlanStepKind.ArtifactInspect
            ? await stateStore.LoadTaskToolAttemptsAsync(state.Task.Id, cancellationToken).ConfigureAwait(false)
            : persistedToolAttempts;
        var attemptTracker = StepToolAttemptTracker.From(currentStep, _strategyFailureTracker, persistedToolAttempts);
        if (await TryCompleteDeterministicStepAsync(
                state,
                currentStep,
                MergeToolAttempts(reusableTaskAttempts, attemptTracker.Attempts),
                evidence,
                contextTokenCount: 0,
                cancellationToken)
            .ConfigureAwait(false))
        {
            return StepLoopOutcome.StepCompleted;
        }
        if (await TryBlockCumulativeToolBudgetAsync(
                state,
                currentStep,
                await stateStore.CountToolCallsInSessionAsync(
                        state.Task.Id,
                        state.SessionId,
                        currentStep.Id,
                        cancellationToken)
                    .ConfigureAwait(false),
                cancellationToken)
            .ConfigureAwait(false))
        {
            return StepLoopOutcome.TaskEnded;
        }
        if (evidence.Count > 0)
        {
            await logger.WriteAsync(
                AppLogLevel.Information,
                "AGENT",
                $"Restored {evidence.Count} persisted evidence reference(s) for step {currentStep.Id}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        for (var turn = 1; turn <= settings.Agent.MaxTurnsPerStep; turn++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryBlockCumulativeToolBudgetAsync(
                    state,
                    currentStep,
                    await stateStore.CountToolCallsInSessionAsync(
                            state.Task.Id,
                            state.SessionId,
                            currentStep.Id,
                            cancellationToken)
                        .ConfigureAwait(false),
                    cancellationToken)
                .ConfigureAwait(false))
            {
                return StepLoopOutcome.TaskEnded;
            }
            var trailingAssistantCount = LlmConversationNormalizer.CountTrailingAssistantMessages(messages);
            if (trailingAssistantCount > 0)
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "LLM",
                    $"Normalized {trailingAssistantCount} trailing assistant message(s) before task {state.Task.Id}, step {currentStep.Id}, turn {turn}.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            messages = LlmConversationNormalizer.NormalizeForRequest(
                    messages,
                    BuildStepContinuationInstruction(currentStep, evidence))
                .ToList();
            var inputTokens = await CountTokensSafeAsync(messages, toolDefinitions, cancellationToken).ConfigureAwait(false);
            var contextSize = await ResolveContextSizeAsync(cancellationToken).ConfigureAwait(false);
            var budget = _budgetCalculator.Calculate(contextSize, inputTokens);
            if (budget.Pressure is ContextPressure.SoftCompression or ContextPressure.HardCompression)
            {
                var hardCompression = budget.Pressure == ContextPressure.HardCompression;
                messages = _contextWindowManager.CompressContextMessages(messages, hardCompression ? 4 : 8);
                inputTokens = await CountTokensSafeAsync(messages, toolDefinitions, cancellationToken).ConfigureAwait(false);
                budget = _budgetCalculator.Calculate(contextSize, inputTokens);
                await logger.WriteAsync(
                    AppLogLevel.Information,
                    "CONTEXT",
                    $"{(hardCompression ? "Hard" : "Soft")} context compression applied; prompt now uses {inputTokens} tokens ({budget.Usage:P0}).",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            publish(
                state.Task.Id,
                TaskRunStatus.Running,
                $"Context usage {budget.Usage:P0}.",
                state,
                currentStep.Id,
                null,
                budget.CurrentInputTokens,
                budget.MaximumInputTokens);
            if (budget.Pressure is ContextPressure.SessionRollover or ContextPressure.Emergency)
            {
                await LogContextBreakdownAsync(
                    state.Task.Id,
                    currentStep.Id,
                    "before-rollover",
                    messages,
                    toolDefinitions,
                    inputTokens,
                    budget.MaximumInputTokens,
                    cancellationToken).ConfigureAwait(false);

                var progressFingerprint = await BuildDurableProgressFingerprintAsync(state, cancellationToken)
                    .ConfigureAwait(false);
                var rolloverRegistration = await stateStore.RegisterContextRolloverAsync(
                        state.Task.Id,
                        state.Plan.Id,
                        currentStep.Id,
                        progressFingerprint,
                        inputTokens,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (rolloverRegistration.ConsecutiveRollovers > settings.Context.MaxContextRolloversWithoutProgress)
                {
                    var reason =
                        $"Context packing failed after {settings.Context.MaxContextRolloversWithoutProgress} consecutive rollover(s) for the same step without durable progress. "
                        + $"The reconstructed prompt still reached {budget.Usage:P0} ({inputTokens}/{budget.MaximumInputTokens} input tokens). "
                        + "The task was paused for review instead of entering an automatic recovery/replan loop.";
                    await stateStore.BlockStepAsync(
                        state.Task.Id,
                        currentStep.Id,
                        reason,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.CreateTaskReviewRequestAsync(
                        state.Task.Id,
                        currentStep.Id,
                        RecoveryCause.ContextOverflow.ToString(),
                        reason,
                        TaskReviewAction.ApplyGuidanceAndResume,
                        [
                            TaskReviewAction.ApplyGuidanceAndResume,
                            TaskReviewAction.ResumeUnchanged,
                            TaskReviewAction.CancelTask
                        ],
                        requiredInput: true,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.SetTaskStatusAsync(
                        state.Task.Id,
                        TaskRunStatus.PausedNeedsReview,
                        reason,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.SetTaskRuntimePhaseAsync(
                        state.Task.Id,
                        TaskRuntimePhase.WaitingForUser,
                        reason,
                        cancellationToken).ConfigureAwait(false);
                    await logger.WriteAsync(
                        AppLogLevel.Error,
                        "CONTEXT",
                        reason,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    publish(
                        state.Task.Id,
                        TaskRunStatus.PausedNeedsReview,
                        reason,
                        state,
                        currentStep.Id,
                        null,
                        inputTokens,
                        budget.MaximumInputTokens);
                    return StepLoopOutcome.TaskEnded;
                }

                var completedStepIds = state.Steps
                    .Where(step => step.Status == PlanStepStatus.Completed)
                    .Select(step => step.Id)
                    .ToArray();
                var compactGoal = TruncateForContext(state.Task.NormalizedGoal, 4000);
                var compactObjective = TruncateForContext(currentStep.Objective, 2000);
                var compactCriteria = TruncateForContext(currentStep.SuccessCriteriaJson, 3000);
                var compactRecentMessages = _contextWindowManager.BuildBoundedRecentMessages(messages);
                var continuationPacket = _contextWindowManager.SerializeBoundedContinuationPacket(
                    new
                    {
                        kind = "context-rollover",
                        taskRunId = state.Task.Id,
                        goal = compactGoal,
                        workspace = TruncateForContext(state.Task.WorkspacePath, 1000),
                        planVersion = state.Plan.Version,
                        planStatus = state.Plan.Status,
                        completedStepIds = completedStepIds.TakeLast(20),
                        currentStep = new
                        {
                            currentStep.Id,
                            currentStep.Sequence,
                            title = TruncateForContext(currentStep.Title, 1000),
                            objective = compactObjective,
                            successCriteriaJson = compactCriteria,
                            currentStep.AttemptCount
                        },
                        rollingSummary = new
                        {
                            currentState = $"Executing step {currentStep.Sequence}: {TruncateForContext(currentStep.Title, 500)}",
                            evidence = evidence.TakeLast(20),
                            recentMessages = compactRecentMessages
                        },
                        lastToolCalls = evidence.TakeLast(6),
                        nextAction = compactObjective,
                        constraints = new[] { "one LLM call at a time", "one MCP tool call at a time" },
                        sessionSequence = state.SessionSequence + 1,
                        previousSessionId = state.SessionId,
                        rolloverRegistration.ConsecutiveRollovers,
                        rolloverRegistration.ProgressFingerprint
                    },
                    new
                    {
                        kind = "context-rollover-compact",
                        taskRunId = state.Task.Id,
                        goal = compactGoal,
                        workspace = TruncateForContext(state.Task.WorkspacePath, 1000),
                        planVersion = state.Plan.Version,
                        completedStepIds = completedStepIds.TakeLast(20),
                        currentStepId = currentStep.Id,
                        currentStepSequence = currentStep.Sequence,
                        currentStepTitle = TruncateForContext(currentStep.Title, 1000),
                        currentStepObjective = compactObjective,
                        successCriteriaJson = compactCriteria,
                        evidence = evidence.TakeLast(20),
                        rolloverRegistration.ConsecutiveRollovers,
                        rolloverRegistration.ProgressFingerprint,
                        instruction = "Continue the same step. Inspect persisted evidence before repeating writes."
                    },
                    "context rollover");
                var rollingSummary = JsonSerializer.Serialize(new
                {
                    kind = "context-rollover-summary",
                    goal = compactGoal,
                    currentState = $"Step {currentStep.Sequence} is in progress.",
                    completedSteps = completedStepIds.TakeLast(20),
                    currentStep = new
                    {
                        currentStep.Id,
                        objective = compactObjective,
                        progress = evidence.Count == 0 ? "No persisted tool evidence yet." : $"{evidence.Count} tool outcomes persisted.",
                        successCriteriaJson = compactCriteria
                    },
                    nextAction = compactObjective,
                    importantPaths = new[] { TruncateForContext(state.Task.WorkspacePath, 1000) },
                    toolOutcomes = evidence.TakeLast(20),
                    rolloverRegistration.ConsecutiveRollovers,
                    rolloverRegistration.ProgressFingerprint
                }, AgentJson.Options);

                await stateStore.CreateCheckpointAsync(
                    state.Task.Id,
                    state.SessionId,
                    state.Plan.Id,
                    currentStep.Id,
                    CheckpointKind.SessionRollover,
                    new
                    {
                        reason = "Context threshold reached",
                        inputTokens,
                        maximumInputTokens = budget.MaximumInputTokens,
                        currentStep = currentStep.Id,
                        evidence,
                        rolloverRegistration.ConsecutiveRollovers,
                        rolloverRegistration.ProgressFingerprint
                    },
                    inputTokens,
                    evidence.LastOrDefault(),
                    cancellationToken).ConfigureAwait(false);
                var currentStepId = currentStep.Id;
                state = await stateStore.RolloverSessionAsync(
                    state.Task.Id,
                    continuationPacket,
                    rollingSummary,
                    inputTokens,
                    cancellationToken).ConfigureAwait(false);
                await captureMcpSnapshotsAsync(state.SessionId, cancellationToken).ConfigureAwait(false);
                currentStep = state.Steps.Single(step => step.Id == currentStepId);

                activeTools = _toolSelector.SelectRelevantTools(state, currentStep, tools);
                emergencyContextMode = rolloverRegistration.ConsecutiveRollovers
                                       >= settings.Context.MaxContextRolloversWithoutProgress;
                if (emergencyContextMode)
                {
                    activeTools = activeTools.Take(settings.Context.EmergencyToolLimit).ToArray();
                }
                toolDefinitions = activeTools
                    .Select(_toolCallArgumentAdapter.BuildAgentFacingDefinition)
                    .ToArray();
                messages = await BuildStepMessagesAsync(
                        state,
                        currentStep,
                        activeTools,
                        cancellationToken,
                        emergencyContextMode)
                    .ConfigureAwait(false);

                var postRolloverInputTokens = await CountTokensSafeAsync(
                        messages,
                        toolDefinitions,
                        cancellationToken)
                    .ConfigureAwait(false);
                var postRolloverBudget = _budgetCalculator.Calculate(contextSize, postRolloverInputTokens);
                if (!emergencyContextMode
                    && postRolloverBudget.Usage > settings.Context.PostRolloverTargetThreshold)
                {
                    emergencyContextMode = true;
                    activeTools = activeTools.Take(settings.Context.EmergencyToolLimit).ToArray();
                    toolDefinitions = activeTools
                        .Select(_toolCallArgumentAdapter.BuildAgentFacingDefinition)
                        .ToArray();
                    messages = await BuildStepMessagesAsync(
                            state,
                            currentStep,
                            activeTools,
                            cancellationToken,
                            emergencyContextMode)
                        .ConfigureAwait(false);
                    postRolloverInputTokens = await CountTokensSafeAsync(
                            messages,
                            toolDefinitions,
                            cancellationToken)
                        .ConfigureAwait(false);
                    postRolloverBudget = _budgetCalculator.Calculate(contextSize, postRolloverInputTokens);
                }

                await LogContextBreakdownAsync(
                    state.Task.Id,
                    currentStep.Id,
                    emergencyContextMode ? "after-rollover-emergency" : "after-rollover",
                    messages,
                    toolDefinitions,
                    postRolloverInputTokens,
                    postRolloverBudget.MaximumInputTokens,
                    cancellationToken).ConfigureAwait(false);
                await logger.WriteAsync(
                    AppLogLevel.Information,
                    "CONTEXT",
                    $"Session rollover completed in session {state.SessionSequence}; prompt uses {postRolloverInputTokens} tokens ({postRolloverBudget.Usage:P0}), mode={(emergencyContextMode ? "emergency" : "normal")}, consecutive={rolloverRegistration.ConsecutiveRollovers}.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                publish(
                    state.Task.Id,
                    TaskRunStatus.Running,
                    $"Session rollover completed. Session {state.SessionSequence} continues the same step in {(emergencyContextMode ? "emergency" : "normal")} context mode.",
                    state,
                    currentStep.Id,
                    null,
                    postRolloverInputTokens,
                    postRolloverBudget.MaximumInputTokens);
                continue;
            }

            await logger.WriteAsync(
                AppLogLevel.Information,
                "LLM",
                $"Task {state.Task.Id}, step {currentStep.Sequence}, turn {turn}, input tokens {inputTokens}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            LlmCompletionResult completion;
            try
            {
                completion = await llmAgentService.CompleteAsync(
                    messages,
                    toolDefinitions,
                    requireJsonObject: false,
                    LlmCallPurpose.Executor,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (IsAssistantTailSequenceError(ex))
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "LLM",
                    $"llama.cpp rejected the persisted message tail for task {state.Task.Id}, step {currentStep.Id}. Rebuilding a safe step context and retrying once.",
                    ex,
                    cancellationToken).ConfigureAwait(false);

                messages = await BuildStepMessagesAsync(
                        state,
                        currentStep,
                        activeTools,
                        cancellationToken,
                        emergencyContextMode)
                    .ConfigureAwait(false);
                messages = LlmConversationNormalizer.NormalizeForRequest(
                        messages,
                        BuildStepContinuationInstruction(currentStep, evidence))
                    .ToList();
                inputTokens = await CountTokensSafeAsync(messages, toolDefinitions, cancellationToken).ConfigureAwait(false);

                try
                {
                    completion = await llmAgentService.CompleteAsync(
                        messages,
                        toolDefinitions,
                        requireJsonObject: false,
                        LlmCallPurpose.Executor,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException retryError) when (IsAssistantTailSequenceError(retryError))
                {
                    var blockReason = "llama.cpp rejected the rebuilt conversation because it still contained an invalid assistant-message tail. The step was blocked instead of failing the task.";
                    await logger.WriteAsync(
                        AppLogLevel.Error,
                        "LLM",
                        blockReason,
                        retryError,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.BlockStepAsync(
                        state.Task.Id,
                        currentStep.Id,
                        blockReason,
                        cancellationToken).ConfigureAwait(false);
                    publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
                    return StepLoopOutcome.TaskEnded;
                }
            }
            if (completion.ToolCalls.Count == 0
                && _narratedToolCallRepair.TryCreateSafeToolCall(
                    completion.Content,
                    activeTools,
                    state,
                    currentStep,
                    attemptTracker.Attempts,
                    out var repairedNarratedToolCall))
            {
                completion = completion with
                {
                    ToolCalls = [repairedNarratedToolCall],
                    FinishReason = "tool_calls"
                };
                await logger.WriteAsync(
                    AppLogLevel.Information,
                    "TOOL",
                    $"Auto-repaired an unambiguous narrated read-only/research action into native tool call '{repairedNarratedToolCall.Name}'.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            var toolCallsJson = completion.ToolCalls.Count == 0
                ? null
                : JsonSerializer.Serialize(completion.ToolCalls, AgentJson.Options);
            await stateStore.AppendAgentMessageAsync(
                state.Task.Id,
                state.SessionId,
                MessageRole.Assistant,
                completion.Content,
                toolCallsJson,
                completion.CompletionTokens,
                cancellationToken).ConfigureAwait(false);

            if (completion.ToolCalls.Count == 0
                && _narratedToolCallRepair.TryDetectIntent(completion.Content, activeTools, out var narratedToolName))
            {
                invalidPrimaryResponseRounds++;
                var narrationMessage =
                    $"Model described an invocation of '{narratedToolName}' instead of emitting a native tool call. "
                    + "The tool was not executed. Re-prompting with the available tool definitions.";
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "TOOL",
                    $"{narrationMessage} Round {invalidPrimaryResponseRounds}/{settings.Agent.MaxInvalidPrimaryResponseRounds}. Raw response: {PreviewForLog(completion.Content)}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (invalidPrimaryResponseRounds >= settings.Agent.MaxInvalidPrimaryResponseRounds)
                {
                    var blockReason =
                        $"Model repeatedly described tool '{narratedToolName}' without emitting a native tool call. "
                        + $"The current attempt ended after {invalidPrimaryResponseRounds} consecutive invalid primary responses.";
                    await stateStore.BlockStepAsync(
                        state.Task.Id,
                        currentStep.Id,
                        blockReason,
                        cancellationToken).ConfigureAwait(false);
                    publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
                    return StepLoopOutcome.TaskEnded;
                }

                messages.Add(new ChatMessage("assistant", completion.Content));
                messages.Add(new ChatMessage(
                    "user",
                    _narratedToolCallRepair.BuildNativeToolCallCorrectionInstruction(narratedToolName, evidence)));
                continue;
            }

            if (completion.ToolCalls.Count > 0)
            {
                invalidStructuredDecisionRounds = 0;
                var call = completion.ToolCalls[0];
                if (completion.ToolCalls.Count > 1)
                {
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "TOOL",
                        $"Model returned {completion.ToolCalls.Count} tool calls; only the first is executed to preserve sequential semantics.",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                var descriptor = activeTools.FirstOrDefault(tool =>
                    string.Equals(tool.StableName, call.Name, StringComparison.Ordinal));
                if (descriptor is null)
                {
                    messages.Add(new ChatMessage("user", $"Tool '{call.Name}' is unavailable. Select one tool from the supplied definitions or return a blocked decision."));
                    continue;
                }

                var preparedCall = _toolCallArgumentAdapter.Prepare(call);
                if (preparedCall.ValidationError is not null)
                {
                    invalidPrimaryResponseRounds++;
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "TOOL",
                        $"Rejected invalid tool metaparameters for '{descriptor.StableName}'. Round {invalidPrimaryResponseRounds}/{settings.Agent.MaxInvalidPrimaryResponseRounds}. {preparedCall.ValidationError}",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (invalidPrimaryResponseRounds >= settings.Agent.MaxInvalidPrimaryResponseRounds)
                    {
                        await stateStore.BlockStepAsync(
                            state.Task.Id,
                            currentStep.Id,
                            preparedCall.ValidationError,
                            cancellationToken).ConfigureAwait(false);
                        publish(state.Task.Id, TaskRunStatus.Blocked, preparedCall.ValidationError, state, currentStep.Id);
                        return StepLoopOutcome.TaskEnded;
                    }
                    messages.Add(new ChatMessage("assistant", completion.Content));
                    messages.Add(new ChatMessage("user", preparedCall.ValidationError));
                    continue;
                }

                if (preparedCall.AdaptationMessage is not null)
                {
                    await logger.WriteAsync(
                        AppLogLevel.Information,
                        "TOOL",
                        preparedCall.AdaptationMessage,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                call = preparedCall.Call;
                call = ToolCallNewlineNormalizer.NormalizeFromPriorEvidence(
                    call,
                    attemptTracker.Attempts,
                    out var newlineAdaptationReason);
                if (newlineAdaptationReason is not null)
                {
                    await logger.WriteAsync(
                        AppLogLevel.Information,
                        "TOOL",
                        newlineAdaptationReason,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                var toolCallFingerprint = CreateToolCallFingerprint(descriptor.StableName, call.ArgumentsJson);
                var strategyFingerprint = attemptTracker.CreateStrategyFingerprint(
                    descriptor.StableName,
                    call.ArgumentsJson,
                    attemptTracker.FailedToolCallErrors.TryGetValue(toolCallFingerprint, out var lastToolError)
                        ? lastToolError
                        : null);
                if (attemptTracker.FailedStrategyCounts.TryGetValue(strategyFingerprint, out var repeatedStrategyCount)
                    && repeatedStrategyCount >= settings.Agent.RepeatedIdenticalToolFailureLimit)
                {
                    invalidPrimaryResponseRounds++;
                    var priorError = attemptTracker.FailedStrategyErrors.TryGetValue(strategyFingerprint, out var knownStrategyError)
                        ? knownStrategyError
                        : null;
                    var strategyRejection = "This strategy pattern has already failed repeatedly for the current step. "
                                            + "Do not retry the same operation family against the same artifact/package/API surface. "
                                            + "Change strategy, inspect the real API/workspace state, or revise the plan toward ApiGrounding/minimal compile probe."
                                            + (string.IsNullOrWhiteSpace(priorError) ? string.Empty : $" Previous error cluster: {TruncateForContext(priorError, 1200)}");
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "RECOVERY",
                        $"Rejected repeated failed strategy for task {state.Task.Id}, step {currentStep.Id}. Fingerprint={strategyFingerprint}. Round {invalidPrimaryResponseRounds}/{settings.Agent.MaxInvalidPrimaryResponseRounds}.",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (invalidPrimaryResponseRounds >= settings.Agent.MaxInvalidPrimaryResponseRounds)
                    {
                        var blockReason = $"Model repeated a rejected strategy fingerprint {strategyFingerprint} for {invalidPrimaryResponseRounds} consecutive rounds.";
                        await stateStore.BlockStepAsync(
                            state.Task.Id,
                            currentStep.Id,
                            blockReason,
                            cancellationToken).ConfigureAwait(false);
                        publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
                        return StepLoopOutcome.TaskEnded;
                    }
                    messages.Add(new ChatMessage("assistant", completion.Content));
                    messages.Add(new ChatMessage("user", strategyRejection));
                    continue;
                }

                var guardrailViolation = _toolCallGuardrailEvaluator.Evaluate(new ToolCallGuardrailContext(
                    state,
                    currentStep,
                    descriptor,
                    call.ArgumentsJson,
                    toolCallFingerprint,
                    attemptTracker.Attempts,
                    attemptTracker.FailedToolCallCounts,
                    attemptTracker.FailedToolCallErrors,
                    attemptTracker.FireAndForgetCallCounts,
                    evidence,
                    activeTools,
                    requirementContract,
                    settings.Agent.RepeatedIdenticalToolFailureLimit,
                    projectArtifactState));
                if (guardrailViolation is not null)
                {
                    if (guardrailViolation.RecordFailedToolCall)
                    {
                        attemptTracker.RecordFailed(
                            toolCallFingerprint,
                            strategyFingerprint,
                            guardrailViolation.FailedToolCallError);
                    }
                    invalidPrimaryResponseRounds++;
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "TOOL",
                        $"{guardrailViolation.LogMessage} Rejected round {invalidPrimaryResponseRounds}/{settings.Agent.MaxInvalidPrimaryResponseRounds}.",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (invalidPrimaryResponseRounds >= settings.Agent.MaxInvalidPrimaryResponseRounds)
                    {
                        var blockReason = guardrailViolation.BuildBlockReason(invalidPrimaryResponseRounds);
                        await stateStore.BlockStepAsync(
                            state.Task.Id,
                            currentStep.Id,
                            blockReason,
                            cancellationToken).ConfigureAwait(false);
                        publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
                        return StepLoopOutcome.TaskEnded;
                    }
                    messages.Add(new ChatMessage("assistant", completion.Content));
                    messages.Add(new ChatMessage("user", guardrailViolation.CorrectionInstruction));
                    continue;
                }

                invalidPrimaryResponseRounds = 0;
                var permission = await _toolPermissionCoordinator.ResolveAsync(
                    state.Task.Id,
                    currentStep.Id,
                    descriptor,
                    call.ArgumentsJson,
                    state.Task.WorkspacePath,
                    cancellationToken).ConfigureAwait(false);
                if (permission == ToolPermissionDecision.Deny)
                {
                    var pauseReason = $"User denied permission for tool {descriptor.StableName}.";
                    await stateStore.SetTaskStatusAsync(
                        state.Task.Id,
                        TaskRunStatus.Paused,
                        pauseReason,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.SetTaskRuntimePhaseAsync(
                        state.Task.Id,
                        TaskRuntimePhase.WaitingForUser,
                        pauseReason,
                        cancellationToken).ConfigureAwait(false);
                    publish(state.Task.Id, TaskRunStatus.Paused, pauseReason, state, currentStep.Id);
                    return StepLoopOutcome.TaskEnded;
                }

                if (WebToolQueryLogFormatter.TryFormat(descriptor, call.ArgumentsJson, out var webQueryLog))
                {
                    await logger.WriteAsync(
                        AppLogLevel.Information,
                        "WEB",
                        webQueryLog,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                var pipelineResult = await _toolCallPipeline.ExecuteAsync(
                        state,
                        currentStep,
                        call,
                        activeTools,
                        requirementContract,
                        inputTokens,
                        cancellationToken)
                    .ConfigureAwait(false);
                switch (pipelineResult)
                {
                    case ToolCallPipelineResult.Executed executed:
                        {
                            if (executed.Result.IsError)
                            {
                                var failedStrategyFingerprint = attemptTracker.CreateStrategyFingerprint(
                                    executed.Descriptor.StableName,
                                    call.ArgumentsJson,
                                    executed.Result.ResultForContext);
                                attemptTracker.RecordFailed(
                                    toolCallFingerprint,
                                    failedStrategyFingerprint,
                                    executed.Result.ResultForContext);
                            }
                            else
                            {
                                attemptTracker.ClearToolFailure(toolCallFingerprint);
                                if (ProcessExecutionPolicy.IsFireAndForgetStartProcessTool(executed.Descriptor))
                                {
                                    attemptTracker.RecordSuccessfulFireAndForget(toolCallFingerprint);
                                }
                            }
                            _toolCallArgumentAdapter.ObserveResult(
                                call,
                                executed.Descriptor,
                                executed.Result);
                            await stateStore.AppendAgentMessageAsync(
                                state.Task.Id,
                                state.SessionId,
                                MessageRole.Tool,
                                executed.Result.ResultForContext,
                                JsonSerializer.Serialize(new { externalCallId = call.Id, persistedToolCallId = executed.EvidenceId }, AgentJson.Options),
                                null,
                                cancellationToken).ConfigureAwait(false);

                            evidence.Add(executed.EvidenceId);
                            attemptTracker.Attempts.Add(new ToolAttemptSummary(
                                executed.EvidenceId,
                                currentStep.Id,
                                executed.Descriptor.StableName,
                                call.ArgumentsJson,
                                executed.Result.IsError ? "Failed" : "Completed",
                                executed.Result.IsError ? executed.Result.ResultForContext : null,
                                executed.ArtifactValidation.Accepted ? "Accepted" : "Rejected",
                                executed.Result.ResultForContext));
                            projectArtifactState = await runtimeArtifactRegistry.LoadDotNetProjectStateAsync(
                                    state.Task.Id,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (await TryEscalateBuildApiMismatchAsync(
                                    state,
                                    currentStep,
                                    executed.Descriptor,
                                    call.ArgumentsJson,
                                    executed.Result.ResultForContext,
                                    executed.EvidenceId,
                                    cancellationToken)
                                .ConfigureAwait(false))
                            {
                                return StepLoopOutcome.TaskEnded;
                            }
                            if (!executed.Result.IsError
                                && await TryCompleteDeterministicStepAsync(
                                        state,
                                        currentStep,
                                        MergeToolAttempts(reusableTaskAttempts, attemptTracker.Attempts),
                                        evidence,
                                        inputTokens,
                                        cancellationToken)
                                    .ConfigureAwait(false))
                            {
                                return StepLoopOutcome.StepCompleted;
                            }
                            messages.Add(new ChatMessage(
                                "assistant",
                                completion.Content.Length == 0 ? $"Calling {executed.Descriptor.StableName}." : completion.Content));
                            messages.Add(new ChatMessage(
                                "user",
                                _toolResultContextFormatter.Format(
                                    executed.EvidenceId,
                                    executed.Descriptor,
                                    executed.Result,
                                    executed.TrustLevel,
                                    executed.ArtifactValidation,
                                    preparedCall.ResponseFormat)));
                            publish(
                                state.Task.Id,
                                TaskRunStatus.Running,
                                $"Tool completed: {executed.Descriptor.StableName}",
                                state,
                                currentStep.Id,
                                executed.EvidenceId);
                            continue;
                        }

                    case ToolCallPipelineResult.ServiceFailure failure:
                        var failedServiceStrategyFingerprint = attemptTracker.CreateStrategyFingerprint(
                            failure.Descriptor.StableName,
                            call.ArgumentsJson,
                            failure.Message);
                        attemptTracker.RecordFailed(
                            toolCallFingerprint,
                            failedServiceStrategyFingerprint,
                            failure.Message);
                        attemptTracker.Attempts.Add(new ToolAttemptSummary(
                            failure.EvidenceId,
                            currentStep.Id,
                            failure.Descriptor.StableName,
                            call.ArgumentsJson,
                            "Failed",
                            failure.Message,
                            "Accepted",
                            failure.Message));
                        messages.Add(new ChatMessage(
                            "user",
                            $"TOOL ERROR\nEvidenceId: {failure.EvidenceId}\nTool: {failure.Descriptor.StableName}\n{failure.Message}"));
                        evidence.Add(failure.EvidenceId);
                        if (await TryEscalateBuildApiMismatchAsync(
                                state,
                                currentStep,
                                failure.Descriptor,
                                call.ArgumentsJson,
                                failure.Message,
                                failure.EvidenceId,
                                cancellationToken)
                            .ConfigureAwait(false))
                        {
                            return StepLoopOutcome.TaskEnded;
                        }
                        continue;

                    case ToolCallPipelineResult.ToolUnavailable unavailable:
                        messages.Add(new ChatMessage("user", $"Tool '{unavailable.ToolName}' is unavailable. Select one tool from the supplied definitions or return a blocked decision."));
                        continue;

                    case ToolCallPipelineResult.Rejected rejected:
                        messages.Add(new ChatMessage("user", rejected.PolicyViolation));
                        continue;

                    case ToolCallPipelineResult.PermissionDenied denied:
                        messages.Add(new ChatMessage("user", denied.Reason));
                        continue;
                }
            }

            AgentDecisionResponse decision;
            try
            {
                decision = await _structuredDecisionRepairer.ParseWithRepairAsync(
                        completion.Content,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                invalidPrimaryResponseRounds++;
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "AGENT",
                    $"Primary response rejected for task {state.Task.Id}, step {currentStep.Id}, round {invalidPrimaryResponseRounds}/{settings.Agent.MaxInvalidPrimaryResponseRounds}. {ex.Message} Raw response: {PreviewForLog(completion.Content)}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (invalidPrimaryResponseRounds >= settings.Agent.MaxInvalidPrimaryResponseRounds)
                {
                    var blockReason = $"Model did not return a native tool_call or valid structured decision after {invalidPrimaryResponseRounds} consecutive primary-response rounds. Last validation error: {ex.Message}";
                    await stateStore.BlockStepAsync(
                        state.Task.Id,
                        currentStep.Id,
                        blockReason,
                        cancellationToken).ConfigureAwait(false);
                    publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
                    return StepLoopOutcome.TaskEnded;
                }

                messages.Add(new ChatMessage("assistant", completion.Content));
                messages.Add(new ChatMessage(
                    "user",
                    _decisionRepairPromptBuilder.BuildStrictDecisionInstruction(
                        ex.Message,
                        evidence,
                        DecisionJsonSchemaInstruction)));
                continue;
            }

            invalidPrimaryResponseRounds = 0;
            var transition = await _decisionStateTransitionHandler.HandleAsync(
                    new DecisionTransitionContext(
                        state,
                        currentStep,
                        decision,
                        completion.Content,
                        turn,
                        inputTokens,
                        evidence,
                        activeTools,
                        requirementContract,
                        messages,
                        invalidStructuredDecisionRounds),
                    cancellationToken)
                .ConfigureAwait(false);
            invalidStructuredDecisionRounds = transition.InvalidStructuredDecisionRounds;
            state = transition.State;
            if (transition.Update is not null)
            {
                publishUpdate(transition.Update);
            }
            if (transition.Outcome == DecisionTransitionOutcome.StepCompleted)
            {
                return StepLoopOutcome.StepCompleted;
            }
            if (transition.Outcome == DecisionTransitionOutcome.TaskEnded)
            {
                return StepLoopOutcome.TaskEnded;
            }
        }

        await stateStore.BlockStepAsync(
            state.Task.Id,
            currentStep.Id,
            $"Maximum turns per step ({settings.Agent.MaxTurnsPerStep}) reached.",
            cancellationToken).ConfigureAwait(false);
        publish(state.Task.Id, TaskRunStatus.Blocked, "Maximum turns reached.", state, currentStep.Id);
        return StepLoopOutcome.TaskEnded;
    }

    private async Task<bool> TryEscalateBuildApiMismatchAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        McpToolDescriptor descriptor,
        string argumentsJson,
        string resultText,
        string evidenceId,
        CancellationToken cancellationToken)
    {
        if (!ShouldEscalateBuildApiMismatch(currentStep, descriptor, argumentsJson, resultText))
        {
            return false;
        }

        var compactCompilerOutput = TruncateForContext(resultText, 4000);
        var reason =
            $"Build evidence {evidenceId} reported a dependency/public-API mismatch ({descriptor.StableName}). "
            + "The current implementation must not continue guessing members or signatures. "
            + "Automatic recovery must replace the active segment with authoritative web/API grounding, installed package or assembly inspection (or a successful minimal API compile probe), corrected implementation, build, and invalidated verification stages. "
            + $"Compiler output: {compactCompilerOutput}";

        await stateStore.BlockStepAsync(
            state.Task.Id,
            currentStep.Id,
            reason,
            cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Warning,
            "RECOVERY",
            $"Escalating compiler API mismatch immediately from task {state.Task.Id}, step {currentStep.Id}, evidence {evidenceId}. The build step will not continue with speculative edits.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        publish(
            state.Task.Id,
            TaskRunStatus.Blocked,
            reason,
            state,
            currentStep.Id,
            evidenceId);
        return true;
    }

    internal static bool ShouldEscalateBuildApiMismatch(
        PlanStep currentStep,
        McpToolDescriptor descriptor,
        string argumentsJson,
        string resultText)
    {
        if (new PlanStepKindClassifier().Classify(currentStep) != PlanStepKind.Build
            || !IsBuildExecutionTool(descriptor, argumentsJson))
        {
            return false;
        }

        return new RecoveryCauseClassifier().Classify(resultText)
               == RecoveryCause.DependencyApiMismatch;
    }

    private static bool IsBuildExecutionTool(
        McpToolDescriptor descriptor,
        string argumentsJson)
    {
        if (descriptor.IsReadOnly)
        {
            return false;
        }

        if (ContainsAny(
                descriptor.StableName,
                "dotnet_build",
                "rebuild_dot_net_project",
                "ms_build",
                "msbuild",
                "devenv_build",
                "build_dot_net"))
        {
            return true;
        }

        return ContainsAny(descriptor.StableName, "run_cmd", "run_power_shell")
               && ContainsAny(
                   argumentsJson,
                   "dotnet build",
                   "dotnet msbuild",
                   "msbuild ",
                   "devenv.com",
                   "devenv.exe");
    }

    private async Task<bool> TryBlockCumulativeToolBudgetAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        int persistedToolCallCount,
        CancellationToken cancellationToken)
    {
        if (persistedToolCallCount < settings.Agent.MaxCumulativeToolCallsPerStep)
        {
            return false;
        }

        var blockReason =
            $"Cumulative tool-call budget for the step was reached ({persistedToolCallCount}/{settings.Agent.MaxCumulativeToolCallsPerStep}) across all attempts. "
            + "The step is stalled and another identical turn loop would produce no state change; recovery must change strategy or replace the active segment.";
        await stateStore.BlockStepAsync(
            state.Task.Id,
            currentStep.Id,
            blockReason,
            cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Warning,
            "RECOVERY",
            blockReason,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        publish(state.Task.Id, TaskRunStatus.Blocked, blockReason, state, currentStep.Id);
        return true;
    }

    private static IReadOnlyList<ToolAttemptSummary> MergeToolAttempts(
        IReadOnlyList<ToolAttemptSummary> reusableTaskAttempts,
        IReadOnlyList<ToolAttemptSummary> currentStepAttempts)
        => reusableTaskAttempts
            .Concat(currentStepAttempts)
            .GroupBy(attempt => attempt.Id, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToArray();

    private async Task<bool> TryCompleteDeterministicStepAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        IReadOnlyList<ToolAttemptSummary> attempts,
        IReadOnlyList<string> knownEvidence,
        int contextTokenCount,
        CancellationToken cancellationToken)
    {
        var completion = DeterministicStepCompletionPolicy.Evaluate(currentStep, attempts);
        if (completion is null)
        {
            return false;
        }

        var evidenceRefs = completion.EvidenceIds
            .Where(knownEvidence.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (evidenceRefs.Length != completion.EvidenceIds.Distinct(StringComparer.Ordinal).Count())
        {
            return false;
        }

        var result = new StepResult(
            completion.Summary,
            SuccessCriteriaMet: true,
            evidenceRefs);
        var decision = new AgentDecisionResponse(
            AgentControlDecision.CompleteStep,
            "Runtime completed a deterministic step from persisted objective evidence.",
            result,
            null,
            Array.Empty<MemoryCandidate>());
        var validationError = await _completionEvidenceValidator.ValidateAsync(
                decision,
                knownEvidence,
                state,
                currentStep,
                cancellationToken)
            .ConfigureAwait(false);
        if (validationError is not null)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "AGENT",
                $"Deterministic completion was not applied for task {state.Task.Id}, step {currentStep.Id}: {validationError}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return false;
        }

        await stateStore.CompleteStepAsync(
            state.Task.Id,
            currentStep.Id,
            result,
            Array.Empty<MemoryCandidate>(),
            cancellationToken).ConfigureAwait(false);
        await stateStore.CreateCheckpointAsync(
            state.Task.Id,
            state.SessionId,
            state.Plan.Id,
            currentStep.Id,
            CheckpointKind.StepCompleted,
            new
            {
                source = "deterministic-runtime-postcondition",
                result.Summary,
                result.EvidenceRefs
            },
            contextTokenCount,
            evidenceRefs.LastOrDefault(),
            cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Information,
            "AGENT",
            $"Deterministically completed step {currentStep.Sequence} from persisted postcondition evidence: {string.Join(", ", evidenceRefs)}.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        publish(
            state.Task.Id,
            TaskRunStatus.Running,
            completion.Summary,
            state,
            currentStep.Id,
            evidenceRefs.LastOrDefault());
        return true;
    }

    internal static IReadOnlyList<string> SelectReusableTaskEvidence(
        PlanStep currentStep,
        IReadOnlyList<RollingToolOutcome> outcomes)
    {
        var kind = new PlanStepKindClassifier().Classify(currentStep);
        return outcomes
            .Where(outcome => string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            .Where(outcome => !string.Equals(outcome.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase))
            .Where(outcome => IsReusableForStep(kind, outcome))
            .Select(outcome => outcome.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(kind == PlanStepKind.FinalReport ? 40 : 20)
            .ToArray();
    }

    private static bool IsReusableForStep(PlanStepKind kind, RollingToolOutcome outcome)
    {
        if (kind == PlanStepKind.FinalReport)
        {
            return true;
        }

        var text = outcome.ToolName + " " + outcome.ResultSummary;
        return kind switch
        {
            PlanStepKind.ScaffoldProject => ContainsAny(
                text,
                "create_dot_net_project",
                "inspect_dot_net_project",
                "detect_solution",
                "project scaffold"),
            PlanStepKind.AddDependency => ContainsAny(
                text,
                "nu_get_add_package",
                "nuget_add",
                "package reference",
                "inspect_dot_net_project"),
            PlanStepKind.WebResearch => ContainsAny(
                text,
                "web_research_",
                "web_search_",
                "web_open_url",
                "open_url",
                "search_web",
                "internet"),
            PlanStepKind.DependencyResearch => ContainsAny(
                text,
                "web_",
                "github",
                "search_nu_get",
                "inspect_nu_get_package_api"),
            PlanStepKind.ApiGrounding => ContainsAny(
                text,
                "web_",
                "github",
                "inspect_dot_net_assembly_public_api",
                "inspect_dot_net_assembly_metadata",
                "minimal api compile",
                "minimal compile probe"),
            PlanStepKind.Implement => ContainsAny(
                text,
                "inspect_dot_net_assembly_public_api",
                "inspect_dot_net_assembly_metadata",
                "read_text_file",
                "inspect_dot_net_project",
                "api facts"),
            PlanStepKind.Build => ContainsAny(
                text,
                "write_text_file",
                "replace_text",
                "dotnet_build",
                "build succeeded",
                "build failed"),
            PlanStepKind.RuntimeVerify => ContainsAny(
                text,
                "dotnet_build",
                "managed_process",
                "run_dot_net_project",
                "run_executable",
                "process output"),
            PlanStepKind.ArtifactInspect => ContainsAny(
                text,
                "read_text_file",
                "read_text_range",
                "search_text_in_files",
                "search_files",
                "inspect_dot_net_project",
                "list_directory",
                "artifact"),
            PlanStepKind.Cleanup => ContainsAny(
                text,
                "delete_path",
                "move_path",
                "cleanup",
                "list_directory"),
            _ => false
        };
    }

    private async Task<TaskRequirementContract> LoadRequirementContractAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
        => await _requirementService.LoadOrExtractAsync(state, cancellationToken).ConfigureAwait(false);

    private async Task<List<ChatMessage>> BuildStepMessagesAsync(
        ActiveTaskState state,
        PlanStep currentStep,
        IReadOnlyList<McpToolDescriptor> activeTools,
        CancellationToken cancellationToken,
        bool emergencyMode = false)
        => await _stepPromptBuilder.BuildAsync(
                state,
                currentStep,
                activeTools,
                cancellationToken,
                emergencyMode)
            .ConfigureAwait(false);

    private async Task<string> BuildDurableProgressFingerprintAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
    {
        var history = await stateStore.LoadPlanHistoryAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var artifacts = await stateStore.LoadCurrentArtifactsAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var outcomes = await stateStore.LoadToolOutcomesAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        return AutomaticRecoveryService.BuildStableProgressKey(history, artifacts, outcomes);
    }

    private async Task LogContextBreakdownAsync(
        string taskRunId,
        string stepId,
        string stage,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        int totalTokens,
        int maximumInputTokens,
        CancellationToken cancellationToken)
    {
        var messageCharacters = messages.Sum(message => message.Content.Length);
        var toolCharacters = tools.Sum(tool => tool.Name.Length + tool.Description.Length + tool.InputSchemaJson.Length);
        var allCharacters = Math.Max(1, messageCharacters + toolCharacters);
        var components = messages
            .Select((message, index) =>
            {
                var estimatedTokens = (int)Math.Round(totalTokens * (message.Content.Length / (double)allCharacters));
                return $"m{index + 1}:{DescribeContextComponent(message)}={message.Content.Length}c/~{estimatedTokens}t";
            })
            .Append(
                $"tools({tools.Count})={toolCharacters}c/~{(int)Math.Round(totalTokens * (toolCharacters / (double)allCharacters))}t")
            .ToArray();
        await logger.WriteAsync(
            AppLogLevel.Information,
            "CONTEXT",
            $"Prompt breakdown [{stage}] task={taskRunId}, step={stepId}: total={totalTokens}/{maximumInputTokens} tokens; "
            + string.Join("; ", components),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string DescribeContextComponent(ChatMessage message)
    {
        var firstLine = message.Content
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? message.Role;
        var compact = firstLine.Length <= 36 ? firstLine : firstLine[..36];
        return message.Role + ":" + compact.Replace(' ', '_');
    }

    private async Task<int> ResolveContextSizeAsync(CancellationToken cancellationToken)
        => await _contextWindowManager.ResolveContextSizeAsync(
                llmAgentService,
                logger,
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<int> CountTokensSafeAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        CancellationToken cancellationToken)
        => await _contextWindowManager.CountTokensSafeAsync(
                tokenCounter,
                logger,
                messages,
                tools,
                cancellationToken)
            .ConfigureAwait(false);

    private static string BuildStepContinuationInstruction(
        PlanStep currentStep,
        IReadOnlyCollection<string> knownEvidence)
    {
        var evidenceInstruction = knownEvidence.Count == 0
            ? "No persisted evidence IDs are currently available."
            : "Known persisted evidence IDs: " + string.Join(", ", knownEvidence);
        return $"Resume the current step '{currentStep.Title}' ({currentStep.Id}). "
               + evidenceInstruction
               + " Use one available MCP tool if more evidence is required. Otherwise return exactly one structured decision JSON object matching the step-executor schema.";
    }

    private static bool IsAssistantTailSequenceError(HttpRequestException exception)
        => exception.Message.Contains(
            "Cannot have 2 or more assistant messages at the end of the list",
            StringComparison.OrdinalIgnoreCase);

    private static string CreateToolCallFingerprint(string toolName, string argumentsJson)
    {
        string normalizedArguments;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            normalizedArguments = JsonSerializer.Serialize(document.RootElement, AgentJson.Options);
        }
        catch (JsonException)
        {
            normalizedArguments = argumentsJson.Trim();
        }
        return toolName + "\n" + normalizedArguments;
    }

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }
        return value[..maximumLength] + " [truncated]";
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string PreviewForLog(string value)
    {
        const int maximumLength = 2000;
        var normalized = value
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength] + " [truncated]";
    }
}



