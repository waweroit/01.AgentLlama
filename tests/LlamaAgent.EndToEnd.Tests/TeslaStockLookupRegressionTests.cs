using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class TeslaStockLookupRegressionTests
{
    [Fact]
    public void Router_UsesDirectWebResearchWorkflowForCurrentStockPrice()
    {
        var route = new TaskWorkflowRouter().Route(
            "Find the current stock price of Tesla (TSLA) on the stock market.");

        Assert.Equal(TaskWorkflowKind.DirectWorkflow, route.Kind);
        var plan = Assert.IsType<PlanDraft>(route.DeterministicPlan);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(PlanStepKind.WebResearch, step.Kind);
        Assert.Contains("workflow:DirectWorkflow", step.AllowedToolPhases ?? [], StringComparer.Ordinal);
    }

    [Fact]
    public void Router_KeepsCurrentWeatherForecastAsDirectWebLookup()
    {
        var route = new TaskWorkflowRouter().Route(
            "Find the current weather forecast for Warsaw today.");

        Assert.Equal(TaskWorkflowKind.DirectWorkflow, route.Kind);
        Assert.Equal(PlanStepKind.WebResearch, Assert.Single(route.DeterministicPlan!.Steps).Kind);
    }

    [Fact]
    public void Classifier_DistinguishesGeneralWebLookupFromDependencyResearch()
    {
        var currentQuote = PlanStepKindClassifier.ClassifyText(
            "Search the web",
            "Retrieve the current TSLA stock price from an online source.",
            "The current price and currency are present.");
        var dependency = PlanStepKindClassifier.ClassifyText(
            "Research package",
            "Research the NuGet package API and documentation.",
            "A compatible package is selected.");

        Assert.Equal(PlanStepKind.WebResearch, currentQuote);
        Assert.Equal(PlanStepKind.DependencyResearch, dependency);
    }

    [Fact]
    public void ToolSelector_SelectsWebResearchToolInsteadOfLocalProcessDiagnostics()
    {
        var step = NewStep(
            PlanStepKind.WebResearch,
            "Retrieve current TSLA quote from the web.");
        var state = NewState(step);
        var tools = new[]
        {
            Tool("local__web_research_parallel", "Search several web sources and extract page content.", ["web.search", "web.open", "web.extract"]),
            Tool("local__list_managed_processes", "List local managed processes."),
            Tool("local__server_info", "Return local MCP server information."),
            Tool("local__inspect_dot_net_environment", "Inspect the local .NET environment.")
        };

        var selected = new ToolSelector().SelectRelevantTools(state, step, tools);

        Assert.Contains(selected, tool => tool.StableName == "local__web_research_parallel");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__list_managed_processes");
        Assert.DoesNotContain(selected, tool => tool.StableName == "local__inspect_dot_net_environment");
    }

    [Fact]
    public void PlanToolAvailabilityPolicy_RejectsInventedExactToolName()
    {
        var step = NewStep(
            PlanStepKind.WebResearch,
            "Use local__finance_quote to retrieve the TSLA quote.");
        var available = new[]
        {
            Tool("local__web_research_parallel", "Search the web.", ["web.search"])
        };

        var unavailable = PlanToolAvailabilityPolicy.FindUnavailableToolReference(step, available);

        Assert.Equal("local__finance_quote", unavailable);
        Assert.Null(PlanToolAvailabilityPolicy.FindUnavailableToolReference(
            step with { Objective = "Use local__web_research_parallel to retrieve the TSLA quote." },
            available));
    }

    [Fact]
    public void MissingPlanToolReference_IsClassifiedForImmediateReplanning()
    {
        var classifier = new RecoveryCauseClassifier();
        var cause = classifier.Classify(
            "Plan references unavailable tool 'local__finance_quote'. The current MCP catalog does not contain this exact stable tool name.");

        Assert.Equal(RecoveryCause.RequirementViolation, cause);
        Assert.True(RecoveryCauseClassifier.ShouldReplan(cause));
    }

    private static ActiveTaskState NewState(PlanStep step)
        => new(
            new TaskRun(
                "task-1",
                "Tesla quote",
                "Find the current stock price of Tesla (TSLA).",
                "Find the current stock price of Tesla (TSLA).",
                @"C:\",
                TaskRunStatus.Running,
                DateTimeOffset.UtcNow),
            new Plan(
                "plan-1",
                "task-1",
                1,
                "Find the current stock price of Tesla (TSLA).",
                "Active",
                DateTimeOffset.UtcNow),
            [step],
            "session-1",
            1,
            []);

    private static PlanStep NewStep(PlanStepKind kind, string objective)
        => new(
            "step-1",
            "plan-1",
            1,
            "Retrieve current information",
            objective,
            "[\"Current value and source are present.\"]",
            PlanStepStatus.Running,
            StepKind: kind);

    private static McpToolDescriptor Tool(
        string stableName,
        string description,
        IReadOnlyList<string>? capabilities = null)
        => new(
            "local",
            stableName["local__".Length..],
            stableName,
            description,
            "{\"type\":\"object\",\"properties\":{}}",
            true,
            true,
            capabilities);
}
