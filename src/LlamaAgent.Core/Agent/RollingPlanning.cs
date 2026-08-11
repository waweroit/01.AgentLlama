using System.Text;
using System.Text.Json;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Core.Agent;

public sealed record RollingProgressStep(
    int SegmentNumber,
    int PlanVersion,
    int Sequence,
    string Title,
    string Objective,
    string Status,
    string? ResultSummary,
    IReadOnlyList<string> EvidenceRefs,
    string? Error);

public sealed record RollingToolOutcome(
    string Id,
    string? StepId,
    string ToolName,
    string Status,
    bool IsReadOnly,
    bool IsIdempotent,
    string? ResultSummary,
    string? Error,
    EvidenceTrustLevel TrustLevel = EvidenceTrustLevel.Informational,
    string ArtifactValidation = "Accepted");

public sealed record RollingProgressSnapshot(
    string TaskRunId,
    string NormalizedGoal,
    string WorkspacePath,
    int CompletedSegments,
    int NextSegmentNumber,
    IReadOnlyList<RollingProgressStep> Steps,
    IReadOnlyList<RollingToolOutcome> ToolOutcomes,
    IReadOnlyList<string> OpenIssues,
    string? PreviousNextPlanningHint,
    DateTimeOffset CreatedAt,
    EvidenceLedger? EvidenceLedger = null)
{
    public string ToJson()
        => JsonSerializer.Serialize(this, AgentJson.Options);
}

public static class RollingProgressSnapshotBuilder
{
    public static RollingProgressSnapshot Build(
        TaskRun task,
        IReadOnlyList<PlanSegmentHistory> history,
        int nextSegmentNumber,
        IReadOnlyList<RollingToolOutcome>? toolOutcomes = null,
        EvidenceLedger? evidenceLedger = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(history);
        var effectiveToolOutcomes = toolOutcomes ?? [];

        var steps = history
            .OrderBy(segment => segment.Plan.SegmentNumber)
            .ThenBy(segment => segment.Plan.Version)
            .SelectMany(segment => segment.Steps.Select(step => new RollingProgressStep(
                segment.Plan.SegmentNumber,
                segment.Plan.Version,
                step.Sequence,
                step.Title,
                step.Objective,
                step.Status.ToString(),
                step.ResultSummary,
                ParseEvidence(step.EvidenceJson),
                step.LastError)))
            .ToArray();

        var activeSegment = history
            .OrderBy(segment => segment.Plan.SegmentNumber)
            .ThenBy(segment => segment.Plan.Version)
            .LastOrDefault();
        var activeSteps = activeSegment?.Steps ?? [];
        var stepIssues = activeSteps
            .Where(step => step.Status is PlanStepStatus.Blocked or PlanStepStatus.Failed)
            .Select(step => string.IsNullOrWhiteSpace(step.LastError)
                ? $"Segment {activeSegment!.Plan.SegmentNumber}, step {step.Sequence} '{step.Title}' is {step.Status}."
                : $"Segment {activeSegment!.Plan.SegmentNumber}, step {step.Sequence} '{step.Title}': {step.LastError}");
        var activeIncompleteStepIds = activeSteps
            .Where(step => step.Status != PlanStepStatus.Completed)
            .Select(step => step.Id)
            .ToHashSet(StringComparer.Ordinal);
        var toolIssues = effectiveToolOutcomes
            .Where(outcome =>
                string.Equals(outcome.Status, "Pending", StringComparison.OrdinalIgnoreCase)
                || string.Equals(outcome.Status, "Dispatched", StringComparison.OrdinalIgnoreCase)
                || string.Equals(outcome.Status, "UnknownAfterRestart", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(outcome.Status, "Failed", StringComparison.OrdinalIgnoreCase)
                    && (outcome.StepId is null || activeIncompleteStepIds.Contains(outcome.StepId))))
            .Select(outcome => string.IsNullOrWhiteSpace(outcome.Error)
                ? $"Tool {outcome.ToolName} ({outcome.Id}) ended with unresolved status {outcome.Status}."
                : $"Tool {outcome.ToolName} ({outcome.Id}) has an unresolved failure: {outcome.Error}");
        var openIssues = stepIssues
            .Concat(toolIssues)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var completedSegments = history.Count(segment =>
            segment.Steps.Count > 0
            && segment.Steps.All(step => step.Status == PlanStepStatus.Completed));
        var previousHint = history
            .OrderByDescending(segment => segment.Plan.SegmentNumber)
            .ThenByDescending(segment => segment.Plan.Version)
            .Select(segment => segment.Plan.NextPlanningHint)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        return new RollingProgressSnapshot(
            task.Id,
            task.NormalizedGoal,
            task.WorkspacePath,
            completedSegments,
            nextSegmentNumber,
            steps,
            effectiveToolOutcomes,
            openIssues,
            previousHint,
            DateTimeOffset.UtcNow,
            evidenceLedger);
    }

    private static IReadOnlyList<string> ParseEvidence(string? evidenceJson)
    {
        if (string.IsNullOrWhiteSpace(evidenceJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(evidenceJson, AgentJson.Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

public static class PlanningFingerprint
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "as", "at", "be", "by", "do", "for", "from", "in", "is", "it", "of", "on", "or", "the", "to", "with"
    };

    public static string Create(PlanDraft plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var tokens = plan.Steps
            .SelectMany(step => Tokenize(step.Title)
                .Concat(Tokenize(step.Objective))
                .Concat(step.SuccessCriteria.SelectMany(Tokenize)))
            .Where(token => !StopWords.Contains(token))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(token => token, StringComparer.Ordinal)
            .ToArray();
        return string.Join(' ', tokens);
    }

    public static double Similarity(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return 0;
        }

        var leftSet = left.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var rightSet = right.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (leftSet.Count == 0 || rightSet.Count == 0)
        {
            return 0;
        }

        var intersection = leftSet.Count(rightSet.Contains);
        var union = leftSet.Count + rightSet.Count - intersection;
        return union == 0 ? 0 : intersection / (double)union;
    }

    public static int CountConsecutiveSimilar(
        string candidate,
        IEnumerable<PlanSegmentHistory> priorSegments,
        double threshold = 0.82)
    {
        var count = 0;
        foreach (var segment in priorSegments
                     .OrderByDescending(item => item.Plan.SegmentNumber)
                     .ThenByDescending(item => item.Plan.Version))
        {
            if (Similarity(candidate, segment.Plan.Fingerprint) < threshold)
            {
                break;
            }
            count++;
        }
        return count;
    }

    private static IEnumerable<string> Tokenize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        var buffer = new StringBuilder();
        foreach (var character in value.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                buffer.Append(character);
                continue;
            }

            if (buffer.Length > 1)
            {
                yield return buffer.ToString();
            }
            buffer.Clear();
        }
        if (buffer.Length > 1)
        {
            yield return buffer.ToString();
        }
    }
}

