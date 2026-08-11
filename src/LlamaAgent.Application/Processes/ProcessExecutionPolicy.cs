using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Processes;

public static class ProcessExecutionPolicy
{
    public static string? GetViolation(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<McpToolDescriptor> availableTools)
    {
        var shellWrapperViolation = GetShellWrappedStartProcessViolation(
            descriptor,
            argumentsJson,
            availableTools);
        if (shellWrapperViolation is not null)
        {
            return shellWrapperViolation;
        }

        var isBlockingRunAndWait = IsBlockingRunAndWaitTool(descriptor, argumentsJson);
        if (!isBlockingRunAndWait)
        {
            return null;
        }

        var stepRequiresNonBlocking = RequiresNonBlockingProcessExecution(state, step);
        var taskRequiresNonBlocking = RequiresNonBlockingProcessExecution(state, step, includeOriginalGoal: true);
        if (!stepRequiresNonBlocking && !taskRequiresNonBlocking)
        {
            return null;
        }

        var startProcess = availableTools.FirstOrDefault(tool =>
                tool.StableName.Contains("start_managed_process", StringComparison.OrdinalIgnoreCase))
            ?? availableTools.FirstOrDefault(tool =>
                tool.StableName.Contains("start_process", StringComparison.OrdinalIgnoreCase));
        var inputTool = availableTools.FirstOrDefault(tool => IsProcessInputToolName(tool.StableName));

        var instruction =
            $"'{descriptor.StableName}' waits for process exit and must not be used for this program because the requirement indicates keyboard/input waiting or another non-terminating execution mode. "
            + (startProcess is null
                ? "No StartProcess capability is currently available; do not launch through a blocking tool."
                : $"Launch with '{startProcess.StableName}' instead.");
        if (RequiresExplicitProcessInput(state, step))
        {
            instruction += inputTool is null
                ? " The task explicitly requires sending input, but the current MCP catalog has no managed process-input tool. Do not claim the interaction succeeded merely because the process waited or timed out."
                : $" Send the required input with '{inputTool.StableName}' and verify the expected process exit/state before completing the step.";
        }
        return instruction;
    }

    public static string? GetManagedSessionLifecycleViolation(
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        if (!IsManagedSessionOperation(descriptor.StableName)
            || IsManagedProcessStartTool(descriptor.StableName)
            || TryReadSessionId(argumentsJson) is not { Length: > 0 } sessionId)
        {
            return null;
        }

        var priorAttempts = attempts
            .Where(attempt => string.Equals(TryReadSessionId(attempt.ArgumentsJson), sessionId, StringComparison.Ordinal))
            .ToArray();
        if (priorAttempts.Any(attempt =>
                attempt.ToolName.Contains("stop_managed_process", StringComparison.OrdinalIgnoreCase)
                && string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                && (attempt.ResultSummary?.Contains("\"success\": true", StringComparison.OrdinalIgnoreCase) == true)
                && (attempt.ResultSummary?.Contains("\"removed\": true", StringComparison.OrdinalIgnoreCase) == true)))
        {
            return $"Managed process session '{sessionId}' was already stopped and removed. Do not read, wait for, send input to, or stop that closed session again. Reuse its persisted output evidence, or start a new managed process when another runtime observation is genuinely required.";
        }

        if (priorAttempts.Any(attempt =>
                ContainsAny(
                    (attempt.Error ?? string.Empty) + " " + (attempt.ResultSummary ?? string.Empty),
                    "MANAGED_SESSION_NOT_FOUND",
                    "managed process session was not found")))
        {
            return $"Managed process session '{sessionId}' is already known to be unavailable. Do not repeat operations against the same missing session. Use existing evidence or start a new managed process if the step still requires execution.";
        }

        return null;
    }

    private static bool IsManagedSessionOperation(string toolName)
        => toolName.Contains("managed_process", StringComparison.OrdinalIgnoreCase)
           || ContainsAny(
               toolName,
               "send_managed_console_key",
               "write_managed_process_input");

    private static bool IsManagedProcessStartTool(string toolName)
        => toolName.Contains("start_managed_process", StringComparison.OrdinalIgnoreCase);

