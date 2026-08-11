using System.Text.Json;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Requirements;

public interface IRequirementConstraintValidator
{
    Task<ConstraintValidationResult> ValidateChangedArtifactAsync(
        TaskRequirementContract contract,
        ToolExecutionResult toolResult,
        CancellationToken cancellationToken);
}

public sealed class RequirementConstraintValidator : IRequirementConstraintValidator
{
    public async Task<ConstraintValidationResult> ValidateChangedArtifactAsync(
        TaskRequirementContract contract,
        ToolExecutionResult toolResult,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(toolResult);
        if (!MayModifyArtifact(toolResult.ToolName))
        {
            return Accepted();
        }

        var projectLocationViolations = ValidateProjectLocations(contract, toolResult).ToArray();
        if (projectLocationViolations.Length > 0)
        {
            return new ConstraintValidationResult(
                Accepted: false,
                Violations: projectLocationViolations,
                Message: "Changed artifact is not in the required project location.");
        }

        if (contract.ForbiddenMechanisms.Count == 0)
        {
            return Accepted();
        }

        var artifactPath = TryReadArtifactPath(toolResult.ArgumentsJson);
        if (string.IsNullOrWhiteSpace(artifactPath) || !File.Exists(artifactPath))
        {
            return Accepted();
        }

        var inspectedText = await File.ReadAllTextAsync(artifactPath, cancellationToken).ConfigureAwait(false);
        var violations = contract.ForbiddenMechanisms
            .Where(forbidden => forbidden.MatchPatterns.Any(pattern =>
                inspectedText.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
            .Select(forbidden => new RequirementViolation(
                forbidden.Id,
                forbidden.Description,
                toolResult.EvidenceRef))
            .DistinctBy(violation => violation.RequirementId, StringComparer.Ordinal)
            .ToArray();
        if (violations.Length == 0)
        {
            return Accepted();
        }

        return new ConstraintValidationResult(
            Accepted: false,
            Violations: violations,
            Message: "Changed artifact violates explicit task constraints.");
    }

    private static ConstraintValidationResult Accepted()
        => new(true, [], "Changed artifact satisfies explicit task constraints.");

    private static bool MayModifyArtifact(string toolName)
        => ContainsAny(
            toolName,
            "write_text_file",
            "replace_text",
            "replace_lines",
            "apply_exact_patch",
            "create_dot_net_project",
            "run_power_shell",
            "run_cmd");

    private static IEnumerable<RequirementViolation> ValidateProjectLocations(
        TaskRequirementContract contract,
        ToolExecutionResult toolResult)
    {
        var requiredProjectDirectories = contract.RequiredArtifacts
            .Where(artifact => string.Equals(artifact.Id, "artifact-project-directory", StringComparison.Ordinal)
                               && !string.IsNullOrWhiteSpace(artifact.PathHint))
            .ToArray();
        if (requiredProjectDirectories.Length == 0 || !MayCreateDotNetProject(toolResult))
        {
            yield break;
        }

        foreach (var artifact in requiredProjectDirectories)
        {
            var expectedDirectory = TryNormalizeDirectory(artifact.PathHint!);
            if (string.IsNullOrWhiteSpace(expectedDirectory))
            {
                continue;
            }

            var requestedDirectory = TryReadProjectDirectory(toolResult.ArgumentsJson);
            if (!string.IsNullOrWhiteSpace(requestedDirectory)
                && !string.Equals(requestedDirectory, expectedDirectory, StringComparison.OrdinalIgnoreCase))
            {
                yield return new RequirementViolation(
                    artifact.Id,
                    $"{artifact.Description} The tool targeted {requestedDirectory}, but the task requires {expectedDirectory}.",
                    toolResult.EvidenceRef);
                continue;
            }

            var hasDirectProject = Directory.Exists(expectedDirectory)
                                   && Directory.GetFiles(expectedDirectory, "*.csproj", SearchOption.TopDirectoryOnly).Length > 0;
            var nestedProjectPath = TryFindSameNameNestedProject(expectedDirectory);
            if (hasDirectProject && nestedProjectPath is null)
            {
                continue;
            }

            var description = nestedProjectPath is null
                ? $"{artifact.Description} No .csproj file exists directly in the required directory."
                : $"{artifact.Description} A same-name nested project also exists and will be included by SDK globbing: {nestedProjectPath}.";
            yield return new RequirementViolation(
                artifact.Id,
                description,
                toolResult.EvidenceRef);
        }
    }

    private static string? TryReadProjectDirectory(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            foreach (var name in new[] { "directory", "workingDirectory", "targetPath", "projectPath" })
            {
                if (root.TryGetProperty(name, out var node)
                    && node.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(node.GetString()))
                {
                    var value = node.GetString()!;
                    if (value.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        value = Path.GetDirectoryName(value) ?? value;
                    }

                    return TryNormalizeDirectory(value);
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (ArgumentException)
        {
        }

        return null;
    }

    private static bool MayCreateDotNetProject(ToolExecutionResult toolResult)
        => ContainsAny(toolResult.ToolName, "create_dot_net_project")
           || ContainsAny(toolResult.ArgumentsJson, "dotnet new")
           || ContainsAny(toolResult.ResultForContext, "dotnet new", ".csproj", "The template");

    private static string? TryFindSameNameNestedProject(string expectedDirectory)
    {
        var directoryName = Path.GetFileName(expectedDirectory);
        if (string.IsNullOrWhiteSpace(directoryName))
        {
            return null;
        }

        var nestedDirectory = Path.Combine(expectedDirectory, directoryName);
        if (!Directory.Exists(nestedDirectory))
        {
            return null;
        }

        return Directory.GetFiles(nestedDirectory, "*.csproj", SearchOption.TopDirectoryOnly)
            .FirstOrDefault();
    }

    private static string? TryNormalizeDirectory(string value)
    {
        try
        {
            return TrimTrailingSeparators(Path.GetFullPath(value));
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryReadArtifactPath(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            foreach (var name in new[] { "filePath", "path", "targetPath", "projectFilePath", "entryPointPath" })
            {
                if (root.TryGetProperty(name, out var node)
                    && node.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(node.GetString()))
                {
                    return Path.GetFullPath(node.GetString()!);
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (ArgumentException)
        {
        }
        return null;
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        while (path.Length > root.Length
               && (path[^1] == Path.DirectorySeparatorChar || path[^1] == Path.AltDirectorySeparatorChar))
        {
            path = path[..^1];
        }

        return path;
    }
}
