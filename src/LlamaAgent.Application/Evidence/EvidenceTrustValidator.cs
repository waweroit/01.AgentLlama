using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Evidence;

public interface IEvidenceTrustValidator
{
    bool IsAtLeast(EvidenceTrustLevel actual, EvidenceTrustLevel minimum);
}

public sealed class EvidenceTrustValidator : IEvidenceTrustValidator
{
    public bool IsAtLeast(EvidenceTrustLevel actual, EvidenceTrustLevel minimum)
        => actual >= minimum;
}
