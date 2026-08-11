using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class TaskWorkflowRouterTests
{
    private readonly TaskWorkflowRouter _router = new();

    [Fact]
    public void Route_UsesDirectWorkflowForExplicitBuildOnlyTask()
    {
        var route = _router.Route("Build solution C:\\Work\\App\\App.sln in Release configuration.");

        Assert.Equal(TaskWorkflowKind.DirectWorkflow, route.Kind);
        var plan = Assert.IsType<LlamaAgent.Core.Agent.PlanDraft>(route.DeterministicPlan);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(PlanStepKind.Build, step.Kind);
        Assert.Contains("Release", plan.Goal, StringComparison.Ordinal);
    }

    [Fact]
    public void Route_UsesStructuredWorkflowForRestoreBuildAndTestSequence()
    {
        var route = _router.Route("Run dotnet restore, then dotnet build, then dotnet test for C:\\Work\\App.sln.");

        Assert.Equal(TaskWorkflowKind.StructuredWorkflow, route.Kind);
        Assert.NotNull(route.DeterministicPlan);
        Assert.Equal(3, route.DeterministicPlan.Steps.Count);
        Assert.Equal(
            [PlanStepKind.AddDependency, PlanStepKind.Build, PlanStepKind.Build],
            route.DeterministicPlan.Steps.Select(step => step.Kind).ToArray());
    }

    [Theory]
    [InlineData("Napraw bÅ‚Ä™dy kompilacji i uruchom testy.")]
    [InlineData("Przeanalizuj logi i popraw implementacjÄ™.")]
    [InlineData("Research the package API, implement the change, build and test it.")]
    [InlineData("Create a console project that reads CPU temperature.")]
    public void Route_KeepsOpenEndedWorkInAgenticWorkflow(string goal)
    {
        var route = _router.Route(goal);

        Assert.Equal(TaskWorkflowKind.AgenticWorkflow, route.Kind);
        Assert.Null(route.DeterministicPlan);
    }

    [Fact]
    public void Route_UsesStructuredImplementationWorkflowForCpuTemperatureApplication()
    {
        var route = _router.Route(
            "Create a .NET 10 console application in C# that reads real CPU temperature every second and displays it in the console.");

        Assert.Equal(TaskWorkflowKind.StructuredImplementationWorkflow, route.Kind);
        var plan = Assert.IsType<LlamaAgent.Core.Agent.PlanDraft>(route.DeterministicPlan);
        Assert.Equal(
            [
                PlanStepKind.ScaffoldProject,
                PlanStepKind.DependencyResearch,
                PlanStepKind.AddDependency,
                PlanStepKind.ApiGrounding,
                PlanStepKind.Implement,
                PlanStepKind.Build,
                PlanStepKind.RuntimeVerify
            ],
            plan.Steps.Select(step => step.Kind).ToArray());
        Assert.All(plan.Steps, step =>
            Assert.Contains(
                "workflow:StructuredImplementationWorkflow",
                step.AllowedToolPhases ?? [],
                StringComparer.Ordinal));
    }

    [Fact]
    public void Route_UsesShortStructuredImplementationWorkflowWhenNoExternalDependencyIsNeeded()
    {
        var route = _router.Route(
            "Create a .NET 10 console application in C# that prints a timestamp every second.");

        Assert.Equal(TaskWorkflowKind.StructuredImplementationWorkflow, route.Kind);
        Assert.Equal(
            [PlanStepKind.ScaffoldProject, PlanStepKind.Implement, PlanStepKind.Build, PlanStepKind.RuntimeVerify],
            route.DeterministicPlan!.Steps.Select(step => step.Kind).ToArray());
    }

    [Fact]
    public void PlanningService_AllowsSevenStepStructuredImplementationDespiteRollingHorizonFiveStepLimit()
    {
        var route = _router.Route(
            "Create a .NET 10 console application in C# that reads real CPU temperature every second and displays it in the console.");

        var prepared = new PlanningService().PreparePlanDraft(
            route.DeterministicPlan!,
            expectedSegmentNumber: 1,
            progressSnapshotJson: null,
            LlamaAgent.Core.Configuration.PlanningMode.RollingHorizon,
            rollingHorizonMaxSteps: 5);

        Assert.Equal(7, prepared.Steps.Count);
        Assert.True(prepared.IsFinalSegment);
    }

    [Fact]
    public void Route_DoesNotTreatRunOnlyDotNetConsoleTaskAsImplementation()
    {
        var route = _router.Route(
            "Run a .NET console application with Console.ReadKey(), then send a key and verify it exits.");

        Assert.Equal(TaskWorkflowKind.AgenticWorkflow, route.Kind);
        Assert.Null(route.DeterministicPlan);
    }

    [Fact]
    public void Route_KeepsUnspecifiedCreateThenRunTaskAgentic()
    {
        var route = _router.Route(
            "Create the project, then run the program and send a key to close it.");

        Assert.Equal(TaskWorkflowKind.AgenticWorkflow, route.Kind);
        Assert.Null(route.DeterministicPlan);
    }

    [Fact]
    public void Route_DoesNotCombinePotentiallyDestructiveCleanupWithInspection()
    {
        var route = _router.Route("Inspect logs and cleanup workspace temporary output.");

        Assert.Equal(TaskWorkflowKind.AgenticWorkflow, route.Kind);
        Assert.Null(route.DeterministicPlan);
    }
}

