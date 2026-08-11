using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Processes;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Application.Steps;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Tools;

public sealed record ToolCallGuardrailContext(
    ActiveTaskState State,
    PlanStep Step,
    McpToolDescriptor Descriptor,
    string ArgumentsJson,
    string ToolCallFingerprint,
    IReadOnlyList<ToolAttemptSummary> StepToolAttempts,
    IReadOnlyDictionary<string, int> FailedToolCallCounts,
    IReadOnlyDictionary<string, string?> FailedToolCallErrors,
    IReadOnlyDictionary<string, int> FireAndForgetCallCounts,
    IReadOnlyList<string> KnownEvidence,
    IReadOnlyList<McpToolDescriptor> ActiveTools,
    TaskRequirementContract RequirementContract,
    int RepeatedIdenticalToolFailureLimit,
    DotNetProjectArtifactState? ProjectState = null);

public sealed record ToolCallGuardrailViolation(
    string CorrectionInstruction,
    string LogMessage,
    Func<int, string> BuildBlockReason,
    bool RecordFailedToolCall,
    string? FailedToolCallError);

public interface IToolCallGuardrailEvaluator
{
    ToolCallGuardrailViolation? Evaluate(ToolCallGuardrailContext context);
}

public sealed class ToolCallGuardrailEvaluator(
    IToolPolicyEngine toolPolicyEngine,
    IDependencyResearchPolicy dependencyResearchPolicy,
    IToolTripwirePolicy? toolTripwirePolicy = null) : IToolCallGuardrailEvaluator
{
    private readonly IToolTripwirePolicy _toolTripwirePolicy = toolTripwirePolicy ?? new ToolTripwirePolicy();

    public ToolCallGuardrailViolation? Evaluate(ToolCallGuardrailContext context)
    {
        var stepScopeViolation = StepScopePolicy.GetViolation(
            context.State,
            context.Step,
            context.Descriptor,
            context.ArgumentsJson,
            context.StepToolAttempts,
            context.RequirementContract,
            context.ProjectState);
        if (stepScopeViolation is not null)
        {
            return new ToolCallGuardrailViolation(
                RecoveryPromptBuilder.BuildStepScopeViolationCorrectionInstruction(
                    stepScopeViolation,
                    context.Descriptor.StableName,
                    context.KnownEvidence),
                $"Rejected out-of-scope tool '{context.Descriptor.StableName}'. {stepScopeViolation}",
                invalidRounds => RecoveryPromptBuilder.BuildRepeatedStepScopeViolationBlockReason(
                    stepScopeViolation,
                    context.Descriptor.StableName,
                    invalidRounds),
                RecordFailedToolCall: false,
                FailedToolCallError: null);
        }

        var managedSessionLifecycleViolation = ProcessExecutionPolicy.GetManagedSessionLifecycleViolation(
            context.Descriptor,
            context.ArgumentsJson,
            context.StepToolAttempts);
        if (managedSessionLifecycleViolation is not null)
        {
            return new ToolCallGuardrailViolation(
                managedSessionLifecycleViolation,
                $"Rejected operation on a closed or missing managed process session. {managedSessionLifecycleViolation}",
                invalidRounds => $"Model repeated operations against a closed or missing managed process session for {invalidRounds} consecutive rounds.",
                RecordFailedToolCall: false,
                FailedToolCallError: null);
        }

        var successfulNoProgressViolation = SuccessfulToolCallLoopPolicy.GetViolation(
            context.Step,
            context.Descriptor,
            context.ArgumentsJson,
            context.StepToolAttempts);
        if (successfulNoProgressViolation is not null)
        {
            return new ToolCallGuardrailViolation(
                successfulNoProgressViolation,
                $"Rejected successful no-progress tool repetition '{context.Descriptor.StableName}'. {successfulNoProgressViolation}",
                invalidRounds => $"Model repeated successful deterministic tool operations that produced no state change for {invalidRounds} consecutive rounds.",
                RecordFailedToolCall: false,
                FailedToolCallError: null);
        }

        if (ProcessExecutionPolicy.IsFireAndForgetStartProcessTool(context.Descriptor)
            && context.FireAndForgetCallCounts.TryGetValue(context.ToolCallFingerprint, out var identicalStartCount)
            && toolPolicyEngine.GetRepeatedFireAndForgetViolation(
                context.Descriptor,
                identicalStartCount,
                context.RepeatedIdenticalToolFailureLimit) is { } fireAndForgetRejection)
        {
            return new ToolCallGuardrailViolation(
                fireAndForgetRejection,
                fireAndForgetRejection,
                toolPolicyEngine.BuildRepeatedFireAndForgetBlockReason,
                RecordFailedToolCall: false,
                FailedToolCallError: null);
        }

        if (context.FailedToolCallCounts.TryGetValue(context.ToolCallFingerprint, out var identicalFailureCount)
            && toolPolicyEngine.GetRepeatedFailedToolCallViolation(
                context.Descriptor,
                identicalFailureCount,
                context.RepeatedIdenticalToolFailureLimit,
                context.FailedToolCallErrors.TryGetValue(context.ToolCallFingerprint, out var knownError) ? knownError : null) is { } failedToolRejection)
        {
            return new ToolCallGuardrailViolation(
                failedToolRejection,
                failedToolRejection,
                toolPolicyEngine.BuildRepeatedFailedToolCallBlockReason,
                RecordFailedToolCall: false,
                FailedToolCallError: null);
        }

        var dependencyResearchViolation = dependencyResearchPolicy.GetToolPolicyViolation(
            context.Descriptor,
            context.ArgumentsJson,
            context.ActiveTools);
        if (dependencyResearchViolation is not null)
        {
            return new ToolCallGuardrailViolation(
                dependencyResearchViolation,
                $"Rejected dependency research tool '{context.Descriptor.StableName}'. {dependencyResearchViolation}",
                _ => "Model repeatedly selected invalid dependency/API research commands without changing strategy.",
                RecordFailedToolCall: true,
                FailedToolCallError: dependencyResearchViolation);
        }

        var processPolicyViolation = ProcessExecutionPolicy.GetViolation(
            context.State,
            context.Step,
            context.Descriptor,
            context.ArgumentsJson,
            context.ActiveTools);
        if (processPolicyViolation is not null)
        {
            return new ToolCallGuardrailViolation(
                processPolicyViolation,
                $"Rejected process tool '{context.Descriptor.StableName}' because it violates the execution policy. {processPolicyViolation}",
                _ => "Model repeatedly selected process tools that violate the execution policy without changing strategy.",
                RecordFailedToolCall: true,
                FailedToolCallError: processPolicyViolation);
        }

        var tripwireViolation = _toolTripwirePolicy.GetViolation(
            context.State,
            context.Step,
            context.Descriptor,
            context.ArgumentsJson);
        if (tripwireViolation is not null)
        {
            return new ToolCallGuardrailViolation(
                tripwireViolation,
                $"Tripwire blocked tool '{context.Descriptor.StableName}'. {tripwireViolation}",
                invalidRounds => $"Model repeatedly attempted a destructive or high-risk tool call for {invalidRounds} consecutive rounds.",
                RecordFailedToolCall: true,
                FailedToolCallError: tripwireViolation);
        }

        return null;
    }
}
