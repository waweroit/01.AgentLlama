namespace LlamaAgent.Application.Runtime;

public sealed record RuntimeEvalRunInput(
    string ScenarioId,
    string ConfigurationName,
    string TaskRunId,
    IReadOnlyList<TaskRuntimeEvent> Events);

public sealed record RuntimeEvalTaskReference(
    string ScenarioId,
    string ConfigurationName,
    string TaskRunId);

public sealed record RuntimeEvalScenarioResult(
    string ScenarioId,
    string ScenarioName,
    string ConfigurationName,
    string TaskRunId,
    bool Passed,
    IReadOnlyList<string> Failures,
    AgentRuntimeEvalMetrics Metrics);

public sealed record RuntimeEvalConfigurationSummary(
    string ConfigurationName,
    int Runs,
    int Passed,
    double PassRate,
    double AverageTaskCompletionRate,
    double AverageToolCalls,
    double AverageLlmCalls,
    double AveragePromptTokens,
    double AverageCompletionTokens,
    double AverageDurationMilliseconds,
    double AverageRepeatedToolCalls,
    double AverageInvalidDecisions,
    double AverageEvidenceTrustCoverage);

public sealed record RuntimeEvalReport(
    IReadOnlyList<RuntimeEvalScenarioResult> Results,
    IReadOnlyList<RuntimeEvalConfigurationSummary> Configurations);

public interface IRuntimeEvalRunner
{
    RuntimeEvalReport Evaluate(IReadOnlyList<RuntimeEvalRunInput> runs);

    Task<RuntimeEvalReport> EvaluatePersistedAsync(
        IReadOnlyList<RuntimeEvalTaskReference> taskReferences,
        CancellationToken cancellationToken);
}

