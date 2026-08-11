using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public sealed record RollingHorizonAdvancerCallbacks(
    Func<ActiveTaskState, RollingProgressSnapshot, string?, int, CancellationToken, Task<PlanDraft>> GenerateNextPlanSegmentAsync,
    Func<ActiveTaskState, RollingProgressSnapshot, CancellationToken, Task<FinalGoalAuditResult>> AuditFinalGoalAsync,
    Func<ActiveTaskState, string, CancellationToken, Task> CompleteTaskAsync,
    Func<string, CancellationToken, Task> CaptureMcpSnapshotsAsync,
    Action<TaskExecutionUpdate> Publish);

public interface IRollingHorizonAdvancer
{
    Task<bool> AdvanceAsync(ActiveTaskState state, CancellationToken cancellationToken);
}

public sealed class RollingHorizonAdvancer(
    IAgentStateStore stateStore,
    LlamaAgentSettings settings,
    IAppLogger logger,
    IProgressSnapshotService progressSnapshotService,
    IContextWindowManager contextWindowManager,
    IPlanAntiLoopGuard planAntiLoopGuard,
    RollingHorizonAdvancerCallbacks callbacks) : IRollingHorizonAdvancer
{
    public async Task<bool> AdvanceAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
    {
        var history = await stateStore.LoadPlanHistoryAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        if (history.Count == 0)
        {
            throw new InvalidDataException("Rolling planning history is empty.");
        }

        var nextSegmentNumber = state.Plan.SegmentNumber + 1;
        var snapshot = await progressSnapshotService.BuildAsync(
                state.Task,
                history,
                nextSegmentNumber,
                cancellationToken)
            .ConfigureAwait(false);
        await stateStore.CreateCheckpointAsync(
            state.Task.Id,
            state.SessionId,
            state.Plan.Id,
            null,
            CheckpointKind.PlanSegmentCompleted,
            new
            {
                segmentNumber = state.Plan.SegmentNumber,
                state.Plan.SegmentGoal,
                state.Plan.IsFinalSegment,
                progressSnapshot = snapshot
            },
            state.RecentMessages.Sum(message => message.TokenCount ?? 0),
            null,
            cancellationToken).ConfigureAwait(false);

        FinalGoalAuditResult? finalAudit = null;
        if (state.Plan.IsFinalSegment)
        {
            if (!settings.Agent.FinalGoalAuditEnabled)
            {
                await callbacks.CompleteTaskAsync(
                    state,
                    $"Final rolling segment {state.Plan.SegmentNumber} completed.",
                    cancellationToken).ConfigureAwait(false);
                return true;
            }

            finalAudit = await callbacks.AuditFinalGoalAsync(state, snapshot, cancellationToken).ConfigureAwait(false);
            await stateStore.CreateCheckpointAsync(
                state.Task.Id,
                state.SessionId,
                state.Plan.Id,
                null,
                CheckpointKind.FinalGoalAudit,
                finalAudit,
                state.RecentMessages.Sum(message => message.TokenCount ?? 0),
                finalAudit.EvidenceRefs.LastOrDefault(reference => reference.StartsWith("tool-", StringComparison.Ordinal)),
                cancellationToken).ConfigureAwait(false);

            if (finalAudit.GoalSatisfied && finalAudit.OpenIssues.Count == 0)
            {
                await callbacks.CompleteTaskAsync(state, finalAudit.Summary, cancellationToken).ConfigureAwait(false);
                return true;
            }

            await logger.WriteAsync(
                AppLogLevel.Information,
                "PLAN",
                $"Final audit for task {state.Task.Id} requires another segment. Open issues: {string.Join(" | ", finalAudit.OpenIssues)}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (state.Plan.SegmentNumber >= settings.Agent.RollingHorizonMaxSegments)
        {
            await BlockAtPlanningBoundaryAsync(
                state,
                $"Rolling horizon reached the maximum of {settings.Agent.RollingHorizonMaxSegments} segments without satisfying the final audit.",
                snapshot,
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        var nextHint = finalAudit?.NextPlanningHint
                       ?? (finalAudit?.OpenIssues.Count > 0
                           ? string.Join("; ", finalAudit.OpenIssues)
                           : state.Plan.NextPlanningHint);
        var nextPlan = await callbacks.GenerateNextPlanSegmentAsync(
                state,
                snapshot,
                nextHint,
                nextSegmentNumber,
                cancellationToken)
            .ConfigureAwait(false);

        if (planAntiLoopGuard.IsRepeatedPlan(
                nextPlan,
                history,
                settings.Agent.RollingHorizonRepeatedSegmentLimit))
        {
            await BlockAtPlanningBoundaryAsync(
                state,
                "Planner generated substantially similar consecutive segments without measurable plan change.",
                snapshot,
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        var revisedState = await stateStore.RevisePlanAsync(
                state.Task.Id,
                nextPlan,
                $"Rolling horizon advanced from segment {state.Plan.SegmentNumber} to {nextSegmentNumber}.",
                cancellationToken)
            .ConfigureAwait(false);

        if (settings.Agent.RolloverOnPlanSegment)
        {
            revisedState = await RolloverPlanSegmentAsync(
                    state,
                    revisedState,
                    snapshot,
                    nextPlan,
                    finalAudit,
                    nextSegmentNumber,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await stateStore.CreateCheckpointAsync(
            revisedState.Task.Id,
            revisedState.SessionId,
            revisedState.Plan.Id,
            null,
            CheckpointKind.PlanSegmentPlanned,
            new
            {
                segmentNumber = revisedState.Plan.SegmentNumber,
                revisedState.Plan.SegmentGoal,
                revisedState.Plan.IsFinalSegment,
                revisedState.Plan.NextPlanningHint,
                stepCount = revisedState.Steps.Count,
                progressSnapshot = snapshot
            },
            0,
            null,
            cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Information,
            "PLAN",
            $"Rolling horizon created segment {revisedState.Plan.SegmentNumber}: {revisedState.Plan.SegmentGoal} ({revisedState.Steps.Count} steps, final={revisedState.Plan.IsFinalSegment}).",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        callbacks.Publish(new TaskExecutionUpdate(
            revisedState.Task.Id,
            TaskRunStatus.Running,
            $"Segment {revisedState.Plan.SegmentNumber} planned: {revisedState.Plan.SegmentGoal}",
            revisedState));
        return false;
    }

    private async Task<ActiveTaskState> RolloverPlanSegmentAsync(
        ActiveTaskState previousState,
        ActiveTaskState revisedState,
        RollingProgressSnapshot snapshot,
        PlanDraft nextPlan,
        FinalGoalAuditResult? finalAudit,
        int nextSegmentNumber,
        CancellationToken cancellationToken)
    {
        var compactSnapshot = new
        {
            snapshot.TaskRunId,
            originalGoal = TruncateForContext(snapshot.NormalizedGoal, 4000),
            workspacePath = TruncateForContext(snapshot.WorkspacePath, 1000),
            snapshot.CompletedSegments,
            snapshot.NextSegmentNumber,
            steps = snapshot.Steps.TakeLast(20).Select(step => new
            {
                step.SegmentNumber,
                step.PlanVersion,
                step.Sequence,
                title = TruncateForContext(step.Title, 800),
                objective = TruncateForContext(step.Objective, 1500),
                step.Status,
                resultSummary = TruncateForContext(step.ResultSummary ?? string.Empty, 1500),
                evidenceRefs = step.EvidenceRefs.TakeLast(12),
                error = TruncateForContext(step.Error ?? string.Empty, 1200)
            }),
            toolOutcomes = snapshot.ToolOutcomes.TakeLast(20).Select(outcome => new
            {
                outcome.Id,
                outcome.StepId,
                outcome.ToolName,
                outcome.Status,
                resultSummary = TruncateForContext(outcome.ResultSummary ?? string.Empty, 1200),
                error = TruncateForContext(outcome.Error ?? string.Empty, 1200)
            }),
            openIssues = snapshot.OpenIssues.TakeLast(20).Select(issue => TruncateForContext(issue, 1200)),
            previousNextPlanningHint = TruncateForContext(snapshot.PreviousNextPlanningHint ?? string.Empty, 1500)
        };
        var compactNextPlan = new
        {
            segmentGoal = TruncateForContext(nextPlan.SegmentGoal ?? nextPlan.Goal, 1500),
            nextPlan.IsFinalSegment,
            nextPlanningHint = TruncateForContext(nextPlan.NextPlanningHint ?? string.Empty, 1500),
            steps = nextPlan.Steps.Select(step => new
            {
                title = TruncateForContext(step.Title, 800),
                objective = TruncateForContext(step.Objective, 1500),
                successCriteria = step.SuccessCriteria.Take(10).Select(criterion => TruncateForContext(criterion, 1000))
            })
        };
        var continuationPacketJson = contextWindowManager.SerializeBoundedContinuationPacket(
            new
            {
                kind = "plan-segment-boundary",
                previousSegment = previousState.Plan.SegmentNumber,
                nextSegment = nextSegmentNumber,
                progressSnapshot = compactSnapshot,
                finalAudit = finalAudit is null
                    ? null
                    : new
                    {
                        finalAudit.GoalSatisfied,
                        summary = TruncateForContext(finalAudit.Summary, 2000),
                        openIssues = finalAudit.OpenIssues.Take(20).Select(issue => TruncateForContext(issue, 1200)),
                        evidenceRefs = finalAudit.EvidenceRefs.TakeLast(20),
                        nextPlanningHint = TruncateForContext(finalAudit.NextPlanningHint ?? string.Empty, 1500)
                    },
                nextPlan = compactNextPlan
            },
            new
            {
                kind = "plan-segment-boundary-compact",
                taskRunId = previousState.Task.Id,
                previousSegment = previousState.Plan.SegmentNumber,
                nextSegment = nextSegmentNumber,
                goal = TruncateForContext(previousState.Task.NormalizedGoal, 4000),
                workspace = TruncateForContext(previousState.Task.WorkspacePath, 1000),
                nextPlan = compactNextPlan,
                openIssues = snapshot.OpenIssues.TakeLast(12).Select(issue => TruncateForContext(issue, 1000))
            },
            "plan segment rollover");
        var rollingSummaryJson = JsonSerializer.Serialize(new
        {
            kind = "rolling-horizon-progress",
            snapshot = compactSnapshot,
            finalAudit,
            nextSegmentGoal = compactNextPlan.segmentGoal
        }, AgentJson.Options);
        revisedState = await stateStore.RolloverSessionAsync(
                previousState.Task.Id,
                continuationPacketJson,
                rollingSummaryJson,
                previousState.RecentMessages.Sum(message => message.TokenCount ?? 0),
                "PlanSegment",
                cancellationToken)
            .ConfigureAwait(false);
        await callbacks.CaptureMcpSnapshotsAsync(revisedState.SessionId, cancellationToken).ConfigureAwait(false);
        return revisedState;
    }

    private async Task BlockAtPlanningBoundaryAsync(
        ActiveTaskState state,
        string reason,
        RollingProgressSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await stateStore.SetTaskStatusAsync(state.Task.Id, TaskRunStatus.Blocked, reason, cancellationToken)
            .ConfigureAwait(false);
        await stateStore.CreateCheckpointAsync(
            state.Task.Id,
            state.SessionId,
            state.Plan.Id,
            null,
            CheckpointKind.Failure,
            new { reason, progressSnapshot = snapshot },
            state.RecentMessages.Sum(message => message.TokenCount ?? 0),
            null,
            cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Warning,
            "PLAN",
            $"Task {state.Task.Id} blocked at rolling planning boundary: {reason}",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        callbacks.Publish(new TaskExecutionUpdate(state.Task.Id, TaskRunStatus.Blocked, reason, state));
    }

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }
        return value[..maximumLength] + " [truncated]";
    }
}


