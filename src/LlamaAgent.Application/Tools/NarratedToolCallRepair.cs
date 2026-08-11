using System.Text.Json;
using System.Text.RegularExpressions;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Tools;

public interface INarratedToolCallRepair
{
    bool TryDetectIntent(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        out string narratedToolName);

    bool TryCreateSafeToolCall(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        ActiveTaskState state,
        PlanStep currentStep,
        out LlmToolCall toolCall);

    bool TryCreateSafeToolCall(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        ActiveTaskState state,
        PlanStep currentStep,
        IReadOnlyList<ToolAttemptSummary> attempts,
        out LlmToolCall toolCall)
        => TryCreateSafeToolCall(content, availableTools, state, currentStep, out toolCall);

    string BuildNativeToolCallCorrectionInstruction(
        string narratedToolName,
        IReadOnlyCollection<string> knownEvidence);
}

public sealed class NarratedToolCallRepair : INarratedToolCallRepair
{
    public bool TryDetectIntent(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        out string narratedToolName)
    {
        narratedToolName = string.Empty;
        if (string.IsNullOrWhiteSpace(content) || content.Length > 1000)
        {
            return false;
        }

        var trimmed = content.Trim();
        const string functionMarker = "<function=";
        var functionIndex = trimmed.IndexOf(functionMarker, StringComparison.OrdinalIgnoreCase);
        if (functionIndex >= 0)
        {
            var nameStart = functionIndex + functionMarker.Length;
            var nameEnd = trimmed.IndexOfAny(['>', ' ', '\t', '\r', '\n'], nameStart);
            if (nameEnd < 0)
            {
                nameEnd = trimmed.Length;
            }

            var pseudoToolName = trimmed[nameStart..nameEnd].Trim('"', '\'', ' ');
            var pseudoMatch = availableTools.FirstOrDefault(tool =>
                string.Equals(tool.StableName, pseudoToolName, StringComparison.OrdinalIgnoreCase));
            if (pseudoMatch is not null)
            {
                narratedToolName = pseudoMatch.StableName;
                return true;
            }
        }

        if (trimmed.Contains('{')
            && trimmed.Contains('}'))
        {
            return false;
        }

        var normalized = trimmed.ToLowerInvariant();
        var narrationPrefixes = new[]
        {
            "calling ",
            "invoking ",
            "using ",
            "running ",
            "executing ",
            "call ",
            "invoke ",
            "use ",
            "run ",
            "execute ",
            "i will call ",
            "i'll call ",
            "i am calling ",
            "i'm calling ",
            "let me call "
        };
        var matchedTool = availableTools.FirstOrDefault(tool =>
            trimmed.Contains(tool.StableName, StringComparison.OrdinalIgnoreCase));
        if (matchedTool is not null
            && narrationPrefixes.Any(prefix => normalized.StartsWith(prefix, StringComparison.Ordinal)))
        {
            narratedToolName = matchedTool.StableName;
            return true;
        }

        if (TrySelectNarratedIntentTool(normalized, availableTools, out var inferredToolName))
        {
            narratedToolName = inferredToolName;
            return true;
        }

        return false;
    }

    public bool TryCreateSafeToolCall(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        ActiveTaskState state,
        PlanStep currentStep,
        out LlmToolCall toolCall)
        => TryCreateSafeToolCall(
            content,
            availableTools,
            state,
            currentStep,
            [],
            out toolCall);

    public bool TryCreateSafeToolCall(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        ActiveTaskState state,
        PlanStep currentStep,
        IReadOnlyList<ToolAttemptSummary> attempts,
        out LlmToolCall toolCall)
    {
        toolCall = null!;
        if (TryExtractNarratedToolDescriptor(content, availableTools, out var descriptor)
            && IsSafeAutoRepairResearchTool(descriptor))
        {
            var arguments = ExtractPseudoFunctionParameters(content);
            if (arguments.Count == 0 && IsSearchLikeResearchTool(descriptor.StableName))
            {
                arguments["query"] = BuildFallbackResearchQuery(state, currentStep);
            }

            if (arguments.Count > 0
                && (!ContainsAny(descriptor.StableName, "open_url", "openurl")
                    || arguments.ContainsKey("url")))
            {
                toolCall = new LlmToolCall(
                    "auto-repaired-" + Guid.NewGuid().ToString("N"),
                    descriptor.StableName,
                    JsonSerializer.Serialize(arguments, AgentJson.Options));
                return true;
            }
        }

        return TryCreateSafeReadBackCall(content, availableTools, attempts, out toolCall);
    }

