using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Tools;

/// <summary>
/// Reuses a target file's line-ending information reported by an earlier deterministic tool result.
/// This prevents repeated exact-replacement failures when a model emits LF snippets for a CRLF file.
/// The normalizer never reads the filesystem; it uses only persisted tool evidence for the same path.
/// </summary>
public static class ToolCallNewlineNormalizer
{
    public static LlmToolCall NormalizeFromPriorEvidence(
        LlmToolCall call,
        IReadOnlyList<ToolAttemptSummary> attempts,
        out string? adaptationReason)
    {
        adaptationReason = null;
        if (!ContainsAny(call.Name, "replace_text_in_file", "apply_exact_patch"))
        {
            return call;
        }

        JsonObject? arguments;
        try
        {
            arguments = JsonNode.Parse(call.ArgumentsJson) as JsonObject;
        }
        catch (JsonException)
        {
            return call;
        }
        if (arguments is null)
        {
            return call;
        }

        var path = ReadString(arguments, "path");
        var oldText = ReadString(arguments, "oldText");
        var newText = ReadString(arguments, "newText");
        if (string.IsNullOrWhiteSpace(path)
            || oldText is null
            || !ContainsNewline(oldText))
        {
            return call;
        }

        var newline = attempts
            .Reverse()
            .Where(attempt => SameTarget(path, attempt.ArgumentsJson))
            .Select(attempt => DetectReportedNewline(attempt.ResultSummary))
            .FirstOrDefault(value => value is not null);
        if (newline is null)
        {
            return call;
        }

        var normalizedOld = NormalizeLineEndings(oldText, newline);
        var normalizedNew = newText is null ? null : NormalizeLineEndings(newText, newline);
        if (string.Equals(oldText, normalizedOld, StringComparison.Ordinal)
            && (newText is null || string.Equals(newText, normalizedNew, StringComparison.Ordinal)))
        {
            return call;
        }

        arguments["oldText"] = normalizedOld;
        if (newText is not null)
        {
            arguments["newText"] = normalizedNew;
        }

        adaptationReason = $"Normalized exact replacement text to the target file's {NewlineName(newline)} line endings using prior tool evidence.";
        return call with { ArgumentsJson = arguments.ToJsonString(AgentJson.Options) };
    }

    private static bool SameTarget(string expectedPath, string argumentsJson)
    {
        try
        {
            var root = JsonNode.Parse(argumentsJson) as JsonObject;
            var actualPath = root is null ? null : ReadString(root, "path");
            return !string.IsNullOrWhiteSpace(actualPath)
                   && string.Equals(NormalizePath(expectedPath), NormalizePath(actualPath), StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? DetectReportedNewline(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
        {
            return null;
        }

        var match = ReportedNewlineRegex.Match(result);
        if (!match.Success)
        {
            return null;
        }

        return match.Groups["newline"].Value.ToUpperInvariant() switch
        {
            "CRLF" => "\r\n",
            "LF" => "\n",
            "CR" => "\r",
            _ => null
        };
    }

    private static string? ReadString(JsonObject root, string propertyName)
    {
        foreach (var property in root)
        {
            if (property.Key.Equals(propertyName, StringComparison.OrdinalIgnoreCase)
                && property.Value is JsonValue value
                && value.TryGetValue<string>(out var text))
            {
                return text;
            }
        }
        return null;
    }

    private static string NormalizePath(string value)
        => value.Replace('/', '\\').Trim();

    private static bool ContainsNewline(string value)
        => value.Contains('\n') || value.Contains('\r');

    private static string NormalizeLineEndings(string value, string newline)
        => value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", newline, StringComparison.Ordinal);

    private static string NewlineName(string newline)
        => newline == "\r\n" ? "CRLF" : newline == "\n" ? "LF" : "CR";

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static readonly Regex ReportedNewlineRegex = new(
        "\\\"detectedNewLine\\\"\\s*:\\s*\\\"(?<newline>CRLF|LF|CR)\\\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
}
