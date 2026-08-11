using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Core.Tests;

public sealed class TaskResultFormatterTests
{
    [Fact]
    public void Format_UsesPersistedStepResultsForCompletedTask()
    {
        var finishedAt = DateTimeOffset.Parse("2026-07-18T01:28:32+02:00");
        var state = new ActiveTaskState(
            new TaskRun(
                "task-1",
                "test",
                "create app",
                "create app",
                @"C:\Temp",
                TaskRunStatus.Completed,
                finishedAt.AddMinutes(-3),
                finishedAt.AddMinutes(-3),
                finishedAt,
                "plan-1",
                "session-1"),
            new Plan("plan-1", "task-1", 1, "create app", "Completed", finishedAt.AddMinutes(-3)),
            [
                new PlanStep(
                    "step-1",
                    "plan-1",
                    1,
                    "Build",
                    "Build application",
                    "[]",
                    PlanStepStatus.Completed,
                    ResultSummary: "Build succeeded with 0 errors."),
                new PlanStep(
                    "step-2",
                    "plan-1",
                    2,
                    "Run",
                    "Run application",
                    "[]",
                    PlanStepStatus.Completed,
                    ResultSummary: "Displayed Hello, World! and waited for a key press.")
            ],
            "session-1",
            1,
            []);

        var report = TaskResultFormatter.Format(state);

        Assert.Contains("Status: Completed", report, StringComparison.Ordinal);
        Assert.Contains("Progress: 2/2", report, StringComparison.Ordinal);
        Assert.Contains("Final result:", report, StringComparison.Ordinal);
        Assert.Contains("Displayed Hello, World!", report, StringComparison.Ordinal);
        Assert.Contains("Build succeeded with 0 errors.", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildCompletionLogSummary_IncludesTaskWorkspaceAndFinalResult()
    {
        var state = new ActiveTaskState(
            new TaskRun("task-1", "test", "goal", "goal", @"C:\Temp", TaskRunStatus.Completed, DateTimeOffset.UtcNow),
            new Plan("plan-1", "task-1", 1, "goal", "Completed", DateTimeOffset.UtcNow),
            [new PlanStep("step-1", "plan-1", 1, "Done", "Done", "[]", PlanStepStatus.Completed, ResultSummary: "Final evidence confirmed.")],
            "session-1",
            1,
            []);

        var summary = TaskResultFormatter.BuildCompletionLogSummary(state, "Completed.");

        Assert.Contains("task-1", summary, StringComparison.Ordinal);
        Assert.Contains(@"C:\Temp", summary, StringComparison.Ordinal);
        Assert.Contains("Final evidence confirmed.", summary, StringComparison.Ordinal);
    }
}
