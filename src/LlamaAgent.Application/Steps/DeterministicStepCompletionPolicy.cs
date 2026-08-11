using System.Text.Json;
using System.Text.RegularExpressions;
using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Steps;

public sealed record DeterministicStepCompletion(
    string Summary,
    IReadOnlyList<string> EvidenceIds);

/// <summary>
/// Recognizes narrow step kinds whose postcondition can be proven directly from persisted MCP output.
/// It never completes implementation, runtime verification, research, or generic steps.
/// </summary>
public static class DeterministicStepCompletionPolicy
{
    public static DeterministicStepCompletion? Evaluate(
        PlanStep step,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        if (HasMixedImplementationScope(step))
        {
            return null;
        }

        return new PlanStepKindClassifier().Classify(step) switch
        {
            PlanStepKind.ScaffoldProject => EvaluateScaffold(attempts),
            PlanStepKind.AddDependency => EvaluateDependency(attempts),
            PlanStepKind.ArtifactInspect => EvaluateArtifactInspection(step, attempts),
            _ => null
        };
    }

    private static DeterministicStepCompletion? EvaluateScaffold(
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        var successfulCreation = attempts.LastOrDefault(IsSuccessfulProjectCreation);
        if (successfulCreation is not null)
        {
            return new DeterministicStepCompletion(
                "The .NET project scaffold was created successfully and the canonical project file was reported by the tool.",
                [successfulCreation.Id]);
        }

        // A creation command can report failure even though an earlier or partially completed action
        // left a valid project on disk. A later successful project inspection is authoritative evidence
        // of the postcondition and must not be combined with the failed creation evidence.
        var successfulInspection = attempts.LastOrDefault(IsSuccessfulProjectInspection);
        return successfulInspection is null
            ? null
            : new DeterministicStepCompletion(
                "The existing .NET project scaffold was verified from the canonical project file and target framework.",
                [successfulInspection.Id]);
    }

    private static DeterministicStepCompletion? EvaluateDependency(
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        for (var acquisitionIndex = attempts.Count - 1; acquisitionIndex >= 0; acquisitionIndex--)
        {
            var acquisition = attempts[acquisitionIndex];
            if (!IsSuccessfulPackageAcquisition(acquisition))
            {
                continue;
            }

            var packageId = ExtractPackageId(acquisition.ArgumentsJson, acquisition.ResultSummary);
            if (string.IsNullOrWhiteSpace(packageId))
            {
                continue;
            }

            var verification = attempts
                .Skip(acquisitionIndex + 1)
                .FirstOrDefault(attempt => IsSuccessfulPackageVerification(attempt, packageId));
            if (verification is null)
            {
                continue;
            }

            return new DeterministicStepCompletion(
                $"Dependency '{packageId}' was added successfully and its project reference was verified.",
                [acquisition.Id, verification.Id]);
        }

        return null;
    }

    private static DeterministicStepCompletion? EvaluateArtifactInspection(
        PlanStep step,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        var candidates = attempts
            .Select((attempt, index) => (Attempt: attempt, Index: index))
            .Where(item => IsSuccessfulArtifactInspection(item.Attempt))
            .Where(item => !HasLaterMutationToSameTarget(item.Attempt, item.Index, attempts))
            .ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        var criteria = ReadSuccessCriteria(step.SuccessCriteriaJson);
        if (criteria.Count == 0)
        {
            return null;
        }

        var evidenceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var criterion in criteria)
        {
            var remainingAnchors = new HashSet<string>(
                ExtractInspectionAnchors(criterion),
                StringComparer.OrdinalIgnoreCase);
            if (remainingAnchors.Count == 0)
            {
                // Do not infer completion from generic prose. Deterministic completion is allowed only
                // when the criterion names a concrete file, symbol, handle, function, or acronym.
                return null;
            }

            foreach (var candidate in candidates)
            {
                var searchable = candidate.Attempt.ArgumentsJson
                                 + Environment.NewLine
                                 + candidate.Attempt.ResultSummary;
                var matched = remainingAnchors
                    .Where(anchor => searchable.Contains(anchor, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matched.Length == 0)
                {
                    continue;
                }

                evidenceIds.Add(candidate.Attempt.Id);
                foreach (var anchor in matched)
                {
                    remainingAnchors.Remove(anchor);
                }
            }

            if (remainingAnchors.Count > 0)
            {
                return null;
            }
        }

        return new DeterministicStepCompletion(
            "The requested local artifact inspection is already proven by persisted file read/search evidence; the referenced files and symbols were found without requiring another unchanged read.",
            evidenceIds.ToArray());
    }

