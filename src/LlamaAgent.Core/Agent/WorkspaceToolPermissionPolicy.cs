using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlamaAgent.Core.Agent;

public sealed record WorkspaceToolPermissionResult(
    bool AutoAllow,
    string Reason,
    IReadOnlyList<string> ReferencedPaths);

public static partial class WorkspaceToolPermissionPolicy
{
    private static readonly HashSet<string> SafeWorkspaceCapabilities =
    [
        "filesystem.write",
        "project.scaffold",
        "dotnet.restore",
        "dotnet.build",
        "dotnet.test",
        "package.add",
        "source.format",
        "source.compile"
    ];

    private static readonly HashSet<string> UnsafeAutomaticCapabilities =
    [
        "filesystem.delete",
        "command.execute",
        "process.input",
        "process.stop",
        "web.open",
        "web.search",
        "web.extract"
    ];

    public static WorkspaceToolPermissionResult Evaluate(ToolPermissionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Tool.IsReadOnly || request.Tool.SideEffect == McpToolSideEffect.None)
        {
            return new WorkspaceToolPermissionResult(true, "Tool is read-only.", []);
        }
        if (request.Tool.SideEffect is McpToolSideEffect.Destructive or McpToolSideEffect.ExternalWrite)
        {
            return new WorkspaceToolPermissionResult(
                false,
                $"Tool side effect is {request.Tool.SideEffect}.",
                []);
        }
        if (string.IsNullOrWhiteSpace(request.WorkspacePath))
        {
            return new WorkspaceToolPermissionResult(false, "Task workspace is unavailable.", []);
        }

        var capabilities = request.Tool.EffectiveCapabilities;
        if (capabilities.Any(capability =>
                UnsafeAutomaticCapabilities.Contains(capability)
                || capability.StartsWith("web.", StringComparison.Ordinal)))
        {
            return new WorkspaceToolPermissionResult(
                false,
                "Tool exposes a destructive, shell, process-control, or external capability.",
                []);
        }
        if (!capabilities.Any(SafeWorkspaceCapabilities.Contains))
        {
            return new WorkspaceToolPermissionResult(
                false,
                "Tool has no capability approved for automatic workspace execution.",
                []);
        }

        var workspace = Path.GetFullPath(request.WorkspacePath);
        var referencedPaths = ExtractRootedPaths(request.ArgumentsJson)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (referencedPaths.Length == 0)
        {
            return new WorkspaceToolPermissionResult(
                false,
                "No absolute path was found in tool arguments, so workspace confinement cannot be proven.",
                []);
        }

        var outsidePaths = referencedPaths
            .Where(path => !IsWithinWorkspace(workspace, path))
            .ToArray();
        if (outsidePaths.Length > 0)
        {
            return new WorkspaceToolPermissionResult(
                false,
                "At least one referenced path is outside the task workspace.",
                referencedPaths);
        }

        return new WorkspaceToolPermissionResult(
            true,
            "Tool capabilities are locally scoped and every referenced absolute path is inside the task workspace.",
            referencedPaths);
    }

    private static IReadOnlyList<string> ExtractRootedPaths(string argumentsJson)
    {
        var candidates = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            CollectStrings(document.RootElement, candidates);
        }
        catch (JsonException)
        {
            candidates.Add(argumentsJson);
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (TryNormalizeRootedPath(candidate, out var directPath))
            {
                paths.Add(directPath);
            }
            foreach (Match match in WindowsPathRegex().Matches(candidate))
            {
                var value = match.Groups["quoted"].Success
                    ? match.Groups["quoted"].Value
                    : match.Groups["plain"].Value;
                if (TryNormalizeRootedPath(value, out var extractedPath))
                {
                    paths.Add(extractedPath);
                }
            }
        }
        return paths.ToArray();
    }

    private static void CollectStrings(JsonElement element, ICollection<string> output)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                output.Add(element.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectStrings(property.Value, output);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectStrings(item, output);
                }
                break;
        }
    }

    private static bool TryNormalizeRootedPath(string value, out string normalized)
    {
        normalized = string.Empty;
        var trimmed = value.Trim().Trim('"', '\'', ' ', '\t', '\r', '\n', ';', ',');
        if (!Path.IsPathFullyQualified(trimmed))
        {
            return false;
        }
        try
        {
            normalized = Path.GetFullPath(trimmed);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsWithinWorkspace(string workspace, string candidate)
    {
        var relative = Path.GetRelativePath(workspace, candidate);
        return !Path.IsPathRooted(relative)
               && relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    [GeneratedRegex("(?:\\\"(?<quoted>[A-Za-z]:\\\\[^\\\"]+)\\\"|'(?<quoted>[A-Za-z]:\\\\[^']+)'|(?<plain>[A-Za-z]:\\\\[^\\s;&|]+))", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();
}
