using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Steps;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class CpuTest03OrchestrationRegressionTests
{
    [Fact]
    public void DependencyResearch_AllowsAuthoritativeResearchBeforeProjectAndPackageExist()
    {
        var policy = new DependencyResearchPolicy();
        var step = NewStep(
            PlanStepKind.DependencyResearch,
            "Research a hardware monitoring package",
            "Find a NuGet package and concrete C# examples for reading real sensor values.");
        var web = new RollingToolOutcome(
            "tool-web",
            step.Id,
            "local__web_research_duck_duck_go",
            "Completed",
            true,
            true,
            "Authoritative example uses new Computer(), computer.Open(), hardware.Update(), SensorType.Temperature and sensor.Value.",
            null,
            EvidenceTrustLevel.Observed);
        var package = new RollingToolOutcome(
            "tool-package",
            step.Id,
            "local__inspect_nu_get_package_api",
            "Completed",
            true,
            true,
            "Best-effort metadata only. Package LibreHardwareMonitorLib version 0.9.6 is available.",
            null,
            EvidenceTrustLevel.Observed);

        var error = policy.GetCompletionValidationError(NewState([step]), step, [web, package]);

        Assert.Null(error);
    }

    [Fact]
    public void DependencyResearch_RejectsPackageMetadataWithoutAnOpenedUsageSource()
    {
        var policy = new DependencyResearchPolicy();
        var step = NewStep(
            PlanStepKind.DependencyResearch,
            "Research a hardware monitoring package",
            "Find a NuGet package and concrete C# examples for reading real sensor values.");
        var package = new RollingToolOutcome(
            "tool-package",
            step.Id,
            "local__search_nu_get_package_versions",
            "Completed",
            true,
            true,
            "Package LibreHardwareMonitorLib version 0.9.6 is available from nuget.org.",
            null,
            EvidenceTrustLevel.Observed);

        var error = policy.GetCompletionValidationError(NewState([step]), step, [package]);

        Assert.NotNull(error);
        Assert.Contains("opened documentation/example source", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("installed DLL is not required", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecoveryClassifier_DoesNotTreatResearchValidationTextAsCompilerApiMismatch()
    {
        var reason = "Model did not return a valid complete_step decision. Dependency research requires public API inspection or a source example before implementation.";

        var cause = new RecoveryCauseClassifier().Classify(reason);

        Assert.NotEqual(RecoveryCause.DependencyApiMismatch, cause);
    }

    [Fact]
    public void RecoveryPlan_InsertsScaffoldWhenDependencyIsPlannedForANewProject()
    {
        var research = NewStep(PlanStepKind.DependencyResearch, "Research", "Select a package.") with
        {
            Status = PlanStepStatus.Blocked
        };
        var generated = new PlanDraft(
            "Create application",
            [
                Draft(PlanStepKind.AddDependency, "Add selected package"),
                GroundingDraft(),
                Draft(PlanStepKind.Implement, "Implement"),
                Draft(PlanStepKind.Build, "Build")
            ]);

        var normalized = RecoverySegmentPolicy.NormalizeReplacementPlan(
            NewState([research]),
            generated,
            RecoveryCause.DependencyApiMismatch,
            "Recovery plan omitted project scaffolding.");

        Assert.Equal(PlanStepKind.ScaffoldProject, normalized.Steps[0].Kind);
        Assert.Equal(PlanStepKind.AddDependency, normalized.Steps[1].Kind);
        Assert.Equal(PlanStepKind.ApiGrounding, normalized.Steps[2].Kind);
    }

    [Fact]
    public void RecoveryPlan_OrdersMissingProjectAndPackageBeforeExactApiGrounding()
    {
        var blockedResearch = NewStep(
            PlanStepKind.DependencyResearch,
            "Research package",
            "Find a package.") with
        {
            Status = PlanStepStatus.Blocked
        };
        var generated = new PlanDraft(
            "Create the application",
            [
                GroundingDraft(),
                Draft(PlanStepKind.ScaffoldProject, "Scaffold project"),
                Draft(PlanStepKind.AddDependency, "Add package"),
                Draft(PlanStepKind.Implement, "Implement"),
                Draft(PlanStepKind.Build, "Build"),
                Draft(PlanStepKind.RuntimeVerify, "Verify runtime")
            ]);

        var normalized = RecoverySegmentPolicy.NormalizeReplacementPlan(
            NewState([blockedResearch]),
            generated,
            RecoveryCause.DependencyApiMismatch,
            "Compiler/API recovery requires exact evidence.");

        Assert.Equal(
            [
                PlanStepKind.ScaffoldProject,
                PlanStepKind.AddDependency,
                PlanStepKind.ApiGrounding,
                PlanStepKind.Implement,
                PlanStepKind.Build,
                PlanStepKind.RuntimeVerify
            ],
            normalized.Steps.Select(step => step.Kind));
    }

    [Fact]
    public void RecoveryPlan_ForExistingProjectAndPackageStartsWithApiGrounding()
    {
        var state = NewState(
        [
            CompletedStep(PlanStepKind.ScaffoldProject, 1),
            CompletedStep(PlanStepKind.AddDependency, 2),
            CompletedStep(PlanStepKind.Implement, 3),
            NewStep(PlanStepKind.Build, "Build", "Compile the project.", 4) with
            {
                Status = PlanStepStatus.Failed,
                LastError = "error CS1061: 'Computer' does not contain a definition for 'Initialize'"
            },
            NewStep(PlanStepKind.RuntimeVerify, "Runtime", "Run the application.", 5)
        ]);
        var generated = new PlanDraft(
            "Repair the application",
            [
                GroundingDraft(),
                Draft(PlanStepKind.Implement, "Correct implementation"),
                Draft(PlanStepKind.Build, "Build corrected project"),
                Draft(PlanStepKind.RuntimeVerify, "Verify runtime")
            ]);

        var normalized = RecoverySegmentPolicy.NormalizeReplacementPlan(
            state,
            generated,
            RecoveryCause.DependencyApiMismatch,
            "error CS1061");

        Assert.Equal(PlanStepKind.ApiGrounding, normalized.Steps[0].Kind);
        Assert.DoesNotContain(normalized.Steps, step => step.Kind == PlanStepKind.ScaffoldProject);
        Assert.DoesNotContain(normalized.Steps, step => step.Kind == PlanStepKind.AddDependency);
    }

    [Fact]
    public void RecoveryPlanValidation_RejectsApiGroundingBeforeIncludedPrerequisites()
    {
        var candidate = new PlanDraft(
            "Repair",
            [
                GroundingDraft(),
                Draft(PlanStepKind.ScaffoldProject, "Scaffold"),
                Draft(PlanStepKind.AddDependency, "Add dependency"),
                Draft(PlanStepKind.Implement, "Implement"),
                Draft(PlanStepKind.Build, "Build")
            ]);

        var issues = RecoverySegmentPolicy.ValidateReplacementPlan(
            NewState(),
            candidate,
            RecoveryCause.DependencyApiMismatch);

        Assert.Contains(issues, issue => issue.Contains("ScaffoldProject must occur before ApiGrounding", StringComparison.Ordinal));
        Assert.Contains(issues, issue => issue.Contains("AddDependency must occur before ApiGrounding", StringComparison.Ordinal));
    }

    [Fact]
    public void AddDependency_CompletesFromNuGetAddAndProjectInspectionEvidence()
    {
        var step = NewStep(
            PlanStepKind.AddDependency,
            "Add LibreHardwareMonitorLib",
            "Install LibreHardwareMonitorLib in the canonical project.");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-add",
                step.Id,
                "local__nu_get_add_package",
                """{"projectPath":"C:\\Temp\\CpuTemperatureReader\\CpuTemperatureReader.csproj","packageName":"LibreHardwareMonitorLib"}""",
                "Completed",
                null,
                ResultSummary: """{"exitCode":0,"stdOut":"Adding PackageReference for package 'LibreHardwareMonitorLib'. Restore completed."}"""),
            new ToolAttemptSummary(
                "tool-inspect",
                step.Id,
                "local__inspect_dot_net_project",
                """{"projectPath":"C:\\Temp\\CpuTemperatureReader\\CpuTemperatureReader.csproj"}""",
                "Completed",
                null,
                ResultSummary: """{"path":"C:\\Temp\\CpuTemperatureReader\\CpuTemperatureReader.csproj","targetFrameworks":["net10.0"],"packages":[{"id":"LibreHardwareMonitorLib","version":"0.9.6"}]}""")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.NotNull(completion);
        Assert.Equal(["tool-add", "tool-inspect"], completion.EvidenceIds);
        Assert.Contains("LibreHardwareMonitorLib", completion.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void AddDependency_CompletesFromDotNetAddProjectPackageCommandForm()
    {
        var step = NewStep(PlanStepKind.AddDependency, "Add package", "Install Contoso.SensorSdk.");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-add",
                step.Id,
                "local__run_cmd",
                """{"command":"dotnet add C:\\Work\\App\\App.csproj package Contoso.SensorSdk","workingDirectory":"C:\\Work\\App"}""",
                "Completed",
                null,
                ResultSummary: """{"exitCode":0,"stdOut":"Adding PackageReference for package 'Contoso.SensorSdk'."}"""),
            new ToolAttemptSummary(
                "tool-inspect",
                step.Id,
                "local__inspect_dot_net_project",
                """{"projectPath":"C:\\Work\\App\\App.csproj"}""",
                "Completed",
                null,
                ResultSummary: """{"path":"C:\\Work\\App\\App.csproj","targetFrameworks":["net10.0"],"packages":[{"id":"Contoso.SensorSdk","version":"1.2.3"}]}""")
        };

        Assert.NotNull(DeterministicStepCompletionPolicy.Evaluate(step, attempts));
    }

    [Fact]
    public void AddDependency_CompletesWhenNuGetListPackagesVerifiesTheReference()
    {
        var step = NewStep(PlanStepKind.AddDependency, "Add package", "Install Contoso.SensorSdk.");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-add",
                step.Id,
                "local__nu_get_add_package",
                """{"projectPath":"C:\\Work Folder\\App\\App.csproj","packageName":"Contoso.SensorSdk"}""",
                "Completed",
                null,
                ResultSummary: """{"exitCode":0,"stdOut":"Adding PackageReference for package 'Contoso.SensorSdk'."}"""),
            new ToolAttemptSummary(
                "tool-list",
                step.Id,
                "local__nu_get_list_packages",
                """{"targetPath":"C:\\Work Folder\\App\\App.csproj"}""",
                "Completed",
                null,
                ResultSummary: "Project 'App' has the following package references: Contoso.SensorSdk 1.2.3")
        };

        var completion = DeterministicStepCompletionPolicy.Evaluate(step, attempts);

        Assert.NotNull(completion);
        Assert.Equal(["tool-add", "tool-list"], completion.EvidenceIds);
    }

    [Fact]
    public void AddDependencyScope_AllowsPackageOperationsButBlocksImplementationBuildAndRun()
    {
        var state = NewState();
        var step = NewStep(PlanStepKind.AddDependency, "Add package", "Install Contoso.SensorSdk.");

        Assert.Null(ScopeViolation(
            state,
            step,
            NewTool("local__nu_get_add_package", false),
            """{"projectPath":"C:\\Work\\App\\App.csproj","packageName":"Contoso.SensorSdk"}"""));
        Assert.Null(ScopeViolation(
            state,
            step,
            NewTool("local__inspect_dot_net_project", true),
            """{"projectPath":"C:\\Work\\App\\App.csproj"}"""));
        Assert.Null(ScopeViolation(
            state,
            step,
            NewTool("local__run_cmd", false),
            """{"command":"dotnet add C:\\Work\\App\\App.csproj package Contoso.SensorSdk","workingDirectory":"C:\\Work\\App"}"""));
        Assert.Null(ScopeViolation(
            state,
            step,
            NewTool("local__run_cmd", false),
            """{"command":"dotnet list \"C:\\Work Folder\\App\\App.csproj\" package","workingDirectory":"C:\\Work Folder\\App"}"""));

        Assert.Contains("AddDependency", ScopeViolation(
            state,
            step,
            NewTool("local__write_text_file", false),
            """{"path":"C:\\Work\\App\\Program.cs","content":"code"}""")!);
        Assert.Contains("AddDependency", ScopeViolation(
            state,
            step,
            NewTool("local__rebuild_dot_net_project", false),
            """{"projectPath":"C:\\Work\\App\\App.csproj"}""")!);
        Assert.Contains("AddDependency", ScopeViolation(
            state,
            step,
            NewTool("local__run_cmd", false),
            """{"command":"dotnet run --no-build","workingDirectory":"C:\\Work\\App"}""")!);
    }

    [Fact]
    public void ToolSelector_AddDependencyExposesAcquisitionAndVerificationWithoutBuildOrSourceWrite()
    {
        var selector = new ToolSelector();
        var available = new[]
        {
            NewTool("local__nu_get_add_package", false),
            NewTool("local__inspect_dot_net_project", true),
            NewTool("local__nu_get_list_packages", true),
            NewTool("local__dotnet_build", false),
            NewTool("local__rebuild_dot_net_project", false),
            NewTool("local__write_text_file", false),
            NewTool("local__run_cmd", false)
        };

        var selected = selector.SelectRelevantTools(
            NewState(),
            NewStep(PlanStepKind.AddDependency, "Add package", "Install package."),
            available);

        Assert.Contains(selected, tool => tool.StableName == "local__nu_get_add_package");
        Assert.Contains(selected, tool => tool.StableName == "local__inspect_dot_net_project");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__dotnet_build");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__rebuild_dot_net_project");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__write_text_file");
    }

    [Fact]
    public void ProjectPathGuard_AllowsShellChainInsideRequiredWorkingDirectory()
    {
        var violation = StepScopePolicy.GetViolation(
            NewState(),
            NewStep(PlanStepKind.RuntimeVerify, "Run", "Run the canonical project."),
            NewTool("local__run_cmd", false),
            """{"command":"cd /d C:\\Temp\\CpuTemperatureReader && dotnet run --no-build 2 && timeout /t 2","workingDirectory":"C:\\Temp\\CpuTemperatureReader"}""",
            [],
            RequiredProjectContract(@"C:\Temp\CpuTemperatureReader"));

        Assert.Null(violation);
    }

    [Fact]
    public void ProjectPathGuard_StillRejectsExplicitAlternateProjectInShellCommand()
    {
        var violation = StepScopePolicy.GetViolation(
            NewState(),
            NewStep(PlanStepKind.Build, "Build", "Build the canonical project."),
            NewTool("local__run_cmd", false),
            """{"command":"dotnet build C:\\Temp\\OtherApp\\OtherApp.csproj && echo done","workingDirectory":"C:\\Temp\\CpuTemperatureReader"}""",
            [],
            RequiredProjectContract(@"C:\Temp\CpuTemperatureReader"));

        Assert.NotNull(violation);
        Assert.Contains(@"C:\Temp\OtherApp", violation, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ScopeViolation(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor tool,
        string argumentsJson)
        => StepScopePolicy.GetViolation(state, step, tool, argumentsJson, []);

    private static TaskRequirementContract RequiredProjectContract(string path)
        => new(
            [new RequiredArtifact("artifact-project-directory", "Required project directory", path)],
            [],
            [],
            [],
            [],
            []);

    private static PlanStepDraft GroundingDraft()
        => new(
            "Ground API",
            RecoverySegmentPolicy.RequiredWebGroundingMarker
            + ". Open an authoritative web source, inspect the real installed assembly public API, and verify exact members/signatures.",
            [
                "Authoritative web evidence exists.",
                "Exact installed assembly inspection or a successful minimal compile probe exists."
            ],
            PlanStepKind.ApiGrounding);

    private static PlanStepDraft Draft(PlanStepKind kind, string title)
        => new(title, "Perform the required operation.", ["The operation succeeds."], kind);

    private static PlanStep CompletedStep(PlanStepKind kind, int sequence)
        => NewStep(kind, kind.ToString(), "Completed operation.", sequence) with
        {
            Status = PlanStepStatus.Completed,
            ResultSummary = "Completed."
        };

    private static PlanStep NewStep(
        PlanStepKind kind,
        string title,
        string objective,
        int sequence = 1)
        => new(
            $"step-{kind}-{sequence}",
            "plan-1",
            sequence,
            title,
            objective,
            "[\"The operation succeeds.\"]",
            PlanStepStatus.Running,
            StepKind: kind);

    private static ActiveTaskState NewState(IReadOnlyList<PlanStep>? steps = null)
    {
        var task = new TaskRun(
            "task-1",
            "CPU TEST",
            "Create a .NET 10 application using a real external sensor library without WMI.",
            "Create a .NET 10 application using a real external sensor library without WMI.",
            @"C:\",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow);
        var plan = new Plan("plan-1", task.Id, 1, task.OriginalGoal, "Active", DateTimeOffset.UtcNow);
        return new ActiveTaskState(task, plan, steps ?? [], "session-1", 1, []);
    }

    private static McpToolDescriptor NewTool(string stableName, bool isReadOnly)
        => new("local", stableName, stableName, stableName, "{}", isReadOnly, isReadOnly);
}
