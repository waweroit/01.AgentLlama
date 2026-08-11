using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public interface IPlannerCapabilitySummarizer
{
    Task<string> BuildAsync(string goal, CancellationToken cancellationToken);
}

public sealed class PlannerCapabilitySummarizer(
    IMcpToolService mcpToolService,
    IAppLogger logger) : IPlannerCapabilitySummarizer
{
    public async Task<string> BuildAsync(string goal, CancellationToken cancellationToken)
    {
        try
        {
            var tools = await mcpToolService.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            if (tools.Count == 0)
            {
                return "MCP CAPABILITIES: No tools are currently available. Plan only actions that can be performed without tools.";
            }

            var keywords = goal
                .Split([' ', '\t', '\r', '\n', '.', ',', ':', ';', '/', '\\', '-', '_', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.ToLowerInvariant())
                .Where(word => word.Length >= 3)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var isDotNet = ContainsAny(goal, "c#", ".net", "dotnet", "csproj", "winforms", "wpf");
            var isEmbedded = ContainsAny(goal, "stm32", "cubeide", "cmsis", "firmware", "microcontroller");
            var suggestsCurrentOnlineLookup = ContainsAny(
                                                   goal,
                                                   "current",
                                                   "latest",
                                                   "live",
                                                   "today",
                                                   "right now",
                                                   "real-time",
                                                   "real time",
                                                   "aktualn",
                                                   "dzisiaj",
                                                   "teraz")
                                               && ContainsAny(
                                                   goal,
                                                   "stock",
                                                   "share price",
                                                   "market price",
                                                   "quote",
                                                   "exchange rate",
                                                   "weather",
                                                   "news",
                                                   "score",
                                                   "standings",
                                                   "schedule",
                                                   "release",
                                                   "service status",
                                                   "outage",
                                                   "akcj",
                                                   "kurs",
                                                   "pogoda",
                                                   "wynik");
            var suggestsInternetResearch = suggestsCurrentOnlineLookup
                                           || ContainsAny(
                                               goal,
                                               "internet",
                                               "web",
                                               "online",
                                               "documentation",
                                               "docs",
                                               "example",
                                               "examples",
                                               "nuget",
                                               "package",
                                               "library",
                                               "api");
            var selected = tools
                .Select((tool, index) =>
                {
                    var score = keywords.Sum(keyword =>
                        (tool.StableName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ? 5 : 0)
                        + (tool.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase) ? 2 : 0));
                    if (isDotNet && ContainsAny(tool.StableName, "dot_net", "dotnet", "nuget", "csproj"))
                    {
                        score += 50;
                    }
                    if (isDotNet && ContainsAny(tool.StableName, "stm32", "cmake", "compile_cpp", "run_make"))
                    {
                        score -= 100;
                    }
                    if (isEmbedded && ContainsAny(tool.StableName, "stm32", "cmake", "compile_cpp", "run_make"))
                    {
                        score += 50;
                    }
                    if (suggestsInternetResearch
                        && IsPreferredWebResearchToolName(tool.StableName))
                    {
                        score += 150;
                    }
                    else if (suggestsInternetResearch
                        && IsFallbackWebResearchToolName(tool.StableName))
                    {
                        score += 90;
                    }
                    if (suggestsInternetResearch
                        && ContainsAny(
                            tool.StableName,
                            "dotnet_package_search",
                            "package_search",
                            "run_cmd",
                            "run_power_shell",
                            "start_managed_process",
                            "inspect_dot_net_assembly_public_api",
                            "inspect_dot_net_assembly_metadata"))
                    {
                        score += 30;
                    }
                    if (ContainsAny(tool.StableName, "create_dot_net_project", "start_process", "read_text_file", "write_text_file", "replace_text", "dotnet_build", "rebuild_dot_net_project"))
                    {
                        score += 15;
                    }

                    return new { Tool = tool, Index = index, Score = score };
                })
                .OrderByDescending(item => item.Score)
                .ThenBy(item => item.Index)
                .Take(24)
                .Select(item => $"- {item.Tool.StableName}: {TruncateForContext(item.Tool.Description, 240)}")
                .ToArray();

            var researchInstruction = suggestsCurrentOnlineLookup
                ? "The goal is a current/live online-information lookup. Use a WebResearch step and one exact web research/search tool listed below. Prefer a combined research tool that opens sources and extracts page text. Do not invent a finance_quote, HTTP, PowerShell, shell, browser, or process tool that is not listed. After one sufficient result, report the requested value and stop instead of repeating the same query.\n"
                : suggestsInternetResearch
                    ? "The goal suggests internet/docs/package research. Prefer a first research step using an exact MCP web/search/page-extraction tool listed below, dotnet package search, official docs, public API inspection, or a minimal API experiment before implementation. Avoid Google-specific search tools while DuckDuckGo/extraction tools are available.\n"
                    : string.Empty;
            return "AVAILABLE MCP CAPABILITIES FOR PLANNING\n"
                   + "Plan around only these actual capabilities and exact stable tool names. Never name a tool that is not listed below. A single tool may create or verify multiple artifacts; do not create redundant steps for work already performed by one tool. Keep each step outcome-based, not one-step-per-file.\n"
                   + researchInstruction
                   + string.Join("\n", selected);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "PLAN",
                $"Could not load MCP capabilities for planning: {ex.Message}. Planning continues without the capability summary.",
                ex,
                cancellationToken).ConfigureAwait(false);
            return "MCP CAPABILITIES: Catalog unavailable during planning. Avoid assuming a specific tool exists.";
        }
    }

    private static bool IsPreferredWebResearchToolName(string toolName)
    {
        if (toolName.Contains("web_view", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ContainsAny(
            toolName,
            "web_search_duck",
            "web_research_duck",
            "web_research_parallel",
            "web_open_url",
            "web_extract_links",
            "open_url",
            "search_nu_get");
    }

    private static bool IsFallbackWebResearchToolName(string toolName)
        => !toolName.Contains("web_view", StringComparison.OrdinalIgnoreCase)
           && ContainsAny(toolName, "web", "open_url", "search_url", "search_web", "internet", "http", "google", "duck");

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
}
