using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Processes;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class UniversalFlowRegressionTests
{
    [Fact]
    public void RequirementExtractor_RecognizesGenericRuntimePhrasesWithoutDomainSpecificLoadLiteral()
    {
        var contract = new TaskRequirementExtractor().Extract(
            "Run the program for at least 12 seconds. Capture a value >0 every 1 second, verify that it changes over time and changes under network load. Do not use WMI or WMIC.");

        Assert.Contains(contract.RuntimeAssertions, assertion => assertion.Id == "runtime-positive-value");
        Assert.Contains(contract.RuntimeAssertions, assertion => assertion.Id == "runtime-one-second-interval");
        Assert.Contains(contract.RuntimeAssertions, assertion => assertion.Id == "runtime-variable-value");
        Assert.Contains(contract.RuntimeAssertions, assertion => assertion.Id == "runtime-under-load");
        Assert.Contains(contract.RuntimeAssertions, assertion => assertion.Id == "runtime-minimum-duration-12-seconds");
        Assert.Contains(contract.RequiredBehaviors, behavior => behavior.Id == "respect-forbidden-mechanisms");
    }

    [Fact]
    public void DependencyResearchPolicy_DoesNotClassifyFinalReportAsResearchFromSelectionWording()
    {
        var state = NewState();
        var step = NewStep(
            "step-final",
            "plan-2",
            PlanStepKind.FinalReport,
            PlanStepStatus.Running,
            "Generate final report for the selected library and implementation results.");

        Assert.False(new DependencyResearchPolicy().IsResearchStep(state, step));
    }

    [Fact]
    public void StructuredToolResultInspector_TreatsSuccessfulManagedStopAsSuccessDespiteTerminationExitCode()
    {
        const string result = """
            {
              "success": true,
              "tool": "stop_managed_process",
              "action": "stopManagedProcess",
              "sessionId": "managed-process-1",
              "wasRunning": true,
              "exitCode": -1,
              "removed": true,
              "error": null
            }
            """;

        var assessment = StructuredToolResultInspector.Assess(result, "local__stop_managed_process");

        Assert.False(assessment.IsFailure);
    }

    [Fact]
    public void StructuredToolResultInspector_DoesNotIgnoreNonzeroExitCodeForUnrelatedTools()
    {
        const string result = """{"success":true,"exitCode":-1,"error":null}""";

        var assessment = StructuredToolResultInspector.Assess(result, "local__run_cmd");

        Assert.True(assessment.IsFailure);
        Assert.Equal("exitCode=-1", assessment.Reason);
    }

    [Fact]
    public void ProcessExecutionPolicy_RejectsOperationsAgainstAlreadyRemovedManagedSession()
    {
        const string sessionArguments = """{"sessionId":"managed-process-1"}""";
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-stop",
                "step-runtime",
                "local__stop_managed_process",
                sessionArguments,
                "Completed",
                null,
                ResultSummary: """{"success": true, "removed": true, "exitCode": -1}""")
        };

        var violation = ProcessExecutionPolicy.GetManagedSessionLifecycleViolation(
            NewTool("local__read_managed_process_output", true),
            sessionArguments,
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("already stopped and removed", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProcessExecutionPolicy_RejectsAnotherOperationAfterSessionNotFound()
    {
        const string sessionArguments = """{"sessionId":"managed-process-missing"}""";
        var attempts = new[]
        {
            new ToolAttemptSummary(
                "tool-read",
                "step-runtime",
                "local__read_managed_process_output",
                sessionArguments,
                "Failed",
                "MANAGED_SESSION_NOT_FOUND: Managed process session was not found.")
        };

        var violation = ProcessExecutionPolicy.GetManagedSessionLifecycleViolation(
            NewTool("local__stop_managed_process", false),
            sessionArguments,
            attempts);

        Assert.NotNull(violation);
        Assert.Contains("known to be unavailable", violation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollingSnapshot_DoesNotKeepFailuresFromSupersededPlanAsOpenIssues()
    {
        var task = NewTask();
        var oldPlan = NewPlan("plan-1", 1, 1);
        var newPlan = NewPlan("plan-2", 2, 2);
        var oldStep = NewStep(
            "step-old",
            oldPlan.Id,
            PlanStepKind.RuntimeVerify,
            PlanStepStatus.Blocked,
            "First runtime strategy failed.") with
        {
            LastError = "Repeated strategy failure."
        };
        var newStep = NewStep(
            "step-new",
            newPlan.Id,
            PlanStepKind.RuntimeVerify,
            PlanStepStatus.Completed,
            "Alternative runtime strategy verified the requirement.");
        var history = new[]
        {
            new PlanSegmentHistory(oldPlan, [oldStep]),
            new PlanSegmentHistory(newPlan, [newStep])
        };
        var oldFailure = new RollingToolOutcome(
            "tool-old-failure",
            oldStep.Id,
            "local__stop_managed_process",
            "Failed",
            false,
            true,
            null,
            "Old cleanup failure.");

        var snapshot = RollingProgressSnapshotBuilder.Build(task, history, 3, [oldFailure]);

        Assert.Empty(snapshot.OpenIssues);
    }

    [Fact]
    public void EvidenceLedger_DoesNotTreatSupersededPlanFailuresAsCurrentOpenIssues()
    {
        var oldStep = NewStep(
            "step-old",
            "plan-1",
            PlanStepKind.Build,
            PlanStepStatus.Blocked,
            "Old build strategy failed.") with
        {
            LastError = "Old build strategy failed."
        };
        var currentStep = NewStep(
            "step-current",
            "plan-2",
            PlanStepKind.Build,
            PlanStepStatus.Completed,
            "Build succeeded with the replacement strategy.");
        var oldFailure = new RollingToolOutcome(
            "tool-old-failure",
            oldStep.Id,
            "local__dotnet_build",
            "Failed",
            false,
            true,
            null,
            "Old compiler failure.");

        var repeatedOldFailure = oldFailure with { Id = "tool-old-failure-2" };
        var ledger = new EvidenceLedgerBuilder().Build(
            [oldFailure, repeatedOldFailure],
            [oldStep, currentStep],
            [],
            [oldFailure.Id, repeatedOldFailure.Id]);

        Assert.Empty(ledger.OpenIssues);
        Assert.NotEmpty(ledger.RejectedStrategies);
    }

    [Fact]
    public void WebToolQueryLogFormatter_LogsGeneratedSearchQuery()
    {
        var formatted = WebToolQueryLogFormatter.TryFormat(
            NewTool("local__web_research_duck_duck_go", true),
            """{"query":"official package API documentation","maxResultsToOpen":3}""",
            out var message);

        Assert.True(formatted);
        Assert.Contains("official package API documentation", message, StringComparison.Ordinal);
        Assert.Contains("local__web_research_duck_duck_go", message, StringComparison.Ordinal);
    }

    [Fact]
    public void WebToolQueryLogFormatter_DoesNotTreatFilesystemSearchAsWebQuery()
    {
        var formatted = WebToolQueryLogFormatter.TryFormat(
            NewTool("local__search_files", true),
            """{"directory":"C:\\Work","containsText":"query"}""",
            out _);

        Assert.False(formatted);
    }

    [Fact]
    public void RecoveryPrompt_WithCurrentStepDoesNotClaimThatNoStepExists()
    {
        var instruction = RecoveryPromptBuilder.Build(
            RecoveryCause.RepeatedStrategyFailure,
            NewStep("step-current", "plan-2", PlanStepKind.RuntimeVerify, PlanStepStatus.Running, "Verify runtime."),
            "Previous strategy failed.",
            shouldReplan: true);

        Assert.Contains("Current step:", instruction, StringComparison.Ordinal);
        Assert.DoesNotContain("No current step is available", instruction, StringComparison.Ordinal);
    }

    private static ActiveTaskState NewState()
        => new(NewTask(), NewPlan("plan-2", 2, 2), [], "session-1", 1, []);

    private static TaskRun NewTask()
        => new(
            "task-1",
            "test",
            "Create and verify an application.",
            "Create and verify an application.",
            @"C:\Work",
            TaskRunStatus.Running,
            DateTimeOffset.UtcNow);

    private static Plan NewPlan(string id, int version, int segmentNumber)
        => new(id, "task-1", version, "goal", "Active", DateTimeOffset.UtcNow, SegmentNumber: segmentNumber);

    private static PlanStep NewStep(
        string id,
        string planId,
        PlanStepKind kind,
        PlanStepStatus status,
        string objective)
        => new(
            id,
            planId,
            1,
            kind.ToString(),
            objective,
            "[\"Requirement is objectively verified\"]",
            status,
            ResultSummary: status == PlanStepStatus.Completed ? objective : null,
            StepKind: kind);

    private static McpToolDescriptor NewTool(string stableName, bool isReadOnly)
        => new("local", stableName, stableName, stableName, "{}", isReadOnly, isReadOnly);
}
