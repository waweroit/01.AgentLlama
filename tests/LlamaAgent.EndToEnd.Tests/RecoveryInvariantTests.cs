using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Steps;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RecoveryInvariantTests
{
    [Fact]
    public void ApplyPersistedInvariants_RemovesCompletedPrerequisitesAndCurrentApiGrounding()
    {
        var invariants = new RecoveryStateInvariants(
            HasCanonicalProject: true,
            InstalledPackageIds: ["LibreHardwareMonitorLib"],
            HasCurrentExactApiFacts: true,
            HasNewApiMismatchAfterFacts: false);
        var plan = new PlanDraft(
            "Repair CPU monitor",
            [
                new PlanStepDraft("Create project", "Create the console project", ["exists"], PlanStepKind.ScaffoldProject),
                new PlanStepDraft("Add LibreHardwareMonitorLib", "Add LibreHardwareMonitorLib package", ["installed"], PlanStepKind.AddDependency),
                new PlanStepDraft("Inspect API", "Inspect LibreHardwareMonitorLib public API", ["verified"], PlanStepKind.ApiGrounding),
                new PlanStepDraft("Correct implementation", "Implement the corrected CPU reader", ["source updated"], PlanStepKind.Implement),
                new PlanStepDraft("Build", "Build the corrected application", ["build succeeds"], PlanStepKind.Build)
            ],
            SegmentGoal: "Repair CPU monitor",
            IsFinalSegment: false,
            NextPlanningHint: "Run verification");

        var normalized = RecoverySegmentPolicy.ApplyPersistedInvariants(plan, invariants);

        Assert.Equal([PlanStepKind.Implement, PlanStepKind.Build], normalized.Steps.Select(step => step.Kind));
        Assert.Contains("canonical project already exists", normalized.PlanningSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("already installed", normalized.PlanningSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("current exact API facts", normalized.PlanningSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildStateInvariants_RequiresFreshGroundingWhenMismatchIsNewerThanApiFacts()
    {
        var now = DateTimeOffset.UtcNow;
        var projectState = new DotNetProjectArtifactState(
            @"C:\Temp\App",
            @"C:\Temp\App\App.csproj",
            "App",
            "net10.0",
            @"C:\Temp\App\Program.cs",
            [new PackageReferenceArtifactState("LibreHardwareMonitorLib", "0.9.6", ["tool-package"])],
            [],
            [@"C:\NuGet\LibreHardwareMonitorLib.dll"],
            [],
            new NestedProjectArtifactState(false, [], null),
            "source-fingerprint",
            ["tool-package"]);
        var artifacts = new TaskArtifact[]
        {
            new("api", "task", "ApiFacts", @"C:\NuGet\LibreHardwareMonitorLib.dll", "{}", true, now, now),
            new("rejected", "task", "RejectedApiFacts", @"C:\Temp\App\Program.cs", "{}", true, now.AddSeconds(1), now.AddSeconds(1))
        };

        var invariants = RecoverySegmentPolicy.BuildStateInvariants(
            projectState,
            artifacts,
            RecoveryCause.DependencyApiMismatch);

        Assert.True(invariants.HasCanonicalProject);
        Assert.Contains("LibreHardwareMonitorLib", invariants.InstalledPackageIds);
        Assert.True(invariants.HasCurrentExactApiFacts);
        Assert.True(invariants.HasNewApiMismatchAfterFacts);
    }

    [Fact]
    public void PlanningService_RejectsImplementationDisguisedAsApiGrounding()
    {
        var service = new PlanningService();
        var plan = new PlanDraft(
            "Implement CPU monitor",
            [
                new PlanStepDraft(
                    "Implement CPU Temperature Reading Logic",
                    "Write the production source code and modify Program.cs to read temperatures.",
                    ["The implementation is complete."],
                    PlanStepKind.ApiGrounding)
            ],
            SegmentGoal: "Implement CPU monitor",
            IsFinalSegment: true);

        var error = Assert.Throws<InvalidDataException>(() => service.PreparePlanDraft(
            plan,
            1,
            null,
            PlanningMode.RollingHorizon,
            5));

        Assert.Contains("declares kind ApiGrounding", error.Message, StringComparison.Ordinal);
        Assert.Contains("describe Implement", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectReusableTaskEvidence_CarriesExactApiAndWebEvidenceAcrossPlanReplacement()
    {
        var step = new PlanStep(
            "new-step",
            "new-plan",
            1,
            "Verify package API",
            "Inspect the installed assembly public API.",
            "[]",
            PlanStepStatus.Running,
            StepKind: PlanStepKind.ApiGrounding);
        var outcomes = new[]
        {
            new RollingToolOutcome("tool-web", "old-step", "local__web_open_url", "Completed", true, true, "Official docs", null, EvidenceTrustLevel.Observed),
            new RollingToolOutcome("tool-api", "old-step", "local__inspect_dot_net_assembly_public_api", "Completed", true, true, "Exact API facts", null, EvidenceTrustLevel.Verified),
            new RollingToolOutcome("tool-write", "old-step", "local__write_text_file", "Completed", false, false, "Source written", null, EvidenceTrustLevel.Observed),
            new RollingToolOutcome("tool-failed", "old-step", "local__inspect_dot_net_assembly_public_api", "Failed", true, true, null, "failed")
        };

        var evidence = StepExecutor.SelectReusableTaskEvidence(step, outcomes);

        Assert.Equal(["tool-web", "tool-api"], evidence);
    }
}
