using System.Text.Json;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Planning;

public interface IProgressSnapshotService
{
    Task<RollingProgressSnapshot> BuildAsync(
        TaskRun task,
        IReadOnlyList<PlanSegmentHistory> history,
        int nextSegmentNumber,
        CancellationToken cancellationToken);

    string BuildPlannerSnapshotJson(
        RollingProgressSnapshot snapshot,
        ContextSettings contextSettings,
        bool emergencyMode);
}

public sealed class ProgressSnapshotService(
    IAgentStateStore stateStore,
    IArtifactRegistry artifactRegistry,
    IEvidenceLedgerBuilder ledgerBuilder) : IProgressSnapshotService
{
    public async Task<RollingProgressSnapshot> BuildAsync(
        TaskRun task,
        IReadOnlyList<PlanSegmentHistory> history,
        int nextSegmentNumber,
        CancellationToken cancellationToken)
    {
        var toolOutcomes = await stateStore.LoadToolOutcomesAsync(task.Id, cancellationToken).ConfigureAwait(false);
        var artifacts = await artifactRegistry.LoadCurrentAsync(task.Id, cancellationToken).ConfigureAwait(false);
        var ledger = ledgerBuilder.Build(
            toolOutcomes,
            history.SelectMany(segment => segment.Steps).ToArray(),
            artifacts,
            toolOutcomes.Select(outcome => outcome.Id).ToArray());
        return RollingProgressSnapshotBuilder.Build(task, history, nextSegmentNumber, toolOutcomes, ledger);
    }

    public string BuildPlannerSnapshotJson(
        RollingProgressSnapshot snapshot,
        ContextSettings contextSettings,
        bool emergencyMode)
    {
        var maximumChars = emergencyMode
            ? contextSettings.PlannerEmergencySnapshotMaxChars
            : contextSettings.PlannerSnapshotMaxChars;
        var maximumSteps = emergencyMode ? 6 : 16;
        var maximumTools = emergencyMode ? 8 : 20;
        var maximumIssues = emergencyMode ? 8 : 16;

        var unresolvedTools = snapshot.ToolOutcomes
            .Where(outcome => IsUnresolvedToolStatus(outcome.Status))
            .Reverse()
            .DistinctBy(outcome =>
                outcome.ToolName + "\n" + outcome.Status + "\n"
                + TruncateForContext(outcome.Error ?? outcome.ResultSummary ?? string.Empty, 240))
            .Take(Math.Max(1, maximumTools / 2));
        var recentCompletedTools = snapshot.ToolOutcomes
            .Where(outcome => !IsUnresolvedToolStatus(outcome.Status))
            .Reverse()
            .DistinctBy(outcome => outcome.ToolName + "\n" + outcome.Status)
            .Take(Math.Max(1, maximumTools / 2));
        var selectedTools = unresolvedTools
            .Concat(recentCompletedTools)
            .DistinctBy(outcome => outcome.Id)
            .Take(maximumTools)
            .ToArray();

        object BuildCandidate(int stepLimit, int toolLimit, int issueLimit, int detailLimit)
            => new
            {
                snapshot.TaskRunId,
                originalGoal = TruncateForContext(snapshot.NormalizedGoal, emergencyMode ? 3000 : 6000),
                workspacePath = TruncateForContext(snapshot.WorkspacePath, 1000),
                snapshot.CompletedSegments,
                snapshot.NextSegmentNumber,
                steps = snapshot.Steps.TakeLast(stepLimit).Select(step => new
                {
                    step.SegmentNumber,
                    step.PlanVersion,
                    step.Sequence,
                    title = TruncateForContext(step.Title, Math.Min(600, detailLimit)),
                    objective = TruncateForContext(step.Objective, detailLimit),
                    step.Status,
                    resultSummary = TruncateForContext(step.ResultSummary ?? string.Empty, detailLimit),
                    evidenceRefs = step.EvidenceRefs.TakeLast(emergencyMode ? 4 : 8),
                    error = TruncateForContext(step.Error ?? string.Empty, detailLimit)
                }).ToArray(),
                toolOutcomes = selectedTools.Take(toolLimit).Select(outcome => new
                {
                    outcome.Id,
                    outcome.StepId,
                    outcome.ToolName,
                    outcome.Status,
                    resultSummary = TruncateForContext(outcome.ResultSummary ?? string.Empty, detailLimit),
                    error = TruncateForContext(outcome.Error ?? string.Empty, detailLimit)
                }).ToArray(),
                openIssues = snapshot.OpenIssues.TakeLast(issueLimit)
                    .Select(issue => TruncateForContext(issue, detailLimit))
                    .ToArray(),
                previousNextPlanningHint = TruncateForContext(
                    snapshot.PreviousNextPlanningHint ?? string.Empty,
                    detailLimit),
                omitted = new
                {
                    earlierSteps = Math.Max(0, snapshot.Steps.Count - stepLimit),
                    otherToolOutcomes = Math.Max(0, snapshot.ToolOutcomes.Count - Math.Min(toolLimit, selectedTools.Length)),
                    earlierOpenIssues = Math.Max(0, snapshot.OpenIssues.Count - issueLimit)
                }
            };

        var candidates = new[]
        {
            BuildCandidate(maximumSteps, maximumTools, maximumIssues, emergencyMode ? 500 : 900),
            BuildCandidate(Math.Max(3, maximumSteps / 2), Math.Max(4, maximumTools / 2), Math.Max(4, maximumIssues / 2), emergencyMode ? 280 : 450),
            BuildCandidate(2, 3, 4, 220)
        };
        foreach (var candidate in candidates)
        {
            var json = JsonSerializer.Serialize(candidate, AgentJson.Options);
            if (json.Length <= maximumChars)
            {
                return json;
            }
        }

        var minimalJson = JsonSerializer.Serialize(new
        {
            snapshot.TaskRunId,
            originalGoal = TruncateForContext(snapshot.NormalizedGoal, 1200),
            workspacePath = TruncateForContext(snapshot.WorkspacePath, 500),
            snapshot.CompletedSegments,
            snapshot.NextSegmentNumber,
            latestStep = snapshot.Steps.TakeLast(1).Select(step => new
            {
                step.SegmentNumber,
                step.Sequence,
                title = TruncateForContext(step.Title, 240),
                step.Status,
                resultSummary = TruncateForContext(step.ResultSummary ?? string.Empty, 300),
                error = TruncateForContext(step.Error ?? string.Empty, 300)
            }).FirstOrDefault(),
            openIssues = snapshot.OpenIssues.TakeLast(3)
                .Select(issue => TruncateForContext(issue, 240))
                .ToArray(),
            omittedHistory = true
        }, AgentJson.Options);
        if (minimalJson.Length <= maximumChars)
        {
            return minimalJson;
        }

        throw new InvalidDataException(
            $"Minimal planner snapshot contains {minimalJson.Length} characters and exceeds the configured limit of {maximumChars}.");
    }

    private static bool IsUnresolvedToolStatus(string status)
        => status.Equals("Pending", StringComparison.OrdinalIgnoreCase)
           || status.Equals("Dispatched", StringComparison.OrdinalIgnoreCase)
           || status.Equals("UnknownAfterRestart", StringComparison.OrdinalIgnoreCase)
           || status.Equals("Failed", StringComparison.OrdinalIgnoreCase);

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }

        return value[..maximumLength] + "...";
    }
}

