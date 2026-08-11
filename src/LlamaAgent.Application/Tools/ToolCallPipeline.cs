using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Tools;

public abstract record ToolCallPipelineResult
{
    public sealed record Executed(
        McpToolDescriptor Descriptor,
        McpToolResult Result,
        string EvidenceId,
        EvidenceTrustLevel TrustLevel,
        ConstraintValidationResult ArtifactValidation) : ToolCallPipelineResult;

    public sealed record Rejected(string PolicyViolation) : ToolCallPipelineResult;

    public sealed record PermissionDenied(string Reason) : ToolCallPipelineResult;

    public sealed record ToolUnavailable(string ToolName) : ToolCallPipelineResult;

    public sealed record ServiceFailure(
        McpToolDescriptor Descriptor,
        string EvidenceId,
        string Message,
        RecoveryCause RecoveryCause) : ToolCallPipelineResult;
}

public interface IToolCallPipeline
{
    Task<ToolCallPipelineResult> ExecuteAsync(
        ActiveTaskState state,
        LlamaAgent.Core.Domain.PlanStep step,
        LlmToolCall call,
        IReadOnlyList<McpToolDescriptor> activeTools,
        TaskRequirementContract requirementContract,
        int inputTokens,
        CancellationToken cancellationToken);
}

public sealed class ToolCallPipeline(
    IAgentStateStore stateStore,
    IMcpToolService mcpToolService,
    IEvidencePolicy evidencePolicy,
    IRequirementConstraintValidator requirementConstraintValidator,
    IArtifactRegistry artifactRegistry) : IToolCallPipeline
{
    public async Task<ToolCallPipelineResult> ExecuteAsync(
        ActiveTaskState state,
        LlamaAgent.Core.Domain.PlanStep step,
        LlmToolCall call,
        IReadOnlyList<McpToolDescriptor> activeTools,
        TaskRequirementContract requirementContract,
        int inputTokens,
        CancellationToken cancellationToken)
    {
        var descriptor = activeTools.FirstOrDefault(tool =>
            string.Equals(tool.StableName, call.Name, StringComparison.Ordinal));
        if (descriptor is null)
        {
            return new ToolCallPipelineResult.ToolUnavailable(call.Name);
        }

        var toolCallId = await stateStore.RecordToolCallRequestedAsync(
                state.Task.Id,
                state.SessionId,
                step.Id,
                call.Id,
                descriptor,
                call.ArgumentsJson,
                cancellationToken)
            .ConfigureAwait(false);
        await stateStore.CreateCheckpointAsync(
            state.Task.Id,
            state.SessionId,
            state.Plan.Id,
            step.Id,
            CheckpointKind.BeforeToolCall,
            new { toolCallId, call.Id, descriptor.StableName, call.ArgumentsJson },
            inputTokens,
            toolCallId,
            cancellationToken).ConfigureAwait(false);

        try
        {
            await stateStore.MarkToolCallDispatchedAsync(toolCallId, cancellationToken).ConfigureAwait(false);
            var result = await mcpToolService.CallToolAsync(
                    descriptor.StableName,
                    call.ArgumentsJson,
                    cancellationToken)
                .ConfigureAwait(false);
            await stateStore.CompleteToolCallAsync(toolCallId, result, cancellationToken).ConfigureAwait(false);
            var trustLevel = evidencePolicy.Classify(descriptor, result);
            await stateStore.SetToolEvidenceTrustLevelAsync(toolCallId, trustLevel, cancellationToken).ConfigureAwait(false);
            var artifactValidation = result.IsError
                ? new ConstraintValidationResult(true, [], "Tool failed before artifact validation was applicable.")
                : await requirementConstraintValidator.ValidateChangedArtifactAsync(
                        requirementContract,
                        new ToolExecutionResult(
                            descriptor.StableName,
                            call.ArgumentsJson,
                            result.ResultForContext,
                            result.IsError,
                            toolCallId),
                        cancellationToken)
                    .ConfigureAwait(false);
            await stateStore.RecordToolArtifactValidationAsync(toolCallId, artifactValidation, cancellationToken)
                .ConfigureAwait(false);
            if (artifactValidation.Accepted)
            {
                await artifactRegistry.RecordToolResultAsync(
                    state,
                    step,
                    descriptor,
                    call.ArgumentsJson,
                    result,
                    toolCallId,
                    cancellationToken).ConfigureAwait(false);
            }

            await stateStore.CreateCheckpointAsync(
                state.Task.Id,
                state.SessionId,
                state.Plan.Id,
                step.Id,
                CheckpointKind.AfterToolCall,
                new
                {
                    toolCallId,
                    result.IsError,
                    result.DurationMilliseconds,
                    evidenceTrustLevel = trustLevel.ToString(),
                    artifactValidation
                },
                inputTokens,
                toolCallId,
                cancellationToken).ConfigureAwait(false);
            return new ToolCallPipelineResult.Executed(descriptor, result, toolCallId, trustLevel, artifactValidation);
        }
        catch (Exception ex)
        {
            await stateStore.FailToolCallAsync(toolCallId, ex.Message, cancellationToken).ConfigureAwait(false);
            return new ToolCallPipelineResult.ServiceFailure(
                descriptor,
                toolCallId,
                ex.Message,
                new RecoveryCauseClassifier().Classify(ex));
        }
    }
}
