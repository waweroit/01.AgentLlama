using System.Text.Json;
using System.Text.RegularExpressions;

namespace LlamaAgent.Application.Dependencies;

internal static class ConcreteApiEvidencePolicy
{
    private static readonly string[] ExactAssemblyInspectionTools =
    [
        "inspect_dot_net_assembly_public_api",
        "inspect_dot_net_assembly_metadata"
    ];

    public static bool RequiresConcreteApiUsageEvidence(string context)
    {
        var normalized = Normalize(context);
        var asksForApiGrounding = ContainsAny(
            normalized,
            "public api",
            "api inspection",
            "api usage",
            "usage example",
            "code example",
            "sample code",
            "method signature",
            "type member",
            "assembly api",
            "before implementation");
        var externalRuntimeIntegration = ContainsAny(
                normalized,
                "real",
                "runtime",
                "live",
                "hardware",
                "sensor",
                "external",
                "device",
                "driver",
                "service",
                "integration")
            && ContainsAny(normalized, "package", "library", "dependency", "api", "nuget", "sdk");

        return asksForApiGrounding || externalRuntimeIntegration;
    }

    public static bool IsConcreteApiEvidence(string toolName, string argumentsJson, string? resultSummary)
    {
        if (IsExactAssemblyInspectionTool(toolName))
        {
            return IsSuccessfulExactAssemblyInspection(resultSummary);
        }

        if (ContainsAny(toolName, "inspect_nu_get_package_api"))
        {
            return IsExactPackageApiEvidence(resultSummary);
        }

        if (IsSuccessfulMinimalApiProbe(toolName, argumentsJson, resultSummary))
        {
            return true;
        }

        return ContainsAny(toolName, "web", "open_url", "search_web", "internet", "http")
               && ContainsConcreteApiSurface(resultSummary ?? string.Empty);
    }

    public static bool IsLocalExactApiEvidence(string toolName, string argumentsJson, string? resultSummary)
        => IsExactAssemblyInspectionTool(toolName)
            ? IsSuccessfulExactAssemblyInspection(resultSummary)
            : IsSuccessfulMinimalApiProbe(toolName, argumentsJson, resultSummary);

    public static bool IsExactAssemblyInspectionTool(string toolName)
        => ContainsAny(toolName, ExactAssemblyInspectionTools);

    public static bool IsDiscoveryOnlyPackageMetadata(string? resultSummary)
    {
        if (string.IsNullOrWhiteSpace(resultSummary))
        {
            return true;
        }

        return ContainsAny(
            resultSummary,
            "best-effort metadata only",
            "best effort metadata only",
            "for exact api",
            "create temp project, add package",
            "versions\":",
            "published versions")
               && !ContainsExactPublicApiSurface(resultSummary);
    }

    public static bool IsSuccessfulMinimalApiProbe(
        string toolName,
        string argumentsJson,
        string? resultSummary)
    {
        var result = resultSummary ?? string.Empty;
        var evidenceText = toolName + " " + argumentsJson + " " + result;
        return ContainsAny(toolName, "dotnet_build", "rebuild_dot_net_project", "run_cmd", "run_power_shell", "start_managed_process")
               && HasSuccessfulProcessOrBuildResult(result)
               && ContainsAny(evidenceText, "minimal", "experiment", "probe", "api test", "api-test", "compile check");
    }

    public static bool ContainsConcreteApiSurface(string text)
    {
        if (ContainsAny(text, "```", "<code", "public class", "public interface", "public enum", "namespace "))
        {
            return true;
        }

        return Regex.IsMatch(text, @"\busing\s+[A-Z][A-Za-z0-9_.]+;", RegexOptions.CultureInvariant)
               || Regex.IsMatch(text, @"\bnew\s+[A-Z][A-Za-z0-9_]+\s*[\(\{]", RegexOptions.CultureInvariant)
               || Regex.IsMatch(text, @"\b[A-Z][A-Za-z0-9_]+(\.[A-Z][A-Za-z0-9_]+)+\b", RegexOptions.CultureInvariant)
               || Regex.IsMatch(text, @"\b[A-Za-z_][A-Za-z0-9_]*\.[A-Z][A-Za-z0-9_]+\b", RegexOptions.CultureInvariant)
               || Regex.IsMatch(text, @"\b[A-Z][A-Za-z0-9_]+\.[A-Za-z_][A-Za-z0-9_]+\s*\(", RegexOptions.CultureInvariant);
    }

