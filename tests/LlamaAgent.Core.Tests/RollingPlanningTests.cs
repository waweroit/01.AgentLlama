using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Core.Tests;

public sealed class RollingPlanningTests
{
    [Fact]
    public void Fingerprint_DetectsSubstantiallyRepeatedSegments()
    {
        var first = Draft(
            "Inspect project structure",
            "Read project files and inspect the current structure",
            "Project structure is known");
        var repeated = Draft(
            "Inspect current project structure",
            "Inspect project files to understand the structure",
            "The project structure is known");
        var different = Draft(
            "Build application",
            "Compile the project and collect compiler diagnostics",
            "Build exits with code zero");

        var firstFingerprint = PlanningFingerprint.Create(first);
        var repeatedFingerprint = PlanningFingerprint.Create(repeated);
        var differentFingerprint = PlanningFingerprint.Create(different);

        Assert.True(PlanningFingerprint.Similarity(firstFingerprint, repeatedFingerprint) >= 0.5);
        Assert.True(
            PlanningFingerprint.Similarity(firstFingerprint, repeatedFingerprint)
            > PlanningFingerprint.Similarity(firstFingerprint, differentFingerprint));

        var history = new[]
        {
            Segment(1, firstFingerprint, PlanStepStatus.Completed)
        };
        Assert.Equal(
            1,
            PlanningFingerprint.CountConsecutiveSimilar(repeatedFingerprint, history, threshold: 0.5));
        Assert.Equal(
            0,
            PlanningFingerprint.CountConsecutiveSimilar(differentFingerprint, history, threshold: 0.5));
    }

    [Fact]
    public void ProgressSnapshot_IncludesAllToolOutcomes_AndOnlyUnresolvedFailuresAsOpenIssues()
    {
        var task = new TaskRun(
            "task-1",
            "Rolling test",
            "complete the result",
            "complete the result",
            @"C:\Temp",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow,
            ActivePlanId: "plan-1",
            ActiveSessionId: "session-1");
        var completedSegment = Segment(1, "create result", PlanStepStatus.Completed);
        var completedStepId = completedSegment.Steps[0].Id;
        var outcomes = new[]
        {
            new RollingToolOutcome(
                "tool-failed-resolved",
                completedStepId,
                "local__replace_text",
                "Failed",
                false,
                false,
                null,
                "first edit attempt failed"),
            new RollingToolOutcome(
                "tool-success",
                completedStepId,
                "local__write_text_file",
                "Completed",
                false,
                false,
                "file written",
                null),
            new RollingToolOutcome(
                "tool-unknown",
                null,
                "local__start_process",
                "UnknownAfterRestart",
                false,
                false,
                null,
                "process outcome is unknown")
        };

        var snapshot = RollingProgressSnapshotBuilder.Build(
            task,
            [completedSegment],
            nextSegmentNumber: 2,
            outcomes);

        Assert.Equal(3, snapshot.ToolOutcomes.Count);
        Assert.DoesNotContain(snapshot.OpenIssues, issue => issue.Contains("tool-failed-resolved", StringComparison.Ordinal));
        Assert.Contains(snapshot.OpenIssues, issue => issue.Contains("tool-unknown", StringComparison.Ordinal));
        Assert.Contains("tool-success", snapshot.ToJson(), StringComparison.Ordinal);
    }

    private static PlanDraft Draft(string title, string objective, string criterion)
        => new(
            "goal",
            [new PlanStepDraft(title, objective, [criterion])],
            SegmentGoal: objective,
            IsFinalSegment: false,
            NextPlanningHint: "continue",
            SegmentNumber: 1);

    private static PlanSegmentHistory Segment(
        int segmentNumber,
        string fingerprint,
        PlanStepStatus status)
    {
        var plan = new Plan(
            $"plan-{segmentNumber}",
            "task-1",
            segmentNumber,
            "goal",
            "Active",
            DateTimeOffset.UtcNow,
            SegmentNumber: segmentNumber,
            IsFinalSegment: false,
            SegmentGoal: "segment",
            Fingerprint: fingerprint);
        var evidence = JsonSerializer.Serialize(new[] { $"no-tool:segment-{segmentNumber}" });
        var step = new PlanStep(
            $"step-{segmentNumber}",
            plan.Id,
            1,
            "Inspect project structure",
            "Inspect the current project structure",
            "[\"structure known\"]",
            status,
            ResultSummary: status == PlanStepStatus.Completed ? "completed" : null,
            EvidenceJson: evidence);
        return new PlanSegmentHistory(plan, [step]);
    }
}