    private static string? TryReadSessionId(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var propertyName in new[] { "sessionId", "managedSessionId", "processSessionId" })
            {
                if (document.RootElement.TryGetProperty(propertyName, out var node)
                    && node.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(node.GetString()))
                {
                    return node.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    public static bool IsBlockingRunAndWaitTool(McpToolDescriptor descriptor, string argumentsJson)
    {
        var name = descriptor.StableName;
        if (ContainsAny(name, "run_dot_net_project", "run_executable_with_output_expectation"))
        {
            return true;
        }

        if (ContainsAny(name, "run_cmd", "run_power_shell"))
        {
            var arguments = argumentsJson.ToLowerInvariant();
            return arguments.Contains("dotnet run", StringComparison.Ordinal)
                   || arguments.Contains("waitforexit", StringComparison.Ordinal);
        }
        return false;
    }

    public static string? GetShellWrappedStartProcessViolation(
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<McpToolDescriptor> availableTools)
    {
        if (!IsFireAndForgetStartProcessTool(descriptor))
        {
            return null;
        }

        string fileName;
        string arguments;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            fileName = root.TryGetProperty("fileName", out var fileNode)
                && fileNode.ValueKind == JsonValueKind.String
                ? fileNode.GetString() ?? string.Empty
                : string.Empty;
            arguments = root.TryGetProperty("arguments", out var argumentsNode)
                && argumentsNode.ValueKind == JsonValueKind.String
                ? argumentsNode.GetString() ?? string.Empty
                : string.Empty;
        }
        catch (JsonException)
        {
            return null;
        }

        var executable = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        if (executable is not ("cmd" or "powershell" or "pwsh"))
        {
            return null;
        }

        var deleteTool = availableTools.FirstOrDefault(tool =>
            tool.StableName.Contains("delete_path", StringComparison.OrdinalIgnoreCase));
        var commandTool = executable == "cmd"
            ? availableTools.FirstOrDefault(tool =>
                tool.StableName.Contains("run_cmd", StringComparison.OrdinalIgnoreCase))
            : availableTools.FirstOrDefault(tool =>
                tool.StableName.Contains("run_power_shell", StringComparison.OrdinalIgnoreCase));
        var lowerArguments = arguments.ToLowerInvariant();
        var isDeletionCommand = ContainsAny(
            lowerArguments,
            "rmdir",
            " rd ",
            "del ",
            "erase ",
            "remove-item");

        if (isDeletionCommand && deleteTool is not null)
        {
            return $"'{descriptor.StableName}' is a fire-and-forget launcher and must not wrap a shell deletion command. "
                   + $"Use the dedicated '{deleteTool.StableName}' tool and verify the resulting filesystem state before completing the step.";
        }

        return $"'{descriptor.StableName}' must not be used as a wrapper for a one-shot {executable} command. "
               + (commandTool is null
                   ? "Use a dedicated MCP operation that directly represents the requested action."
                   : $"Use '{commandTool.StableName}' for a finite shell command, or a dedicated filesystem/build tool when one exists.")
               + " Reserve StartProcess for visible, interactive, server, watcher, UI, or otherwise intentionally long-running processes.";
    }

    public static bool IsFireAndForgetStartProcessTool(McpToolDescriptor descriptor)
        => IsFireAndForgetStartProcessToolName(descriptor.StableName);

    public static bool IsFireAndForgetStartProcessToolName(string stableName)
        => stableName.Contains("start_process", StringComparison.OrdinalIgnoreCase)
           && !stableName.Contains("start_managed_process", StringComparison.OrdinalIgnoreCase);

    public static bool RequiresNonBlockingProcessExecution(
        ActiveTaskState state,
        PlanStep step,
        bool includeOriginalGoal = false)
    {
        var text = (includeOriginalGoal ? state.Task.NormalizedGoal + " " : string.Empty)
                   + step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ContainsAny(
            text,
            "console.readkey",
            "console.readline",
            "readkey()",
            "readline()",
            "press any key",
            "wait for a key",
            "waits for a key",
            "key press",
            "keyboard input",
            "wait for input",
            "long-running",
            "watcher",
            " repl",
            "server process",
            "monitoring",
            "sampling",
            "continuous sampling",
            "continuous process",
            "infinite loop",
            "runs until stopped",
            "without a natural end");
    }

    public static bool RequiresExplicitProcessInput(
        ActiveTaskState state,
        PlanStep step,
        bool includeOriginalGoal = true)
    {
        var text = (includeOriginalGoal ? state.Task.NormalizedGoal + " " : string.Empty)
                   + step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ContainsAny(
            text,
            "send a key",
            "send key",
            "send input",
            "provide input",
            "type text");
    }

    public static bool IsProcessInputToolName(string stableToolName)
        => ContainsAny(
            stableToolName,
            "write_managed_process_input",
            "send_managed_console_key",
            "send_process_input",
            "send_console_key",
            "write_standard_input",
            "press_console_key");

    public static bool IsPausedForProcessInputCapability(TaskRun task)
    {
        if (task.Status != TaskRunStatus.Paused || string.IsNullOrWhiteSpace(task.FailureReason))
        {
            return false;
        }

        return task.FailureReason.StartsWith("external_input_required:", StringComparison.OrdinalIgnoreCase)
               || ContainsAny(
                   task.FailureReason,
                   "unable to send input to the running process",
                   "managed process input is unavailable",
                   "no real process-input capability",
                   "requires sending input to the running process");
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}