    public static bool IsConcreteApiResearchRequest(string argumentsJson)
    {
        var text = ExtractSearchableText(argumentsJson);
        return ContainsAny(
                   text,
                   "public api",
                   "api usage",
                   "usage",
                   "example",
                   "sample",
                   "code",
                   "method",
                   "member",
                   "class",
                   "interface",
                   "enum",
                   "signature",
                   "assembly",
                   "inspect",
                   "minimal compile",
                   "minimal experiment")
               && ContainsAny(text, "api", "usage", "example", "sample", "code", "method", "member", "signature", "assembly", "compile");
    }

    private static bool IsExactPackageApiEvidence(string? resultSummary)
    {
        if (string.IsNullOrWhiteSpace(resultSummary)
            || IsDiscoveryOnlyPackageMetadata(resultSummary)
            || LooksLikeFailure(resultSummary))
        {
            return false;
        }

        return ContainsExactPublicApiSurface(resultSummary);
    }

    private static bool IsSuccessfulExactAssemblyInspection(string? resultSummary)
    {
        if (string.IsNullOrWhiteSpace(resultSummary) || LooksLikeFailure(resultSummary))
        {
            return false;
        }

        var result = resultSummary;
        var structuredInspection = ContainsAny(result, "\"isManaged\":true", "\"isManaged\": true")
                                   && ContainsAny(result, "\"assembly\":", "\"types\":", "\"inspection\":")
                                   && ContainsAny(result, "\"fullName\":", "\"members\":", "\"signature\":");
        return structuredInspection || ContainsExactPublicApiSurface(result);
    }

    private static bool ContainsExactPublicApiSurface(string text)
        => ContainsAny(text, "public class", "public interface", "public enum")
           || (ContainsAny(text, "\"types\":", "\"members\":", "\"signature\":")
               && ContainsAny(text, "\"fullName\":", "\"memberKind\":", "\"kind\":"))
           || Regex.IsMatch(
               text,
               @"\b(?:class|interface|enum|struct)\s+[A-Z][A-Za-z0-9_]*\b.*\b(?:void|bool|string|int|float|double|[A-Z][A-Za-z0-9_.<>]*)\s+[A-Za-z_][A-Za-z0-9_]*\s*\(",
               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static bool HasSuccessfulProcessOrBuildResult(string result)
    {
        if (LooksLikeFailure(result))
        {
            return false;
        }

        return ContainsAny(
            result,
            "build succeeded",
            "Build succeeded",
            "Build succeeded.",
            "\"exitCode\":0",
            "\"exitCode\": 0",
            "exitCode=0",
            "0 Error(s)",
            "0 errors");
    }

    private static bool LooksLikeFailure(string text)
        => ContainsAny(
            text,
            "an error occurred invoking",
            "path not found",
            "file not found",
            "does not exist",
            "\"isError\":true",
            "\"isError\": true",
            "build failed",
            "Build FAILED",
            "\"exitCode\":1",
            "\"exitCode\": 1",
            "timedOut\":true",
            "timedOut\": true");

    private static string ExtractSearchableText(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            return string.Join(
                ' ',
                new[] { "query", "url", "command", "script", "arguments" }
                    .Select(propertyName =>
                        root.TryGetProperty(propertyName, out var property)
                        && property.ValueKind == JsonValueKind.String
                            ? property.GetString()
                            : null)
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
        }
        catch (JsonException)
        {
            return argumentsJson;
        }
    }

    private static string Normalize(string value)
        => " " + value.Replace('_', ' ').Replace('-', ' ') + " ";

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
