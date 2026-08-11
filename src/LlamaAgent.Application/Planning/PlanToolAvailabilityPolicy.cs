using System.Text.RegularExpressions;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Planning;

public static partial class PlanToolAvailabilityPolicy
{
    public static string? FindUnavailableToolReference(
        PlanStep step,
        IReadOnlyList<McpToolDescriptor> availableTools)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(availableTools);

        var availableNames = availableTools
            .Select(tool => tool.StableName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownServerPrefixes = availableTools
            .Select(tool => tool.ServerName + "__")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var text = string.Join(
            Environment.NewLine,
            step.Title,
            step.Objective,
            step.SuccessCriteriaJson);
        return StableToolNameRegex()
            .Matches(text)
            .Select(match => match.Value)
            .Where(toolName => knownServerPrefixes.Any(prefix =>
                toolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(toolName => !availableNames.Contains(toolName));
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z0-9]+__[A-Za-z0-9_]+(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex StableToolNameRegex();
}
