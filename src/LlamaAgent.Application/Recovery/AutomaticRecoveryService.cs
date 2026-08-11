using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Recovery;

public sealed record AutomaticRecoveryRequest(
    string TaskRunId,
    string Reason,
    string? StepId,
    bool ForceReplan,
    int RecoveryAttempt);

public sealed record AutomaticRecoveryCallbacks(
    Func<ActiveTaskState, RollingProgressSnapshot, string, int, CancellationToken, Task<PlanDraft>> GenerateNextPlanSegmentAsync,
    Func<ActiveTaskState, CancellationToken, Task<PlanDraft>> GenerateFullPlanAsync,
    Func<string, CancellationToken, Task> CaptureMcpSnapshotsAsync,
    Action<TaskExecutionUpdate> Publish);

public interface IAutomaticRecoveryService
{
    Task<string> BuildProgressKeyAsync(ActiveTaskState state, CancellationToken cancellationToken);

    Task RecoverAsync(AutomaticRecoveryRequest request, CancellationToken cancellationToken);
}

public sealed class AutomaticRecoveryService(
    IAgentStateStore stateStore,
    LlamaAgentSettings settings,
    IAppLogger logger,
    IRecoveryManager recoveryManager,
    IProgressSnapshotService progressSnapshotService,
    IContextWindowManager contextWindowManager,
    AutomaticRecoveryCallbacks callbacks) : IAutomaticRecoveryService
{
    public async Task<string> BuildProgressKeyAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var history = await stateStore.LoadPlanHistoryAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var artifacts = await stateStore.LoadCurrentArtifactsAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var toolOutcomes = await stateStore.LoadToolOutcomesAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        return BuildStableProgressKey(history, artifacts, toolOutcomes);
    }

    internal static string BuildStableProgressKey(
        IReadOnlyList<PlanSegmentHistory> history,
        IReadOnlyList<TaskArtifact> artifacts)
        => BuildStableProgressKey(history, artifacts, []);

    internal static string BuildStableProgressKey(
        IReadOnlyList<PlanSegmentHistory> history,
        IReadOnlyList<TaskArtifact> artifacts,
        IReadOnlyList<RollingToolOutcome> toolOutcomes)
    {
        var planState = history
            .Select(segment => string.Join(
                '|',
                "plan",
                NormalizeProgressText(segment.Plan.Fingerprint ?? string.Empty),
                NormalizeProgressText(segment.Plan.SegmentGoal ?? string.Empty)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var completedWork = history
            .SelectMany(segment => segment.Steps)
            .Where(step => step.Status == PlanStepStatus.Completed)
            .Select(step => string.Join(
                '|',
                "completed",
                step.StepKind,
                NormalizeProgressText(step.Title),
                NormalizeProgressText(step.Objective),
                NormalizeProgressText(step.ResultSummary ?? string.Empty),
                NormalizeProgressText(step.EvidenceJson ?? string.Empty)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var artifactState = artifacts
            .Where(artifact => artifact.IsCurrent)
            .Select(artifact => string.Join(
                '|',
                "artifact",
                artifact.ArtifactType.ToLowerInvariant(),
                artifact.CanonicalPath.ToLowerInvariant(),
                NormalizeArtifactMetadata(artifact.MetadataJson)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var toolState = toolOutcomes
            .Where(outcome => string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(outcome.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .Select(outcome => string.Join(
                '|',
                "tool",
                NormalizeProgressText(outcome.ToolName),
                outcome.Status.ToLowerInvariant(),
                NormalizeProgressText(outcome.ResultSummary ?? string.Empty),
                NormalizeProgressText(outcome.Error ?? string.Empty),
                outcome.TrustLevel,
                NormalizeProgressText(outcome.ArtifactValidation)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var payload = string.Join(
            '\n',
            planState
                .Concat(completedWork)
                .Concat(artifactState)
                .Concat(toolState)
                .OrderBy(value => value, StringComparer.Ordinal));
        return Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)))
            .ToLowerInvariant();
    }

    public async Task RecoverAsync(
        AutomaticRecoveryRequest request,
        CancellationToken cancellationToken)
    {
        var state = await stateStore.LoadActiveTaskAsync(request.TaskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"Task '{request.TaskRunId}' is unavailable during automatic recovery.");
        if (state.Task.Status is TaskRunStatus.Completed or TaskRunStatus.Cancelled or TaskRunStatus.Paused or TaskRunStatus.PausedNeedsReview)
        {
            return;
        }

        var currentStep = request.StepId is { Length: > 0 } explicitStepId
            ? state.Steps.FirstOrDefault(step => string.Equals(step.Id, explicitStepId, StringComparison.Ordinal))
              ?? FindRecoveryStep(state)
            : FindRecoveryStep(state);
        var reason = string.IsNullOrWhiteSpace(request.Reason)
            ? state.Task.FailureReason ?? currentStep?.LastError ?? "Automatic recovery requested."
            : request.Reason;
        var recoveryPlan = recoveryManager.BuildPlan(state, currentStep, reason);
        IReadOnlyList<PlanSegmentHistory>? recoveryHistory = null;
        RollingProgressSnapshot? recoverySnapshot = null;

        // Build failures frequently reach recovery through a repeated-tool or repeated-strategy wrapper.
        // Inspect the persisted compiler output before deciding whether this is merely a local retry.
        // This allows a concrete dependency/type/member/signature mismatch to trigger API grounding on
        // the first recovery cycle instead of waiting for several failed recovery sessions.
        if (currentStep is not null
            && new PlanStepKindClassifier().Classify(currentStep) == PlanStepKind.Build
            && recoveryPlan.Cause is RecoveryCause.CompilerFailure
                or RecoveryCause.RepeatedToolFailure
                or RecoveryCause.RepeatedStrategyFailure
                or RecoveryCause.Unknown)
        {
            recoveryHistory = await stateStore.LoadPlanHistoryAsync(request.TaskRunId, cancellationToken).ConfigureAwait(false);
            if (recoveryHistory.Count > 0)
            {
                recoverySnapshot = await progressSnapshotService.BuildAsync(
                        state.Task,
                        recoveryHistory,
                        state.Plan.SegmentNumber,
                        cancellationToken)
                    .ConfigureAwait(false);
                var refinedCause = RecoverySegmentPolicy.RefineCauseFromEvidence(
                    recoveryPlan.Cause,
                    currentStep,
                    recoverySnapshot);
                if (refinedCause != recoveryPlan.Cause)
                {
                    var originalCause = recoveryPlan.Cause;
                    recoveryPlan = recoveryManager.BuildPlan(state, currentStep, reason, refinedCause);
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "RECOVERY",
                        $"Recovery cause for task {request.TaskRunId} was refined from {originalCause} to {refinedCause} before retry selection using persisted compiler/tool outcomes.",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await stateStore.SetTaskRuntimePhaseAsync(
            request.TaskRunId,
            recoveryPlan.Phase,
            reason,
            cancellationToken).ConfigureAwait(false);
        var reachedReplanThreshold = request.RecoveryAttempt >= settings.Agent.AutomaticRecoveryReplanAfterAttempts
                                     || currentStep?.AttemptCount >= settings.Agent.MaxStepAttempts;
        var canEscalateAfterRepeatedLocalFailure = recoveryPlan.Cause is RecoveryCause.CompilerFailure
            or RecoveryCause.RepeatedToolFailure
            or RecoveryCause.Unknown;
        var canReplanForCause = recoveryPlan.ShouldReplan
                                || request.ForceReplan
                                || currentStep is null
                                || (canEscalateAfterRepeatedLocalFailure && reachedReplanThreshold);
        var requiresImmediateStrategyShift = RequiresImmediateStrategyShift(recoveryPlan.Cause);
        var forceReplan = canReplanForCause
                          && (request.ForceReplan
                              || currentStep is null
                              || requiresImmediateStrategyShift
                              || reachedReplanThreshold);
        var recoveryInstruction = recoveryPlan.Instruction + Environment.NewLine + RecoveryPromptBuilder.BuildAutomaticInstruction(reason, currentStep);

        if (forceReplan)
        {
            var history = recoveryHistory
                          ?? await stateStore.LoadPlanHistoryAsync(request.TaskRunId, cancellationToken).ConfigureAwait(false);
            if (history.Count == 0)
            {
                throw new InvalidDataException("Automatic recovery cannot replan because plan history is empty.");
            }

            var snapshot = recoverySnapshot
                           ?? await progressSnapshotService.BuildAsync(
                                   state.Task,
                                   history,
                                   state.Plan.SegmentNumber,
                                   cancellationToken)
                               .ConfigureAwait(false);
            var originalCause = recoveryPlan.Cause;
            var refinedCause = RecoverySegmentPolicy.RefineCauseFromEvidence(
                originalCause,
                currentStep,
                snapshot);
            if (refinedCause != originalCause)
            {
                recoveryPlan = recoveryManager.BuildPlan(state, currentStep, reason, refinedCause);
                recoveryInstruction = recoveryPlan.Instruction
                                      + Environment.NewLine
                                      + RecoveryPromptBuilder.BuildAutomaticInstruction(reason, currentStep);
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "RECOVERY",
                    $"Recovery cause for task {request.TaskRunId} was refined from {originalCause} to {refinedCause} using persisted compiler/tool outcomes.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            var currentArtifacts = await stateStore.LoadCurrentArtifactsAsync(
                    request.TaskRunId,
                    cancellationToken)
                .ConfigureAwait(false);
            var projectState = await new ArtifactRegistry(stateStore)
                .LoadDotNetProjectStateAsync(request.TaskRunId, cancellationToken)
                .ConfigureAwait(false);
            var recoveryInvariants = RecoverySegmentPolicy.BuildStateInvariants(
                projectState,
                currentArtifacts,
                recoveryPlan.Cause);
            snapshot = RecoverySegmentPolicy.PrepareSnapshot(
                state,
                snapshot,
                recoveryPlan.Cause,
                reason);
            PlanDraft replacementPlan;
            if (settings.Agent.PlanningMode == PlanningMode.RollingHorizon)
            {
                var segmentRecoveryInstruction = RecoverySegmentPolicy.BuildPlanningInstruction(
                    state,
                    currentStep,
                    recoveryPlan.Cause,
                    reason);
                var recoveryHint = $"""
                    AUTOMATIC RECOVERY ATTEMPT {request.RecoveryAttempt}.
                    The previous strategy did not finish the task.
                    Failure or stall reason: {reason}
                    Recovery next action: {recoveryInstruction}
                    Replace the current segment with a materially different executable strategy.
                    Do not repeat completed external actions unless the recovery snapshot explicitly marks them InvalidatedByRecovery.
                    Reuse persisted evidence only where it remains logically valid after the failure.
                    Prefer inspecting the real workspace state before writing again.

                    {segmentRecoveryInstruction}
                    """;
                replacementPlan = await callbacks.GenerateNextPlanSegmentAsync(
                        state,
                        snapshot,
                        recoveryHint,
                        state.Plan.SegmentNumber,
                        cancellationToken)
                    .ConfigureAwait(false);

                var validationIssues = RecoverySegmentPolicy.ValidateReplacementPlan(
                        state,
                        replacementPlan,
                        recoveryPlan.Cause)
                    .Concat(RecoverySegmentPolicy.ValidatePersistedInvariants(
                        replacementPlan,
                        recoveryInvariants))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (validationIssues.Length > 0)
                {
                    var correctiveHint = recoveryHint
                                         + Environment.NewLine
                                         + "THE PREVIOUS RECOVERY PLAN CANDIDATE WAS REJECTED BY THE RUNTIME CONTRACT:"
                                         + Environment.NewLine
                                         + string.Join(Environment.NewLine, validationIssues.Select(issue => "- " + issue))
                                         + Environment.NewLine
                                         + "Generate the replacement active segment again and satisfy every listed contract requirement.";
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "RECOVERY",
                        $"Recovery plan candidate for task {request.TaskRunId} violated the segment recovery contract: {string.Join(" | ", validationIssues)}",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    replacementPlan = await callbacks.GenerateNextPlanSegmentAsync(
                            state,
                            snapshot,
                            correctiveHint,
                            state.Plan.SegmentNumber,
                            cancellationToken)
                        .ConfigureAwait(false);
                    validationIssues = RecoverySegmentPolicy.ValidateReplacementPlan(
                            state,
                            replacementPlan,
                            recoveryPlan.Cause)
                        .Concat(RecoverySegmentPolicy.ValidatePersistedInvariants(
                            replacementPlan,
                            recoveryInvariants))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }

                if (validationIssues.Length > 0)
                {
                    replacementPlan = RecoverySegmentPolicy.NormalizeReplacementPlan(
                        state,
                        replacementPlan,
                        recoveryPlan.Cause,
                        reason);
                    await logger.WriteAsync(
                        AppLogLevel.Warning,
                        "RECOVERY",
                        $"Recovery plan for task {request.TaskRunId} remained incomplete after planner retry and was normalized to the required grounding -> implementation -> build -> verification sequence.",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                replacementPlan = await callbacks.GenerateFullPlanAsync(state, cancellationToken)
                    .ConfigureAwait(false);
                replacementPlan = RecoverySegmentPolicy.NormalizeReplacementPlan(
                    state,
                    replacementPlan,
                    recoveryPlan.Cause,
                    reason);
            }

            replacementPlan = RecoverySegmentPolicy.ApplyPersistedInvariants(
                replacementPlan,
                recoveryInvariants);

            if (IsRepeatedRecoveryPlan(
                    replacementPlan,
                    history,
                    settings.Agent.AutomaticRecoveryRepeatedPlanLimit))
            {
                var repeatedPlanReason =
                    $"Recovery planner produced {settings.Agent.AutomaticRecoveryRepeatedPlanLimit} consecutive semantically equivalent replacement plans without measurable completed work or artifact progress. "
                    + "The task was paused instead of creating another equivalent plan with fresh step IDs.";
                await stateStore.CreateTaskReviewRequestAsync(
                    request.TaskRunId,
                    currentStep?.Id,
                    RecoveryCause.RepeatedStrategyFailure.ToString(),
                    repeatedPlanReason,
                    TaskReviewAction.RevisePlanWithGuidance,
                    [
                        TaskReviewAction.ApplyGuidanceAndResume,
                        TaskReviewAction.RevisePlanWithGuidance,
                        TaskReviewAction.ResumeUnchanged,
                        TaskReviewAction.CancelTask
                    ],
                    requiredInput: true,
                    cancellationToken).ConfigureAwait(false);
                await stateStore.SetTaskStatusAsync(
                    request.TaskRunId,
                    TaskRunStatus.PausedNeedsReview,
                    repeatedPlanReason,
                    cancellationToken).ConfigureAwait(false);
                await stateStore.SetTaskRuntimePhaseAsync(
                    request.TaskRunId,
                    TaskRuntimePhase.WaitingForUser,
                    repeatedPlanReason,
                    cancellationToken).ConfigureAwait(false);
                await logger.WriteAsync(
                    AppLogLevel.Error,
                    "RECOVERY",
                    repeatedPlanReason,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                callbacks.Publish(new TaskExecutionUpdate(
                    request.TaskRunId,
                    TaskRunStatus.PausedNeedsReview,
                    repeatedPlanReason,
                    state,
                    currentStep?.Id));
                return;
            }

            state = await stateStore.RevisePlanAsync(
                    request.TaskRunId,
                    replacementPlan,
                    $"Automatic recovery attempt {request.RecoveryAttempt}: {reason}",
                    cancellationToken)
                .ConfigureAwait(false);
            currentStep = FindRecoveryStep(state);
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "RECOVERY",
                $"Task {request.TaskRunId} replaced its active plan during automatic recovery attempt {request.RecoveryAttempt}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (currentStep is not null)
        {
            await stateStore.SetStepRunningAsync(request.TaskRunId, currentStep.Id, cancellationToken).ConfigureAwait(false);
            state = await stateStore.LoadActiveTaskAsync(request.TaskRunId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException($"Task '{request.TaskRunId}' disappeared while reactivating step {currentStep.Id}.");
            currentStep = state.Steps.Single(step => step.Id == currentStep.Id);
        }

        recoveryPlan = recoveryManager.BuildPlan(state, currentStep, reason, recoveryPlan.Cause);
        recoveryInstruction = recoveryPlan.Instruction
                              + Environment.NewLine
                              + RecoveryPromptBuilder.BuildAutomaticInstruction(reason, currentStep);

        var taskOutcomes = await stateStore.LoadToolOutcomesAsync(request.TaskRunId, cancellationToken).ConfigureAwait(false);
        var currentStepEvidence = currentStep is null
            ? Array.Empty<string>()
            : (await stateStore.LoadKnownEvidenceIdsAsync(request.TaskRunId, currentStep.Id, cancellationToken).ConfigureAwait(false))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        var evidence = taskOutcomes
            .Select(outcome => outcome.Id)
            .Concat(currentStepEvidence)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(40)
            .ToArray();
        var recentToolOutcomes = taskOutcomes
            .TakeLast(12)
            .Select(outcome => new
            {
                outcome.Id,
                outcome.StepId,
                outcome.ToolName,
                outcome.Status,
                resultSummary = TruncateForContext(outcome.ResultSummary ?? string.Empty, 600),
                error = TruncateForContext(outcome.Error ?? string.Empty, 600)
            })
            .ToArray();
        var compactReason = TruncateForContext(reason, 2000);
        var compactGoal = TruncateForContext(state.Task.NormalizedGoal, 4000);
        var compactWorkspace = TruncateForContext(state.Task.WorkspacePath, 1000);
        var compactInstruction = TruncateForContext(recoveryInstruction, 6000);
        var compactStep = currentStep is null
            ? null
            : new
            {
                currentStep.Id,
                currentStep.Sequence,
                title = TruncateForContext(currentStep.Title, 1000),
                objective = TruncateForContext(currentStep.Objective, 2000),
                successCriteriaJson = TruncateForContext(currentStep.SuccessCriteriaJson, 3000),
                currentStep.AttemptCount
            };
        var continuationPacketJson = contextWindowManager.SerializeBoundedContinuationPacket(
            new
            {
                kind = "automatic-recovery",
                taskRunId = request.TaskRunId,
                attempt = request.RecoveryAttempt,
                recoveryCause = recoveryPlan.Cause.ToString(),
                runtimePhase = recoveryPlan.Phase.ToString(),
                reason = compactReason,
                forceReplan,
                goal = compactGoal,
                workspace = compactWorkspace,
                planVersion = state.Plan.Version,
                segmentNumber = state.Plan.SegmentNumber,
                currentStep = compactStep,
                evidence = evidence.TakeLast(20),
                recentToolOutcomes,
                instruction = recoveryInstruction
            },
            new
            {
                kind = "automatic-recovery-compact",
                taskRunId = request.TaskRunId,
                attempt = request.RecoveryAttempt,
                recoveryCause = recoveryPlan.Cause.ToString(),
                runtimePhase = recoveryPlan.Phase.ToString(),
                reason = compactReason,
                goal = compactGoal,
                workspace = compactWorkspace,
                planVersion = state.Plan.Version,
                segmentNumber = state.Plan.SegmentNumber,
                currentStepId = currentStep?.Id,
                currentStepObjective = TruncateForContext(currentStep?.Objective ?? string.Empty, 2000),
                evidence = evidence.TakeLast(20),
                recentToolOutcomes,
                instruction = compactInstruction
            },
            "automatic recovery");
        var rollingSummaryJson = JsonSerializer.Serialize(new
        {
            kind = "automatic-recovery-summary",
            goal = compactGoal,
            reason = compactReason,
            recoveryCause = recoveryPlan.Cause.ToString(),
            runtimePhase = recoveryPlan.Phase.ToString(),
            request.RecoveryAttempt,
            planVersion = state.Plan.Version,
            segmentNumber = state.Plan.SegmentNumber,
            currentStepId = currentStep?.Id,
            evidence = evidence.TakeLast(20),
            recentToolOutcomes,
            instruction = compactInstruction
        }, AgentJson.Options);

        state = await stateStore.RolloverSessionAsync(
                request.TaskRunId,
                continuationPacketJson,
                rollingSummaryJson,
                state.RecentMessages.Sum(message => message.TokenCount ?? 0),
                "ErrorRecovery",
                cancellationToken)
            .ConfigureAwait(false);
        await callbacks.CaptureMcpSnapshotsAsync(state.SessionId, cancellationToken).ConfigureAwait(false);
        await stateStore.CreateCheckpointAsync(
            request.TaskRunId,
            state.SessionId,
            state.Plan.Id,
            currentStep?.Id,
            CheckpointKind.Recovery,
            new
            {
                automatic = true,
                attempt = request.RecoveryAttempt,
                recoveryCause = recoveryPlan.Cause.ToString(),
                runtimePhase = recoveryPlan.Phase.ToString(),
                reason,
                forceReplan,
                sessionId = state.SessionId,
                currentStepId = currentStep?.Id,
                evidence
            },
            0,
            evidence.LastOrDefault(),
            cancellationToken).ConfigureAwait(false);
        await stateStore.SetTaskStatusAsync(request.TaskRunId, TaskRunStatus.Running, null, cancellationToken)
            .ConfigureAwait(false);
        if (recoveryPlan.Phase is TaskRuntimePhase.WaitingForLlm or TaskRuntimePhase.WaitingForMcp)
        {
            await stateStore.SetTaskRuntimePhaseAsync(request.TaskRunId, recoveryPlan.Phase, reason, cancellationToken)
                .ConfigureAwait(false);
        }
        await logger.WriteAsync(
            AppLogLevel.Information,
            "RECOVERY",
            $"Automatic recovery attempt {request.RecoveryAttempt} completed for task {request.TaskRunId}; execution continues in session {state.SessionSequence}.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        callbacks.Publish(new TaskExecutionUpdate(
            request.TaskRunId,
            TaskRunStatus.Running,
            $"Automatic recovery completed; continuing task in session {state.SessionSequence}.",
            state,
            currentStep?.Id));
    }

    public static PlanStep? FindRecoveryStep(ActiveTaskState state)
        => state.Steps.FirstOrDefault(step =>
            step.Status is PlanStepStatus.Running
                or PlanStepStatus.Ready
                or PlanStepStatus.Pending
                or PlanStepStatus.Blocked
                or PlanStepStatus.Failed);

    internal static bool RequiresImmediateStrategyShift(RecoveryCause cause)
        => cause is RecoveryCause.DependencyApiMismatch
            or RecoveryCause.RepeatedNoOp;

    internal static bool IsRepeatedRecoveryPlan(
        PlanDraft candidate,
        IReadOnlyList<PlanSegmentHistory> history,
        int maximumConsecutiveMatches)
    {
        if (new PlanAntiLoopGuard().IsRepeatedPlan(candidate, history, maximumConsecutiveMatches))
        {
            return true;
        }

        var classifier = new PlanStepKindClassifier();
        var candidateSequence = string.Join(
            '>',
            candidate.Steps.Select(step => classifier.Classify(step).ToString()));
        var matching = 0;
        foreach (var segment in history.OrderByDescending(item => item.Plan.Version))
        {
            var segmentSequence = string.Join(
                '>',
                segment.Steps.OrderBy(step => step.Sequence).Select(step => classifier.Classify(step).ToString()));
            if (!string.Equals(candidateSequence, segmentSequence, StringComparison.Ordinal))
            {
                break;
            }
            matching++;
        }

        return matching >= maximumConsecutiveMatches;
    }

    private static string NormalizeProgressText(string value)
        => string.Join(
            ' ',
            value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Trim()
            .ToLowerInvariant();

    private static string NormalizeArtifactMetadata(string metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var fragments = new List<string>();
            FlattenMetadata(document.RootElement, string.Empty, fragments);
            return string.Join(';', fragments.OrderBy(value => value, StringComparer.Ordinal));
        }
        catch (JsonException)
        {
            return NormalizeProgressText(metadataJson);
        }
    }

    private static void FlattenMetadata(
        JsonElement element,
        string path,
        ICollection<string> fragments)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsVolatileProgressMetadata(property.Name))
                    {
                        continue;
                    }
                    var childPath = path.Length == 0 ? property.Name : path + "." + property.Name;
                    FlattenMetadata(property.Value, childPath, fragments);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    FlattenMetadata(item, path, fragments);
                }
                break;
            case JsonValueKind.String:
                fragments.Add(path.ToLowerInvariant() + "=" + NormalizeProgressText(element.GetString() ?? string.Empty));
                break;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                fragments.Add(path.ToLowerInvariant() + "=" + element.GetRawText().ToLowerInvariant());
                break;
        }
    }

    private static bool IsVolatileProgressMetadata(string propertyName)
        => propertyName.Equals("evidenceRefs", StringComparison.OrdinalIgnoreCase)
           || propertyName.Equals("evidenceRef", StringComparison.OrdinalIgnoreCase)
           || propertyName.Equals("tool", StringComparison.OrdinalIgnoreCase)
           || propertyName.Equals("requestedAt", StringComparison.OrdinalIgnoreCase)
           || propertyName.Equals("createdAt", StringComparison.OrdinalIgnoreCase)
           || propertyName.Equals("updatedAt", StringComparison.OrdinalIgnoreCase)
           || propertyName.Equals("durationMs", StringComparison.OrdinalIgnoreCase);

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }
        return value[..maximumLength] + " [truncated]";
    }
}

