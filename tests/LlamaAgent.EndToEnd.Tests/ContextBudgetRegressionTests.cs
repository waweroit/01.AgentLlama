using System.Text.Json;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class ContextBudgetRegressionTests
{
    [Fact]
    public void EvidenceLedgerContextProjector_DeduplicatesAndBoundsRepeatedApiFacts()
    {
        var repeatedFacts = Enumerable.Range(0, 12)
            .Select(index => new DependencyApiFacts(
                "LibreHardwareMonitorLib",
                "0.9.6",
                Enumerable.Range(0, 40).Select(item => $"LibreHardwareMonitor.Hardware.Type{item}").ToArray(),
                Enumerable.Range(0, 120).Select(item => $"LibreHardwareMonitor.Hardware.Computer.Member{item}(System.String value)").ToArray(),
                [$"tool-api-{index}"]))
            .ToArray();
        var source = new EvidenceLedger(
            LatestSuccessfulBuild: null,
            LatestBuildFailure: new EvidenceItem(
                "tool-build-failure",
                "LatestBuildFailure",
                new string('x', 3000),
                EvidenceTrustLevel.Verified),
            CurrentSourceRevision: null,
            LatestRuntimeObservation: null,
            LatestRuntimeFailure: null,
            VerifiedApiFacts: repeatedFacts,
            PackageResearchFindings: Enumerable.Range(0, 20)
                .Select(index => new PackageResearchFinding(
                    "LibreHardwareMonitorLib",
                    "0.9.6",
                    new string('r', 1000),
                    [$"tool-web-{index}"]))
                .ToArray(),
            RequirementViolations: [],
            RejectedArtifacts: [],
            RejectedStrategies: [],
            OpenIssues: Enumerable.Range(0, 20).Select(index => new string('o', 1000) + index).ToArray(),
            KnownEvidenceIds: Enumerable.Range(0, 200).Select(index => $"tool-{index}").ToArray());
        var step = new PlanStep(
            "step-api",
            "plan-1",
            1,
            "Verify LibreHardwareMonitor Computer Update API",
            "Inspect the installed DLL and establish the exact Computer, IHardware and Update members.",
            "[]",
            PlanStepStatus.Running,
            StepKind: PlanStepKind.ApiGrounding);

        var projected = new EvidenceLedgerContextProjector().Project(source, step, maximumTokenBudget: 2000);
        var json = JsonSerializer.Serialize(projected, AgentJson.Options);

        Assert.True(json.Length <= 4000, $"Projected evidence ledger contained {json.Length} characters.");
        var apiFacts = Assert.Single(projected.VerifiedApiFacts);
        Assert.Equal("LibreHardwareMonitorLib", apiFacts.PackageId);
        Assert.Equal(apiFacts.VerifiedMembers.Count, apiFacts.VerifiedMembers.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(apiFacts.VerifiedMembers.Count <= 24);
        Assert.True(projected.KnownEvidenceIds.Count <= 30);
    }

    [Fact]
    public void EvidenceLedgerContextProjector_RemovesApiFactsFromScaffoldStep()
    {
        var source = new EvidenceLedger(
            null,
            null,
            null,
            null,
            null,
            [new DependencyApiFacts("Package", "1.0", ["Type"], ["Member"], ["tool-api"])],
            [new PackageResearchFinding("Package", "1.0", "research", ["tool-web"])],
            [],
            [],
            [],
            [],
            ["tool-api"]);
        var step = new PlanStep(
            "step-scaffold",
            "plan-1",
            1,
            "Create project",
            "Create the .NET project scaffold.",
            "[]",
            PlanStepStatus.Running,
            StepKind: PlanStepKind.ScaffoldProject);

        var projected = new EvidenceLedgerContextProjector().Project(source, step, 2000);

        Assert.Empty(projected.VerifiedApiFacts);
        Assert.Empty(projected.PackageResearchFindings);
    }

    [Fact]
    public void ArtifactStateContextProjector_BoundsLargeAssemblyAndEvidenceCollections()
    {
        var source = new DotNetProjectArtifactState(
            ProjectDirectory: @"C:\Temp\App",
            ProjectFile: @"C:\Temp\App\App.csproj",
            ProjectName: "App",
            TargetFramework: "net10.0",
            EntrypointPath: @"C:\Temp\App\Program.cs",
            PackageReferences: Enumerable.Range(0, 10)
                .Select(index => new PackageReferenceArtifactState($"Package{index}", "1.0.0", [$"tool-package-{index}"]))
                .ToArray(),
            PackageApiMetadata: Enumerable.Range(0, 10)
                .Select(index => new PackageApiMetadataArtifactState($"Package{index}", "1.0.0", false, [$"tool-metadata-{index}"]))
                .ToArray(),
            ResolvedAssemblyPaths: Enumerable.Range(0, 200)
                .Select(index => $@"C:\Users\test\.nuget\packages\package\1.0\lib\net10.0\Assembly{index}.dll")
                .ToArray(),
            RejectedApiFacts: Enumerable.Range(0, 100)
                .Select(index => new RejectedApiFact($"Missing.Member{index}", "Computer", "CS1061", $"tool-failure-{index}"))
                .ToArray(),
            NestedProject: new NestedProjectArtifactState(false, [], null),
            SourceFingerprint: new string('f', 64),
            EvidenceRefs: Enumerable.Range(0, 200).Select(index => $"tool-{index}").ToArray());

        var projected = new ArtifactStateContextProjector().Project(source, maximumTokenBudget: 2000);
        var json = JsonSerializer.Serialize(projected, AgentJson.Options);

        Assert.True(json.Length <= 4000, $"Projected artifact state contained {json.Length} characters.");
        Assert.True(projected.ResolvedAssemblyPaths.Count <= 20);
        Assert.True(projected.RejectedApiFacts.Count <= 16);
        Assert.True(projected.EvidenceRefs.Count <= 24);
    }
}
