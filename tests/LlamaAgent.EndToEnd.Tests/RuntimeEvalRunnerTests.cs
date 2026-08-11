using LlamaAgent.Application.Runtime;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RuntimeEvalRunnerTests
{
    [Fact]
    public void Evaluate_PassesTraceThatMeetsExpectedEventsAndBudgets()
    {
        var runner = CreateRunner();
        var events = SuccessfulTrace("task-good", llmCalls: 1, toolCalls: 1);

        var report = runner.Evaluate(
        [
            new RuntimeEvalRunInput("build-eval", "efficient", "task-good", events)
        ]);

        var result = Assert.Single(report.Results);
        Assert.True(result.Passed);
        Assert.Empty(result.Failures);
        Assert.Equal(1, result.Metrics.LlmCallCount);
        Assert.Equal(1, result.Metrics.ToolCallCount);
        var summary = Assert.Single(report.Configurations);
        Assert.Equal(1, summary.PassRate);
    }

    [Fact]
    public void Evaluate_FailsMissingExpectedEventAndExceededBudgets()
    {
        var runner = CreateRunner();
        var events = new List<TaskRuntimeEvent>
        {
            new(TaskRuntimeEventType.TaskStarted, "task-bad")
        };
        events.AddRange(Enumerable.Range(0, 3)
            .Select(_ => new TaskRuntimeEvent(TaskRuntimeEventType.LlmRequested, "task-bad")));
        events.Add(new TaskRuntimeEvent(
            TaskRuntimeEventType.RecoveryStarted,
            "task-bad",
            Phase: TaskRuntimePhase.WaitingForUser,
            IsRepeated: true));

        var report = runner.Evaluate(
        [
            new RuntimeEvalRunInput("build-eval", "inefficient", "task-bad", events)
        ]);

        var result = Assert.Single(report.Results);
        Assert.False(result.Passed);
        Assert.Contains(result.Failures, failure => failure.Contains("ToolCompleted", StringComparison.Ordinal));
        Assert.Contains(result.Failures, failure => failure.Contains("successful task completion", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Failures, failure => failure.Contains("LLM calls", StringComparison.Ordinal));
        Assert.Contains(result.Failures, failure => failure.Contains("repeated tool calls", StringComparison.Ordinal));
    }

    [Fact]
    public void Evaluate_OrdersConfigurationComparisonByPassRateThenEfficiency()
    {
        var runner = CreateRunner();
        var efficient = SuccessfulTrace("task-efficient", llmCalls: 1, toolCalls: 1);
        var slower = SuccessfulTrace("task-slower", llmCalls: 2, toolCalls: 2);
        var failed = new[]
        {
            new TaskRuntimeEvent(TaskRuntimeEventType.TaskStarted, "task-failed"),
            new TaskRuntimeEvent(TaskRuntimeEventType.LlmRequested, "task-failed"),
            new TaskRuntimeEvent(TaskRuntimeEventType.LlmRequested, "task-failed"),
            new TaskRuntimeEvent(TaskRuntimeEventType.LlmRequested, "task-failed", Phase: TaskRuntimePhase.Failed)
        };

        var report = runner.Evaluate(
        [
            new RuntimeEvalRunInput("build-eval", "efficient", "task-efficient", efficient),
            new RuntimeEvalRunInput("build-eval", "slower", "task-slower", slower),
            new RuntimeEvalRunInput("build-eval", "slower", "task-failed", failed)
        ]);

        Assert.Equal("efficient", report.Configurations[0].ConfigurationName);
        Assert.Equal(1, report.Configurations[0].PassRate);
        Assert.Equal(0.5, report.Configurations[1].PassRate);
        Assert.True(report.Configurations[0].AverageLlmCalls < report.Configurations[1].AverageLlmCalls);
    }

    [Fact]
    public async Task EvaluatePersistedAsync_LoadsEventsFromRuntimeSink()
    {
        var sink = new InMemoryRuntimeEventSink();
        foreach (var runtimeEvent in SuccessfulTrace("task-persisted", llmCalls: 1, toolCalls: 1))
        {
            await sink.RecordAsync(runtimeEvent, CancellationToken.None);
        }
        var runner = new RuntimeEvalRunner(new TestEvalSuite(), new RuntimeTraceExporter(), sink);

        var report = await runner.EvaluatePersistedAsync(
        [
            new RuntimeEvalTaskReference("build-eval", "persisted", "task-persisted")
        ],
            CancellationToken.None);

        Assert.True(Assert.Single(report.Results).Passed);
    }

    [Fact]
    public void Evaluate_RejectsEventsFromAnotherTask()
    {
        var runner = CreateRunner();
        var input = new RuntimeEvalRunInput(
            "build-eval",
            "config",
            "task-one",
            [new TaskRuntimeEvent(TaskRuntimeEventType.TaskStarted, "task-two")]);

        Assert.Throws<InvalidDataException>(() => runner.Evaluate([input]));
    }

    private static RuntimeEvalRunner CreateRunner()
        => new(new TestEvalSuite(), new RuntimeTraceExporter(), NullRuntimeEventSink.Instance);

    private static IReadOnlyList<TaskRuntimeEvent> SuccessfulTrace(
        string taskId,
        int llmCalls,
        int toolCalls)
    {
        var events = new List<TaskRuntimeEvent>
        {
            new(TaskRuntimeEventType.TaskStarted, taskId, WorkflowKind: "DirectWorkflow"),
            new(TaskRuntimeEventType.PlanGenerated, taskId, WorkflowKind: "DirectWorkflow")
        };
        for (var index = 0; index < llmCalls; index++)
        {
            events.Add(new TaskRuntimeEvent(TaskRuntimeEventType.LlmRequested, taskId));
            events.Add(new TaskRuntimeEvent(
                TaskRuntimeEventType.LlmCompleted,
                taskId,
                PromptTokens: 100,
                CompletionTokens: 20,
                DurationMilliseconds: 100));
        }
        for (var index = 0; index < toolCalls; index++)
        {
            events.Add(new TaskRuntimeEvent(
                TaskRuntimeEventType.ToolRequested,
                taskId,
                ToolName: "local__dotnet_build"));
            events.Add(new TaskRuntimeEvent(
                TaskRuntimeEventType.ToolCompleted,
                taskId,
                ToolName: "local__dotnet_build",
                EvidenceTrustLevel: EvidenceTrustLevel.Verified,
                DurationMilliseconds: 200));
        }
        events.Add(new TaskRuntimeEvent(
            TaskRuntimeEventType.StepCompleted,
            taskId,
            EvidenceTrustLevel: EvidenceTrustLevel.Verified));
        events.Add(new TaskRuntimeEvent(
            TaskRuntimeEventType.TaskCompleted,
            taskId,
            Phase: TaskRuntimePhase.Completed));
        return events;
    }

    private sealed class TestEvalSuite : IRuntimeEvalSuite
    {
        public IReadOnlyList<RuntimeEvalScenario> Scenarios { get; } =
        [
            new RuntimeEvalScenario(
                "build-eval",
                "Build evaluation",
                "Build the project.",
                [
                    TaskRuntimeEventType.TaskStarted,
                    TaskRuntimeEventType.PlanGenerated,
                    TaskRuntimeEventType.ToolCompleted,
                    TaskRuntimeEventType.StepCompleted,
                    TaskRuntimeEventType.TaskCompleted
                ],
                [
                    "tool_call_count",
                    "llm_call_count",
                    "evidence_trust_coverage",
                    "prompt_token_usage"
                ],
                new RuntimeEvalAcceptanceCriteria(
                    RequireTerminalEvent: true,
                    RequireSuccessfulCompletion: true,
                    MaxRepeatedToolCalls: 0,
                    MaxInvalidDecisions: 0,
                    MaxToolCalls: 3,
                    MaxLlmCalls: 2,
                    MinimumEvidenceTrustCoverage: 1))
        ];
    }

    private sealed class InMemoryRuntimeEventSink : IRuntimeEventSink
    {
        private readonly Dictionary<string, List<TaskRuntimeEvent>> _events = new(StringComparer.Ordinal);

        public Task RecordAsync(TaskRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
        {
            if (!_events.TryGetValue(runtimeEvent.TaskRunId, out var list))
            {
                list = [];
                _events.Add(runtimeEvent.TaskRunId, list);
            }
            list.Add(runtimeEvent);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<TaskRuntimeEvent>> LoadTaskEventsAsync(
            string taskRunId,
            CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<TaskRuntimeEvent>>(
                _events.TryGetValue(taskRunId, out var list) ? list.ToArray() : []);
    }
}
