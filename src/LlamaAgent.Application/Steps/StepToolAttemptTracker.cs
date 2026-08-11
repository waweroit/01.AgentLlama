using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Processes;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Steps;

public sealed class StepToolAttemptTracker
{
    private readonly PlanStep _step;
    private readonly IStrategyFailureTracker _strategyFailureTracker;

    private StepToolAttemptTracker(
        PlanStep step,
        IStrategyFailureTracker strategyFailureTracker,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        _step = step;
        _strategyFailureTracker = strategyFailureTracker;
        Attempts = attempts.ToList();
        FailedToolCallCounts = Attempts
            .Where(attempt => string.Equals(attempt.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                attempt => CreateToolCallFingerprint(attempt.ToolName, attempt.ArgumentsJson),
                StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        FailedToolCallErrors = Attempts
            .Where(attempt => string.Equals(attempt.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                attempt => CreateToolCallFingerprint(attempt.ToolName, attempt.ArgumentsJson),
                StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.LastOrDefault()?.Error,
                StringComparer.Ordinal);
        FireAndForgetCallCounts = Attempts
            .Where(attempt => ProcessExecutionPolicy.IsFireAndForgetStartProcessToolName(attempt.ToolName)
                              && string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                attempt => CreateToolCallFingerprint(attempt.ToolName, attempt.ArgumentsJson),
                StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        FailedStrategyCounts = Attempts
            .Where(attempt => string.Equals(attempt.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(CreateStrategyFingerprint, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        FailedStrategyErrors = Attempts
            .Where(attempt => string.Equals(attempt.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(CreateStrategyFingerprint, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.LastOrDefault()?.Error ?? group.LastOrDefault()?.ResultSummary,
                StringComparer.Ordinal);
    }

    public List<ToolAttemptSummary> Attempts { get; }
    public Dictionary<string, int> FailedToolCallCounts { get; }
    public Dictionary<string, string?> FailedToolCallErrors { get; }
    public Dictionary<string, int> FireAndForgetCallCounts { get; }
    public Dictionary<string, int> FailedStrategyCounts { get; }
    public Dictionary<string, string?> FailedStrategyErrors { get; }

    public static StepToolAttemptTracker From(
        PlanStep step,
        IStrategyFailureTracker strategyFailureTracker,
        IReadOnlyList<ToolAttemptSummary> attempts)
        => new(step, strategyFailureTracker, attempts);

    public string CreateStrategyFingerprint(
        string toolName,
        string argumentsJson,
        string? errorOrResult)
        => _strategyFailureTracker.CreateFingerprint(_step, toolName, argumentsJson, errorOrResult);

    public void RecordFailed(
        string toolCallFingerprint,
        string strategyFingerprint,
        string? error)
    {
        FailedToolCallCounts[toolCallFingerprint] = FailedToolCallCounts.GetValueOrDefault(toolCallFingerprint) + 1;
        FailedToolCallErrors[toolCallFingerprint] = error;
        FailedStrategyCounts[strategyFingerprint] = FailedStrategyCounts.GetValueOrDefault(strategyFingerprint) + 1;
        FailedStrategyErrors[strategyFingerprint] = error;
    }

    public void RecordSuccessfulFireAndForget(string toolCallFingerprint)
        => FireAndForgetCallCounts[toolCallFingerprint] = FireAndForgetCallCounts.GetValueOrDefault(toolCallFingerprint) + 1;

    public void ClearToolFailure(string toolCallFingerprint)
    {
        FailedToolCallCounts.Remove(toolCallFingerprint);
        FailedToolCallErrors.Remove(toolCallFingerprint);
    }

    private string CreateStrategyFingerprint(ToolAttemptSummary attempt)
        => _strategyFailureTracker.CreateFingerprint(
            _step,
            attempt.ToolName,
            attempt.ArgumentsJson,
            attempt.Error ?? attempt.ResultSummary);

    private static string CreateToolCallFingerprint(string toolName, string argumentsJson)
    {
        string normalizedArguments;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(argumentsJson);
            normalizedArguments = System.Text.Json.JsonSerializer.Serialize(document.RootElement, AgentJson.Options);
        }
        catch (System.Text.Json.JsonException)
        {
            normalizedArguments = argumentsJson.Trim();
        }
        return toolName + "\n" + normalizedArguments;
    }
}
