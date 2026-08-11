using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Runtime;

public interface IRuntimeTraceExporter
{
    string ToJsonLines(IEnumerable<TaskRuntimeEvent> events);

    AgentRuntimeEvalMetrics CalculateMetrics(IEnumerable<TaskRuntimeEvent> events);
}

public sealed class RuntimeTraceExporter : IRuntimeTraceExporter
{
    public string ToJsonLines(IEnumerable<TaskRuntimeEvent> events)
        => string.Join(
            Environment.NewLine,
            events.Select(item => JsonSerializer.Serialize(
                item with { CreatedAt = item.CreatedAt ?? DateTimeOffset.UtcNow },
                LlamaAgent.Core.Agent.AgentJson.Options)));

    public AgentRuntimeEvalMetrics CalculateMetrics(IEnumerable<TaskRuntimeEvent> events)
    {
        var materialized = events.ToArray();
        var taskIds = materialized.Select(item => item.TaskRunId).Distinct(StringComparer.Ordinal).ToArray();
        var completedTaskIds = materialized
            .Where(item => item.Type == TaskRuntimeEventType.TaskCompleted)
            .Select(item => item.TaskRunId)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var recoveryByCause = materialized
            .Where(item => item.Type == TaskRuntimeEventType.RecoveryStarted)
            .Select(item => item.RecoveryCause ?? TryReadRecoveryCause(item.Message))
            .Where(cause => cause is not null)
            .Cast<RecoveryCause>()
            .GroupBy(cause => cause)
            .ToDictionary(group => group.Key, group => group.Count());
        var promptTokenUsage = materialized.Sum(item =>
            item.PromptTokens ?? TryReadInt(item.Message, "tokens") ?? 0);
        var completionTokenUsage = materialized.Sum(item => item.CompletionTokens ?? 0);
        var totalDurationMilliseconds = materialized.Sum(item => item.DurationMilliseconds ?? 0L);
        var errorCountByCode = materialized
            .Where(item => !string.IsNullOrWhiteSpace(item.ErrorCode))
            .GroupBy(item => item.ErrorCode!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var workflowCountByKind = materialized
            .Where(item => !string.IsNullOrWhiteSpace(item.WorkflowKind))
            .GroupBy(item => item.WorkflowKind!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

        return new AgentRuntimeEvalMetrics(
            TaskCompletionRate: taskIds.Length == 0 ? 0 : (double)completedTaskIds / taskIds.Length,
            ToolCallCount: materialized.Count(item => item.Type == TaskRuntimeEventType.ToolRequested),
            RepeatedToolCallCount: materialized.Count(item =>
                item.IsRepeated
                || (item.Type is (TaskRuntimeEventType.ToolRequested or TaskRuntimeEventType.DecisionRejected)
                    && ContainsAny(item.Message, "repeat", "repeated", "identical"))),
            InvalidDecisionCount: materialized.Count(item => item.Type == TaskRuntimeEventType.DecisionRejected),
            RecoveryCountByCause: recoveryByCause,
            EvidenceTrustCoverage: CalculateEvidenceTrustCoverage(materialized),
            FinalAuditPassByRequirement: BuildFinalAuditPassMap(materialized),
            PromptTokenUsage: promptTokenUsage,
            CompletionTokenUsage: completionTokenUsage,
            LlmCallCount: materialized.Count(item => item.Type == TaskRuntimeEventType.LlmRequested),
            TotalDurationMilliseconds: totalDurationMilliseconds,
            ErrorCountByCode: errorCountByCode,
            WorkflowCountByKind: workflowCountByKind);
    }

    private static double CalculateEvidenceTrustCoverage(IReadOnlyList<TaskRuntimeEvent> events)
    {
        var evidenceEvents = events
            .Where(item => item.Type is TaskRuntimeEventType.ToolCompleted or TaskRuntimeEventType.StepCompleted)
            .ToArray();
        if (evidenceEvents.Length == 0)
        {
            return 0;
        }

        var trusted = evidenceEvents.Count(item =>
            item.EvidenceTrustLevel is EvidenceTrustLevel.Observed or EvidenceTrustLevel.Verified
            || (item.EvidenceTrustLevel is null && ContainsAny(item.Message, "Observed", "Verified")));
        return (double)trusted / evidenceEvents.Length;
    }

    private static IReadOnlyDictionary<string, bool> BuildFinalAuditPassMap(IReadOnlyList<TaskRuntimeEvent> events)
        => events
            .Where(item => item.Type == TaskRuntimeEventType.FinalAuditCompleted)
            .Select((item, index) => new
            {
                Key = item.RequirementId
                      ?? TryReadString(item.Message, "requirementId")
                      ?? $"final-audit-{index + 1}",
                Passed = item.RequirementPassed
                         ?? (ContainsAny(item.Message, "pass", "passed", "satisfied", "true")
                             && !ContainsAny(item.Message, "open issue", "failed", "false"))
            })
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last().Passed, StringComparer.Ordinal);

    private static RecoveryCause? TryReadRecoveryCause(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }
        foreach (var cause in Enum.GetValues<RecoveryCause>())
        {
            if (message.Contains(cause.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return cause;
            }
        }
        return null;
    }

    private static int? TryReadInt(string? message, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }
        var match = System.Text.RegularExpressions.Regex.Match(
            message,
            $@"{System.Text.RegularExpressions.Regex.Escape(propertyName)}[""'\s:=]+(?<value>\d+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success && int.TryParse(match.Groups["value"].Value, out var value) ? value : null;
    }

    private static string? TryReadString(string? message, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }
        var match = System.Text.RegularExpressions.Regex.Match(
            message,
            $@"{System.Text.RegularExpressions.Regex.Escape(propertyName)}[""'\s:=]+(?<value>[A-Za-z0-9_.-]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["value"].Value : null;
    }

    private static bool ContainsAny(string? value, params string[] fragments)
        => fragments.Any(fragment => value?.Contains(fragment, StringComparison.OrdinalIgnoreCase) == true);
}

public sealed record AgentRuntimeEvalMetrics(
    double TaskCompletionRate,
    int ToolCallCount,
    int RepeatedToolCallCount,
    int InvalidDecisionCount,
    IReadOnlyDictionary<RecoveryCause, int> RecoveryCountByCause,
    double EvidenceTrustCoverage,
    IReadOnlyDictionary<string, bool> FinalAuditPassByRequirement,
    int PromptTokenUsage,
    int CompletionTokenUsage = 0,
    int LlmCallCount = 0,
    long TotalDurationMilliseconds = 0,
    IReadOnlyDictionary<string, int>? ErrorCountByCode = null,
    IReadOnlyDictionary<string, int>? WorkflowCountByKind = null);
