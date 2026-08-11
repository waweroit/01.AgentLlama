using LlamaAgent.Core.Agent;
using System.Text.RegularExpressions;

namespace LlamaAgent.Application.Requirements;

public interface ITaskRequirementExtractor
{
    TaskRequirementContract Extract(string taskText);
}

public sealed class TaskRequirementExtractor : ITaskRequirementExtractor
{
    public TaskRequirementContract Extract(string taskText)
    {
        ArgumentNullException.ThrowIfNull(taskText);
        var forbidden = new List<ForbiddenMechanism>();
        var runtime = new List<RuntimeAssertion>();
        var evidence = new List<RequiredEvidence>();
        var behaviors = new List<BehaviorRequirement>();
        var artifacts = new List<RequiredArtifact>();
        var finalFields = new List<string> { "summary", "evidenceRefs" };

        var requiredProjectDirectory = ExtractRequiredProjectDirectory(taskText);
        if (!string.IsNullOrWhiteSpace(requiredProjectDirectory))
        {
            artifacts.Add(new RequiredArtifact(
                "artifact-project-directory",
                $"Project artifacts must be created directly in {requiredProjectDirectory}.",
                requiredProjectDirectory));
        }

        AddForbiddenIfPresent(
            forbidden,
            taskText,
            "forbidden-random",
            "Do not use random number generation.",
            ["random"],
            ["Random", "new Random", "Random.Shared", "System.Random"]);
        AddForbiddenIfPresent(
            forbidden,
            taskText,
            "forbidden-simulated-values",
            "Do not use simulated, fake or mock values as task data.",
            ["simulat", "fake", "mock"],
            ["simulated", "simulation", "fake", "mock", "dummy"]);
        AddForbiddenIfPresent(
            forbidden,
            taskText,
            "forbidden-hardcoded-values",
            "Do not use manually entered or hardcoded measured values.",
            ["hardcod", "manual"],
            ["hardcoded", "hard-code", "manual value"]);
        AddForbiddenIfPresent(
            forbidden,
            taskText,
            "forbidden-management-object-searcher",
            "Do not use ManagementObjectSearcher.",
            ["managementobjectsearcher"],
            ["ManagementObjectSearcher"]);
        if (PositiveValueRegex.IsMatch(taskText))
        {
            runtime.Add(new RuntimeAssertion(
                "runtime-positive-value",
                "Runtime value must be greater than 0.",
                EvidenceTrustLevel.Observed));
        }
        if (MultipleSamplesRegex.IsMatch(taskText))
        {
            runtime.Add(new RuntimeAssertion(
                "runtime-multiple-samples",
                "Runtime verification must include multiple samples.",
                EvidenceTrustLevel.Observed));
        }
        if (OneSecondIntervalRegex.IsMatch(taskText))
        {
            runtime.Add(new RuntimeAssertion(
                "runtime-one-second-interval",
                "Samples must be captured at about one second intervals.",
                EvidenceTrustLevel.Observed));
        }
        if (ChangingValueRegex.IsMatch(taskText))
        {
            runtime.Add(new RuntimeAssertion(
                "runtime-variable-value",
                "Runtime values must vary during observation.",
                EvidenceTrustLevel.Observed));
        }
        if (LoadConditionRegex.IsMatch(taskText))
        {
            runtime.Add(new RuntimeAssertion(
                "runtime-under-load",
                "Runtime verification must include a load/stress condition.",
                EvidenceTrustLevel.Observed));
        }
        if (MinimumRuntimeRegex.Match(taskText) is { Success: true } runtimeMatch
            && int.TryParse(runtimeMatch.Groups["seconds"].Value, out var minimumRuntimeSeconds))
        {
            runtime.Add(new RuntimeAssertion(
                $"runtime-minimum-duration-{minimumRuntimeSeconds}-seconds",
                $"Runtime observation must last at least {minimumRuntimeSeconds} seconds.",
                EvidenceTrustLevel.Observed));
        }

        if (ContainsAny(
                taskText,
                "dotnet build",
                "successful build",
                "build succeeds",
                "build must pass",
                "compile successfully"))
        {
            evidence.Add(new RequiredEvidence(
                "evidence-build",
                "Source changes require a successful build.",
                EvidenceTrustLevel.Verified));
        }
        if (ContainsAny(
                taskText,
                "runtime behavior",
                "run program",
                "execute program",
                "program output",
                "process output",
                "observed output"))
        {
            evidence.Add(new RequiredEvidence(
                "evidence-runtime",
                "Runtime behavior must be observed from an executed program or process.",
                EvidenceTrustLevel.Observed));
        }
        if (ContainsAny(taskText, "final report"))
        {
            finalFields.Add("requirementStatus");
        }
        if (ContainsAny(taskText, "do not use", "don't use", "forbidden"))
        {
            behaviors.Add(new BehaviorRequirement(
                "respect-forbidden-mechanisms",
                "All implementation and verification steps must respect explicit forbidden mechanisms."));
        }

        return new TaskRequirementContract(
            RequiredArtifacts: artifacts,
            RequiredBehaviors: behaviors,
            ForbiddenMechanisms: forbidden,
            RuntimeAssertions: runtime,
            RequiredEvidence: evidence,
            RequiredFinalReportFields: finalFields.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private static void AddForbiddenIfPresent(
        List<ForbiddenMechanism> forbidden,
        string text,
        string id,
        string description,
        IReadOnlyList<string> triggers,
        IReadOnlyList<string> patterns)
    {
        if (!triggers.Any(trigger => text.Contains(trigger, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        forbidden.Add(new ForbiddenMechanism(id, description, patterns));
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string? ExtractRequiredProjectDirectory(string text)
    {
        if (!ContainsAny(text, "project", "program", "application", ".net", "dotnet", "c#", "csproj", "directory"))
        {
            return null;
        }

        var paths = WindowsPathRegex.Matches(text)
            .Select(match => TryNormalizeDirectory(match.Value))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(path => path.Length)
            .ToArray();
        if (paths.Length == 0)
        {
            return null;
        }

        return paths.First(path => !paths.Any(other =>
            other.Length > path.Length
            && other.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? TryNormalizeDirectory(string value)
    {
        try
        {
            var candidate = value.Trim();
            foreach (var separator in new[]
                     {
                         ". ",
                         ", ",
                         "; ",
                         " that ",
                         " which ",
                         " where ",
                         " with ",
                         " for the ",
                         " intended for ",
                         " using ",
                         " reads ",
                         " displays ",
                         " every ",
                         " should ",
                         " must ",
                         " needs "
                     })
            {
                var index = candidate.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    candidate = candidate[..index];
                }
            }

            return TrimTrailingSeparators(Path.GetFullPath(candidate.Trim().Trim('`', '\'', '"', '.', ',', ';', ':')));
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? string.Empty;
        while (path.Length > root.Length
               && (path[^1] == Path.DirectorySeparatorChar || path[^1] == Path.AltDirectorySeparatorChar))
        {
            path = path[..^1];
        }

        return path;
    }

    private static readonly Regex PositiveValueRegex = new(
        @"(?ix)(?:>\s*0\b|greater\s+than\s+0\b|above\s+0\b|more\s+than\s+0\b|większ\w*\s+niż\s+0\b|powyżej\s+0\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MultipleSamplesRegex = new(
        @"(?ix)\b(?:multiple|many|several|repeated)\s+(?:samples?|readings?|measurements?)\b|\b(?:wiele|kilka)\s+(?:próbek|odczytów|pomiarów)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OneSecondIntervalRegex = new(
        @"(?ix)\b(?:every|each|once\s+per|at\s+(?:about\s+)?)\s*1\s*(?:seconds?|secs?|s)\b|\bco\s+1\s*(?:sekundę|sekunda|sekundy|sekund|s)\b|\b1[- ]second\s+interval\b|\bone[- ]second\s+interval\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ChangingValueRegex = new(
        @"(?ix)\b(?:changing|variable|varying|dynamic)\s+(?:value|values|reading|readings|measurement|measurements)\b|\b(?:change|changes|vary|varies)\s+over\s+time\b|\b(?:zmieniać|zmienia|zmienny|zmienne)\w*\s+(?:w\s+czasie|odczyt\w*|wartoś\w*)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LoadConditionRegex = new(
        @"(?ix)\bunder\s+(?:an?\s+)?(?:[\p{L}\p{N}_-]+\s+){0,3}load\b|\bduring\s+(?:an?\s+)?(?:[\p{L}\p{N}_-]+\s+){0,3}load\b|\bload[- ]condition\b|\bstress(?:ed|ing|\s+test)?\b|\bpod\s+(?:[\p{L}\p{N}_-]+\s+){0,3}obciążeniem\b|\btest\s+obciążeniow\w*\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MinimumRuntimeRegex = new(
        @"(?ix)(?:at\s+least|minimum|for)\s*(?<seconds>\d+)\s*\+?\s*(?:seconds?|secs?|s)\b|(?<seconds>\d+)\s*\+\s*(?:seconds?|secs?|s)\b|(?:co\s+najmniej|minimum|przez)\s*(?<seconds>\d+)\s*(?:sekundę|sekundy|sekund|s)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WindowsPathRegex = new(
        @"[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n`]+\\)*[^\\/:*?""<>|\r\n`]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
}