public sealed class RuntimeEvalRunner(
    IRuntimeEvalSuite? suite = null,
    IRuntimeTraceExporter? traceExporter = null,
    IRuntimeEventSink? runtimeEventSink = null) : IRuntimeEvalRunner
{
    private static readonly HashSet<string> SupportedMetricNames =
    [
        "task_completion_rate",
        "tool_call_count",
        "llm_call_count",
        "repeated_tool_call_count",
        "invalid_decision_count",
        "recovery_count_by_cause",
        "evidence_trust_coverage",
        "final_audit_pass_by_requirement",
        "prompt_token_usage",
        "completion_token_usage",
        "total_duration_milliseconds",
        "error_count_by_code",
        "workflow_count_by_kind"
    ];

    private readonly IRuntimeEvalSuite _suite = suite ?? new RuntimeEvalSuite();
    private readonly IRuntimeTraceExporter _traceExporter = traceExporter ?? new RuntimeTraceExporter();
    private readonly IRuntimeEventSink _runtimeEventSink = runtimeEventSink ?? NullRuntimeEventSink.Instance;

    public RuntimeEvalReport Evaluate(IReadOnlyList<RuntimeEvalRunInput> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var scenarios = _suite.Scenarios.ToDictionary(scenario => scenario.Id, StringComparer.Ordinal);
        var results = new List<RuntimeEvalScenarioResult>(runs.Count);

        foreach (var run in runs)
        {
            ValidateRunInput(run);
            if (!scenarios.TryGetValue(run.ScenarioId, out var scenario))
            {
                throw new KeyNotFoundException($"Runtime eval scenario '{run.ScenarioId}' is not registered.");
            }

            var failures = EvaluateScenario(scenario, run.Events);
            results.Add(new RuntimeEvalScenarioResult(
                scenario.Id,
                scenario.Name,
                run.ConfigurationName,
                run.TaskRunId,
                failures.Count == 0,
                failures,
                _traceExporter.CalculateMetrics(run.Events)));
        }

        return new RuntimeEvalReport(
            results,
            results
                .GroupBy(result => result.ConfigurationName, StringComparer.Ordinal)
                .Select(CreateConfigurationSummary)
                .OrderByDescending(summary => summary.PassRate)
                .ThenBy(summary => summary.AverageTaskCompletionRate)
                .ThenBy(summary => summary.AverageLlmCalls)
                .ThenBy(summary => summary.AverageToolCalls)
                .ThenBy(summary => summary.ConfigurationName, StringComparer.Ordinal)
                .ToArray());
    }

    public async Task<RuntimeEvalReport> EvaluatePersistedAsync(
        IReadOnlyList<RuntimeEvalTaskReference> taskReferences,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskReferences);
        var inputs = new List<RuntimeEvalRunInput>(taskReferences.Count);
        foreach (var reference in taskReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var events = await _runtimeEventSink
                .LoadTaskEventsAsync(reference.TaskRunId, cancellationToken)
                .ConfigureAwait(false);
            inputs.Add(new RuntimeEvalRunInput(
                reference.ScenarioId,
                reference.ConfigurationName,
                reference.TaskRunId,
                events));
        }
        return Evaluate(inputs);
    }

    private List<string> EvaluateScenario(
        RuntimeEvalScenario scenario,
        IReadOnlyList<TaskRuntimeEvent> events)
    {
        var failures = new List<string>();
        var eventTypes = events.Select(item => item.Type).ToHashSet();
        foreach (var expectedEvent in scenario.ExpectedEvents.Distinct())
        {
            if (!eventTypes.Contains(expectedEvent))
            {
                failures.Add($"Missing expected event: {expectedEvent}.");
            }
        }

        foreach (var metric in scenario.RequiredMetrics.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!SupportedMetricNames.Contains(metric))
            {
                failures.Add($"Scenario requires unsupported metric '{metric}'.");
            }
        }

        var metrics = _traceExporter.CalculateMetrics(events);
        var acceptance = scenario.Acceptance ?? new RuntimeEvalAcceptanceCriteria();
        if (acceptance.RequireTerminalEvent && !HasTerminalEvent(events))
        {
            failures.Add("The trace has no terminal task event or terminal runtime phase.");
        }
        if (acceptance.RequireSuccessfulCompletion
            && events.All(item => item.Type != TaskRuntimeEventType.TaskCompleted))
        {
            failures.Add("The scenario requires successful task completion.");
        }
        AddMaximumFailure(failures, "repeated tool calls", metrics.RepeatedToolCallCount, acceptance.MaxRepeatedToolCalls);
        AddMaximumFailure(failures, "invalid decisions", metrics.InvalidDecisionCount, acceptance.MaxInvalidDecisions);
        AddMaximumFailure(failures, "tool calls", metrics.ToolCallCount, acceptance.MaxToolCalls);
        AddMaximumFailure(failures, "LLM calls", metrics.LlmCallCount, acceptance.MaxLlmCalls);
        if (acceptance.MinimumEvidenceTrustCoverage.HasValue
            && metrics.EvidenceTrustCoverage < acceptance.MinimumEvidenceTrustCoverage.Value)
        {
            failures.Add(
                $"Evidence trust coverage {metrics.EvidenceTrustCoverage:0.###} is below the required {acceptance.MinimumEvidenceTrustCoverage.Value:0.###}.");
        }
        return failures;
    }

    private static bool HasTerminalEvent(IReadOnlyList<TaskRuntimeEvent> events)
        => events.Any(item => item.Type == TaskRuntimeEventType.TaskCompleted
                              || item.Phase is LlamaAgent.Core.Domain.TaskRuntimePhase.Completed
                                  or LlamaAgent.Core.Domain.TaskRuntimePhase.Failed
                                  or LlamaAgent.Core.Domain.TaskRuntimePhase.WaitingForUser
                                  or LlamaAgent.Core.Domain.TaskRuntimePhase.PausedByUser);

    private static void AddMaximumFailure(
        ICollection<string> failures,
        string metricName,
        int actual,
        int? maximum)
    {
        if (maximum.HasValue && actual > maximum.Value)
        {
            failures.Add($"The trace used {actual} {metricName}; maximum is {maximum.Value}.");
        }
    }

    private static RuntimeEvalConfigurationSummary CreateConfigurationSummary(
        IGrouping<string, RuntimeEvalScenarioResult> group)
    {
        var runs = group.ToArray();
        return new RuntimeEvalConfigurationSummary(
            group.Key,
            runs.Length,
            runs.Count(result => result.Passed),
            Average(runs, result => result.Passed ? 1 : 0),
            Average(runs, result => result.Metrics.TaskCompletionRate),
            Average(runs, result => result.Metrics.ToolCallCount),
            Average(runs, result => result.Metrics.LlmCallCount),
            Average(runs, result => result.Metrics.PromptTokenUsage),
            Average(runs, result => result.Metrics.CompletionTokenUsage),
            Average(runs, result => result.Metrics.TotalDurationMilliseconds),
            Average(runs, result => result.Metrics.RepeatedToolCallCount),
            Average(runs, result => result.Metrics.InvalidDecisionCount),
            Average(runs, result => result.Metrics.EvidenceTrustCoverage));
    }

    private static double Average<T>(IReadOnlyCollection<T> values, Func<T, double> selector)
        => values.Count == 0 ? 0 : values.Average(selector);

    private static void ValidateRunInput(RuntimeEvalRunInput run)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(run.ScenarioId);
        ArgumentException.ThrowIfNullOrWhiteSpace(run.ConfigurationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(run.TaskRunId);
        ArgumentNullException.ThrowIfNull(run.Events);
        if (run.Events.Any(item => !string.Equals(item.TaskRunId, run.TaskRunId, StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                $"Runtime eval run '{run.TaskRunId}' contains events belonging to a different task.");
        }
    }
}
