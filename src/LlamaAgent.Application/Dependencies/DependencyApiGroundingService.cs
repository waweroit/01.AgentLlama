using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Dependencies;

public interface IDependencyApiGroundingService
{
    bool HasConcreteApiEvidence(
        string context,
        IReadOnlyList<RollingToolOutcome> outcomes);
}

public sealed class DependencyApiGroundingService : IDependencyApiGroundingService
{
    public bool HasConcreteApiEvidence(
        string context,
        IReadOnlyList<RollingToolOutcome> outcomes)
    {
        if (!ConcreteApiEvidencePolicy.RequiresConcreteApiUsageEvidence(context))
        {
            return true;
        }

        return outcomes.Any(outcome =>
            string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
            && ConcreteApiEvidencePolicy.IsConcreteApiEvidence(
                outcome.ToolName,
                string.Empty,
                outcome.ResultSummary));
    }
}
