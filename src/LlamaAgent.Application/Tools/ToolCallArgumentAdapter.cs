using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Tools;

public sealed record PreparedToolCall(
    LlmToolCall Call,
    ToolResponseFormat ResponseFormat,
    string? ValidationError,
    string? AdaptationMessage = null);

public interface IToolCallArgumentAdapter
{
    ToolDefinition BuildAgentFacingDefinition(McpToolDescriptor descriptor);

    PreparedToolCall Prepare(LlmToolCall call);

    void ObserveResult(
        LlmToolCall call,
        McpToolDescriptor descriptor,
        McpToolResult result)
    {
    }
}

public sealed class ToolCallArgumentAdapter : IToolCallArgumentAdapter
{
    public const string ResponseFormatPropertyName = "response_format";
    private const int ManagedProcessMaximumChunkCharacters = 8000;
    private readonly Dictionary<string, long> _managedProcessNextOffsets = new(StringComparer.Ordinal);

    public ToolDefinition BuildAgentFacingDefinition(McpToolDescriptor descriptor)
        => new(
            descriptor.StableName,
            descriptor.Description,
            AddResponseFormatProperty(descriptor.InputSchemaJson));

    public PreparedToolCall Prepare(LlmToolCall call)
    {
        try
        {
            var node = JsonNode.Parse(call.ArgumentsJson);
            if (node is not JsonObject arguments)
            {
                return new PreparedToolCall(call, ToolResponseFormat.Detailed, null);
            }

            var responseFormat = ToolResponseFormat.Detailed;
            if (arguments.TryGetPropertyValue(ResponseFormatPropertyName, out var formatNode))
            {
                var value = formatNode?.GetValue<string>();
                if (string.Equals(value, "concise", StringComparison.OrdinalIgnoreCase))
                {
                    responseFormat = ToolResponseFormat.Concise;
                }
                else if (string.Equals(value, "detailed", StringComparison.OrdinalIgnoreCase))
                {
                    responseFormat = ToolResponseFormat.Detailed;
                }
                else
                {
                    return new PreparedToolCall(
                        call,
                        ToolResponseFormat.Detailed,
                        "Invalid tool metaparameter response_format. Use exactly \"concise\" or \"detailed\", then retry the native tool_call.");
                }

                arguments.Remove(ResponseFormatPropertyName);
            }

            var adaptationMessage = AdaptManagedProcessOutputArguments(call.Name, arguments);
            return new PreparedToolCall(
                call with { ArgumentsJson = arguments.ToJsonString(AgentJson.Options) },
                responseFormat,
                null,
                adaptationMessage);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new PreparedToolCall(call, ToolResponseFormat.Detailed, null);
        }
    }

    public void ObserveResult(
        LlmToolCall call,
        McpToolDescriptor descriptor,
        McpToolResult result)
    {
        if (result.IsError || !IsManagedProcessOutputTool(descriptor.StableName))
        {
            return;
        }

        try
        {
            var arguments = JsonNode.Parse(call.ArgumentsJson) as JsonObject;
            var sessionId = arguments?["sessionId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return;
            }

            using var document = JsonDocument.Parse(result.ResultForContext);
            if (document.RootElement.TryGetProperty("nextOffset", out var offsetNode)
                && offsetNode.TryGetInt64(out var nextOffset)
                && nextOffset >= 0)
            {
                _managedProcessNextOffsets[sessionId] = nextOffset;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // A malformed or non-JSON tool result must not interfere with normal tool execution.
        }
    }

    private string? AdaptManagedProcessOutputArguments(string toolName, JsonObject arguments)
    {
        if (!IsManagedProcessOutputTool(toolName))
        {
            return null;
        }

        var changes = new List<string>();
        var sessionId = arguments["sessionId"]?.GetValue<string>();
        var hasRequestedOffset = TryReadNonNegativeInteger(arguments["fromOffset"], out var requestedOffset);
        if (!string.IsNullOrWhiteSpace(sessionId)
            && _managedProcessNextOffsets.TryGetValue(sessionId, out var nextOffset)
            && nextOffset > 0
            && (!hasRequestedOffset || requestedOffset == 0))
        {
            arguments["fromOffset"] = nextOffset;
            changes.Add($"advanced fromOffset to the previous nextOffset ({nextOffset})");
        }
        else if (!hasRequestedOffset)
        {
            arguments["fromOffset"] = 0;
        }

        if (!TryReadNonNegativeInteger(arguments["maxChars"], out var requestedMaxChars)
            || requestedMaxChars == 0
            || requestedMaxChars > ManagedProcessMaximumChunkCharacters)
        {
            arguments["maxChars"] = ManagedProcessMaximumChunkCharacters;
            changes.Add($"bounded maxChars to {ManagedProcessMaximumChunkCharacters}");
        }

        return changes.Count == 0
            ? null
            : "Managed-process output read was normalized: " + string.Join("; ", changes) + ".";
    }

    private static bool IsManagedProcessOutputTool(string toolName)
        => toolName.EndsWith("__read_managed_process_output", StringComparison.OrdinalIgnoreCase)
           || string.Equals(toolName, "read_managed_process_output", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadNonNegativeInteger(JsonNode? node, out long value)
    {
        value = 0;
        if (node is null)
        {
            return false;
        }

        try
        {
            value = node.GetValue<long>();
            return value >= 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string AddResponseFormatProperty(string schemaJson)
    {
        try
        {
            var node = JsonNode.Parse(schemaJson) as JsonObject ?? new JsonObject();
            node["type"] ??= "object";
            var properties = node["properties"] as JsonObject;
            if (properties is null)
            {
                properties = new JsonObject();
                node["properties"] = properties;
            }

            properties[ResponseFormatPropertyName] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray("concise", "detailed"),
                ["description"] = "Optional agent-side verbosity hint. Use concise when a short confirmation is enough; use detailed when diagnosing, auditing, or collecting technical evidence."
            };
            return node.ToJsonString(AgentJson.Options);
        }
        catch (JsonException)
        {
            return new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    [ResponseFormatPropertyName] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("concise", "detailed"),
                        ["description"] = "Optional agent-side verbosity hint."
                    }
                }
            }.ToJsonString(AgentJson.Options);
        }
    }
}
