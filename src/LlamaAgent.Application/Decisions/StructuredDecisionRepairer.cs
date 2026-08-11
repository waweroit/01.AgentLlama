using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Decisions;

public interface IStructuredDecisionRepairer
{
    Task<AgentDecisionResponse> ParseWithRepairAsync(
        string content,
        CancellationToken cancellationToken);
}

public sealed class StructuredDecisionRepairer(
    ILlmAgentService llmAgentService,
    PromptCatalog prompts,
    IAppLogger logger,
    int repairAttempts,
    string decisionJsonSchemaInstruction) : IStructuredDecisionRepairer
{
    public async Task<AgentDecisionResponse> ParseWithRepairAsync(
        string content,
        CancellationToken cancellationToken)
    {
        if (!ContainsJsonObjectCandidate(content))
        {
            throw new InvalidDataException(
                "Response contains no JSON object. The primary model must emit a native tool_call or one structured decision JSON object; prose is not repairable into a control decision.");
        }

        var candidate = content;
        var originalDecision = TryReadDecisionName(content);
        Exception? lastError = null;

        for (var attempt = 0; attempt <= repairAttempts; attempt++)
        {
            try
            {
                var parsed = AgentResponseParser.ParseDecision(candidate);
                if (attempt > 0
                    && IsTerminalControlDecision(parsed.Decision)
                    && !string.Equals(originalDecision, ToDecisionName(parsed.Decision), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        "The JSON repair response attempted to create or change a terminal control decision. Terminal decisions must be present in the primary model response.");
                }

                return parsed;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                lastError = ex;
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "AGENT",
                    $"Structured decision parse failed on attempt {attempt + 1}/{repairAttempts + 1}: {ex.Message}. Raw response: {PreviewForLog(candidate)}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (attempt >= repairAttempts)
                {
                    break;
                }

                var repairMessages = new List<ChatMessage>
                {
                    new("system", prompts.Read("structured-response-repair.txt")),
                    new("system", decisionJsonSchemaInstruction),
                    new(
                        "user",
                        $"Validation error: {ex.Message}\n\nInvalid response to repair:\n{candidate}\n\nPreserve the original decision semantics. Return exactly one corrected JSON object and no other text.")
                };
                var repaired = await llmAgentService.CompleteAsync(
                        repairMessages,
                        [],
                        requireJsonObject: true,
                        cancellationToken)
                    .ConfigureAwait(false);
                candidate = repaired.Content;
            }
        }

        throw new InvalidDataException(
            $"Structured decision remained invalid after {repairAttempts} repair attempt(s): {lastError?.Message ?? "unknown validation error"}.",
            lastError);
    }

    private static bool ContainsJsonObjectCandidate(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        return first >= 0 && last > first;
    }

    private static string? TryReadDecisionName(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(AgentResponseParser.ExtractJson(content));
            return document.RootElement.TryGetProperty("decision", out var node)
                   && node.ValueKind == JsonValueKind.String
                ? node.GetString()?.Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant()
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            var marker = "\"decision\"";
            var markerIndex = content.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                return null;
            }

            var colon = content.IndexOf(':', markerIndex + marker.Length);
            var firstQuote = colon < 0 ? -1 : content.IndexOf('"', colon + 1);
            var secondQuote = firstQuote < 0 ? -1 : content.IndexOf('"', firstQuote + 1);
            return firstQuote >= 0 && secondQuote > firstQuote
                ? content[(firstQuote + 1)..secondQuote].Replace("-", "_", StringComparison.Ordinal).ToLowerInvariant()
                : null;
        }
    }

    private static bool IsTerminalControlDecision(AgentControlDecision decision)
        => decision is AgentControlDecision.Blocked
            or AgentControlDecision.CompleteTask
            or AgentControlDecision.FailTask;

    private static string ToDecisionName(AgentControlDecision decision)
        => decision switch
        {
            AgentControlDecision.Continue => "continue",
            AgentControlDecision.CompleteStep => "complete_step",
            AgentControlDecision.RevisePlan => "revise_plan",
            AgentControlDecision.Blocked => "blocked",
            AgentControlDecision.CompleteTask => "complete_task",
            AgentControlDecision.FailTask => "fail_task",
            _ => throw new ArgumentOutOfRangeException(nameof(decision), decision, null)
        };

    private static string PreviewForLog(string value)
    {
        var normalized = value.Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
        return normalized.Length <= 500 ? normalized : normalized[..500] + "...";
    }
}
