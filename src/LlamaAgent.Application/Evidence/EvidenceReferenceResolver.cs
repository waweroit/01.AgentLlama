using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Evidence;

public interface IEvidenceReferenceResolver
{
    IReadOnlyList<RollingToolOutcome> Resolve(
        IEnumerable<string> evidenceRefs,
        IReadOnlyList<RollingToolOutcome> outcomes);
}

public sealed class EvidenceReferenceResolver : IEvidenceReferenceResolver
{
    public IReadOnlyList<RollingToolOutcome> Resolve(
        IEnumerable<string> evidenceRefs,
        IReadOnlyList<RollingToolOutcome> outcomes)
    {
        var wanted = evidenceRefs.ToHashSet(StringComparer.Ordinal);
        return outcomes.Where(outcome => wanted.Contains(outcome.Id)).ToArray();
    }
}
