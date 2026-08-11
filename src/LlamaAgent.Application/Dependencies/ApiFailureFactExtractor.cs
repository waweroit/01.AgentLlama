using System.Text.RegularExpressions;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Dependencies;

public sealed record RejectedApiFact(
    string Symbol,
    string? DeclaringType,
    string CompilerCode,
    string Reason);

public static class ApiFailureFactExtractor
{
    private static readonly Regex MissingMemberRegex = new(
        @"(?<code>CS(?:0117|1061))[^\r\n]*?'(?<type>[^']+)'\s+does not contain a definition for\s+'(?<member>[^']+)'",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MissingTypeRegex = new(
        @"(?<code>CS0246)[^\r\n]*?type or namespace name\s+'(?<symbol>[^']+)'\s+could not be found",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MissingOverrideRegex = new(
        @"(?<code>CS0115)[^\r\n]*?'(?<symbol>[^']+)'\s*:\s*no suitable method found to override",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MissingContractRegex = new(
        @"(?<code>CS(?:0534|0535|0738))[^\r\n]*?'(?<type>[^']+)'[^\r\n]*?(?:member|abstract member)\s+'(?<symbol>[^']+)'",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IReadOnlyList<RejectedApiFact> Extract(string? compilerOutput)
    {
        if (string.IsNullOrWhiteSpace(compilerOutput))
        {
            return [];
        }

        var facts = new List<RejectedApiFact>();
        foreach (Match match in MissingMemberRegex.Matches(compilerOutput))
        {
            Add(
                match.Groups["member"].Value,
                match.Groups["type"].Value,
                match.Groups["code"].Value,
                $"Compiler proved that type '{match.Groups["type"].Value}' does not expose member '{match.Groups["member"].Value}'.");
        }
        foreach (Match match in MissingTypeRegex.Matches(compilerOutput))
        {
            Add(
                match.Groups["symbol"].Value,
                null,
                match.Groups["code"].Value,
                $"Compiler could not resolve type or namespace '{match.Groups["symbol"].Value}'.");
        }
        foreach (Match match in MissingOverrideRegex.Matches(compilerOutput))
        {
            Add(
                match.Groups["symbol"].Value,
                null,
                match.Groups["code"].Value,
                $"Compiler proved that '{match.Groups["symbol"].Value}' is not a valid override for the referenced API.");
        }
        foreach (Match match in MissingContractRegex.Matches(compilerOutput))
        {
            Add(
                match.Groups["symbol"].Value,
                match.Groups["type"].Value,
                match.Groups["code"].Value,
                $"Compiler reported an unresolved API contract for '{match.Groups["symbol"].Value}' on '{match.Groups["type"].Value}'.");
        }

        return facts
            .DistinctBy(
                fact => fact.CompilerCode + "|" + fact.DeclaringType + "|" + fact.Symbol,
                StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();

        void Add(string symbol, string? declaringType, string compilerCode, string reason)
        {
            if (!string.IsNullOrWhiteSpace(symbol))
            {
                facts.Add(new RejectedApiFact(
                    symbol.Trim(),
                    string.IsNullOrWhiteSpace(declaringType) ? null : declaringType.Trim(),
                    compilerCode.ToUpperInvariant(),
                    reason));
            }
        }
    }

    public static string? FindUnsupportedPositiveClaim(
        string? summary,
        IReadOnlyList<RollingToolOutcome> allOutcomes,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        var facts = allOutcomes
            .Where(outcome => !string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            .SelectMany(outcome => Extract((outcome.Error ?? string.Empty) + " " + (outcome.ResultSummary ?? string.Empty)))
            .DistinctBy(fact => fact.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var fact in facts)
        {
            if (!ContainsPositiveClaim(summary, fact.Symbol))
            {
                continue;
            }

            var exactEvidenceRestoresSymbol = referencedOutcomes.Any(outcome =>
                string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                && ConcreteApiEvidencePolicy.IsLocalExactApiEvidence(
                    outcome.ToolName,
                    string.Empty,
                    outcome.ResultSummary)
                && (outcome.ResultSummary?.Contains(fact.Symbol, StringComparison.OrdinalIgnoreCase) == true));
            if (!exactEvidenceRestoresSymbol)
            {
                return $"The completion summary positively claims API symbol '{fact.Symbol}', but prior compiler evidence ({fact.CompilerCode}) rejected that assumption. Cite exact assembly inspection or a successful minimal API compile probe that proves this symbol before claiming it is usable.";
            }
        }

        return null;
    }

    private static bool ContainsPositiveClaim(string summary, string symbol)
    {
        var symbolIndex = summary.IndexOf(symbol, StringComparison.OrdinalIgnoreCase);
        if (symbolIndex < 0)
        {
            return false;
        }

        var start = Math.Max(0, symbolIndex - 120);
        var length = Math.Min(summary.Length - start, symbol.Length + 240);
        var context = summary.Substring(start, length);
        if (ContainsAny(
                context,
                "does not exist",
                "doesn't exist",
                "not available",
                "not exposed",
                "could not be found",
                "unverified",
                "rejected",
                "must not use",
                "remove ",
                "removed ",
                "replace ",
                "replaced ",
                "missing "))
        {
            return false;
        }

        return ContainsAny(
            context,
            "verified",
            "confirmed",
            "available",
            "exists",
            "use ",
            "using ",
            "requires",
            "supports",
            "call ",
            "invoke",
            "implementation will",
            "api includes");
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
