using System.Text.Json;
using System.Text.RegularExpressions;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public interface IGoalNormalizationService
{
    Task<string> NormalizeAsync(string originalGoal, CancellationToken cancellationToken);
}

public sealed partial class GoalNormalizationService(
    ILlmAgentService llmAgentService,
    PromptCatalog prompts,
    IAppLogger logger) : IGoalNormalizationService
{
    public async Task<string> NormalizeAsync(
        string originalGoal,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalGoal);

        var systemPrompt = prompts.Read("goal-normalizer.txt");
        var messages = new List<ChatMessage>
        {
            new("system", systemPrompt),
            new("user", "USER TASK GOAL:\n" + originalGoal.Trim())
        };

        var primary = await llmAgentService.CompleteAsync(
                messages,
                [],
                requireJsonObject: true,
                LlmCallPurpose.GoalNormalization,
                cancellationToken)
            .ConfigureAwait(false);

        if (TryParseAndValidate(originalGoal, primary.Content, out var normalizedGoal, out var validationError))
        {
            return normalizedGoal;
        }

        await logger.WriteAsync(
            AppLogLevel.Warning,
            "PLAN",
            $"Goal normalization response was rejected: {validationError}. Retrying with a strict JSON repair instruction.",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        messages.Add(new ChatMessage("assistant", primary.Content));
        messages.Add(new ChatMessage(
            "user",
            "The previous response is invalid. Return exactly one JSON object with a non-empty normalizedGoal in canonical English. "
            + "Preserve every protected literal and every constraint from the original task. Validation error: "
            + validationError));

        var repaired = await llmAgentService.CompleteAsync(
                messages,
                [],
                requireJsonObject: true,
                LlmCallPurpose.StructuredRepair,
                cancellationToken)
            .ConfigureAwait(false);

        if (TryParseAndValidate(originalGoal, repaired.Content, out normalizedGoal, out validationError))
        {
            return normalizedGoal;
        }

        throw new InvalidDataException(
            "The task goal could not be normalized into canonical English without losing protected literals. "
            + validationError);
    }

    internal static bool TryParseAndValidate(
        string originalGoal,
        string responseContent,
        out string normalizedGoal,
        out string validationError)
    {
        normalizedGoal = string.Empty;
        validationError = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(AgentResponseParser.ExtractJson(responseContent));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("normalizedGoal", out var normalizedNode)
                || normalizedNode.ValueKind != JsonValueKind.String)
            {
                validationError = "Response must contain a string property named normalizedGoal.";
                return false;
            }

            normalizedGoal = normalizedNode.GetString()?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            validationError = ex.Message;
            return false;
        }

        if (string.IsNullOrWhiteSpace(normalizedGoal))
        {
            validationError = "normalizedGoal is empty.";
            return false;
        }

        if (normalizedGoal.Contains("```", StringComparison.Ordinal))
        {
            validationError = "normalizedGoal contains Markdown fencing.";
            return false;
        }

        var validatedGoal = normalizedGoal;
        var missingProtectedLiterals = ExtractProtectedLiterals(originalGoal)
            .Where(literal => !validatedGoal.Contains(literal, StringComparison.Ordinal))
            .Take(5)
            .ToArray();
        if (missingProtectedLiterals.Length > 0)
        {
            validationError = "Protected literals were changed or omitted: "
                              + string.Join(", ", missingProtectedLiterals.Select(Preview));
            return false;
        }

        if (ContainsSubstantialNonAsciiNaturalLanguage(originalGoal)
            && string.Equals(originalGoal.Trim(), normalizedGoal, StringComparison.Ordinal))
        {
            validationError = "The non-English input was returned unchanged instead of being translated to English.";
            return false;
        }

        return true;
    }

    private static IReadOnlyList<string> ExtractProtectedLiterals(string input)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        AddMatches(BacktickLiteralRegex());
        AddMatches(DoubleQuotedLiteralPattern);
        AddMatches(SingleQuotedLiteralPattern);
        AddMatches(UrlRegex());
        AddMatches(WindowsPathRegex());
        AddMatches(VersionOrNumberRegex());
        return values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .OrderByDescending(value => value.Length)
            .ToArray();

        void AddMatches(Regex regex)
        {
            foreach (Match match in regex.Matches(input))
            {
                values.Add(match.Value);
            }
        }
    }

    private static bool ContainsSubstantialNonAsciiNaturalLanguage(string value)
        => value.Count(character => char.IsLetter(character) && character > 127) >= 2;

    private static string Preview(string value)
        => value.Length <= 80 ? value : value[..77] + "...";

    [GeneratedRegex("`[^`]+`", RegexOptions.CultureInvariant)]
    private static partial Regex BacktickLiteralRegex();

    private static readonly Regex DoubleQuotedLiteralPattern = new(
        @"""(?:\\.|[^""\\])*""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SingleQuotedLiteralPattern = new(
        @"'(?:\\.|[^'\\])*'",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"https?://[^\s<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])[A-Za-z]:\\[^\s,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z_])\d+(?:\.\d+)*(?:-[A-Za-z0-9.-]+)?(?![A-Za-z_])", RegexOptions.CultureInvariant)]
    private static partial Regex VersionOrNumberRegex();
}