    private static bool IsSuccessfulArtifactInspection(ToolAttemptSummary attempt)
        => IsAcceptedCompleted(attempt)
           && !string.IsNullOrWhiteSpace(attempt.ResultSummary)
           && ContainsAny(
               attempt.ToolName,
               "read_text_file",
               "read_text_range",
               "search_text_in_files",
               "search_files");

    private static bool HasLaterMutationToSameTarget(
        ToolAttemptSummary inspection,
        int inspectionIndex,
        IReadOnlyList<ToolAttemptSummary> attempts)
    {
        var inspectedTarget = ReadTargetPath(inspection.ArgumentsJson);
        if (string.IsNullOrWhiteSpace(inspectedTarget))
        {
            return false;
        }

        return attempts
            .Skip(inspectionIndex + 1)
            .Any(attempt =>
                IsAcceptedCompleted(attempt)
                && SuccessfulToolCallLoopPolicy.IsArtifactMutation(attempt.ToolName, attempt.ArgumentsJson)
                && string.Equals(
                    ReadTargetPath(attempt.ArgumentsJson),
                    inspectedTarget,
                    StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<string> ReadSuccessCriteria(string successCriteriaJson)
    {
        try
        {
            using var document = JsonDocument.Parse(successCriteriaJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return document.RootElement
                .EnumerateArray()
                .Where(node => node.ValueKind == JsonValueKind.String)
                .Select(node => node.GetString())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ExtractInspectionAnchors(string criterion)
    {
        var anchors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in InspectionFileRegex.Matches(criterion))
        {
            anchors.Add(match.Value);
        }
        foreach (Match match in InspectionIdentifierRegex.Matches(criterion))
        {
            anchors.Add(match.Value);
        }
        return anchors.ToArray();
    }

    private static string ReadTargetPath(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            foreach (var propertyName in new[] { "path", "filePath", "targetPath", "projectPath" })
            {
                if (document.RootElement.TryGetProperty(propertyName, out var node)
                    && node.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(node.GetString()))
                {
                    return node.GetString()!
                        .Replace('/', '\\')
                        .Trim()
                        .ToLowerInvariant();
                }
            }
        }
        catch (JsonException)
        {
        }

        return string.Empty;
    }

    private static bool HasMixedImplementationScope(PlanStep step)
    {
        var text = step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ContainsAny(
            text,
            "implement source",
            "implement code",
            "write source",
            "write code",
            "modify program",
            "runtime verification",
            "run the application",
            "execute the application",
            "functional implementation");
    }

    private static bool IsSuccessfulProjectCreation(ToolAttemptSummary attempt)
    {
        if (!IsAcceptedCompleted(attempt))
        {
            return false;
        }

        var request = attempt.ToolName + " " + attempt.ArgumentsJson;
        var result = attempt.ResultSummary ?? string.Empty;
        return ContainsAny(request, "create_dot_net_project", "dotnet new")
               && ContainsAny(result, ".csproj", "projectFiles", "project file")
               && ContainsAny(result, "net", "targetFramework", "restore succeeded", "created successfully");
    }

    private static bool IsSuccessfulProjectInspection(ToolAttemptSummary attempt)
    {
        if (!IsAcceptedCompleted(attempt)
            || !ContainsAny(attempt.ToolName, "inspect_dot_net_project")
            || string.IsNullOrWhiteSpace(attempt.ResultSummary))
        {
            return false;
        }

        var result = attempt.ResultSummary;
        return ContainsAny(result, ".csproj", "\"path\"")
               && ContainsAny(result, "targetFramework", "targetFrameworks")
               && TargetFrameworkRegex.IsMatch(result);
    }

    private static bool IsSuccessfulPackageAcquisition(ToolAttemptSummary attempt)
    {
        if (!IsAcceptedCompleted(attempt))
        {
            return false;
        }

        var text = attempt.ToolName + " " + attempt.ArgumentsJson + " " + attempt.ResultSummary;
        return ContainsAny(
                   text,
                   "nu_get_add_package",
                   "add_nu_get_package",
                   "add_dot_net_package",
                   "install_package")
               || DotNetAddPackageRegex.IsMatch(text);
    }

    private static bool IsSuccessfulPackageVerification(ToolAttemptSummary attempt, string packageId)
    {
        if (!IsAcceptedCompleted(attempt)
            || string.IsNullOrWhiteSpace(attempt.ResultSummary)
            || !attempt.ResultSummary.Contains(packageId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var text = attempt.ToolName + " " + attempt.ArgumentsJson + " " + attempt.ResultSummary;
        if (ContainsAny(
                text,
                "inspect_dot_net_project",
                "nu_get_list_packages",
                "nuget_list_packages")
            || DotNetListPackageRegex.IsMatch(text))
        {
            return true;
        }

        return ContainsAny(text, "read_text_file", "read_text_range")
               && ContainsAny(attempt.ArgumentsJson, ".csproj", ".props", ".targets")
               && ContainsAny(attempt.ResultSummary, "PackageReference", "\"packages\"");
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

        if (TryReadExitCode(result, out var exitCode))
        {
            return exitCode != 0;
        }

        return ContainsAny(result, "build failed", "restore failed", "command failed", "timedOut\": true");
    }

    private static bool TryReadExitCode(string result, out int exitCode)
    {
        exitCode = 0;
        try
        {
            using var document = JsonDocument.Parse(result);
            if (document.RootElement.TryGetProperty("exitCode", out var node)
                && node.ValueKind == JsonValueKind.Number
                && node.TryGetInt32(out exitCode))
            {
                return true;
            }
        }
        catch (JsonException)
        {
        }

        var match = ExitCodeRegex.Match(result);
        return match.Success && int.TryParse(match.Groups["code"].Value, out exitCode);
    }

    private static string ExtractPackageId(string argumentsJson, string? resultSummary)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var propertyName in new[] { "packageName", "packageId", "package" })
                {
                    if (document.RootElement.TryGetProperty(propertyName, out var property)
                        && property.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(property.GetString()))
                    {
                        return property.GetString()!;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        var text = argumentsJson + " " + resultSummary;
        foreach (var regex in new[] { DotNetAddPackageRegex, PackageReferenceRegex, PackagePropertyRegex })
        {
            var match = regex.Match(text);
            if (match.Success)
            {
                return match.Groups["id"].Value;
            }
        }

        return string.Empty;
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static readonly Regex TargetFrameworkRegex = new(
        @"\bnet(?:standard|coreapp)?\d+(?:\.\d+)?(?:-[A-Za-z0-9.-]+)?\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex DotNetAddPackageRegex = new(
        """(?i)\bdotnet\s+add(?:\s+(?:"[^"]+"|'[^']+'|\S+\.csproj))?\s+package\s+["']?(?<id>[A-Za-z0-9_.-]+)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DotNetListPackageRegex = new(
        """(?i)\bdotnet\s+(?:list(?:\s+(?:"[^"]+"|'[^']+'|\S+))?\s+package|package\s+list)\b""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PackageReferenceRegex = new(
        """(?i)PackageReference\s+Include\s*=\s*["'](?<id>[A-Za-z0-9_.-]+)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PackagePropertyRegex = new(
        """(?i)["']?(?:packageName|packageId|package)["']?\s*[:=]\s*["']?(?<id>[A-Za-z0-9_.-]+)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ExitCodeRegex = new(
        @"(?i)[\""']?exitCode[\""']?\s*[:=]\s*(?<code>-?\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InspectionFileRegex = new(
        @"(?i)\b[A-Za-z0-9_.-]+\.(?:c|h|cpp|hpp|cc|cs|json|xml|config|csproj|props|targets)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InspectionIdentifierRegex = new(
        @"\b(?:[A-Za-z]+[A-Z][A-Za-z0-9_]*|[A-Za-z_][A-Za-z0-9_]*_[A-Za-z0-9_]+|h?i2c\d+|[A-Z]{2,}[A-Za-z0-9_]*)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
}
