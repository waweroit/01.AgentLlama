using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Recovery;

public interface IStrategyFailureTracker
{
    string CreateFingerprint(
        PlanStep step,
        string toolName,
        string argumentsJson,
        string? errorOrResult);

    bool IsRejected(
        string fingerprint,
        IReadOnlyList<RejectedStrategy> rejectedStrategies);
}

public sealed class StrategyFailureTracker : IStrategyFailureTracker
{
    public string CreateFingerprint(
        PlanStep step,
        string toolName,
        string argumentsJson,
        string? errorOrResult)
    {
        var operation = ClassifyOperation(toolName, argumentsJson);
        var data = new
        {
            stepKind = step.StepKind.ToString(),
            operation,
            targetArtifact = ExtractTargetArtifact(argumentsJson),
            package = ExtractPackage(argumentsJson + " " + errorOrResult),
            apiMembers = ExtractApiMembers(argumentsJson + " " + errorOrResult),
            compilerErrorCluster = ExtractCompilerErrorCluster(errorOrResult),
            toolFamily = ClassifyToolFamily(toolName, operation),
            intendedResult = Normalize(step.Objective)
        };
        var json = JsonSerializer.Serialize(data, AgentJson.Options);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }

    public bool IsRejected(
        string fingerprint,
        IReadOnlyList<RejectedStrategy> rejectedStrategies)
        => rejectedStrategies.Any(strategy =>
            string.Equals(strategy.Fingerprint, fingerprint, StringComparison.Ordinal));

    private static string ClassifyOperation(string toolName, string argumentsJson)
    {
        var text = toolName + " " + argumentsJson;
        if (ContainsAny(text, "dotnet build", "dotnet_build", "compile"))
        {
            return "Build";
        }
        if (ContainsAny(text, "dotnet add package", "PackageReference", "nuget"))
        {
            return "AddDependency";
        }
        if (ContainsAny(text, "write", "replace", "patch"))
        {
            return "WriteSource";
        }
        if (ContainsAny(text, "search", "open_url", "http", "docs"))
        {
            return "Research";
        }
        if (ContainsAny(text, "start", "run", "process"))
        {
            return "Runtime";
        }
        return "Generic";
    }

    private static string ClassifyToolFamily(string toolName, string operation)
    {
        // The strategy fingerprint represents the attempted strategy, not the transport wrapper.
        // A build performed through dotnet_build and the same build performed through run_cmd must
        // collapse to one rejected strategy instead of allowing the model to alternate wrappers.
        if (!string.Equals(operation, "Generic", StringComparison.Ordinal))
        {
            return operation;
        }
        if (ContainsAny(toolName, "dotnet"))
        {
            return "DotNet";
        }
        if (ContainsAny(toolName, "read", "write", "replace", "file"))
        {
            return "FileSystem";
        }
        if (ContainsAny(toolName, "web", "open_url", "search", "http"))
        {
            return "Research";
        }
        if (ContainsAny(toolName, "process", "run_cmd", "power_shell"))
        {
            return "Process";
        }
        return toolName;
    }

    private static string ExtractTargetArtifact(string argumentsJson)
        => WindowsPathRegex.Matches(argumentsJson)
            .Select(match => Normalize(match.Value))
            .FirstOrDefault() ?? string.Empty;

    private static string ExtractPackage(string text)
    {
        var match = PackageRegex.Match(text);
        return match.Success ? match.Groups["id"].Value.ToLowerInvariant() : string.Empty;
    }

    private static IReadOnlyList<string> ExtractApiMembers(string text)
        => ApiMemberRegex.Matches(text)
            .Select(match => match.Value)
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToArray();

    private static string ExtractCompilerErrorCluster(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : string.Join(
                "|",
                CompilerErrorRegex.Matches(text)
                    .Select(match => match.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(10));

    private static string Normalize(string value)
        => value.Trim().Replace('\\', '/').ToLowerInvariant();

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static readonly System.Text.RegularExpressions.Regex WindowsPathRegex = new(
        @"[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n`]+\\)*[^\\/:*?""<>|\r\n`]+",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex PackageRegex = new(
        @"(?:dotnet\s+add\s+package|PackageReference\s+Include=)[""'\s]*(?<id>[A-Za-z0-9_.-]+)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex ApiMemberRegex = new(
        @"\b[A-Z][A-Za-z0-9_]*(?:\.[A-Z_a-z][A-Za-z0-9_]*)+\b",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex CompilerErrorRegex = new(
        @"CS\d{4}",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}
