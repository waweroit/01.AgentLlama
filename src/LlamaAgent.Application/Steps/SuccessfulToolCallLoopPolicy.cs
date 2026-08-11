using System.Text.Json;
using System.Text.RegularExpressions;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Steps;

/// <summary>
/// Stops deterministic MCP operations from being repeated after they already completed successfully
/// and no intervening artifact/project mutation could have changed their result.
/// Runtime polling, process interaction and web research are intentionally excluded.
/// </summary>
public static class SuccessfulToolCallLoopPolicy
{
    public static string? GetViolation(
        PlanStep step,
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        if (!IsDeterministicOperation(descriptor.StableName, argumentsJson))
        {
            return null;
        }

        var currentFingerprint = CreateFingerprint(descriptor.StableName, argumentsJson);
        var latestMatchingIndex = -1;
        for (var index = attempts.Count - 1; index >= 0; index--)
        {
            var attempt = attempts[index];
            if (!IsAcceptedCompleted(attempt)
                || !IsDeterministicOperation(attempt.ToolName, attempt.ArgumentsJson)
                || !string.Equals(
                    CreateFingerprint(attempt.ToolName, attempt.ArgumentsJson),
                    currentFingerprint,
                    StringComparison.Ordinal))
            {
                continue;
            }

            latestMatchingIndex = index;
            break;
        }

        if (latestMatchingIndex < 0)
        {
            return null;
        }

        var interveningMutation = attempts
            .Skip(latestMatchingIndex + 1)
            .Any(attempt =>
                IsAcceptedCompleted(attempt)
                && IsArtifactMutation(attempt.ToolName, attempt.ArgumentsJson)
                && !string.Equals(
                    CreateFingerprint(attempt.ToolName, attempt.ArgumentsJson),
                    currentFingerprint,
                    StringComparison.Ordinal));
        if (interveningMutation)
        {
            return null;
        }

        var previous = attempts[latestMatchingIndex];
        return "This deterministic operation already completed successfully for the current step "
               + $"(evidence {previous.Id}) and no intervening project or artifact mutation could have changed its result. "
               + "Repeating it would produce no state change. Use the existing evidence and complete the step, call a tool that performs the missing state change, or revise the plan. "
               + "Do not repeat successful builds, package additions, restores, project inspections, unchanged file reads, or identical file edits merely to consume another turn.";
    }

    public static bool IsArtifactMutation(string toolName, string argumentsJson)
    {
        var command = ReadCommand(argumentsJson);
        var text = toolName + " " + command;
        if (ContainsAny(
                text,
                "write_text_file",
                "replace_text",
                "replace_lines",
                "apply_exact_patch",
                "append_text",
                "insert_text",
                "create_dot_net_project",
                "create_directory",
                "delete_file",
                "delete_directory",
                "move_file",
                "move_directory",
                "rename",
                "copy_file",
                "copy_directory"))
        {
            return true;
        }

        return ContainsAny(
            command,
            "dotnet add package",
            "dotnet remove package",
            "dotnet new ",
            "set-content",
            "add-content",
            "out-file",
            "remove-item",
            "rename-item",
            "move-item",
            "copy-item",
            " del ",
            " rmdir ",
            " mkdir ");
    }

    private static bool IsDeterministicOperation(string toolName, string argumentsJson)
    {
        var command = ReadCommand(argumentsJson);
        if (ContainsAny(
                command,
                "dotnet build",
                "dotnet restore",
                "dotnet add package",
                "dotnet remove package",
                "dotnet list package",
                "dotnet new "))
        {
            return true;
        }

        return ContainsAny(
            toolName,
            "dotnet_build",
            "restore_dot_net",
            "inspect_dot_net_project",
            "inspect_dot_net_assembly",
            "read_text_file",
            "read_text_range",
            "list_directory",
            "search_files",
            "write_text_file",
            "replace_text",
            "replace_lines",
            "apply_exact_patch",
            "create_dot_net_project",
            "create_directory",
            "delete_file",
            "delete_directory",
            "move_file",
            "move_directory",
            "copy_file",
            "copy_directory");
    }

