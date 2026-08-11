using LlamaAgent.Application.Agent;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class StepScopePolicyTests
{
    [Fact]
    public void IsProjectScaffoldStep_DetectsEnglishProjectCreation()
    {
        var step = NewStep(
            title: "Create .NET project",
            objective: "Create a console application in the workspace directory.",
            criteriaJson: """[".NET project exists"]""");

        Assert.True(StepScopePolicy.IsProjectScaffoldStep(step));
    }

    [Fact]
    public void GetViolation_DoesNotApplyDomainSpecificPackageBlacklistWithoutObjectiveEvidence()
    {
        var state = NewState("Create an application that integrates with an external hardware API.");
        var step = NewStep(
            title: "Add selected integration package",
            objective: "Add the dependency selected by the preceding evidence-backed research step.",
            criteriaJson: """["Package is added"]""",
            kind: PlanStepKind.AddDependency);
        var descriptor = NewTool("local__run_cmd");

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            descriptor,
            """{"command":"dotnet add package Contoso.DeviceSdk"}""",
            []);

        Assert.Null(violation);
    }

    [Fact]
    public void GetViolation_RejectsReadTextFileAfterAcceptedScaffoldEvidence()
    {
        var state = NewState("Create a .NET console app that reads CPU temperature.");
        var step = NewStep(
            title: "Create .NET Console Project",
            objective: "Create the project directory and csproj file.",
            criteriaJson: """["Project exists at C:\\Temp\\CpuTemperatureReader"]""");
        var descriptor = NewTool("local__read_text_file");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-scaffold",
                "step-1",
                "local__create_dot_net_project",
                """{"projectPath":"C:\\Temp\\CpuTemperatureReader\\CpuTemperatureReader.csproj"}""",
                "Completed",
                null,
                "Accepted")
        };

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            descriptor,
            """{"path":"C:\\Temp\\CpuTemperatureReader\\Program.cs"}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("already has objective evidence", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tool-scaffold", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void GetViolation_BlocksProjectEditsAfterRejectedNestedProjectUntilCleanup()
    {
        var state = NewState("Create a .NET console app that reads CPU temperature.");
        var step = NewStep(
            title: "Create .NET Console Project",
            objective: "Create the project directory and csproj file.",
            criteriaJson: """["Project exists at C:\\Temp\\CpuTemperatureReader"]""");
        var descriptor = NewTool("local__write_text_file");
        var rejectedAttempt = new ToolAttemptSummary(
            "tool-rejected",
            "step-1",
            "local__create_dot_net_project",
            """{"projectPath":"C:\\Temp\\CpuTemperatureReader\\CpuTemperatureReader\\CpuTemperatureReader.csproj"}""",
            "Completed",
            "The project was created in a same-name nested project directory.",
            "Rejected");

        var blocked = StepScopePolicy.GetViolation(
            state,
            step,
            descriptor,
            """{"path":"C:\\Temp\\CpuTemperatureReader\\Program.cs","content":"Console.WriteLine();"}""",
            [rejectedAttempt],
            RequiredProjectContract(@"C:\Temp\CpuTemperatureReader"));

        Assert.NotNull(blocked);
        Assert.Contains("nested project", blocked, StringComparison.OrdinalIgnoreCase);

        var afterCleanup = StepScopePolicy.GetViolation(
            state,
            step,
            descriptor,
            """{"path":"C:\\Temp\\CpuTemperatureReader\\Program.cs","content":"Console.WriteLine();"}""",
            [
                rejectedAttempt,
                new ToolAttemptSummary(
                    "tool-cleanup",
                    "step-1",
                    "local__run_power_shell",
                    """{"command":"Remove-Item -LiteralPath 'C:\\Temp\\CpuTemperatureReader\\CpuTemperatureReader' -Recurse"}""",
                    "Completed",
                    null,
                    "Accepted")
            ],
            RequiredProjectContract(@"C:\Temp\CpuTemperatureReader"));

        Assert.Null(afterCleanup);
    }

    [Fact]
    public void GetViolation_AllowsCreateDotNetProjectInExactRequiredDirectory()
    {
        var state = NewState("Create the project in C:\\Temp\\CpuTemperatureReader.");
        var step = NewStep(
            title: "Create .NET Console Project",
            objective: "Create the required project directly in C:\\Temp\\CpuTemperatureReader.",
            criteriaJson: """["Project exists at C:\\Temp\\CpuTemperatureReader"]""");
        var contract = RequiredProjectContract(@"C:\Temp\CpuTemperatureReader");

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__create_dot_net_project"),
            """{"directory":"C:\\Temp\\CpuTemperatureReader","name":"CpuTemperatureReader"}""",
            [],
            contract);

        Assert.Null(violation);
    }

    [Fact]
    public void GetViolation_RejectsCreateDotNetProjectInParentDirectoryEvenWhenNameMatches()
    {
        var state = NewState("Create the project in C:\\Temp\\CpuTemperatureReader.");
        var step = NewStep(
            title: "Create .NET Console Project",
            objective: "Create the required project directly in C:\\Temp\\CpuTemperatureReader.",
            criteriaJson: """["Project exists at C:\\Temp\\CpuTemperatureReader"]""");
        var contract = RequiredProjectContract(@"C:\Temp\CpuTemperatureReader");

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__create_dot_net_project"),
            """{"directory":"C:\\Temp","name":"CpuTemperatureReader"}""",
            [],
            contract);

        Assert.NotNull(violation);
        Assert.Contains(@"C:\Temp\CpuTemperatureReader", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetViolation_RejectsAlternateProjectFolderFromDotnetNewCommand()
    {
        var state = NewState("Create the project in C:\\Temp\\CpuTemperatureReader.");
        var step = NewStep(
            title: "Create .NET Console Project",
            objective: "Create the required project directly in C:\\Temp\\CpuTemperatureReader.",
            criteriaJson: """["Project exists at C:\\Temp\\CpuTemperatureReader"]""");
        var contract = RequiredProjectContract(@"C:\Temp\CpuTemperatureReader");

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__run_cmd"),
            """{"fileName":"dotnet","arguments":"new console --output C:\\Temp\\NewCpuTemperatureReader -f net10.0","workingDirectory":"C:\\Temp"}""",
            [],
            contract);

        Assert.NotNull(violation);
        Assert.Contains("NewCpuTemperatureReader", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Temp\CpuTemperatureReader", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetViolation_RejectsWritesToSiblingTempProject()
    {
        var state = NewState("Create the project in C:\\Temp\\CpuTemperatureReader.");
        var step = NewStep(
            title: "Implement Program.cs",
            objective: "Write the implementation in the required project.",
            criteriaJson: """["Program.cs is in C:\\Temp\\CpuTemperatureReader"]""");
        var contract = RequiredProjectContract(@"C:\Temp\CpuTemperatureReader");

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__write_text_file"),
            """{"path":"C:\\Temp\\TempProject\\Program.cs","content":"Console.WriteLine();"}""",
            [],
            contract);

        Assert.NotNull(violation);
        Assert.Contains("TempProject", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Temp\CpuTemperatureReader", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetViolation_RejectsDuplicateWebSearchAfterPackageEvidence()
    {
        var state = NewState("Research a .NET package for real hardware sensor readings.");
        var step = NewStep(
            title: "Research Device Sensor Libraries",
            objective: "Research suitable hardware sensor libraries and select a NuGet package.",
            criteriaJson: """["Web evidence is collected","NuGet package is verified"]""");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-web-search",
                "step-1",
                "local__web_search_duck_duck_go",
                """{"query":".NET hardware sensor library"}""",
                "Completed",
                null,
                "Accepted"),
            new ToolAttemptSummary(
                "tool-open-url",
                "step-1",
                "local__web_open_url",
                """{"url":"https://www.nuget.org/packages/Contoso.SensorSdk/"}""",
                "Completed",
                null,
                "Accepted"),
            new ToolAttemptSummary(
                "tool-package-search",
                "step-1",
                "local__run_cmd",
                """{"command":"dotnet package search Contoso.SensorSdk --take 10"}""",
                "Completed",
                null,
                "Accepted")
        };

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__web_search_duck_duck_go"),
            """{"query":".NET hardware sensor library"}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("exact package/dependency research query", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetViolation_RejectsDuplicateWebSearchDuringDependencyResearchStep()
    {
        var state = NewState("Find a .NET package that reads real CPU temperature sensors.");
        var step = NewStep(
            title: "Research .NET libraries for real CPU temperature reading",
            objective: "Find and verify a .NET library that reads real CPU temperature without WMI thermal zones.",
            criteriaJson: """["Identify a NuGet package","Confirm hardware monitoring API usage"]""",
            kind: PlanStepKind.DependencyResearch);
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-search-1",
                "step-1",
                "local__web_search_google",
                """{"query":"OpenHardwareMonitor .NET wrapper NuGet package","language":"en"}""",
                "Completed",
                null,
                "Accepted")
        };

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__web_search_google"),
            """{"query":"OpenHardwareMonitor .NET wrapper NuGet package","language":"en","maxResults":10}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("exact package/dependency research query", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetViolation_RejectsGenericWebSearchAfterManyDependencyResearchSearchesWithoutApiEvidence()
    {
        var state = NewState("Find a .NET package that reads real CPU temperature sensors.");
        var step = NewStep(
            title: "Research .NET libraries for real CPU temperature reading",
            objective: "Find and verify a .NET library that reads real CPU temperature without WMI thermal zones.",
            criteriaJson: """["Identify a NuGet package","Confirm hardware monitoring API usage"]""",
            kind: PlanStepKind.DependencyResearch);
        var attempts = Enumerable.Range(1, 8)
            .Select(index => new ToolAttemptSummary(
                $"tool-search-{index}",
                "step-1",
                "local__web_search_google",
                $$"""{"query":"OpenHardwareMonitor .NET wrapper search {{index}}","language":"en"}""",
                "Completed",
                null,
                "Accepted"))
            .ToArray();

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__web_search_google"),
            """{"query":"OpenHardwareMonitor .NET wrapper GitHub","language":"en"}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("many web/search evidence refs", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("minimal API compile probe", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetViolation_AllowsConcreteApiSearchAfterManyDependencyResearchSearches()
    {
        var state = NewState("Find a .NET package that reads real CPU temperature sensors.");
        var step = NewStep(
            title: "Research .NET libraries for real CPU temperature reading",
            objective: "Find and verify a .NET library that reads real CPU temperature without WMI thermal zones.",
            criteriaJson: """["Identify a NuGet package","Confirm hardware monitoring API usage"]""",
            kind: PlanStepKind.DependencyResearch);
        var attempts = Enumerable.Range(1, 8)
            .Select(index => new ToolAttemptSummary(
                $"tool-search-{index}",
                "step-1",
                "local__web_search_google",
                $$"""{"query":"OpenHardwareMonitor .NET wrapper search {{index}}","language":"en"}""",
                "Completed",
                null,
                "Accepted"))
            .ToArray();

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__web_search_google"),
            """{"query":"LibreHardwareMonitor public API usage example class method C#","language":"en"}""",
            attempts);

        Assert.Null(violation);
    }

    [Fact]
    public void GetViolation_AllowsRefinedConcreteApiSearchAfterPackageEvidence()
    {
        var state = NewState("Research a .NET package for real hardware sensor readings.");
        var step = NewStep(
            title: "Research Device Sensor Libraries",
            objective: "Research suitable hardware sensor libraries and select a NuGet package.",
            criteriaJson: """["Web evidence is collected","NuGet package is verified"]""");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-web-search",
                "step-1",
                "local__web_search_duck_duck_go",
                """{"query":".NET hardware sensor library"}""",
                "Completed",
                null,
                "Accepted"),
            new ToolAttemptSummary(
                "tool-open-url",
                "step-1",
                "local__web_open_url",
                """{"url":"https://www.nuget.org/packages/Contoso.SensorSdk/"}""",
                "Completed",
                null,
                "Accepted"),
            new ToolAttemptSummary(
                "tool-package-search",
                "step-1",
                "local__run_cmd",
                """{"command":"dotnet package search Contoso.SensorSdk --take 10"}""",
                "Completed",
                null,
                "Accepted")
        };

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__web_search_duck_duck_go"),
            """{"query":"Contoso.SensorSdk public API usage example C# class method property"}""",
            attempts);

        Assert.Null(violation);
    }

    [Fact]
    public void GetViolation_RejectsMoreWebSearchAfterConcretePackageApiEvidence()
    {
        var state = NewState("Research a .NET package for real hardware sensor readings.");
        var step = NewStep(
            title: "Research Device Sensor Libraries",
            objective: "Research suitable hardware sensor libraries and select a NuGet package.",
            criteriaJson: """["Web evidence is collected","NuGet package is verified"]""");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-web-search",
                "step-1",
                "local__web_search_duck_duck_go",
                """{"query":".NET hardware sensor library"}""",
                "Completed",
                null,
                "Accepted"),
            new ToolAttemptSummary(
                "tool-open-url",
                "step-1",
                "local__web_open_url",
                """{"url":"https://github.com/contoso/Contoso.SensorSdk"}""",
                "Completed",
                null,
                "Accepted",
                "Code example: using Contoso.SensorSdk; var reader = new SensorReader(); foreach (var sample in reader.ReadSamples()) Console.WriteLine(sample.Value);"),
            new ToolAttemptSummary(
                "tool-package-search",
                "step-1",
                "local__run_cmd",
                """{"command":"dotnet package search Contoso.SensorSdk --take 10"}""",
                "Completed",
                null,
                "Accepted")
        };

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__web_search_duck_duck_go"),
            """{"query":"another hardware sensor package example"}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("already has enough MCP web/package evidence", violation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tool-open-url", violation, StringComparison.Ordinal);
    }

    [Fact]
    public void GetViolation_RejectsCleanupAfterAcceptedScaffoldEvidence()
    {
        var state = NewState("Create a .NET console app in C:\\Temp\\CpuTemperatureReader.");
        var step = NewStep(
            title: "Create .NET Console Project",
            objective: "Create the project directory and csproj file.",
            criteriaJson: """["Project exists at C:\\Temp\\CpuTemperatureReader"]""");
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-scaffold",
                "step-1",
                "local__run_cmd",
                """{"command":"dotnet new console -n CpuTemperatureReader -o C:\\Temp\\CpuTemperatureReader --force"}""",
                "Completed",
                null,
                "Accepted")
        };

        var violation = StepScopePolicy.GetViolation(
            state,
            step,
            NewTool("local__run_power_shell"),
            """{"script":"Remove-Item -Path \"C:\\Temp\\CpuTemperatureReader\" -Recurse -Force"}""",
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("already has objective evidence", violation, StringComparison.OrdinalIgnoreCase);
    }

    private static ActiveTaskState NewState(string goal)
        => new(
            new TaskRun(
                "task-1",
                "CPU",
                goal,
                goal,
                @"C:\Temp",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan("plan-1", "task-1", 1, goal, "Active", DateTimeOffset.UtcNow),
            [],
            "session-1",
            1,
            []);

    private static PlanStep NewStep(
        string title,
        string objective,
        string criteriaJson,
        PlanStepKind kind = PlanStepKind.Generic)
        => new(
            "step-1",
            "plan-1",
            1,
            title,
            objective,
            criteriaJson,
            PlanStepStatus.Running,
            StepKind: kind);

    private static McpToolDescriptor NewTool(string stableName)
        => new("local", stableName, stableName, stableName, "{}", false, false);

    private static TaskRequirementContract RequiredProjectContract(string path)
        => new(
            [new RequiredArtifact("artifact-project-directory", $"Project file must be created directly in {path}.", path)],
            [],
            [],
            [],
            [],
            []);
}
