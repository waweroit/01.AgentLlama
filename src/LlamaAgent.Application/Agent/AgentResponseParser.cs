using System.Text.Json;
using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Agent;

public static class AgentResponseParser
{
    public static PlanDraft ParsePlan(string content)
    {
        using var document = JsonDocument.Parse(ExtractJson(content));
        var root = document.RootElement;
        var goal = RequiredString(root, "goal");
        if (!root.TryGetProperty("steps", out var stepsNode) || stepsNode.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Plan must contain a steps array.");
        }

        var steps = new List<PlanStepDraft>();
        foreach (var node in stepsNode.EnumerateArray())
        {
            var criteria = node.TryGetProperty("successCriteria", out var criteriaNode)
                           && criteriaNode.ValueKind == JsonValueKind.Array
                ? criteriaNode.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(item => item.Length > 0)
                    .ToArray()
                : [];
            if (criteria.Length == 0)
            {
                throw new InvalidDataException("Every plan step requires at least one success criterion.");
            }

            var title = RequiredString(node, "title");
            var objective = RequiredString(node, "objective");
            var kind = ReadStepKind(node, title, objective, criteria);
            var allowedToolPhases = ReadStringArray(node, "allowedToolPhases", 20);

            steps.Add(new PlanStepDraft(
                title,
                objective,
                criteria,
                kind,
                allowedToolPhases));
        }

        if (steps.Count is < 1 or > 20)
        {
            throw new InvalidDataException("Plan must contain between 1 and 20 steps.");
        }

        var summary = root.TryGetProperty("planningSummary", out var summaryNode)
                      && summaryNode.ValueKind == JsonValueKind.String
            ? summaryNode.GetString()
            : null;
        var segmentGoal = root.TryGetProperty("segmentGoal", out var segmentGoalNode)
                          && segmentGoalNode.ValueKind == JsonValueKind.String
            ? segmentGoalNode.GetString()
            : null;
        var isFinalSegment = !root.TryGetProperty("isFinalSegment", out var finalNode)
                             || finalNode.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                             || finalNode.GetBoolean();
        var nextPlanningHint = root.TryGetProperty("nextPlanningHint", out var hintNode)
                               && hintNode.ValueKind == JsonValueKind.String
            ? hintNode.GetString()
            : null;
        var segmentNumber = root.TryGetProperty("segmentNumber", out var segmentNode)
                            && segmentNode.ValueKind == JsonValueKind.Number
            ? segmentNode.GetInt32()
            : 1;
        return new PlanDraft(
            goal,
            steps,
            summary,
            segmentGoal,
            isFinalSegment,
            nextPlanningHint,
            Math.Max(1, segmentNumber));
    }

