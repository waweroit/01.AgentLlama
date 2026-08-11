using LlamaAgent.Application.Dependencies;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class DependencyResearchPolicyTests
{
    [Fact]
    public void ToolPolicy_RejectsInvalidDotnetSearchCommand()
    {
        var policy = new DependencyResearchPolicy();
        var violation = policy.GetToolPolicyViolation(
            new McpToolDescriptor("local", "StartManagedProcess", "local__start_managed_process", "", "{}", false, false),
            """{"fileName":"dotnet","arguments":"search OpenHardwareMonitor"}""",
            []);

        Assert.NotNull(violation);
        Assert.Contains("dotnet package search", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildInstruction_NamesSelectedMcpWebTools()
    {
        var policy = new DependencyResearchPolicy();
        var instruction = policy.BuildInstruction(
            [
                new McpToolDescriptor("local", "WebSearchParallel", "local__web_search_parallel", "", "{}", true, true),
                new McpToolDescriptor("local", "WebSearchDuckDuckGo", "local__web_search_duck_duck_go", "", "{}", true, true),
                new McpToolDescriptor("local", "WebOpenUrl", "local__web_open_url", "", "{}", true, true),
                new McpToolDescriptor("local", "SearchFiles", "local__search_files", "", "{}", true, true)
            ]);

        Assert.Contains("local__web_search_duck_duck_go", instruction);
        Assert.Contains("Prefer a dedicated DuckDuckGo", instruction);
        Assert.Contains("local__web_open_url", instruction);
        Assert.Contains("open the selected result URL", instruction);
        Assert.Contains("Search-result snippets are only discovery evidence", instruction);
        Assert.True(
            instruction.IndexOf("local__web_search_duck_duck_go", StringComparison.Ordinal)
            < instruction.IndexOf("local__web_search_parallel", StringComparison.Ordinal));
        Assert.DoesNotContain("local__search_files", instruction);
    }

    [Fact]
    public void ToolPolicy_RejectsNugetPackageManagerWindowAsResearch()
    {
        var policy = new DependencyResearchPolicy();
        var violation = policy.GetToolPolicyViolation(
            new McpToolDescriptor("local", "WaitForWindow", "local__wait_for_window", "", "{}", true, true),
            """{"titleContains":"NuGet Package Manager"}""",
            []);

        Assert.NotNull(violation);
        Assert.Contains("GUI package manager", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompletionPolicy_RequiresObjectiveEvidenceForResearchStep()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Research",
                "Find a NuGet package for JSON parsing",
                "Find a NuGet package for JSON parsing",
                "C:\\Temp",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Find package", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Research JSON Packages",
            "Identify working NuGet packages or APIs",
            "[]",
            PlanStepStatus.Running);

        var error = policy.GetCompletionValidationError(
            state,
            step,
            [
                new RollingToolOutcome(
                    "tool-add",
                    "step-test",
                    "local__dotnet_restore",
                    "Completed",
                    false,
                    true,
                    "Restored package from https://api.nuget.org/v3-flatcontainer/example/index.json",
                    null,
                    EvidenceTrustLevel.Observed)
            ]);

        Assert.NotNull(error);
        Assert.Contains("dotnet package search", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompletionPolicy_AcceptsDotnetPackageSearchEvidence()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Research",
                "Find a NuGet package for JSON parsing",
                "Find a NuGet package for JSON parsing",
                "C:\\Temp",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Find package", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Research JSON Packages",
            "Identify working NuGet packages or APIs",
            "[]",
            PlanStepStatus.Running);

        var error = policy.GetCompletionValidationError(
            state,
            step,
            [
                new RollingToolOutcome(
                    "tool-search",
                    "step-test",
                    "local__read_managed_process_output",
                    "Completed",
                    true,
                    true,
                    "dotnet package search OpenHardwareMonitor --take 5\r\nSource: nuget.org\r\n| Package ID | Latest Version |\r\n| LibreHardwareMonitorLib | 0.9.6 |",
                    null,
                    EvidenceTrustLevel.Observed)
            ]);

        Assert.Null(error);
    }

    [Fact]
    public void CompletionPolicy_RequiresConcreteApiEvidenceForRuntimeIntegration()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Research",
                "Find a NuGet package for real hardware sensor readings",
                "Find a NuGet package for real hardware sensor readings",
                "C:\\Temp",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Find package", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Research Device Sensor Libraries",
            "Identify working NuGet packages or APIs for hardware sensor readings.",
            "[]",
            PlanStepStatus.Running);

        var error = policy.GetCompletionValidationError(
            state,
            step,
            [
                new RollingToolOutcome(
                    "tool-search",
                    "step-test",
                    "local__read_managed_process_output",
                    "Completed",
                    true,
                    true,
                    "dotnet package search Contoso.SensorSdk --take 10\r\nSource: nuget.org\r\n| Package ID | Latest Version |\r\n| Contoso.SensorSdk | 1.2.3 |",
                    null,
                    EvidenceTrustLevel.Observed)
            ]);

        Assert.NotNull(error);
        Assert.Contains("concrete API usage evidence", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompletionPolicy_AcceptsConcreteApiUsageEvidence()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Research",
                "Find a NuGet package for real hardware sensor readings",
                "Find a NuGet package for real hardware sensor readings",
                "C:\\Temp",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Find package", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Research Device Sensor Libraries",
            "Identify working NuGet packages or APIs for hardware sensor readings.",
            "[]",
            PlanStepStatus.Running);

        var error = policy.GetCompletionValidationError(
            state,
            step,
            [
                new RollingToolOutcome(
                    "tool-api",
                    "step-test",
                    "local__web_open_url",
                    "Completed",
                    true,
                    true,
                    "Code example: using Contoso.SensorSdk; var reader = new SensorReader(); foreach (var sample in reader.ReadSamples()) Console.WriteLine(sample.Value);",
                    null,
                    EvidenceTrustLevel.Observed)
            ]);

        Assert.Null(error);
    }

    [Fact]
    public void IsResearchStep_DoesNotInheritResearchTermsFromWholeTaskGoal()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Cpu reader",
                "Create a .NET console app that uses a NuGet library and verifies the public API for CPU sensors.",
                "Create a .NET console app that uses a NuGet library and verifies the public API for CPU sensors.",
                "C:\\",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Build app", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Create .NET Console Project",
            "Create the project directory and csproj file.",
            """["Project exists at C:\\Temp\\CpuTemperatureReader"]""",
            PlanStepStatus.Running);

        Assert.False(policy.IsResearchStep(state, step));
    }

    [Fact]
    public void IsResearchStep_DoesNotTreatProjectScaffoldWithPackageReferenceCriterionAsResearch()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Cpu reader",
                "Create a .NET 10 console application using a researched hardware monitoring library.",
                "Create a .NET 10 console application using a researched hardware monitoring library.",
                "C:\\",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Build app", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Create Project Structure",
            "Set up the console application project in C:\\Temp\\CpuTemperatureReader.",
            """["Project file created in C:\\Temp\\CpuTemperatureReader","Project references the identified hardware monitoring library"]""",
            PlanStepStatus.Running);

        Assert.False(policy.IsResearchStep(state, step));
    }

    [Fact]
    public void IsResearchStep_TreatsLibraryComplianceVerificationAsResearch()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Cpu reader",
                "Create a .NET 10 console application using a researched hardware monitoring library.",
                "Create a .NET 10 console application using a researched hardware monitoring library.",
                "C:\\",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 1, "Research app dependencies", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Verify LibreHardwareMonitor Library Compliance",
            "Validate the package documentation and public API before implementation.",
            """["Official docs or web evidence collected","Public API evidence collected"]""",
            PlanStepStatus.Running);

        Assert.True(policy.IsResearchStep(state, step));
    }

    [Fact]
    public void IsResearchStep_TreatsExplicitPackageAddAsAcquisitionNotResearch()
    {
        var policy = new DependencyResearchPolicy();
        var state = new ActiveTaskState(
            new TaskRun(
                "task-test",
                "Cpu reader",
                "Create a .NET console app that reads CPU temperature using researched packages.",
                "Create a .NET console app that reads CPU temperature using researched packages.",
                "C:\\",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-test", "task-test", 2, "Implement with selected package", "Active", DateTimeOffset.UtcNow),
            [],
            "session-test",
            1,
            []);
        var step = new PlanStep(
            "step-test",
            "plan-test",
            1,
            "Add LibreHardwareMonitorLib NuGet Package",
            "Add the LibreHardwareMonitorLib NuGet package to the project for hardware monitoring capabilities.",
            """["LibreHardwareMonitorLib package is added to project dependencies"]""",
            PlanStepStatus.Running);

        Assert.False(policy.IsResearchStep(state, step));
    }
}
