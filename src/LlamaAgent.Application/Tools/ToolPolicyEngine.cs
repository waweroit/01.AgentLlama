using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Tools;

public interface IToolPolicyEngine
{
    string? GetViolation(
        ActiveTaskState state,
        LlamaAgent.Core.Domain.PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> attempts,
        IReadOnlyList<McpToolDescriptor> availableTools,
        TaskRequirementContract? requirementContract);

    string? GetRepeatedFireAndForgetViolation(
        McpToolDescriptor descriptor,
        int identicalStartCount,
        int limit);

    string BuildRepeatedFireAndForgetBlockReason(int invalidRounds);

    string? GetRepeatedFailedToolCallViolation(
        McpToolDescriptor descriptor,
        int identicalFailureCount,
        int limit,
        string? previousError);

    string BuildRepeatedFailedToolCallBlockReason(int invalidRounds);
}

public sealed class ToolPolicyEngine(IDependencyResearchPolicy? dependencyResearchPolicy = null) : IToolPolicyEngine
{
    private readonly IDependencyResearchPolicy _dependencyResearchPolicy = dependencyResearchPolicy ?? new DependencyResearchPolicy();

    public string? GetViolation(
        ActiveTaskState state,
        LlamaAgent.Core.Domain.PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> attempts,
        IReadOnlyList<McpToolDescriptor> availableTools,
        TaskRequirementContract? requirementContract)
        => StepScopePolicy.GetViolation(state, step, descriptor, argumentsJson, attempts, requirementContract)
           ?? _dependencyResearchPolicy.GetToolPolicyViolation(descriptor, argumentsJson, availableTools);

    public string? GetRepeatedFireAndForgetViolation(
        McpToolDescriptor descriptor,
        int identicalStartCount,
        int limit)
        => identicalStartCount >= limit
            ? $"The identical fire-and-forget call to '{descriptor.StableName}' with the same arguments already started {identicalStartCount} process(es). "
              + "It was not executed again because StartProcess does not prove that a one-shot action completed or changed state. "
              + "Inspect the real state, use a managed process session, or choose a dedicated finite tool."
            : null;

    public string BuildRepeatedFireAndForgetBlockReason(int invalidRounds)
        => $"Model repeated the same fire-and-forget process launch without objective verification for {invalidRounds} consecutive rounds.";

    public string? GetRepeatedFailedToolCallViolation(
        McpToolDescriptor descriptor,
        int identicalFailureCount,
        int limit,
        string? previousError)
        => identicalFailureCount >= limit
            ? $"The identical call to '{descriptor.StableName}' with the same arguments already failed {identicalFailureCount} time(s). "
              + "It was not executed again. Change the arguments or choose a materially different available tool."
              + (string.IsNullOrWhiteSpace(previousError)
                  ? string.Empty
                  : $" Previous error: {TruncateForContext(previousError, 1200)}")
            : null;

    public string BuildRepeatedFailedToolCallBlockReason(int invalidRounds)
        => $"Model repeated the same failed tool call without changing strategy for {invalidRounds} consecutive rounds.";

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }

        return value[..maximumLength] + "...";
    }
}