    public static FinalGoalAuditResult ParseFinalGoalAudit(
        string content,
        RollingProgressSnapshot snapshot)
    {
        using var document = JsonDocument.Parse(ExtractJson(content));
        var root = document.RootElement;
        if (!root.TryGetProperty("goalSatisfied", out var satisfiedNode)
            || satisfiedNode.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidDataException("Final audit requires boolean property 'goalSatisfied'.");
        }

        var goalSatisfied = satisfiedNode.GetBoolean();
        var summary = RequiredString(root, "summary");
        var openIssues = root.TryGetProperty("openIssues", out var issuesNode)
                         && issuesNode.ValueKind == JsonValueKind.Array
            ? issuesNode.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];
        var evidenceRefs = root.TryGetProperty("evidenceRefs", out var evidenceNode)
                           && evidenceNode.ValueKind == JsonValueKind.Array
            ? evidenceNode.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString() ?? string.Empty)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : [];

        if (goalSatisfied
            && root.TryGetProperty("requirements", out var requirementsNode)
            && requirementsNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var requirement in requirementsNode.EnumerateArray())
            {
                if (requirement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var status = requirement.TryGetProperty("status", out var statusNode)
                             && statusNode.ValueKind == JsonValueKind.String
                    ? statusNode.GetString()
                    : null;
                if (!string.Equals(status, "passed", StringComparison.OrdinalIgnoreCase))
                {
                    var id = requirement.TryGetProperty("id", out var idNode)
                             && idNode.ValueKind == JsonValueKind.String
                        ? idNode.GetString()
                        : "unknown";
                    throw new InvalidDataException(
                        $"Final audit cannot satisfy the goal while requirement '{id}' is not passed.");
                }
            }
        }

        var knownEvidence = snapshot.Steps
            .SelectMany(step => step.EvidenceRefs)
            .ToHashSet(StringComparer.Ordinal);
        var toolOutcomesById = snapshot.ToolOutcomes
            .ToDictionary(outcome => outcome.Id, StringComparer.Ordinal);
        foreach (var evidenceRef in evidenceRefs)
        {
            if (!knownEvidence.Contains(evidenceRef))
            {
                throw new InvalidDataException($"Final audit references unknown evidence '{evidenceRef}'.");
            }

            if (evidenceRef.StartsWith("tool-", StringComparison.Ordinal)
                && (!toolOutcomesById.TryGetValue(evidenceRef, out var outcome)
                    || !string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(
                    $"Final audit cannot use failed or unresolved tool evidence '{evidenceRef}' as proof of success.");
            }
        }

        if (goalSatisfied && snapshot.OpenIssues.Count > 0)
        {
            throw new InvalidDataException(
                "Final audit cannot satisfy the goal while the progress snapshot contains unresolved issues.");
        }
        if (goalSatisfied && openIssues.Length > 0)
        {
            throw new InvalidDataException("Final audit cannot set goalSatisfied=true while openIssues is non-empty.");
        }
        if (!goalSatisfied && openIssues.Length == 0)
        {
            throw new InvalidDataException("Final audit with goalSatisfied=false requires at least one open issue.");
        }
        if (goalSatisfied && knownEvidence.Count > 0 && evidenceRefs.Length == 0)
        {
            throw new InvalidDataException("A successful final audit must cite persisted evidence from the progress snapshot.");
        }

        var nextPlanningHint = root.TryGetProperty("nextPlanningHint", out var hintNode)
                               && hintNode.ValueKind == JsonValueKind.String
            ? hintNode.GetString()
            : null;
        return new FinalGoalAuditResult(
            goalSatisfied,
            summary,
            openIssues,
            evidenceRefs,
            nextPlanningHint);
    }

    public static AgentDecisionResponse ParseDecision(string content)
    {
        using var document = JsonDocument.Parse(ExtractJson(content));
        var root = document.RootElement;
        var decisionText = RequiredString(root, "decision").Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant();
        var decision = decisionText switch
        {
            "continue" => AgentControlDecision.Continue,
            "complete_step" => AgentControlDecision.CompleteStep,
            "revise_plan" => AgentControlDecision.RevisePlan,
            "blocked" => AgentControlDecision.Blocked,
            "complete_task" => AgentControlDecision.CompleteTask,
            "fail_task" => AgentControlDecision.FailTask,
            _ => throw new InvalidDataException($"Unsupported decision '{decisionText}'.")
        };
        var message = RequiredString(root, "message");

        StepResult? stepResult = null;
        if (root.TryGetProperty("stepResult", out var resultNode)
            && resultNode.ValueKind == JsonValueKind.Object)
        {
            var evidence = ReadStringArray(resultNode, "evidenceRefs", 50);
            var met = resultNode.TryGetProperty("successCriteriaMet", out var metNode)
                      && metNode.ValueKind is JsonValueKind.True or JsonValueKind.False
                      && metNode.GetBoolean();
            stepResult = new StepResult(RequiredString(resultNode, "summary"), met, evidence);
        }

        PlanDraft? revision = null;
        if (root.TryGetProperty("planRevision", out var revisionNode)
            && revisionNode.ValueKind == JsonValueKind.Object)
        {
            revision = ParsePlan(revisionNode.GetRawText());
        }

        BlockerReport? blocker = null;
        if (root.TryGetProperty("blocker", out var blockerNode)
            && blockerNode.ValueKind == JsonValueKind.Object)
        {
            blocker = new BlockerReport(
                RequiredString(blockerNode, "type"),
                ReadStringArray(blockerNode, "evidenceRefs", 20),
                ReadStringArray(blockerNode, "attemptedAlternatives", 20));
        }

        var memories = new List<MemoryCandidate>();
        if (root.TryGetProperty("memoryCandidates", out var memoryNode)
            && memoryNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in memoryNode.EnumerateArray().Take(20))
            {
                var tags = ReadStringArray(item, "tags", 12)
                    .Select(tag => tag.Length <= 80 ? tag : tag[..80])
                    .ToArray();
                var scope = NormalizeMemoryValue(
                    RequiredString(item, "scope"),
                    ["Global", "Workspace", "Task"],
                    "scope");
                var category = NormalizeMemoryValue(
                    RequiredString(item, "category"),
                    ["Fact", "Decision", "Constraint", "UserPreference", "Environment", "Artifact", "Lesson", "FailurePattern", "OpenIssue"],
                    "category");
                var memoryKey = RequiredString(item, "memoryKey").Trim();
                var memoryContent = RequiredString(item, "content").Trim();
                if (memoryKey.Length > 160)
                {
                    throw new InvalidDataException("memoryCandidates[].memoryKey cannot exceed 160 characters.");
                }
                if (memoryContent.Length > 4000)
                {
                    throw new InvalidDataException("memoryCandidates[].content cannot exceed 4000 characters.");
                }

                memories.Add(new MemoryCandidate(
                    scope,
                    category,
                    memoryKey,
                    memoryContent,
                    tags,
                    Math.Clamp(
                        item.TryGetProperty("importance", out var importanceNode) && importanceNode.ValueKind == JsonValueKind.Number
                            ? importanceNode.GetInt32()
                            : 50,
                        0,
                        100),
                    Math.Clamp(
                        item.TryGetProperty("confidence", out var confidenceNode) && confidenceNode.ValueKind == JsonValueKind.Number
                            ? confidenceNode.GetDouble()
                            : 0.7,
                        0,
                        1)));
            }
        }

        return new AgentDecisionResponse(decision, message, stepResult, revision, memories, blocker);
    }

    public static string ExtractJson(string content)
    {
        var trimmed = content.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = trimmed.IndexOf('\n');
            var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewLine >= 0 && lastFence > firstNewLine)
            {
                trimmed = trimmed[(firstNewLine + 1)..lastFence].Trim();
            }
        }

        var objectStart = trimmed.IndexOf('{');
        var objectEnd = trimmed.LastIndexOf('}');
        if (objectStart < 0 || objectEnd < objectStart)
        {
            throw new InvalidDataException("Response contains no JSON object.");
        }

        return trimmed[objectStart..(objectEnd + 1)];
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement element, string property, int maximumCount)
    {
        if (!element.TryGetProperty(property, out var node) || node.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return node.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()?.Trim() ?? string.Empty)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(maximumCount)
            .ToArray();
    }

    private static string NormalizeMemoryValue(
        string value,
        IReadOnlyList<string> allowedValues,
        string propertyName)
    {
        var normalized = allowedValues.FirstOrDefault(allowed =>
            string.Equals(allowed, value.Trim(), StringComparison.OrdinalIgnoreCase));
        if (normalized is null)
        {
            throw new InvalidDataException(
                $"Unsupported memoryCandidates[].{propertyName} '{value}'. Allowed values: {string.Join(", ", allowedValues)}.");
        }

        return normalized;
    }

    private static string RequiredString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var node)
            || node.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(node.GetString()))
        {
            throw new InvalidDataException($"Required string property '{property}' is missing.");
        }

        return node.GetString()!;
    }

    private static PlanStepKind ReadStepKind(
        JsonElement node,
        string title,
        string objective,
        IReadOnlyList<string> criteria)
    {
        if (node.TryGetProperty("kind", out var kindNode)
            && kindNode.ValueKind == JsonValueKind.String
            && Enum.TryParse<PlanStepKind>(kindNode.GetString(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return PlanStepKindClassifier.ClassifyText(
            title,
            objective,
            string.Join(" ", criteria));
    }
}
