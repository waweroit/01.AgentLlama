using System.Collections.Concurrent;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Tools;

public interface IToolPermissionCoordinator
{
    Task<ToolPermissionDecision> ResolveAsync(
        string taskRunId,
        string stepId,
        McpToolDescriptor tool,
        string argumentsJson,
        CancellationToken cancellationToken)
        => ResolveAsync(
            taskRunId,
            stepId,
            tool,
            argumentsJson,
            workspacePath: null,
            cancellationToken);

    Task<ToolPermissionDecision> ResolveAsync(
        string taskRunId,
        string stepId,
        McpToolDescriptor tool,
        string argumentsJson,
        string? workspacePath,
        CancellationToken cancellationToken);
}

public sealed class ToolPermissionCoordinator(IToolPermissionService permissionService) : IToolPermissionCoordinator
{
    private readonly ConcurrentDictionary<(string TaskId, string ToolName), byte> _taskToolGrants = new();

    public Task<ToolPermissionDecision> ResolveAsync(
        string taskRunId,
        string stepId,
        McpToolDescriptor tool,
        string argumentsJson,
        CancellationToken cancellationToken)
        => ResolveAsync(
            taskRunId,
            stepId,
            tool,
            argumentsJson,
            workspacePath: null,
            cancellationToken);

    public async Task<ToolPermissionDecision> ResolveAsync(
        string taskRunId,
        string stepId,
        McpToolDescriptor tool,
        string argumentsJson,
        string? workspacePath,
        CancellationToken cancellationToken)
    {
        if (tool.IsReadOnly || _taskToolGrants.ContainsKey((taskRunId, tool.StableName)))
        {
            return ToolPermissionDecision.AllowOnce;
        }

        var decision = await permissionService.RequestAsync(
                new ToolPermissionRequest(taskRunId, stepId, tool, argumentsJson, workspacePath),
                cancellationToken)
            .ConfigureAwait(false);
        if (decision == ToolPermissionDecision.AllowForTask)
        {
            _taskToolGrants.TryAdd((taskRunId, tool.StableName), 0);
        }
        return decision;
    }
}
