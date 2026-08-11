using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Decisions;

public interface IBlockerValidator
{
    string? Validate(BlockerReport? blocker);

    string? Validate(
        AgentDecisionResponse decision,
        IReadOnlyCollection<string> knownEvidence);
}

public sealed class BlockerValidator : IBlockerValidator
{
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "permission_denied",
        "external_input_required",
        "missing_dependency",
        "unavailable_tool",
        "external_service_unavailable"
    };

    public string? Validate(BlockerReport? blocker)
    {
        if (blocker is null)
        {
            return "A blocker object is required.";
        }
        if (string.IsNullOrWhiteSpace(blocker.Type))
        {
            return "blocker.type is required.";
        }
        if (blocker.AttemptedAlternatives.Count == 0)
        {
            return "blocker.attemptedAlternatives must describe concrete alternatives already attempted.";
        }

        return null;
    }

    public string? Validate(
        AgentDecisionResponse decision,
        IReadOnlyCollection<string> knownEvidence)
    {
        var baseError = Validate(decision.Blocker);
        if (baseError is not null)
        {
            return baseError;
        }

        var blocker = decision.Blocker!;
        if (!AllowedTypes.Contains(blocker.Type))
        {
            return $"Unsupported blocker type '{blocker.Type}'.";
        }

        var blockerAllowsNoEvidence =
            string.Equals(blocker.Type, "external_input_required", StringComparison.OrdinalIgnoreCase)
            || string.Equals(blocker.Type, "permission_denied", StringComparison.OrdinalIgnoreCase);
        if (!blockerAllowsNoEvidence && blocker.EvidenceRefs.Count == 0)
        {
            return "Technical blockers require at least one persisted evidence reference.";
        }
        foreach (var reference in blocker.EvidenceRefs)
        {
            if (!knownEvidence.Contains(reference))
            {
                return $"Unknown blocker evidence reference '{reference}'.";
            }
        }

        return null;
    }
}
