using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class DeterministicFinalGoalVerifierTests
{
    [Fact]
    public void Verify_CompletesDirectBuildFromVerifiedPersistedEvidence()
    {
        var step = CompletedStep(
            PlanStepKind.Build,
            "Build the project",
            "Build the requested solution.",
            "tool-build",
            workflowMarker: true);
        var state = State(step);
        var buildEvidence = new EvidenceItem(
            "tool-build",
            "LatestSuccessfulBuild",
            "Build succeeded. 0 errors.",
            EvidenceTrustLevel.Verified,
            step.Id,
            "local__dotnet_build");
        var snapshot = Snapshot(
            step,
            new RollingToolOutcome(
                "tool-build",
                step.Id,
                "local__dotnet_build",
                "Completed",
                false,
                true,
                "Build succeeded. 0 errors.",
                null,
                EvidenceTrustLevel.Verified),
            Ledger(buildEvidence));
        var contract = EmptyContract();

        var result = new DeterministicFinalGoalVerifier().Verify(state, snapshot, contract);

        Assert.True(result.Conclusive);
        Assert.NotNull(result.Result);
        Assert.True(result.Result.GoalSatisfied);
        Assert.Empty(result.Result.OpenIssues);
        Assert.Contains("tool-build", result.Result.EvidenceRefs);
    }

    [Fact]
    public void Verify_FallsBackForAgenticPlanEvenWithSuccessfulBuild()
    {
        var step = CompletedStep(
            PlanStepKind.Build,
            "Build the project",
            "Build the requested solution.",
            "tool-build",
            workflowMarker: false);
        var state = State(step);
        var buildEvidence = new EvidenceItem(
            "tool-build",
            "LatestSuccessfulBuild",
            "Build succeeded.",
            EvidenceTrustLevel.Verified,
            step.Id,
            "local__dotnet_build");
        var snapshot = Snapshot(
            step,
            new RollingToolOutcome(
                "tool-build",
                step.Id,
                "local__dotnet_build",
                "Completed",
                false,
                true,
                "Build succeeded.",
                null,
                EvidenceTrustLevel.Verified),
            Ledger(buildEvidence));

        var result = new DeterministicFinalGoalVerifier().Verify(state, snapshot, EmptyContract());

        Assert.False(result.Conclusive);
        Assert.Null(result.Result);
    }

    [Fact]
    public void Verify_FallsBackWhenSemanticOrRuntimeRequirementsRemain()
    {
        var step = CompletedStep(
            PlanStepKind.RuntimeVerify,
            "Run and observe the program",
            "Observe runtime output.",
            "tool-run",
            workflowMarker: true);
        var state = State(step);
        var runtimeEvidence = new EvidenceItem(
            "tool-run",
            "LatestRuntimeObservation",
            "Process output observed.",
            EvidenceTrustLevel.Observed,
            step.Id,
            "local__run_dot_net_project");
        var snapshot = Snapshot(
            step,
            new RollingToolOutcome(
                "tool-run",
                step.Id,
                "local__run_dot_net_project",
                "Completed",
                false,
                true,
                "Runtime process output observed.",
                null,
                EvidenceTrustLevel.Observed),
            Ledger(runtimeObservation: runtimeEvidence));
        var contract = EmptyContract() with
        {
            RuntimeAssertions =
            [
                new RuntimeAssertion(
                    "runtime-one-second-interval",
                    "Values must be sampled every second.",
                    EvidenceTrustLevel.Observed)
            ]
        };

        var result = new DeterministicFinalGoalVerifier().Verify(state, snapshot, contract);

        Assert.False(result.Conclusive);
        Assert.Contains("runtime assertions", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    private static ActiveTaskState State(PlanStep step)
    {
        var task = new TaskRun(
            "task-1",
            "Task",
            "Build solution",
            "Build solution",
            @"C:\Work",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            ActivePlanId: "plan-1",
            ActiveSessionId: "session-1");
        var plan = new Plan(
            "plan-1",
            task.Id,
            1,
            task.OriginalGoal,
            "Active",
            DateTimeOffset.UtcNow,
            SegmentNumber: 1,
            IsFinalSegment: true,
            SegmentGoal: task.OriginalGoal,
            Fingerprint: "build project");
        return new ActiveTaskState(task, plan, [step], "session-1", 1, []);
    }

    private static PlanStep CompletedStep(
        PlanStepKind kind,
        string title,
        string objective,
        string evidenceId,
        bool workflowMarker)
        => new(
            "step-1",
            "plan-1",
            1,
            title,
            objective,
            "[\"Operation succeeds\"]",
            PlanStepStatus.Completed,
            FinishedAt: DateTimeOffset.UtcNow,
            ResultSummary: "Verified successfully.",
            EvidenceJson: $"[\"{evidenceId}\"]",
            StepKind: kind,
            MetadataJson: workflowMarker
                ? "{\"kind\":\"Build\",\"allowedToolPhases\":[\"workflow:DirectWorkflow\"]}"
                : "{\"kind\":\"Build\",\"allowedToolPhases\":[]}");

    private static RollingProgressSnapshot Snapshot(
        PlanStep step,
        RollingToolOutcome outcome,
        EvidenceLedger ledger)
        => new(
            "task-1",
            "Build solution",
            @"C:\Work",
            1,
            2,
            [
                new RollingProgressStep(
                    1,
                    1,
                    1,
                    step.Title,
                    step.Objective,
                    "Completed",
                    step.ResultSummary,
                    [outcome.Id],
                    null)
            ],
            [outcome],
            [],
            null,
            DateTimeOffset.UtcNow,
            ledger);

    private static EvidenceLedger Ledger(
        EvidenceItem? successfulBuild = null,
        EvidenceItem? runtimeObservation = null)
        => new(
            successfulBuild,
            null,
            null,
            runtimeObservation,
            null,
            [],
            [],
            [],
            [],
            [],
            [],
            new string?[] { successfulBuild?.Id, runtimeObservation?.Id }
                .Where(value => value is not null)
                .Cast<string>()
                .ToArray());

    private static TaskRequirementContract EmptyContract()
        => new([], [], [], [], [], ["summary", "evidenceRefs"]);
}
