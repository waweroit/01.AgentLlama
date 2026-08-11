using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Evidence;

public interface IEvidencePolicy
{
    EvidenceTrustLevel Classify(McpToolDescriptor tool, McpToolResult result);

    EvidenceTrustLevel Classify(RollingToolOutcome outcome)
        => Classify(outcome.ToolName, outcome.Status, outcome.ResultSummary, outcome.Error);

    EvidenceTrustLevel Classify(string toolName, string status, string? resultSummary, string? error);
}

public sealed class EvidencePolicy : IEvidencePolicy
{
    public EvidenceTrustLevel Classify(McpToolDescriptor tool, McpToolResult result)
        => Classify(
            tool.StableName,
            result.IsError ? "Failed" : "Completed",
            result.ResultForContext,
            result.IsError ? result.ResultForContext : null);

    public EvidenceTrustLevel Classify(string toolName, string status, string? resultSummary, string? error)
    {
        if (!string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            return EvidenceTrustLevel.Informational;
        }
        if (ContainsAny(toolName, "record_runtime_test_result", "record_requirement_review"))
        {
            return EvidenceTrustLevel.SelfReported;
        }
        if (ContainsAny(toolName, "dotnet_build", "dot_net_build", "rebuild_dot_net_project")
            && ContainsAny(resultSummary ?? string.Empty, "exitCode=0", "exit code 0", "succeeded", "build succeeded"))
        {
            return EvidenceTrustLevel.Verified;
        }
        if (ContainsAny(toolName, "wait_for_managed_process_exit", "wait_for_process", "get_process_status")
            && ContainsAny(resultSummary ?? string.Empty, "exitCode=0", "exit code 0", "exited", "completed"))
        {
            return EvidenceTrustLevel.Verified;
        }
        if (ContainsAny(
                toolName,
                "read_text_file",
                "read_managed_process_output",
                "start_managed_process",
                "get_managed_process_status",
                "run_dot_net_project",
                "run_executable_with_output_expectation",
                "inspect_dot_net_project",
                "list_directory"))
        {
            return EvidenceTrustLevel.Observed;
        }
        return EvidenceTrustLevel.Observed;
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
