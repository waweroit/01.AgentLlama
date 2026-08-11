using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Decisions;

public enum DecisionTransitionOutcome
{
    ContinueLoop,
    StepCompleted,
    TaskEnded
}

public sealed record DecisionTransitionResult(
    DecisionTransitionOutcome Outcome,
    int InvalidStructuredDecisionRounds,
    ActiveTaskState State,
    TaskExecutionUpdate? Update = null);

public sealed record DecisionTransitionContext(
    ActiveTaskState State,
    PlanStep CurrentStep,
    AgentDecisionResponse Decision,
    string RawResponse,
    int Turn,
    int InputTokens,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<McpToolDescriptor> ActiveTools,
    TaskRequirementContract RequirementContract,
    List<ChatMessage> Messages,
    int InvalidStructuredDecisionRounds);

public interface IDecisionStateTransitionHandler
{
    Task<DecisionTransitionResult> HandleAsync(
        DecisionTransitionContext context,
        CancellationToken cancellationToken);
}

public sealed class DecisionStateTransitionHandler(
    IAgentStateStore stateStore,
    LlamaAgentSettings settings,
    IAppLogger logger,
    IPlanningService planningService,
    IBlockerValidator blockerValidator,
    ICompletionEvidenceValidator completionEvidenceValidator,
    IDecisionRepairPromptBuilder decisionRepairPromptBuilder,
    INarratedToolCallRepair narratedToolCallRepair,
    ITaskCompletionService taskCompletionService) : IDecisionStateTransitionHandler
{
    public async Task<DecisionTransitionResult> HandleAsync(
        DecisionTransitionContext context,
        CancellationToken cancellationToken)
    {
        var state = context.State;
        var currentStep = context.CurrentStep;
        var decision = context.Decision;
        var invalidRounds = context.InvalidStructuredDecisionRounds;

        switch (decision.Decision)
        {
            case AgentControlDecision.Continue:
                {
                    invalidRounds++;
                    var continueNarratedTool = narratedToolCallRepair.TryDetectIntent(
                        decision.Message,
                        context.ActiveTools,
                        out var continueNarratedToolName);
                    var noOpContinueError = continueNarratedTool
                        ? $"decision=continue described tool '{continueNarratedToolName}' but did not emit a native tool_call, so the tool was not executed."
                        : decision.StepResult is not null
                        ? "decision=continue must not include stepResult because it does not complete a step or change task state. If the success criteria are met, return decision=complete_step with the same evidence; if more work is needed, emit one native tool_call instead of a JSON continue decision."
                        : "A continue decision without a native tool call, plan revision, completion, or blocker does not change task state.";
                    var noOpContinueInstruction = continueNarratedTool
                        ? narratedToolCallRepair.BuildNativeToolCallCorrectionInstruction(continueNarratedToolName, context.Evidence)
                        : noOpContinueError
                          + " On the next response, either call one available tool to make progress, complete the step with evidence, revise the plan, or return blocked with a concrete blocker.";
                    return await RejectSemanticDecisionAsync(
                            context,
                            noOpContinueError,
                            noOpContinueInstruction,
                            "continue",
                            invalidRounds,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

            case AgentControlDecision.CompleteStep:
                {
                    var completionError = await GetCompletionValidationErrorAsync(context, cancellationToken)
                        .ConfigureAwait(false);
                    if (completionError is not null)
                    {
                        invalidRounds++;
                        return await RejectSemanticDecisionAsync(
                                context,
                                completionError,
                                decisionRepairPromptBuilder.BuildEvidenceRepairInstruction(completionError, context.Evidence),
                                "complete_step",
                                invalidRounds,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await stateStore.CompleteStepAsync(
                        state.Task.Id,
                        currentStep.Id,
                        decision.StepResult!,
                        decision.MemoryCandidates,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.CreateCheckpointAsync(
                        state.Task.Id,
                        state.SessionId,
                        state.Plan.Id,
                        currentStep.Id,
                        CheckpointKind.StepCompleted,
                        new { decision.Message, decision.StepResult, turn = context.Turn },
                        context.InputTokens,
                        context.Evidence.LastOrDefault(),
                        cancellationToken).ConfigureAwait(false);
                    return WithUpdate(
                        DecisionTransitionOutcome.StepCompleted,
                        0,
                        state,
                        state.Task.Status,
                        decision.Message,
                        currentStep.Id);
                }

            case AgentControlDecision.RevisePlan:
                {
                    PlanDraft? revisedDraft = null;
                    string? revisionError = null;
                    if (decision.PlanRevision is null)
                    {
                        revisionError = "revise_plan requires a non-null planRevision object.";
                    }
                    else
                    {
                        try
                        {
                            revisedDraft = PreparePlanDraft(
                                decision.PlanRevision,
                                state.Plan.SegmentNumber,
                                state.Plan.ProgressSnapshotJson);
                            revisionError = planningService.GetConstraintValidationError(
                                context.RequirementContract,
                                revisedDraft);
                        }
                        catch (InvalidDataException ex)
                        {
                            revisionError = ex.Message;
                        }
                    }

                    if (revisionError is not null || revisedDraft is null)
                    {
                        invalidRounds++;
                        var validationError = revisionError ?? "revise_plan did not include a valid replacement plan.";
                        return await RejectSemanticDecisionAsync(
                                context,
                                validationError,
                                BuildPlanRevisionRepairInstruction(validationError, state),
                                "revise_plan",
                                invalidRounds,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    var revisedState = await stateStore.RevisePlanAsync(
                        state.Task.Id,
                        revisedDraft,
                        decision.Message,
                        cancellationToken).ConfigureAwait(false);
                    return WithUpdate(
                        DecisionTransitionOutcome.StepCompleted,
                        0,
                        revisedState,
                        TaskRunStatus.Running,
                        "Plan revised.");
                }

            case AgentControlDecision.Blocked:
                {
                    var blockerError = blockerValidator.Validate(decision, context.Evidence);
                    if (blockerError is not null)
                    {
                        invalidRounds++;
                        return await RejectSemanticDecisionAsync(
                                context,
                                blockerError,
                                decisionRepairPromptBuilder.BuildBlockingRepairInstruction(blockerError, context.Evidence),
                                "blocked",
                                invalidRounds,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (string.Equals(decision.Blocker!.Type, "external_input_required", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(decision.Blocker.Type, "permission_denied", StringComparison.OrdinalIgnoreCase))
                    {
                        var persistedPauseReason = string.Equals(
                            decision.Blocker.Type,
                            "external_input_required",
                            StringComparison.OrdinalIgnoreCase)
                            ? "external_input_required: " + decision.Message
                            : decision.Message;
                        await stateStore.SetTaskStatusAsync(
                            state.Task.Id,
                            TaskRunStatus.Paused,
                            persistedPauseReason,
                            cancellationToken).ConfigureAwait(false);
                        await stateStore.CreateCheckpointAsync(
                            state.Task.Id,
                            state.SessionId,
                            state.Plan.Id,
                            currentStep.Id,
                            CheckpointKind.Failure,
                            new { decision.Message, decision.Blocker, waitingForUser = true, turn = context.Turn },
                            context.InputTokens,
                            decision.Blocker.EvidenceRefs.LastOrDefault(),
                            cancellationToken).ConfigureAwait(false);
                        return WithUpdate(
                            DecisionTransitionOutcome.TaskEnded,
                            0,
                            state,
                            TaskRunStatus.Paused,
                            decision.Message,
                            currentStep.Id);
                    }

                    await stateStore.BlockStepAsync(state.Task.Id, currentStep.Id, decision.Message, cancellationToken)
                        .ConfigureAwait(false);
                    return WithUpdate(
                        DecisionTransitionOutcome.TaskEnded,
                        0,
                        state,
                        TaskRunStatus.Blocked,
                        decision.Message,
                        currentStep.Id);
                }

            case AgentControlDecision.CompleteTask:
                {
                    var finalCompletionError = await GetCompletionValidationErrorAsync(context, cancellationToken)
                        .ConfigureAwait(false);
                    if (finalCompletionError is not null)
                    {
                        invalidRounds++;
                        return await RejectSemanticDecisionAsync(
                                context,
                                finalCompletionError,
                                decisionRepairPromptBuilder.BuildEvidenceRepairInstruction(finalCompletionError, context.Evidence),
                                "complete_task",
                                invalidRounds,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await stateStore.CompleteStepAsync(
                        state.Task.Id,
                        currentStep.Id,
                        decision.StepResult!,
                        decision.MemoryCandidates,
                        cancellationToken).ConfigureAwait(false);
                    var completedState = await stateStore.LoadActiveTaskAsync(state.Task.Id, cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidDataException("Task state disappeared before final completion validation.");
                    var remainingSteps = completedState.Steps
                        .Where(step => step.Status != PlanStepStatus.Completed)
                        .ToArray();
                    if (remainingSteps.Length > 0)
                    {
                        await logger.WriteAsync(
                            AppLogLevel.Warning,
                            "AGENT",
                            $"Model requested complete_task with {remainingSteps.Length} plan steps remaining; current step was completed and execution continues.",
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        return new DecisionTransitionResult(
                            DecisionTransitionOutcome.StepCompleted,
                            0,
                            completedState);
                    }

                    if (settings.Agent.PlanningMode == PlanningMode.RollingHorizon)
                    {
                        await logger.WriteAsync(
                            AppLogLevel.Information,
                            "PLAN",
                            $"Model requested complete_task at the end of segment {completedState.Plan.SegmentNumber}; runtime will perform the rolling boundary audit before completing the task.",
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        return new DecisionTransitionResult(
                            DecisionTransitionOutcome.StepCompleted,
                            0,
                            completedState);
                    }

                    var completionUpdate = await taskCompletionService.CompleteAsync(completedState, decision.Message, cancellationToken)
                        .ConfigureAwait(false);
                    return new DecisionTransitionResult(
                        DecisionTransitionOutcome.TaskEnded,
                        0,
                        completedState,
                        completionUpdate);
                }

            case AgentControlDecision.FailTask:
                {
                    var failureBlockerError = blockerValidator.Validate(decision, context.Evidence);
                    if (failureBlockerError is not null)
                    {
                        invalidRounds++;
                        return await RejectSemanticDecisionAsync(
                                context,
                                failureBlockerError,
                                decisionRepairPromptBuilder.BuildBlockingRepairInstruction(failureBlockerError, context.Evidence),
                                "fail_task",
                                invalidRounds,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    await stateStore.SetTaskStatusAsync(
                        state.Task.Id,
                        TaskRunStatus.Failed,
                        decision.Message,
                        cancellationToken).ConfigureAwait(false);
                    await stateStore.CreateCheckpointAsync(
                        state.Task.Id,
                        state.SessionId,
                        state.Plan.Id,
                        currentStep.Id,
                        CheckpointKind.Failure,
                        new { decision.Message, decision.Blocker, turn = context.Turn },
                        context.InputTokens,
                        context.Evidence.LastOrDefault(),
                        cancellationToken).ConfigureAwait(false);
                    return WithUpdate(
                        DecisionTransitionOutcome.TaskEnded,
                        0,
                        state,
                        TaskRunStatus.Failed,
                        decision.Message,
                        currentStep.Id);
                }

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private async Task<string?> GetCompletionValidationErrorAsync(
        DecisionTransitionContext context,
        CancellationToken cancellationToken)
        => await completionEvidenceValidator.ValidateAsync(
                context.Decision,
                context.Evidence,
                context.State,
                context.CurrentStep,
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<DecisionTransitionResult> RejectSemanticDecisionAsync(
        DecisionTransitionContext context,
        string validationError,
        string correctionInstruction,
        string decisionKind,
        int invalidRound,
        CancellationToken cancellationToken)
    {
        var state = context.State;
        var currentStep = context.CurrentStep;
        await logger.WriteAsync(
            AppLogLevel.Warning,
            "AGENT",
            $"{decisionKind} decision rejected for task {state.Task.Id}, step {currentStep.Id}, round {invalidRound}/{settings.Agent.MaxInvalidStructuredDecisionRounds}: {validationError}. Raw response: {PreviewForLog(context.RawResponse)}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (invalidRound >= settings.Agent.MaxInvalidStructuredDecisionRounds)
        {
            var blockReason =
                $"Model did not return a valid {decisionKind} decision after {invalidRound} consecutive invalid decision rounds. "
                + $"Last validation error: {validationError}";
            await stateStore.BlockStepAsync(
                state.Task.Id,
                currentStep.Id,
                blockReason,
                cancellationToken).ConfigureAwait(false);
            if (settings.Agent.AutomaticRecoveryEnabled)
            {
                return new DecisionTransitionResult(
                    DecisionTransitionOutcome.TaskEnded,
                    invalidRound,
                    state);
            }

            return WithUpdate(
                DecisionTransitionOutcome.TaskEnded,
                invalidRound,
                state,
                TaskRunStatus.Blocked,
                blockReason,
                currentStep.Id);
        }

        context.Messages.Add(new ChatMessage("assistant", context.RawResponse));
        context.Messages.Add(new ChatMessage("user", correctionInstruction));
        return new DecisionTransitionResult(DecisionTransitionOutcome.ContinueLoop, invalidRound, state);
    }

    private PlanDraft PreparePlanDraft(
        PlanDraft draft,
        int expectedSegmentNumber,
        string? progressSnapshotJson)
        => planningService.PreparePlanDraft(
            draft,
            expectedSegmentNumber,
            progressSnapshotJson,
            settings.Agent.PlanningMode,
            settings.Agent.RollingHorizonMaxSteps);

    private string BuildPlanRevisionRepairInstruction(
        string validationError,
        ActiveTaskState state)
    {
        var maximumSteps = settings.Agent.PlanningMode == PlanningMode.RollingHorizon
            ? settings.Agent.RollingHorizonMaxSteps
            : 20;
        return decisionRepairPromptBuilder.BuildPlanRevisionRepairInstruction(
            validationError,
            state.Task.NormalizedGoal,
            state.Plan.SegmentNumber,
            maximumSteps);
    }

    private static DecisionTransitionResult WithUpdate(
        DecisionTransitionOutcome outcome,
        int invalidRounds,
        ActiveTaskState state,
        TaskRunStatus status,
        string message,
        string? stepId = null)
        => new(
            outcome,
            invalidRounds,
            state,
            new TaskExecutionUpdate(
                state.Task.Id,
                status,
                message,
                state,
                stepId));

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

