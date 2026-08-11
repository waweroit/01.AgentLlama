using LlamaAgent.Application.Requirements;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Artifacts;

public interface IArtifactConstraintValidator
{
    Task<ConstraintValidationResult> ValidateAsync(
        TaskRequirementContract contract,
        ToolExecutionResult toolResult,
        CancellationToken cancellationToken);
}

public sealed class ArtifactConstraintValidator(
    IRequirementConstraintValidator requirementConstraintValidator) : IArtifactConstraintValidator
{
    public Task<ConstraintValidationResult> ValidateAsync(
        TaskRequirementContract contract,
        ToolExecutionResult toolResult,
        CancellationToken cancellationToken)
        => requirementConstraintValidator.ValidateChangedArtifactAsync(
            contract,
            toolResult,
            cancellationToken);
}
