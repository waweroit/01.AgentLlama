using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Planning;

public interface IPlanStepKindClassifier
{
    PlanStepKind Classify(PlanStepDraft step);

    PlanStepKind Classify(PlanStep step);
}

public sealed class PlanStepKindClassifier : IPlanStepKindClassifier
{
    public PlanStepKind Classify(PlanStepDraft step)
        => NormalizeDeclaredKind(
            step.Kind,
            ClassifyText(step.Title, step.Objective, string.Join(" ", step.SuccessCriteria)));

    public PlanStepKind Classify(PlanStep step)
        => NormalizeDeclaredKind(
            step.StepKind,
            ClassifyText(step.Title, step.Objective, step.SuccessCriteriaJson));

    public static PlanStepKind ClassifyText(params string?[] parts)
    {
        var text = string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        var normalized = text.Replace('_', ' ').Replace('-', ' ');

        if (ContainsAny(normalized, "final report", "summarize result", "deliver final"))
        {
            return PlanStepKind.FinalReport;
        }

        if (ContainsAny(normalized, "cleanup", "clean up", "remove nested", "delete temporary", "move project"))
        {
            return PlanStepKind.Cleanup;
        }

        if (ContainsAny(normalized, "runtime", "run the app", "managed process", "console input", "start process")
            && ContainsAny(normalized, "verify", "test", "observe", "output"))
        {
            return PlanStepKind.RuntimeVerify;
        }

        if (LooksLikeGeneralWebResearch(normalized))
        {
            return PlanStepKind.WebResearch;
        }

        // Reading existing local source/config files to locate declarations, handles, task functions,
        // or integration points is artifact inspection. It must not inherit the .NET dependency/API
        // evidence gates merely because the step mentions a function signature or API-shaped symbol.
        if (LooksLikeLocalArtifactInspection(normalized))
        {
            return PlanStepKind.ArtifactInspect;
        }

        // API grounding is more specific than a normal build. A grounding step may deliberately
        // contain the words "compile" or "minimal compile probe"; classify that as ApiGrounding
        // before the broad Build rule so recovery cannot skip web/API evidence gates.
        if (ContainsAny(normalized, "api grounding", "public api", "api inspection", "minimal compile", "usage example")
            || (ContainsAny(normalized, "inspect", "verify", "validate")
                && ContainsAny(normalized, "api", "member", "type", "signature", "assembly")))
        {
            return PlanStepKind.ApiGrounding;
        }

        if (ContainsAny(normalized, "build", "compile", "dotnet build", "restore succeeds", "build succeeds"))
        {
            return PlanStepKind.Build;
        }

        if (ContainsAny(normalized, "inspect artifact", "inspect project", "read file", "verify file", "artifact")
            || (ContainsAny(normalized, "inspect current", "inspect file", "inspect source", "read current", "check current content")
                && ContainsAny(normalized, "file", "content", ".cs", "program.cs", "source")))
        {
            return PlanStepKind.ArtifactInspect;
        }

        if (ContainsAny(normalized, "research", "documentation", "docs", "find package", "select package", "compare package"))
        {
            return PlanStepKind.DependencyResearch;
        }

        if (ContainsAny(normalized, "add package", "install package", "nuget package", "package reference", "add dependency", "restore package"))
        {
            return PlanStepKind.AddDependency;
        }

        if (ContainsAny(normalized, "scaffold", "create project", "new project", "dotnet new", "console project", "csproj")
            && ContainsAny(normalized, "create", "scaffold", "new"))
        {
            return PlanStepKind.ScaffoldProject;
        }

        if (ContainsAny(normalized, "implement", "edit", "write code", "modify", "replace code", "source"))
        {
            return PlanStepKind.Implement;
        }

        return PlanStepKind.Generic;
    }

    private static PlanStepKind NormalizeDeclaredKind(PlanStepKind declared, PlanStepKind inferred)
    {
        if (declared == PlanStepKind.Generic)
        {
            return inferred;
        }

        // A model may overuse ApiGrounding for ordinary local code inspection. Normalize that narrow
        // mismatch instead of activating package/web/assembly policies that cannot be satisfied by
        // reading the project's own source files.
        if (declared == PlanStepKind.ApiGrounding && inferred == PlanStepKind.ArtifactInspect)
        {
            return PlanStepKind.ArtifactInspect;
        }

        return declared;
    }

    private static bool LooksLikeGeneralWebResearch(string normalized)
    {
        if (ContainsAny(
                normalized,
                "nuget",
                "package",
                "dependency",
                "library",
                "public api",
                "api grounding",
                "assembly",
                "documentation",
                "official docs"))
        {
            return false;
        }

        var explicitWebIntent = ContainsAny(
            normalized,
            "web search",
            "search the web",
            "internet search",
            "online source",
            "look up online",
            "web research",
            "current information from the web");
        var currentLookup = ContainsAny(
                                normalized,
                                "current",
                                "latest",
                                "live",
                                "today",
                                "right now",
                                "real time",
                                "real-time")
                            && ContainsAny(
                                normalized,
                                "price",
                                "quote",
                                "stock",
                                "exchange rate",
                                "weather",
                                "news",
                                "score",
                                "standings",
                                "schedule",
                                "release date",
                                "service status",
                                "outage");
        return explicitWebIntent || currentLookup;
    }

    private static bool LooksLikeLocalArtifactInspection(string normalized)
    {
        if (ContainsAny(
                normalized,
                "implement",
                "write",
                "modify",
                "edit",
                "replace",
                "insert",
                "append",
                "delete",
                "remove code",
                "add code"))
        {
            return false;
        }

        if (!ContainsAny(
                normalized,
                "read",
                "inspect",
                "locate",
                "identify",
                "retrieve",
                "check current",
                "verify file"))
        {
            return false;
        }

        if (!ContainsAny(
                normalized,
                ".c",
                ".h",
                ".cpp",
                ".hpp",
                ".cs",
                ".json",
                ".xml",
                ".config",
                ".csproj",
                "source file",
                "header file",
                "file content"))
        {
            return false;
        }

        // Exact external dependency/API work remains ApiGrounding even when source or project files
        // are inspected as part of locating an installed assembly or validating an authoritative API.
        return !ContainsAny(
            normalized,
            "public api",
            "api grounding",
            "installed assembly",
            "assembly metadata",
            "minimal compile",
            "nuget",
            "package api",
            "official documentation",
            "official docs",
            "external dependency");
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
