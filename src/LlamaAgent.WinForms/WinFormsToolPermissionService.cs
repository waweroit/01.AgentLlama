using System.IO.Enumeration;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;

namespace LlamaAgent.WinForms;

public sealed class WinFormsToolPermissionService(LlamaAgentSettings settings) : IToolPermissionService
{
    private Form? _owner;

    public void AttachOwner(Form owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    public Task<ToolPermissionDecision> RequestAsync(
        ToolPermissionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Tool.IsReadOnly)
        {
            return Task.FromResult(ToolPermissionDecision.AllowOnce);
        }

        if (IsAutomaticallyAllowed(request.Tool))
        {
            return Task.FromResult(ToolPermissionDecision.AllowForTask);
        }

        WorkspaceToolPermissionResult? workspaceEvaluation = null;
        switch (settings.Agent.McpWritePermissionMode)
        {
            case McpWritePermissionMode.WorkspaceSafe:
                workspaceEvaluation = WorkspaceToolPermissionPolicy.Evaluate(request);
                if (workspaceEvaluation.AutoAllow)
                {
                    return Task.FromResult(ToolPermissionDecision.AllowForTask);
                }
                break;

            case McpWritePermissionMode.AllowAll:
                return Task.FromResult(ToolPermissionDecision.AllowForTask);

            case McpWritePermissionMode.DenyAll:
                return Task.FromResult(ToolPermissionDecision.Deny);

            case McpWritePermissionMode.Ask:
                break;

            default:
                throw new InvalidOperationException(
                    $"Unsupported MCP permission mode: {settings.Agent.McpWritePermissionMode}.");
        }

        var owner = _owner;
        if (owner is null || owner.IsDisposed)
        {
            return Task.FromResult(ToolPermissionDecision.Deny);
        }

        var completion = new TaskCompletionSource<ToolPermissionDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        void ShowDialog()
        {
            if (completion.Task.IsCompleted || owner.IsDisposed)
            {
                registration.Dispose();
                completion.TrySetResult(ToolPermissionDecision.Deny);
                return;
            }

            var capabilities = request.Tool.EffectiveCapabilities.Count == 0
                ? "unknown"
                : string.Join(", ", request.Tool.EffectiveCapabilities);
            var workspacePolicy = workspaceEvaluation is null
                ? string.Empty
                : $"WorkspaceSafe decision: manual approval required ({workspaceEvaluation.Reason})\n";
            var message = $"Task requests a write-capable MCP tool.\n\n"
                          + $"Tool: {request.Tool.StableName}\n"
                          + $"Step: {request.StepId}\n"
                          + $"Side effect: {request.Tool.SideEffect}\n"
                          + $"Capabilities: {capabilities}\n"
                          + $"Workspace: {request.WorkspacePath ?? "unknown"}\n"
                          + workspacePolicy
                          + $"\nArguments:\n{Preview(request.ArgumentsJson)}\n\n"
                          + "Yes = allow this tool for the whole task\n"
                          + "No = allow this call once\n"
                          + "Cancel = deny and block the task";
            var result = MessageBox.Show(
                owner,
                message,
                "MCP tool permission",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button3);
            registration.Dispose();
            completion.TrySetResult(result switch
            {
                DialogResult.Yes => ToolPermissionDecision.AllowForTask,
                DialogResult.No => ToolPermissionDecision.AllowOnce,
                _ => ToolPermissionDecision.Deny
            });
        }

        if (owner.InvokeRequired)
        {
            owner.BeginInvoke((Action)ShowDialog);
        }
        else
        {
            ShowDialog();
        }
        return completion.Task;
    }

    private bool IsAutomaticallyAllowed(McpToolDescriptor tool)
    {
        var configuredPatterns = settings.Agent.AutoAllowedMcpTools;
        if (string.IsNullOrWhiteSpace(configuredPatterns))
        {
            return false;
        }

        var patterns = configuredPatterns.Split(
            [';', ',', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pattern in patterns)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, tool.StableName, ignoreCase: true)
                || FileSystemName.MatchesSimpleExpression(pattern, tool.ExternalName, ignoreCase: true))
            {
                return true;
            }
        }
        return false;
    }

    private static string Preview(string value)
        => value.Length <= 2000 ? value : value[..2000] + "\n[truncated]";
}