    private static string CreateFingerprint(string toolName, string argumentsJson)
    {
        var command = Normalize(ReadCommand(argumentsJson));
        var target = NormalizeProjectTarget(ReadFirstString(
            argumentsJson,
            "projectPath",
            "projectFilePath",
            "path",
            "directory",
            "workingDirectory",
            "targetPath") ?? ExtractWindowsPath(command) ?? string.Empty);
        var text = toolName + " " + command;

        if (ContainsAny(text, "dotnet build", "dotnet_build"))
        {
            return "build|" + target + "|" + NormalizeBuildOptions(command);
        }
        if (ContainsAny(text, "dotnet restore", "restore_dot_net"))
        {
            return "restore|" + target;
        }
        if (ContainsAny(text, "dotnet add package", "add_dot_net_package"))
        {
            return "add-package|" + target + "|" + ExtractPackageId(text) + "|" + ExtractPackageVersion(text);
        }
        if (ContainsAny(text, "dotnet remove package", "remove_dot_net_package"))
        {
            return "remove-package|" + target + "|" + ExtractPackageId(text);
        }
        if (ContainsAny(text, "dotnet list package", "inspect_dot_net_project"))
        {
            return "inspect-project|" + target;
        }

        return Normalize(toolName) + "|" + CanonicalizeJson(argumentsJson);
    }

    private static string NormalizeBuildOptions(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return string.Empty;
        }

        var normalized = Regex.Replace(command, @"(?i)^.*?dotnet\s+build\s*", string.Empty);
        normalized = WindowsPathRegex.Replace(normalized, string.Empty);
        return Normalize(normalized);
    }

    private static string CanonicalizeJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return JsonSerializer.Serialize(document.RootElement, AgentJson.Options);
        }
        catch (JsonException)
        {
            return Normalize(value);
        }
    }

    private static string ReadCommand(string argumentsJson)
        => string.Join(
            ' ',
            new[]
            {
                ReadFirstString(argumentsJson, "fileName"),
                ReadFirstString(argumentsJson, "command"),
                ReadFirstString(argumentsJson, "script"),
                ReadFirstString(argumentsJson, "arguments")
            }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static string? ReadFirstString(string argumentsJson, params string[] propertyNames)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            foreach (var propertyName in propertyNames)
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

    private static string ExtractPackageId(string text)
    {
        var match = PackageIdRegex.Match(text);
        return match.Success ? Normalize(match.Groups["id"].Value) : string.Empty;
    }

    private static string ExtractPackageVersion(string text)
    {
        var match = PackageVersionRegex.Match(text);
        return match.Success ? Normalize(match.Groups["version"].Value) : string.Empty;
    }

    private static string? ExtractWindowsPath(string text)
    {
        var match = WindowsPathRegex.Match(text);
        return match.Success ? match.Value : null;
    }

    private static bool IsAcceptedCompleted(ToolAttemptSummary attempt)
        => string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(attempt.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase)
           && !LooksFailed(attempt.ResultSummary);

    private static bool LooksFailed(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return false;
        }

        return Regex.IsMatch(result, "\\\"exitCode\\\"\\s*:\\s*[1-9]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
               || ContainsAny(result, "build failed", "restore failed", "command failed", "timedOut\": true");
    }

    private static string NormalizeProjectTarget(string value)
    {
        var normalized = Normalize(value);
        if (normalized.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            var separator = normalized.LastIndexOf('/');
            return separator > 0 ? normalized[..separator] : normalized;
        }

        return normalized.TrimEnd('/');
    }

    private static string Normalize(string value)
        => Regex.Replace(value.Trim().Replace('\\', '/').ToLowerInvariant(), @"\s+", " ");

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static readonly Regex PackageIdRegex = new(
        @"(?i)(?:dotnet\s+(?:add|remove)\s+package|packageReference\s+include\s*=|packageId\s*[=:])\s*[\""']?(?<id>[A-Za-z0-9_.-]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PackageVersionRegex = new(
        @"(?i)(?:--version|-v|version\s*=)\s*[\""']?(?<version>[A-Za-z0-9_.+\-]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WindowsPathRegex = new(
        @"[A-Za-z]:\\(?:[^\\/:*?\""<>|\r\n`]+\\)*[^\\/:*?\""<>|\r\n`]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
}
