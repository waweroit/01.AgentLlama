using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Planning;

public interface IPlanAntiLoopGuard
{
    bool IsRepeatedPlan(PlanDraft candidate, IEnumerable<PlanSegmentHistory> history, int maximumConsecutiveMatches);
}

public sealed class PlanAntiLoopGuard : IPlanAntiLoopGuard
{
    public bool IsRepeatedPlan(
        PlanDraft candidate,
        IEnumerable<PlanSegmentHistory> history,
        int maximumConsecutiveMatches)
    {
        var fingerprint = string.IsNullOrWhiteSpace(candidate.Fingerprint)
            ? PlanningFingerprint.Create(candidate)
            : candidate.Fingerprint;
        return PlanningFingerprint.CountConsecutiveSimilar(fingerprint, history) >= maximumConsecutiveMatches;
    }
}