    private static bool TryCreateSafeReadBackCall(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        IReadOnlyList<ToolAttemptSummary> attempts,
        out LlmToolCall toolCall)
    {
        toolCall = null!;
        if (string.IsNullOrWhiteSpace(content) || content.Length > 1200)
        {
            return false;
        }

        var normalized = content.Trim().ToLowerInvariant();
        if (!ContainsAny(
                normalized,
                "verify it was written",
                "verify the file was written",
                "verify the write",
                "read it back",
                "read the file back",
                "check it was written correctly",
                "check the file was written correctly",
                "verify it was saved",
                "read the updated file"))
        {
            return false;
        }

        var readTool = availableTools.FirstOrDefault(tool =>
            tool.StableName.Contains("read_text_file", StringComparison.OrdinalIgnoreCase)
            && tool.IsReadOnly);
        if (readTool is null)
        {
            return false;
        }

        var mutation = attempts.LastOrDefault(attempt =>
            string.Equals(attempt.Status, "Completed", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(attempt.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase)
            && ContainsAny(
                attempt.ToolName,
                "write_text_file",
                "replace_text",
                "replace_lines",
                "apply_exact_patch"));
        var path = mutation is null ? null : TryReadMutationTargetPath(mutation.ArgumentsJson);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        toolCall = new LlmToolCall(
            "auto-repaired-" + Guid.NewGuid().ToString("N"),
            readTool.StableName,
            JsonSerializer.Serialize(new { path }, AgentJson.Options));
        return true;
    }

    private static string? TryReadMutationTargetPath(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var propertyName in new[] { "path", "filePath", "targetPath" })
                {
                    if (document.RootElement.TryGetProperty(propertyName, out var node)
                        && node.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(node.GetString()))
                    {
                        return node.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        var match = WindowsFilePathRegex.Match(argumentsJson);
        return match.Success ? match.Value : null;
    }

    public string BuildNativeToolCallCorrectionInstruction(
        string narratedToolName,
        IReadOnlyCollection<string> knownEvidence)
    {
        var evidenceInstruction = knownEvidence.Count == 0
            ? "No persisted evidence IDs are currently available."
            : "Known persisted evidence IDs: " + string.Join(", ", knownEvidence);

        return $"You described an external action best matched by '{narratedToolName}', but no native tool call was emitted and the tool was NOT executed."
               + Environment.NewLine
               + "Do not describe or announce a tool invocation in prose."
               + Environment.NewLine
               + $"On the next response, either emit the native tool call for '{narratedToolName}' with valid JSON arguments, "
               + "or return exactly one structured runtime decision JSON object if the tool is no longer required."
               + Environment.NewLine
               + evidenceInstruction;
    }

    private static bool TrySelectNarratedIntentTool(
        string normalized,
        IReadOnlyList<McpToolDescriptor> availableTools,
        out string toolName)
    {
        toolName = string.Empty;
        if (ContainsAny(
                normalized,
                "let me search",
                "i will search",
                "i'll search",
                "i need to search",
                "let me find",
                "i will find",
                "i'll find",
                "look at the package documentation",
                "check the documentation",
                "check official documentation",
                "search the web",
                "find a simpler example",
                "online example",
                "official docs",
                "package documentation"))
        {
            return TryFindPreferredTool(
                       availableTools,
                       out toolName,
                       "web_research_duck",
                       "web_search_duck",
                       "duck",
                       "web_search",
                       "search_web",
                       "internet",
                       "google",
                       "search_url")
                   || TryFindPreferredTool(
                       availableTools,
                       out toolName,
                       "open_url",
                       "web_open",
                       "http");
        }

        if (ContainsAny(
                normalized,
                "let me check",
                "i will check",
                "i'll check",
                "let me inspect",
                "i will inspect",
                "i'll inspect",
                "let me verify",
                "i will verify",
                "i'll verify",
                "read current",
                "read it back",
                "read the file back",
                "check current content",
                "inspect current content"))
        {
            return TryFindPreferredTool(
                availableTools,
                out toolName,
                "read_text_file",
                "list_directory",
                "search_files",
                "inspect");
        }

        if (ContainsAny(
                normalized,
                "let me create",
                "i will create",
                "i'll create",
                "let me write",
                "i will write",
                "i'll write",
                "let me update",
                "i will update",
                "i'll update",
                "replace it",
                "write program.cs",
                "create program.cs"))
        {
            return TryFindPreferredTool(
                availableTools,
                out toolName,
                "write_text_file",
                "replace_text",
                "replace_lines",
                "apply_exact_patch",
                "create_dot_net_project");
        }

        if (ContainsAny(
                normalized,
                "let me run",
                "i will run",
                "i'll run",
                "let me build",
                "i will build",
                "i'll build",
                "run the build",
                "build the project",
                "execute the command"))
        {
            return TryFindPreferredTool(
                availableTools,
                out toolName,
                "dotnet_build",
                "rebuild_dot_net_project",
                "run_cmd",
                "run_power_shell",
                "start_managed_process",
                "start_process");
        }

        return false;
    }

    private static bool TryExtractNarratedToolDescriptor(
        string content,
        IReadOnlyList<McpToolDescriptor> availableTools,
        out McpToolDescriptor descriptor)
    {
        descriptor = null!;
        var trimmed = content.Trim();
        const string functionMarker = "<function=";
        var functionIndex = trimmed.IndexOf(functionMarker, StringComparison.OrdinalIgnoreCase);
        if (functionIndex >= 0)
        {
            var nameStart = functionIndex + functionMarker.Length;
            var nameEnd = trimmed.IndexOfAny(['>', ' ', '\t', '\r', '\n'], nameStart);
            if (nameEnd < 0)
            {
                nameEnd = trimmed.Length;
            }

            var pseudoToolName = trimmed[nameStart..nameEnd].Trim('"', '\'', ' ');
            descriptor = availableTools.FirstOrDefault(tool =>
                string.Equals(tool.StableName, pseudoToolName, StringComparison.OrdinalIgnoreCase))!;
            return descriptor is not null;
        }

        var normalized = trimmed.ToLowerInvariant();
        var mentionedTool = availableTools.FirstOrDefault(tool =>
            trimmed.Contains(tool.StableName, StringComparison.OrdinalIgnoreCase));
        if (mentionedTool is null)
        {
            return false;
        }

        if (!normalized.StartsWith("calling ", StringComparison.Ordinal)
            && !normalized.StartsWith("call ", StringComparison.Ordinal)
            && !normalized.StartsWith("invoking ", StringComparison.Ordinal)
            && !normalized.StartsWith("invoke ", StringComparison.Ordinal)
            && !normalized.StartsWith("using ", StringComparison.Ordinal)
            && !normalized.StartsWith("use ", StringComparison.Ordinal))
        {
            return false;
        }

        descriptor = mentionedTool;
        return true;
    }

    private static Dictionary<string, string> ExtractPseudoFunctionParameters(string content)
    {
        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in PseudoFunctionParameterRegex.Matches(content))
        {
            var name = match.Groups["name"].Value.Trim();
            var value = match.Groups["value"].Value.Trim();
            if (name.Length > 0 && value.Length > 0)
            {
                arguments[name] = value;
            }
        }

        return arguments;
    }

    private static bool IsSafeAutoRepairResearchTool(McpToolDescriptor descriptor)
        => ContainsAny(
               descriptor.StableName,
               "web_search",
               "web_research",
               "search_web",
               "search_url",
               "open_url")
           || ContainsAny(
               descriptor.Description,
               "web search",
               "search duckduckgo",
               "search google",
               "open url",
               "autonomous web research");

    private static bool IsSearchLikeResearchTool(string stableName)
        => ContainsAny(stableName, "search", "research", "duck", "google");

    private static string BuildFallbackResearchQuery(ActiveTaskState state, PlanStep currentStep)
    {
        var text = string.Join(
            " ",
            new[]
            {
                currentStep.Title,
                currentStep.Objective,
                state.Task.NormalizedGoal
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        return TruncateForContext(text, 180);
    }

    private static bool TryFindPreferredTool(
        IReadOnlyList<McpToolDescriptor> availableTools,
        out string toolName,
        params string[] preferenceFragments)
    {
        foreach (var fragment in preferenceFragments)
        {
            var match = availableTools.FirstOrDefault(tool =>
                tool.StableName.Contains(fragment, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                toolName = match.StableName;
                return true;
            }
        }

        foreach (var fragment in preferenceFragments)
        {
            var match = availableTools.FirstOrDefault(tool =>
                tool.Description.Contains(fragment.Replace('_', ' '), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                toolName = match.StableName;
                return true;
            }
        }

        toolName = string.Empty;
        return false;
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }

        return value[..maximumLength] + "...";
    }

    private static readonly Regex WindowsFilePathRegex = new(
        @"[A-Za-z]:\\(?:[^\\/:*?\""<>|\r\n]+\\)*[^\\/:*?\""<>|\r\n]+\.(?:cs|csproj|json|xml|props|targets|config|txt|md)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex PseudoFunctionParameterRegex = new(
        @"<parameter=(?<name>[^>\s]+)>\s*(?<value>.*?)\s*</parameter>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline);
}
