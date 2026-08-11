using System.Text.Json;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Steps;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class Test2RecoveryRegressionTests
{
    [Theory]
    [InlineData("Build failed: error CS0117: 'HardwareType' does not contain a definition for 'CPU'")]
    [InlineData("Build failed: error CS0535: 'Visitor' does not implement interface member 'IVisitor.VisitComputer(IComputer)'")]
    [InlineData("Build failed: error CS0115: no suitable method found to override")]
    [InlineData("Build failed: error CS0534: type does not implement inherited abstract member")]
    [InlineData("Build failed: error CS0738: type does not implement interface member because the return type does not match")]
    [InlineData("Repeated tool failure while building: error CS0117: type does not contain a definition for the requested enum member")]
    public void RecoveryCauseClassifier_TreatsConcreteApiShapeErrorsAsDependencyMismatch(string error)
    {
        var cause = new RecoveryCauseClassifier().Classify(error);

        Assert.Equal(RecoveryCause.DependencyApiMismatch, cause);
        Assert.True(RecoveryCauseClassifier.ShouldReplan(cause));
    }

    [Fact]
    public void RecoveryCauseClassifier_LeavesPureAccessModifierFailureAsLocalCompilerFailure()
    {
        var cause = new RecoveryCauseClassifier().Classify(
            "Build failed: error CS0122: 'Program._sensors' is inaccessible due to its protection level");

        Assert.Equal(RecoveryCause.CompilerFailure, cause);
    }

    [Theory]
    [InlineData("error CS0115: no suitable method found to override")]
    [InlineData("error CS0117: type does not contain a definition for the requested member")]
    [InlineData("error CS0534: type does not implement inherited abstract member")]
    [InlineData("error CS0535: type does not implement interface member")]
    [InlineData("error CS0738: interface member return type does not match")]
    public void StepExecutor_EscalatesBuildApiMismatchImmediately(string compilerOutput)
    {
        var shouldEscalate = StepExecutor.ShouldEscalateBuildApiMismatch(
            NewStep("step-build", "plan-1", PlanStepKind.Build, PlanStepStatus.Running),
            NewTool("local__dotnet_build", isReadOnly: false),
            """{"targetPath":"C:\\Work\\App\\App.csproj"}""",
            "Build FAILED. " + compilerOutput);

        Assert.True(shouldEscalate);
    }

    [Fact]
    public void StepExecutor_DoesNotEscalateSyntaxFailureAsApiMismatch()
    {
        var shouldEscalate = StepExecutor.ShouldEscalateBuildApiMismatch(
            NewStep("step-build", "plan-1", PlanStepKind.Build, PlanStepStatus.Running),
            NewTool("local__dotnet_build", isReadOnly: false),
            """{"targetPath":"C:\\Work\\App\\App.csproj"}""",
            "Build FAILED. error CS1002: ; expected");

        Assert.False(shouldEscalate);
    }

    [Fact]
    public void StepExecutor_DoesNotTreatReadOnlyBuildLogInspectionAsBuildExecution()
    {
        var shouldEscalate = StepExecutor.ShouldEscalateBuildApiMismatch(
            NewStep("step-build", "plan-1", PlanStepKind.Build, PlanStepStatus.Running),
            NewTool("local__read_text_file", isReadOnly: true),
            """{"path":"C:\\Work\\build.log"}""",
            "Build FAILED. error CS0117: type does not contain a definition for member");

        Assert.False(shouldEscalate);
    }

    [Fact]
    public void StepExecutor_EscalatesSemanticallyClassifiedGenericBuildStep()
    {
        var genericBuild = NewStep(
            "step-build",
            "plan-1",
            PlanStepKind.Generic,
            PlanStepStatus.Running,
            title: "Build the corrected application") with
        {
            Objective = "Compile the canonical .NET project and capture compiler output."
        };

        var shouldEscalate = StepExecutor.ShouldEscalateBuildApiMismatch(
            genericBuild,
            NewTool("local__dotnet_build", isReadOnly: false),
            """{"targetPath":"C:\\Work\\App\\App.csproj"}""",
            "Build FAILED. error CS0535: type does not implement interface member");

        Assert.True(shouldEscalate);
    }

    [Fact]
    public void PlanStepKindClassifier_ClassifiesCurrentFileInspectionAsArtifactInspect()
    {
        var kind = PlanStepKindClassifier.ClassifyText(
            "Inspect current Program.cs content",
            "Read the current source file before applying a correction.");

        Assert.Equal(PlanStepKind.ArtifactInspect, kind);
    }

    [Fact]
    public void PlanStepKindClassifier_PrioritizesAssemblyApiInspectionOverGenericArtifactInspection()
    {
        var kind = PlanStepKindClassifier.ClassifyText(
            "Inspect assembly public API",
            "Inspect types, interface members, enum values and method signatures in the dependency assembly.");

        Assert.Equal(PlanStepKind.ApiGrounding, kind);
    }

    [Fact]
    public void PlanStepKindClassifier_PrioritizesMinimalApiCompileProbeOverBroadBuildRule()
    {
        var kind = PlanStepKindClassifier.ClassifyText(
            "Ground the failing public API",
            "Inspect the installed assembly and compile a minimal API probe before production edits.");

        Assert.Equal(PlanStepKind.ApiGrounding, kind);
    }

    [Fact]
    public void DependencyResearchPolicy_TreatsGenericMinimalApiProbeAsResearchGrounding()
    {
        var step = NewStep(
            "step-api",
            "plan-1",
            PlanStepKind.Generic,
            PlanStepStatus.Running,
            title: "Ground the failing public API") with
        {
            Objective = "Inspect the installed assembly and compile a minimal API probe before implementation."
        };

        Assert.True(new DependencyResearchPolicy().IsResearchStep(NewState(), step));
    }

    [Fact]
    public void StableRecoveryProgressKey_DoesNotChangeOnlyBecausePlanIdAndStepIdsChanged()
    {
        var first = new PlanSegmentHistory(
            NewPlan("plan-a", 3),
            [NewStep("step-a", "plan-a", PlanStepKind.Implement, PlanStepStatus.Blocked)]);
        var second = new PlanSegmentHistory(
            NewPlan("plan-b", 4),
            [NewStep("step-b", "plan-b", PlanStepKind.Implement, PlanStepStatus.Blocked)]);
        var artifact = NewArtifact(
            "artifact-source",
            "SourceFile",
            @"C:\Work\App\Program.cs",
            """{"tool":"local__write_text_file","evidenceRefs":["tool-1"],"extension":".cs"}""");

        var firstKey = AutomaticRecoveryService.BuildStableProgressKey([first], [artifact]);
        var secondKey = AutomaticRecoveryService.BuildStableProgressKey([first, second], [artifact with
        {
            MetadataJson = """{"tool":"local__write_text_file","evidenceRefs":["tool-2"],"extension":".cs"}""",
            UpdatedAt = artifact.UpdatedAt.AddMinutes(5)
        }]);

        Assert.Equal(firstKey, secondKey);
    }

    [Fact]
    public void StableRecoveryProgressKey_ChangesAfterEvidenceValidatedStepCompletion()
    {
        var blocked = new PlanSegmentHistory(
            NewPlan("plan-a", 3),
            [NewStep("step-a", "plan-a", PlanStepKind.Implement, PlanStepStatus.Blocked)]);
        var completed = new PlanSegmentHistory(
            NewPlan("plan-b", 4),
            [NewStep(
                "step-b",
                "plan-b",
                PlanStepKind.ApiGrounding,
                PlanStepStatus.Completed,
                "Verified concrete interface members and enum values from the package API.")]);

        var before = AutomaticRecoveryService.BuildStableProgressKey([blocked], []);
        var after = AutomaticRecoveryService.BuildStableProgressKey([blocked, completed], []);

        Assert.NotEqual(before, after);
    }

    [Fact]
    public void RecoveryPlanAntiLoop_DetectsEquivalentPlansDespiteNewIdsAndWording()
    {
        var history = new[]
        {
            new PlanSegmentHistory(
                NewPlan("plan-a", 4),
                [
                    NewStep("a1", "plan-a", PlanStepKind.Implement, PlanStepStatus.Blocked, title: "Fix current source"),
                    NewStep("a2", "plan-a", PlanStepKind.Build, PlanStepStatus.Pending, title: "Compile project")
                ]),
            new PlanSegmentHistory(
                NewPlan("plan-b", 5),
                [
                    NewStep("b1", "plan-b", PlanStepKind.Implement, PlanStepStatus.Blocked, title: "Rewrite Program.cs"),
                    NewStep("b2", "plan-b", PlanStepKind.Build, PlanStepStatus.Pending, title: "Build corrected app")
                ])
        };
        var candidate = NewDraft(
            new PlanStepDraft("Correct implementation", "Modify the source.", ["Source is corrected"], PlanStepKind.Implement),
            new PlanStepDraft("Build", "Compile the application.", ["Build succeeds"], PlanStepKind.Build));

        Assert.True(AutomaticRecoveryService.IsRepeatedRecoveryPlan(candidate, history, 2));
    }

    [Fact]
    public void RecoveryPlanAntiLoop_AllowsMaterialApiGroundingStrategyShift()
    {
        var history = new[]
        {
            new PlanSegmentHistory(
                NewPlan("plan-a", 4),
                [
                    NewStep("a1", "plan-a", PlanStepKind.Implement, PlanStepStatus.Blocked),
                    NewStep("a2", "plan-a", PlanStepKind.Build, PlanStepStatus.Pending)
                ]),
            new PlanSegmentHistory(
                NewPlan("plan-b", 5),
                [
                    NewStep("b1", "plan-b", PlanStepKind.Implement, PlanStepStatus.Blocked),
                    NewStep("b2", "plan-b", PlanStepKind.Build, PlanStepStatus.Pending)
                ])
        };
        var candidate = NewDraft(
            new PlanStepDraft("Ground dependency API", "Inspect official docs and assembly API.", ["Exact members verified"], PlanStepKind.ApiGrounding),
            new PlanStepDraft("Correct implementation", "Modify the source.", ["Source is corrected"], PlanStepKind.Implement),
            new PlanStepDraft("Build", "Compile the application.", ["Build succeeds"], PlanStepKind.Build));

        Assert.False(AutomaticRecoveryService.IsRepeatedRecoveryPlan(candidate, history, 2));
    }

    [Fact]
    public void RecoveryApiGrounding_RejectsWebOnlyEvidenceWithoutPackageOrAssemblyInspection()
    {
        var policy = new DependencyResearchPolicy();
        var step = NewStep(
            "step-api",
            "plan-1",
            PlanStepKind.ApiGrounding,
            PlanStepStatus.Running,
            title: "Ground failing API");
        step = step with
        {
            Objective = RecoverySegmentPolicy.RequiredWebGroundingMarker
                        + ". Verify official API documentation and the installed package API.",
            SuccessCriteriaJson = "[\"Web source opened\",\"Package API inspected\"]"
        };
        var web = new RollingToolOutcome(
            "tool-web",
            step.Id,
            "local__web_open_url",
            "Completed",
            true,
            true,
            "Official example: using Contoso.SensorSdk; var reader = new SensorReader();",
            null,
            EvidenceTrustLevel.Observed);

        var error = policy.GetCompletionValidationError(NewState(), step, [web]);

        Assert.NotNull(error);
        Assert.Contains("exact inspection", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecoveryApiGrounding_AcceptsAuthoritativeWebAndExactAssemblyInspectionEvidence()
    {
        var policy = new DependencyResearchPolicy();
        var step = NewStep(
            "step-api",
            "plan-1",
            PlanStepKind.ApiGrounding,
            PlanStepStatus.Running,
            title: "Ground failing API");
        step = step with
        {
            Objective = RecoverySegmentPolicy.RequiredWebGroundingMarker
                        + ". Verify official API documentation and the real installed assembly public API.",
            SuccessCriteriaJson = "[\"Web source opened\",\"Exact assembly API inspected\"]"
        };
        var web = new RollingToolOutcome(
            "tool-web",
            step.Id,
            "local__web_open_url",
            "Completed",
            true,
            true,
            "Official example: using Contoso.SensorSdk; var reader = new SensorReader();",
            null,
            EvidenceTrustLevel.Observed);
        var assemblyApi = new RollingToolOutcome(
            "tool-api",
            step.Id,
            "local__inspect_dot_net_assembly_public_api",
            "Completed",
            true,
            true,
            "{\"isManaged\":true,\"assembly\":{\"name\":\"Contoso.SensorSdk\"},\"inspection\":{\"totalMatchingTypes\":2},\"types\":[{\"fullName\":\"Contoso.IVisitor\",\"kind\":\"Interface\",\"members\":[{\"memberKind\":\"Method\",\"signature\":\"void VisitComputer(IComputer computer)\"}]}]}",
            null,
            EvidenceTrustLevel.Verified);

        var error = policy.GetCompletionValidationError(NewState(), step, [web, assemblyApi]);

        Assert.Null(error);
    }

    [Fact]
    public void RecoverySegmentValidation_RejectsGroundingPlanThatMentionsWebButOmitsApiInspection()
    {
        var candidate = NewDraft(
            new PlanStepDraft(
                "Research official API documentation",
                RecoverySegmentPolicy.RequiredWebGroundingMarker + ". Search the web and open authoritative documentation.",
                ["Official web evidence is persisted."],
                PlanStepKind.ApiGrounding),
            new PlanStepDraft("Correct implementation", "Update source code.", ["Source is corrected."], PlanStepKind.Implement),
            new PlanStepDraft("Build", "Compile the project.", ["Build succeeds."], PlanStepKind.Build));

        var issues = RecoverySegmentPolicy.ValidateReplacementPlan(
            NewState(),
            candidate,
            RecoveryCause.DependencyApiMismatch);

        Assert.Contains(issues, issue => issue.Contains("real installed assembly", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NarratedToolCallRepair_ConvertsReadBackNarrationUsingLastSuccessfulWritePath()
    {
        var repair = new NarratedToolCallRepair();
        var tools = new[]
        {
            NewTool("local__read_text_file", isReadOnly: true),
            NewTool("local__write_text_file", isReadOnly: false)
        };
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-write",
                "step-1",
                "local__write_text_file",
                """{"path":"C:\\Work\\App\\Program.cs","content":"updated code"}""",
                "Completed",
                null,
                "Accepted",
                "Wrote Program.cs")
        };

        var repaired = repair.TryCreateSafeToolCall(
            "I've written the Program.cs file. Let me verify it was written correctly by reading it back.",
            tools,
            NewState(),
            NewStep("step-1", "plan-1", PlanStepKind.Implement, PlanStepStatus.Running),
            attempts,
            out var call);

        Assert.True(repaired);
        Assert.Equal("local__read_text_file", call.Name);
        using var arguments = JsonDocument.Parse(call.ArgumentsJson);
        Assert.Equal(@"C:\Work\App\Program.cs", arguments.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void ToolSelector_PrioritizesPackageAndAssemblyInspectionForApiGrounding()
    {
        var selector = new ToolSelector();
        var tools = new[]
        {
            NewTool("local__server_info", true),
            NewTool("local__list_managed_processes", true),
            NewTool("local__inspect_nu_get_package_api", true),
            NewTool("local__inspect_dot_net_assembly_public_api", true),
            NewTool("local__inspect_dot_net_assembly_metadata", true),
            NewTool("local__web_search_duck_duck_go", true)
        };
        var selected = selector.SelectRelevantTools(
            NewState(),
            NewStep("step-api", "plan-1", PlanStepKind.ApiGrounding, PlanStepStatus.Running),
            tools);

        Assert.Contains(selected, tool => tool.StableName == "local__inspect_nu_get_package_api");
        Assert.Contains(selected, tool => tool.StableName == "local__inspect_dot_net_assembly_public_api");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__server_info");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__list_managed_processes");
    }

    [Fact]
    public void ToolSelector_ReservesWebAndApiInspectorSlotsWhenCatalogIsCrowded()
    {
        var selector = new ToolSelector();
        var webTools = Enumerable.Range(1, 30)
            .Select(index => NewTool($"local__web_search_provider_{index}", true));
        var tools = webTools
            .Append(NewTool("local__inspect_dot_net_assembly_public_api", true))
            .Append(NewTool("local__server_info", true))
            .ToArray();

        var selected = selector.SelectRelevantTools(
            NewState(),
            NewStep("step-api", "plan-1", PlanStepKind.ApiGrounding, PlanStepStatus.Running),
            tools);

        Assert.Contains(selected, tool => tool.StableName.StartsWith("local__web_search_provider_", StringComparison.Ordinal));
        Assert.Contains(selected, tool => tool.StableName == "local__inspect_dot_net_assembly_public_api");
        Assert.True(selected.Count <= selector.DetermineToolSchemaBudget(
            NewState(),
            NewStep("step-api", "plan-1", PlanStepKind.ApiGrounding, PlanStepStatus.Running)));
    }

    [Fact]
    public void ToolSelector_UsesBuildToolsForSemanticallyClassifiedGenericBuildStep()
    {
        var selector = new ToolSelector();
        var genericBuild = NewStep(
            "step-build",
            "plan-1",
            PlanStepKind.Generic,
            PlanStepStatus.Running,
            title: "Compile and build the corrected project") with
        {
            Objective = "Run dotnet build and capture compiler evidence."
        };
        var tools = new[]
        {
            NewTool("local__server_info", true),
            NewTool("local__dotnet_build", false),
            NewTool("local__read_text_file", true)
        };

        var selected = selector.SelectRelevantTools(NewState(), genericBuild, tools);

        Assert.Contains(selected, tool => tool.StableName == "local__dotnet_build");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__server_info");
        Assert.Equal(8, selector.DetermineToolSchemaBudget(NewState(), genericBuild));
    }

    private static ActiveTaskState NewState()
    {
        var task = new TaskRun(
            "task-1",
            "test",
            "Create a .NET application.",
            "Create a .NET application.",
            @"C:\Work",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow);
        return new ActiveTaskState(task, NewPlan("plan-1", 1), [], "session-1", 1, []);
    }

    [Fact]
    public void StableRecoveryProgressKey_ChangesWhenPlanFingerprintChanges()
    {
        var original = new PlanSegmentHistory(
            NewPlan("plan-a", 3) with { Fingerprint = "inspect-build-test", SegmentGoal = "Build the project" },
            [NewStep("step-a", "plan-a", PlanStepKind.Build, PlanStepStatus.Blocked)]);
        var revised = new PlanSegmentHistory(
            NewPlan("plan-b", 4) with { Fingerprint = "ground-api-implement-build", SegmentGoal = "Ground the API before rebuilding" },
            [NewStep("step-b", "plan-b", PlanStepKind.ApiGrounding, PlanStepStatus.Pending)]);

        var before = AutomaticRecoveryService.BuildStableProgressKey([original], []);
        var after = AutomaticRecoveryService.BuildStableProgressKey([original, revised], []);

        Assert.NotEqual(before, after);
    }

    [Fact]
    public void StableRecoveryProgressKey_ChangesOnCompilerOrTestOutcomeButIgnoresIdenticalReplay()
    {
        var history = new[]
        {
            new PlanSegmentHistory(
                NewPlan("plan-a", 3),
                [NewStep("step-a", "plan-a", PlanStepKind.Build, PlanStepStatus.Blocked)])
        };
        var compilerFailure = new RollingToolOutcome(
            "tool-a",
            "step-a",
            "local__dotnet_build",
            "Failed",
            true,
            true,
            null,
            "CS0246: type Computer could not be found",
            EvidenceTrustLevel.Observed);
        var identicalReplay = compilerFailure with { Id = "tool-b" };
        var changedCompilerFailure = compilerFailure with
        {
            Id = "tool-c",
            Error = "CS1061: Computer does not contain IsCpuEnabled"
        };
        var failedTests = new RollingToolOutcome(
            "tool-test-a",
            "step-a",
            "local__dotnet_test",
            "Completed",
            true,
            true,
            "9 passed, 1 failed",
            null,
            EvidenceTrustLevel.Verified);
        var passingTests = failedTests with { Id = "tool-test-b", ResultSummary = "10 passed, 0 failed" };

        var first = AutomaticRecoveryService.BuildStableProgressKey(history, [], [compilerFailure]);
        var replayed = AutomaticRecoveryService.BuildStableProgressKey(history, [], [compilerFailure, identicalReplay]);
        var compilerChanged = AutomaticRecoveryService.BuildStableProgressKey(history, [], [compilerFailure, changedCompilerFailure]);
        var testsFailed = AutomaticRecoveryService.BuildStableProgressKey(history, [], [failedTests]);
        var testsPassed = AutomaticRecoveryService.BuildStableProgressKey(history, [], [passingTests]);

        Assert.Equal(first, replayed);
        Assert.NotEqual(first, compilerChanged);
        Assert.NotEqual(testsFailed, testsPassed);
    }

    private static Plan NewPlan(string id, int version)
        => new(id, "task-1", version, "goal", "Active", DateTimeOffset.UtcNow, SegmentNumber: 3);

    private static PlanStep NewStep(
        string id,
        string planId,
        PlanStepKind kind,
        PlanStepStatus status,
        string? result = null,
        string? title = null)
        => new(
            id,
            planId,
            1,
            title ?? kind.ToString(),
            "Perform the required operation.",
            "[\"Operation succeeds\"]",
            status,
            ResultSummary: result,
            StepKind: kind);

    private static TaskArtifact NewArtifact(
        string id,
        string type,
        string path,
        string metadata)
        => new(id, "task-1", type, path, metadata, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static PlanDraft NewDraft(params PlanStepDraft[] steps)
        => new("goal", steps, SegmentNumber: 3, IsFinalSegment: false);

    private static McpToolDescriptor NewTool(string stableName, bool isReadOnly)
        => new("local", stableName, stableName, stableName, "{}", isReadOnly, isReadOnly);
}
