using System.Text.Json;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Dependencies;

public interface IDependencyResearchPolicy
{
    bool IsResearchStep(ActiveTaskState state, PlanStep step);

    string BuildInstruction(IReadOnlyList<McpToolDescriptor> availableTools);

    string? GetToolPolicyViolation(
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<McpToolDescriptor> availableTools);

    string? GetCompletionValidationError(
        ActiveTaskState state,
        PlanStep step,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes);
}

public sealed class DependencyResearchPolicy : IDependencyResearchPolicy
{
    public bool IsResearchStep(ActiveTaskState state, PlanStep step)
    {
        var stepKind = new PlanStepKindClassifier().Classify(step);
        if (stepKind is PlanStepKind.DependencyResearch or PlanStepKind.ApiGrounding)
        {
            return true;
        }
        if (stepKind != PlanStepKind.Generic)
        {
            return false;
        }

        var titleAndObjective = step.Title + " " + step.Objective;
        var stepText = titleAndObjective + " " + step.SuccessCriteriaJson;
        return HasResearchIntent(titleAndObjective)
               && !IsExplicitPackageAcquisitionStep(stepText);
    }

    public string BuildInstruction(IReadOnlyList<McpToolDescriptor> availableTools)
    {
        var webTools = availableTools
            .Where(tool => IsWebResearchTool(tool.StableName))
            .Select(tool => tool.StableName)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(tool => tool.Contains("duck", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(tool => tool.Contains("research", StringComparison.OrdinalIgnoreCase))
            .ThenBy(tool => tool, StringComparer.Ordinal)
            .Take(12)
            .ToArray();
        var availableWebToolText = webTools.Length == 0
            ? "No dedicated web/search/open_url MCP tool is currently selected for this step; use dotnet package search or API inspection evidence."
            : "Selected MCP web/search/open_url tools available in this step: " + string.Join(", ", webTools) + ". Prefer DuckDuckGo research/search tools first when present. After a useful search result, open the selected result URL with a page-text extraction tool such as web_open_url; use web_extract_links when you need to choose a relevant subpage. Use these exact tool names; do not invent web tool names.";
        return """
            DEPENDENCY/API RESEARCH POLICY
            This step is about dependency, package, documentation, or API grounding. Do not claim research from memory or prose.
            Use objective evidence before editing against an unfamiliar API:
            - Prefer a dedicated DuckDuckGo research/search tool when available. Do not use a Google-specific search tool while DuckDuckGo/page extraction tools are selected.
            - Search-result snippets are only discovery evidence. For package/API decisions, open promising result URLs with a main-text extraction tool, or use a combined research tool that opens pages and extracts content.
            - Use link extraction to discover documentation, examples, README, releases, API, or package pages under an already selected source before broadening to another search.
            - Emit a native tool_call immediately. Do not write prose such as "Calling <tool>" or "I will search".
            - For NuGet package discovery through dotnet CLI, use: dotnet package search <query> --take 10
            - Do not use "dotnet search" or "dotnet nuget search"; those are not valid search commands in this runtime.
            - dotnet add package and restore logs prove package acquisition only; they do not prove that the package API is compatible.
            - inspect_nu_get_package_api is package discovery/best-effort metadata unless its result contains an exact public type/member/signature surface. Its normal version/metadata output is not sufficient to close ApiGrounding.
            - After compiler-reported dependency/API shape errors such as CS0115, CS0117, CS0246, CS0534, CS0535, CS0738, CS1061, or CS7036, require either a successful exact inspection of the real installed DLL with inspect_dot_net_assembly_public_api/metadata or a successful minimal API compile probe before further production edits. Do not guess override signatures, enum members, abstract members, or interface contracts from memory.
            - Do not open GUI package managers or editors such as Notepad for autonomous source/project edits; use text/file tools and cite their evidence.
            A research step can complete only with persisted evidence from package search, official docs/web results, public API inspection, or a successful minimal API experiment.
            """
            + Environment.NewLine
            + availableWebToolText;
    }

    public string? GetToolPolicyViolation(
        McpToolDescriptor descriptor,
        string argumentsJson,
        IReadOnlyList<McpToolDescriptor> availableTools)
    {
        var toolName = descriptor.StableName;
        var commandText = ReadCommandText(argumentsJson);
        if (commandText.Contains("dotnet search ", StringComparison.OrdinalIgnoreCase))
        {
            return "The command 'dotnet search' is not a valid package research command in this runtime. Use 'dotnet package search <query> --take 10' or a dedicated web/search tool, then cite the resulting evidence.";
        }
        if (commandText.Contains("dotnet nuget search", StringComparison.OrdinalIgnoreCase))
        {
            return "The command 'dotnet nuget search' is not supported by this dotnet CLI. Use 'dotnet package search <query> --take 10' or a dedicated web/search tool, then cite the resulting evidence.";
        }
        if (ContainsAny(commandText, "nuget package manager")
            && ContainsAny(toolName, "wait_for_window", "start_process", "start_managed_process"))
        {
            return "Do not use GUI package manager windows as research evidence. Use a textual package search, official documentation, or API inspection evidence.";
        }
        if (ContainsAny(commandText, "notepad ", "notepad.exe", " code ", " code.exe", " devenv ")
            && ContainsAny(commandText, ".cs", ".csproj", ".sln", ".json", ".props", ".targets")
            && ContainsAny(toolName, "start_process", "start_managed_process"))
        {
            var textTools = availableTools
                .Where(tool => ContainsAny(
                    tool.StableName,
                    "read_text_file",
                    "write_text_file",
                    "replace_text",
                    "replace_lines"))
                .Select(tool => tool.StableName)
                .Distinct(StringComparer.Ordinal)
                .Take(6)
                .ToArray();
            return "Do not open GUI editors for autonomous source/project edits. "
                   + (textTools.Length == 0
                       ? "Use a dedicated text/file MCP operation if available."
                       : "Use one of these text/file tools instead: " + string.Join(", ", textTools) + ".");
        }
        return null;
    }

    public string? GetCompletionValidationError(
        ActiveTaskState state,
        PlanStep step,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes)
    {
        if (!IsResearchStep(state, step))
        {
            return null;
        }
        if (referencedOutcomes.Count == 0)
        {
            return "Dependency/API research completion requires persisted objective evidence, not a no-tool marker or model memory.";
        }
        if (RecoverySegmentPolicy.RequiresWebEvidence(step)
            && !referencedOutcomes.Any(outcome =>
                string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                && IsWebResearchTool(outcome.ToolName)))
        {
            return "This recovery API-grounding step explicitly requires persisted MCP web/search/open_url evidence from an authoritative dependency/API source before implementation can resume.";
        }
        if (RecoverySegmentPolicy.RequiresWebEvidence(step)
            && !referencedOutcomes.Any(IsRecoveryApiInspectionEvidence))
        {
            return "This recovery API-grounding step requires successful exact inspection of the real installed assembly public API/metadata or a successful minimal API compile probe. Best-effort NuGet metadata and web snippets are insufficient for a compiler-reported type, member, enum, interface, or signature mismatch.";
        }
        if (referencedOutcomes.Any(IsResearchEvidence))
        {
            var persistedStepKind = step.StepKind;
            var context = state.Task.NormalizedGoal + " " + step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
            var requiresConcreteUsage = ConcreteApiEvidencePolicy.RequiresConcreteApiUsageEvidence(context);
            var hasConcreteApiEvidence = referencedOutcomes.Any(outcome => ConcreteApiEvidencePolicy.IsConcreteApiEvidence(
                outcome.ToolName,
                string.Empty,
                outcome.ResultSummary));

            if (persistedStepKind == PlanStepKind.DependencyResearch
                && requiresConcreteUsage
                && !hasConcreteApiEvidence
                && !referencedOutcomes.Any(IsOpenedUsageResearchEvidence))
            {
                return "DependencyResearch requires at least one opened documentation/example source when the selected package will be used through a concrete external API. Package identity/version metadata alone is insufficient, but an installed DLL is not required until AddDependency and ApiGrounding.";
            }

            if (persistedStepKind is PlanStepKind.ApiGrounding or PlanStepKind.Generic
                && !RecoverySegmentPolicy.RequiresWebEvidence(step)
                && requiresConcreteUsage
                && !hasConcreteApiEvidence)
            {
                return "This API grounding/research step requires concrete API usage evidence. Cite an authoritative source example with public types/members/signatures, an exact assembly inspection, or a successful minimal compile probe. Ordinary package discovery metadata is insufficient when concrete API use is part of the step contract.";
            }

            // Explicit DependencyResearch selects a package and gathers opened authoritative usage
            // material. It must not require an installed DLL before ScaffoldProject/AddDependency
            // have made one exist. Exact local API evidence is enforced by ApiGrounding and
            // compiler/API recovery instead.
            return null;
        }
        return "Dependency/API research requires evidence from 'dotnet package search', official web/docs results, public API inspection, or a successful minimal API experiment. dotnet add package/restore logs or prose are insufficient.";
    }

    private static bool IsExplicitPackageAcquisitionStep(string text)
    {
        if (!ContainsAny(text, "add", "install"))
        {
            return false;
        }

        var normalized = text.Replace('_', ' ').Replace('-', ' ');
        return ContainsAny(normalized, "nuget package", "package", "dependency")
               && ContainsAny(normalized, "add", "install", "reference", "package reference", "restore");
    }

    public static bool IsResearchText(string text)
    {
        var normalized = " " + text.Replace('_', ' ').Replace('-', ' ') + " ";
        return ContainsAny(
            normalized,
            "research",
            "documentation",
            "docs",
            "nuget",
            "package",
            "dependency",
            "dependencies",
            "library",
            "libraries",
            "public api",
            " api ",
            "alternative hardware monitoring",
            "hardware monitoring package",
            "hardware monitoring method");
    }

    private static bool HasResearchIntent(string text)
    {
        var normalized = text.Replace('_', ' ').Replace('-', ' ');
        return ContainsWholeTerm(
                   normalized,
                   "research",
                   "investigate",
                   "find",
                   "identify",
                   "discover",
                   "compare",
                   "evaluate",
                   "select",
                   "verify",
                   "validate",
                   "inspect",
                   "documentation",
                   "docs",
                   "public api")
               && IsResearchText(normalized);
    }

    private static bool IsRecoveryApiInspectionEvidence(RollingToolOutcome outcome)
    {
        if (!string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ConcreteApiEvidencePolicy.IsLocalExactApiEvidence(
            outcome.ToolName,
            string.Empty,
            outcome.ResultSummary);
    }

    private static bool IsOpenedUsageResearchEvidence(RollingToolOutcome outcome)
        => string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
           && ContainsAny(
               outcome.ToolName,
               "web_research_",
               "web_open_url",
               "open_url",
               "git_hub_get_file",
               "github_get_file");

    private static bool IsResearchEvidence(RollingToolOutcome outcome)
    {
        if (!string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var toolName = outcome.ToolName;
        var result = outcome.ResultSummary ?? string.Empty;
        if (ContainsAny(
                toolName,
                "search_nu_get",
                "search_nu_get_package_versions",
                "inspect_nu_get_package_api",
                "nu_get_list_packages",
                "nuget_list_packages",
                "inspect_dot_net_assembly_public_api",
                "inspect_dot_net_assembly_metadata"))
        {
            return true;
        }
        if (ContainsAny(toolName, "dotnet_build")
            && ContainsAny(result, "exitCode\": 0", "exitCode=0", "build succeeded", "Build succeeded"))
        {
            return true;
        }
        if (ContainsAny(result, "dotnet package search", "Package ID")
            && ContainsAny(result, "nuget.org", "api.nuget.org", "Source: nuget.org"))
        {
            return true;
        }
        if (IsWebResearchTool(toolName))
        {
            return true;
        }
        return false;
    }

    private static bool IsWebResearchTool(string toolName)
    {
        if (toolName.Contains("search_files", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return ContainsAny(toolName, "web", "open_url", "search_url", "search_web", "internet", "http");
    }

    private static string ReadCommandText(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            var parts = new List<string>();
            foreach (var property in new[]
                     {
                         "fileName",
                         "arguments",
                         "command",
                         "script",
                         "titleContains",
                         "processName",
                         "workingDirectory"
                     })
            {
                if (root.TryGetProperty(property, out var node)
                    && node.ValueKind == JsonValueKind.String)
                {
                    parts.Add(node.GetString() ?? string.Empty);
                }
            }
            return string.Join(' ', parts);
        }
        catch (JsonException)
        {
            return argumentsJson;
        }
    }

    private static bool ContainsWholeTerm(string value, params string[] terms)
        => terms.Any(term => System.Text.RegularExpressions.Regex.IsMatch(
            value,
            $@"(?<![\p{{L}}\p{{N}}]){System.Text.RegularExpressions.Regex.Escape(term)}(?![\p{{L}}\p{{N}}])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.CultureInvariant));

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}

