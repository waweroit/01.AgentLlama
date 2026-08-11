using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Decisions;

public interface IDecisionValidator
{
    string? ValidateNoOpContinue(
        AgentDecisionResponse decision,
        bool toolCallWasExecuted);

    string? ValidateCompletion(
        AgentDecisionResponse decision,
        IReadOnlySet<string> knownEvidenceIds,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes);

    string? ValidateBlocker(AgentDecisionResponse decision);

    string? ValidatePlanRevision(AgentDecisionResponse decision);
}

public sealed class DecisionValidator : IDecisionValidator
{
    public string? ValidateNoOpContinue(
        AgentDecisionResponse decision,
        bool toolCallWasExecuted)
    {
        if (decision.Decision == AgentControlDecision.Continue && !toolCallWasExecuted)
        {
            return "continue without a native tool_call and without a state transition is a no-op.";
        }

        return null;
    }

    public string? ValidateCompletion(
        AgentDecisionResponse decision,
        IReadOnlySet<string> knownEvidenceIds,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes)
    {
        if (decision.Decision is not AgentControlDecision.CompleteStep and not AgentControlDecision.CompleteTask)
        {
            return null;
        }

        var result = decision.StepResult;
        if (result is null)
        {
            return "completion decisions require stepResult.";
        }
        if (!result.SuccessCriteriaMet)
        {
            return "completion decisions require successCriteriaMet=true.";
        }
        if (result.EvidenceRefs.Count == 0)
        {
            return "completion decisions require persisted evidence refs or an explicit runtime no-tool marker accepted by policy.";
        }

        var unknown = result.EvidenceRefs
            .Where(evidenceRef => !knownEvidenceIds.Contains(evidenceRef))
            .ToArray();
        if (unknown.Length > 0)
        {
            return "completion references unknown evidence: " + string.Join(", ", unknown.Take(8)) + ".";
        }

        var failed = referencedOutcomes
            .Where(outcome => !string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            .Select(outcome => outcome.Id)
            .ToArray();
        if (failed.Length > 0)
        {
            return "completion cannot use failed or unresolved evidence: " + string.Join(", ", failed.Take(8)) + ".";
        }

        return null;
    }

    public string? ValidateBlocker(AgentDecisionResponse decision)
    {
        if (decision.Decision is not AgentControlDecision.Blocked and not AgentControlDecision.FailTask)
        {
            return null;
        }
        if (decision.Blocker is null)
        {
            return "blocked/fail_task decisions require a blocker object.";
        }
        if (decision.Blocker.AttemptedAlternatives.Count == 0)
        {
            return "blocker must include attemptedAlternatives.";
        }

        return null;
    }

    public string? ValidatePlanRevision(AgentDecisionResponse decision)
    {
        if (decision.Decision != AgentControlDecision.RevisePlan)
        {
            return null;
        }
        if (decision.PlanRevision is null || decision.PlanRevision.Steps.Count == 0)
        {
            return "revise_plan requires a complete non-empty planRevision.";
        }

        return null;
    }
}
