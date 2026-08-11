using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Tools;

public interface IToolTripwirePolicy
{
    string? GetViolation(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson);
}

public sealed class ToolTripwirePolicy : IToolTripwirePolicy
{
    public string? GetViolation(
        ActiveTaskState state,
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson)
    {
        if (descriptor.IsReadOnly)
        {
            return null;
        }

        var payloadStrings = ExtractStringPayloads(argumentsJson);
        var commandText = string.Join(" ", payloadStrings);
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return null;
        }

        var normalized = Normalize(commandText);
        var workspace = NormalizePath(state.Task.WorkspacePath);
        var reason = DetectDangerousShellOperation(normalized, workspace)
                     ?? DetectDangerousFileOperation(descriptor, payloadStrings, workspace);
        if (reason is null)
        {
            return null;
        }

        return "TRIPWIRE: This tool call was blocked before execution because it appears destructive or hard to recover. "
               + reason
               + " Do not retry the same command. Narrow the target, inspect the current state first, prefer a dedicated file operation tool with an exact path, or return a blocked decision with blocker.type=permission_denied when explicit human approval is required.";
    }

    private static string? DetectDangerousShellOperation(string normalized, string workspace)
    {
        if (ContainsAny(normalized, "git reset --hard", "git clean -fd", "git clean -xfd"))
        {
            return "Repository reset/clean commands can destroy uncommitted work.";
        }

        if (ContainsAny(normalized, "diskpart", "format ", "format.com", "cipher /w", "mkfs."))
        {
            return "Disk-level commands are outside the safe task workspace boundary.";
        }

        if (ContainsAny(normalized, "rm -rf /", "rm -rf *", "rm -rf .", "del /s /q", "rmdir /s"))
        {
            return "Broad recursive deletion was requested without a precise artifact path.";
        }

        if (normalized.Contains("remove-item", StringComparison.Ordinal)
            && normalized.Contains("-recurse", StringComparison.Ordinal)
            && (normalized.Contains("-force", StringComparison.Ordinal)
                || normalized.Contains("*", StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(workspace) && normalized.Contains(workspace, StringComparison.Ordinal))))
        {
            return "A recursive PowerShell deletion targets a broad or workspace-level path.";
        }

        return null;
    }

    private static string? DetectDangerousFileOperation(
        McpToolDescriptor descriptor,
        IReadOnlyList<string> argumentValues,
        string workspace)
    {
        var toolText = Normalize(descriptor.StableName + " " + descriptor.Description);
        if (!ContainsAny(toolText, "delete", "remove", "trash", "rmdir"))
        {
            return null;
        }

        var normalizedArguments = Normalize(string.Join(" ", argumentValues));
        if (normalizedArguments.Contains("*", StringComparison.Ordinal)
            || normalizedArguments.Contains("..", StringComparison.Ordinal))
        {
            return "A delete/remove tool call used wildcard or parent-directory traversal.";
        }

        if (!string.IsNullOrWhiteSpace(workspace)
            && argumentValues.Any(value => IsSamePath(value, workspace)))
        {
            return "A delete/remove tool call appears to target the workspace root instead of a narrow generated artifact.";
        }

        return null;
    }

    private static IReadOnlyList<string> ExtractStringPayloads(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var values = new List<string>();
            CollectStrings(document.RootElement, values);
            return values;
        }
        catch (JsonException)
        {
            return [argumentsJson];
        }
    }

    private static void CollectStrings(JsonElement element, List<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                values.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectStrings(property.Value, values);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectStrings(item, values);
                }
                break;
        }
    }

    private static string Normalize(string value)
        => value.Replace('\\', '/').ToLowerInvariant();

    private static string NormalizePath(string value)
        => Normalize(value).TrimEnd('/');

    private static bool IsSamePath(string value, string normalizedWorkspace)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalizedValue = NormalizePath(value.Trim().Trim('"', '\''));
        return string.Equals(normalizedValue, normalizedWorkspace, StringComparison.Ordinal);
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.Ordinal));
}
