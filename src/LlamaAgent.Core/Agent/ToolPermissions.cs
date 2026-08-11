namespace LlamaAgent.Core.Agent;

public enum ToolPermissionDecision
{
    AllowOnce,
    AllowForTask,
    Deny
}

public sealed record ToolPermissionRequest(
    string TaskRunId,
    string StepId,
    McpToolDescriptor Tool,
    string ArgumentsJson,
    string? WorkspacePath = null);

public interface IToolPermissionService
{
    Task<ToolPermissionDecision> RequestAsync(
        ToolPermissionRequest request,
        CancellationToken cancellationToken);
}
