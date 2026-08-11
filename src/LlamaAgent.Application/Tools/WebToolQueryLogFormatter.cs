using System.Text.Json;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Tools;

public static class WebToolQueryLogFormatter
{
    private static readonly string[] QueryPropertyNames =
    [
        "query",
        "q",
        "searchQuery",
        "searchText",
        "url",
        "uri"
    ];

    public static bool TryFormat(
        McpToolDescriptor descriptor,
        string argumentsJson,
        out string message)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        message = string.Empty;
        if (!IsWebToolName(descriptor.StableName))
        {
            return false;
        }

        var values = ExtractQueryValues(argumentsJson)
            .Where(value => !string.IsNullOrWhiteSpace(value.Value))
            .DistinctBy(value => value.Name + "\n" + value.Value, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
        message = values.Length == 0
            ? $"Web tool call: {descriptor.StableName}; no query or URL argument was found."
            : $"Web tool query: {descriptor.StableName}; "
              + string.Join("; ", values.Select(value => $"{value.Name}=\"{Preview(value.Value, 600)}\""));
        return true;
    }

    public static bool IsWebToolName(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)
            || toolName.Contains("search_files", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ContainsAny(
            toolName,
            "web_search",
            "web_research",
            "web_open",
            "open_url",
            "search_url",
            "search_web",
            "internet_search",
            "http_search",
            "web_view_goto");
    }

    private static IReadOnlyList<(string Name, string Value)> ExtractQueryValues(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var values = new List<(string Name, string Value)>();
            Visit(document.RootElement, values);
            return values;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Visit(JsonElement element, List<(string Name, string Value)> values)
    {
        if (values.Count >= 8)
        {
            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (QueryPropertyNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { Length: > 0 } value)
                {
                    values.Add((property.Name, value));
                }
                else
                {
                    Visit(property.Value, values);
                }
            }
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                Visit(item, values);
            }
        }
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string Preview(string value, int maximumLength)
    {
        var normalized = value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return normalized.Length <= maximumLength
            ? normalized
            : normalized[..maximumLength] + "...";
    }
}
