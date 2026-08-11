using System.Text.Json;

namespace LlamaAgent.Core.Agent;

public sealed record ToolResultAssessment(bool IsFailure, string? Reason)
{
    public static ToolResultAssessment Success { get; } = new(false, null);
}

public static class StructuredToolResultInspector
{
    public static ToolResultAssessment Assess(string text, string? toolName = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return ToolResultAssessment.Success;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (IsSuccessfulManagedProcessStop(toolName, document.RootElement))
            {
                return ToolResultAssessment.Success;
            }
            return InspectElement(document.RootElement);
        }
        catch (JsonException)
        {
            return ToolResultAssessment.Success;
        }
    }

    private static bool IsSuccessfulManagedProcessStop(string? toolName, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || string.IsNullOrWhiteSpace(toolName)
            || !toolName.Contains("stop_managed_process", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return TryReadBoolean(element, "success", out var success)
               && success
               && TryReadBoolean(element, "removed", out var removed)
               && removed
               && (!element.TryGetProperty("error", out var error)
                   || error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                   || (error.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(error.GetString())));
    }

    private static ToolResultAssessment InspectElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return ToolResultAssessment.Success;
        }

        if (TryReadBoolean(element, "success", out var success) && !success)
        {
            return new ToolResultAssessment(true, "success=false");
        }
        if (TryReadBoolean(element, "timedOut", out var timedOut) && timedOut)
        {
            return new ToolResultAssessment(true, "timedOut=true");
        }
        if (TryReadBoolean(element, "matched", out var matched) && !matched)
        {
            return new ToolResultAssessment(true, "matched=false");
        }
        if (element.TryGetProperty("exitCode", out var exitCode)
            && exitCode.ValueKind == JsonValueKind.Number
            && exitCode.TryGetInt32(out var numericExitCode)
            && numericExitCode != 0)
        {
            return new ToolResultAssessment(true, $"exitCode={numericExitCode}");
        }
        if (TryReadNonEmptyString(element, "errorCode", out var errorCode))
        {
            return new ToolResultAssessment(true, $"errorCode={errorCode}");
        }
        if (TryReadNonEmptyString(element, "error", out var error))
        {
            return new ToolResultAssessment(true, $"error={error}");
        }

        foreach (var propertyName in new[] { "result", "data" })
        {
            if (!element.TryGetProperty(propertyName, out var nested))
            {
                continue;
            }
            var nestedAssessment = InspectElement(nested);
            if (nestedAssessment.IsFailure)
            {
                return nestedAssessment;
            }
        }

        return ToolResultAssessment.Success;
    }

    private static bool TryReadBoolean(JsonElement element, string propertyName, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(propertyName, out var node)
            || node.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }
        value = node.GetBoolean();
        return true;
    }

    private static bool TryReadNonEmptyString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var node)
            || node.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = node.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
    }
}
