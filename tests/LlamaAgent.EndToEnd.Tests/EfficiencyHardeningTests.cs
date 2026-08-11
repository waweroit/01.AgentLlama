using LlamaAgent.Application.Runtime;
using LlamaAgent.Application.Tools;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class EfficiencyHardeningTests
{
    [Fact]
    public void ToolSelector_PrioritizesDeclaredCapabilityOverMisleadingToolName()
    {
        var selector = new ToolSelector();
        var step = NewStep(PlanStepKind.Build);
        var tools = new[]
        {
            new McpToolDescriptor(
                "local",
                "opaque-executor",
                "local__opaque_executor",
                "Execute a project operation.",
                "{}",
                false,
                true,
                ["dotnet.build"],
                McpToolSideEffect.LocalWrite,
                McpToolCost.High,
                McpToolLatency.High),
            new McpToolDescriptor(
                "local",
                "dotnet-build-looking-name",
                "local__dotnet_build_fake",
                "Name-only decoy.",
                "{}",
                true,
                true,
                ["filesystem.read"],
                McpToolSideEffect.None,
                McpToolCost.Low,
                McpToolLatency.Low)
        };

        var selected = selector.SelectRelevantTools(NewState(step), step, tools);

        Assert.Equal("local__opaque_executor", selected[0].StableName);
    }

    [Fact]
    public void RuntimeTraceExporter_UsesTypedMetricsWithoutParsingMessageText()
    {
        var events = new[]
        {
            new TaskRuntimeEvent(
                TaskRuntimeEventType.TaskStarted,
                "task-typed",
                WorkflowKind: "DirectWorkflow"),
            new TaskRuntimeEvent(
                TaskRuntimeEventType.LlmRequested,
                "task-typed",
                PromptTokens: 120,
                CompletionTokens: 30,
                DurationMilliseconds: 450),
            new TaskRuntimeEvent(
                TaskRuntimeEventType.ToolRequested,
                "task-typed",
                ToolName: "local__dotnet_build",
                IsRepeated: true),
            new TaskRuntimeEvent(
                TaskRuntimeEventType.ToolCompleted,
                "task-typed",
                ToolName: "local__dotnet_build",
                EvidenceTrustLevel: EvidenceTrustLevel.Verified,
                DurationMilliseconds: 800),
            new TaskRuntimeEvent(
                TaskRuntimeEventType.RecoveryStarted,
                "task-typed",
                RecoveryCause: RecoveryCause.DependencyApiMismatch,
                ErrorCode: "API_MISMATCH"),
            new TaskRuntimeEvent(
                TaskRuntimeEventType.FinalAuditCompleted,
                "task-typed",
                RequirementId: "build-success",
                RequirementPassed: true),
            new TaskRuntimeEvent(TaskRuntimeEventType.TaskCompleted, "task-typed")
        };

        var metrics = new RuntimeTraceExporter().CalculateMetrics(events);

        Assert.Equal(1, metrics.TaskCompletionRate);
        Assert.Equal(1, metrics.LlmCallCount);
        Assert.Equal(120, metrics.PromptTokenUsage);
        Assert.Equal(30, metrics.CompletionTokenUsage);
        Assert.Equal(1250, metrics.TotalDurationMilliseconds);
        Assert.Equal(1, metrics.RepeatedToolCallCount);
        Assert.Equal(1, metrics.RecoveryCountByCause[RecoveryCause.DependencyApiMismatch]);
        Assert.True(metrics.FinalAuditPassByRequirement["build-success"]);
        Assert.Equal(1, metrics.ErrorCountByCode!["API_MISMATCH"]);
        Assert.Equal(1, metrics.WorkflowCountByKind!["DirectWorkflow"]);
        Assert.Equal(1, metrics.EvidenceTrustCoverage);
    }

    private static ActiveTaskState NewState(PlanStep step)
    {
        var task = new TaskRun(
            "task-1",
            "Task",
            "Build project",
            "Build project",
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
            SegmentGoal: task.OriginalGoal,
            IsFinalSegment: true);
        return new ActiveTaskState(task, plan, [step], "session-1", 1, []);
    }

    private static PlanStep NewStep(PlanStepKind kind)
        => new(
            "step-1",
            "plan-1",
            1,
            "Build project",
            "Build the project and capture compiler evidence.",
            "[\"Build succeeds\"]",
            PlanStepStatus.Running,
            StepKind: kind);
}
