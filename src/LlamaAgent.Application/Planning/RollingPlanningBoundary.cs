using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Planning;

public enum RollingPlanningBoundaryDecision
{
    ContinueWithNextSegment,
    RunFinalAudit,
    CompleteTask,
    Blocked
}

public sealed record RollingPlanningBoundaryResult(
    RollingPlanningBoundaryDecision Decision,
    string Message,
    RollingProgressSnapshot Snapshot);

public interface IRollingPlanningBoundary
{
    RollingPlanningBoundaryResult Evaluate(RollingProgressSnapshot snapshot, bool isFinalSegment);
}

public sealed class RollingPlanningBoundary : IRollingPlanningBoundary
{
    public RollingPlanningBoundaryResult Evaluate(RollingProgressSnapshot snapshot, bool isFinalSegment)
    {
        if (snapshot.OpenIssues.Count > 0)
        {
            return new RollingPlanningBoundaryResult(
                RollingPlanningBoundaryDecision.ContinueWithNextSegment,
                "Rolling segment has open issues; plan the next corrective segment.",
                snapshot);
        }

        return new RollingPlanningBoundaryResult(
            isFinalSegment
                ? RollingPlanningBoundaryDecision.RunFinalAudit
                : RollingPlanningBoundaryDecision.ContinueWithNextSegment,
            isFinalSegment ? "Final segment complete; run final audit." : "Segment complete; plan next segment.",
            snapshot);
    }
}
