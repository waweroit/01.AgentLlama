using System.Text.Json;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Planning;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Recovery;

public sealed record RecoveryStateInvariants(
    bool HasCanonicalProject,
    IReadOnlyList<string> InstalledPackageIds,
    bool HasCurrentExactApiFacts,
    bool HasNewApiMismatchAfterFacts);

public static class RecoverySegmentPolicy
{
    public const string RequiredWebGroundingMarker = "RECOVERY WEB/API GROUNDING REQUIRED";

    public static RecoveryStateInvariants BuildStateInvariants(
        DotNetProjectArtifactState projectState,
        IReadOnlyList<TaskArtifact> currentArtifacts,
        RecoveryCause cause)
    {
        var latestApiFacts = currentArtifacts
            .Where(artifact => artifact.IsCurrent
                               && artifact.ArtifactType.Equals("ApiFacts", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(artifact => artifact.UpdatedAt)
            .FirstOrDefault();
        var latestRejectedApiFacts = currentArtifacts
            .Where(artifact => artifact.IsCurrent
                               && artifact.ArtifactType.Equals("RejectedApiFacts", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(artifact => artifact.UpdatedAt)
            .FirstOrDefault();
        var hasNewMismatch = cause == RecoveryCause.DependencyApiMismatch
                             && (latestApiFacts is null
                                 || latestRejectedApiFacts is null
                                 || latestRejectedApiFacts.UpdatedAt >= latestApiFacts.UpdatedAt);
        return new RecoveryStateInvariants(
            HasCanonicalProject: !string.IsNullOrWhiteSpace(projectState.ProjectFile)
                                 || !string.IsNullOrWhiteSpace(projectState.ProjectDirectory),
            InstalledPackageIds: projectState.PackageReferences
                .Select(package => package.PackageId)
                .Where(packageId => !string.IsNullOrWhiteSpace(packageId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            HasCurrentExactApiFacts: latestApiFacts is not null,
            HasNewApiMismatchAfterFacts: hasNewMismatch);
    }

    public static PlanDraft ApplyPersistedInvariants(
        PlanDraft plan,
        RecoveryStateInvariants invariants)
    {
        var removed = new List<string>();
        var steps = plan.Steps
            .Where(step =>
            {
                if (step.Kind == PlanStepKind.ScaffoldProject && invariants.HasCanonicalProject)
                {
                    removed.Add("ScaffoldProject: canonical project already exists");
                    return false;
                }
                if (step.Kind == PlanStepKind.AddDependency
                    && TargetsInstalledPackage(step, invariants.InstalledPackageIds))
                {
                    removed.Add("AddDependency: requested package is already installed");
                    return false;
                }
                if (step.Kind == PlanStepKind.ApiGrounding
                    && invariants.HasCurrentExactApiFacts
                    && !invariants.HasNewApiMismatchAfterFacts)
                {
                    removed.Add("ApiGrounding: current exact API facts already postdate the last mismatch");
                    return false;
                }
                return true;
            })
            .ToArray();

        if (removed.Count == 0 || steps.Length == 0)
        {
            return plan;
        }

        return plan with
        {
            Steps = steps,
            PlanningSummary = AppendReason(
                plan.PlanningSummary,
                "Persisted recovery invariants removed redundant phases: " + string.Join("; ", removed) + ".")
        };
    }

    public static IReadOnlyList<string> ValidatePersistedInvariants(
        PlanDraft plan,
        RecoveryStateInvariants invariants)
    {
        var issues = new List<string>();
        foreach (var step in plan.Steps)
        {
            if (step.Kind == PlanStepKind.ScaffoldProject && invariants.HasCanonicalProject)
            {
                issues.Add("The replacement segment repeats ScaffoldProject although the canonical project is already persisted.");
            }
            if (step.Kind == PlanStepKind.AddDependency
                && TargetsInstalledPackage(step, invariants.InstalledPackageIds))
            {
                issues.Add("The replacement segment repeats AddDependency for a package already present in the canonical project.");
            }
            if (step.Kind == PlanStepKind.ApiGrounding
                && invariants.HasCurrentExactApiFacts
                && !invariants.HasNewApiMismatchAfterFacts)
            {
                issues.Add("The replacement segment repeats ApiGrounding even though current exact API facts exist and no newer dependency/API mismatch invalidated them.");
            }
        }
        return issues;
    }

    public static RecoveryCause RefineCauseFromEvidence(
        RecoveryCause cause,
        PlanStep? currentStep,
        RollingProgressSnapshot snapshot)
    {
        if (currentStep is null
            || new PlanStepKindClassifier().Classify(currentStep) != PlanStepKind.Build
            || cause is not (RecoveryCause.RepeatedStrategyFailure
                or RecoveryCause.RepeatedToolFailure
                or RecoveryCause.CompilerFailure
                or RecoveryCause.Unknown))
        {
            return cause;
        }

        var classifier = new RecoveryCauseClassifier();
        var hasDependencyApiMismatch = snapshot.ToolOutcomes
            .Where(outcome => string.Equals(outcome.StepId, currentStep.Id, StringComparison.Ordinal))
            .Where(outcome => string.Equals(outcome.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            .Select(outcome => outcome.Error ?? outcome.ResultSummary)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Any(value => classifier.Classify(value) == RecoveryCause.DependencyApiMismatch);

        return hasDependencyApiMismatch
            ? RecoveryCause.DependencyApiMismatch
            : cause;
    }

    public static bool RequiresWholeSegmentReanalysis(RecoveryCause cause)
        => cause == RecoveryCause.DependencyApiMismatch;

    public static RollingProgressSnapshot PrepareSnapshot(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        RecoveryCause cause,
        string reason)
    {
        if (!RequiresWholeSegmentReanalysis(cause))
        {
            return snapshot;
        }

        var invalidatedSteps = snapshot.Steps
            .Select(step => step.PlanVersion == state.Plan.Version
                            && step.SegmentNumber == state.Plan.SegmentNumber
                ? step with
                {
                    Status = "InvalidatedByRecovery",
                    Error = AppendReason(
                        step.Error,
                        "A downstream dependency/API build failure invalidated this active-segment result. "
                        + "The replacement segment must reassess and re-execute it after objective API grounding.")
                }
                : step)
            .ToArray();
        var issue = $"Active segment {state.Plan.SegmentNumber}, plan v{state.Plan.Version}, is invalidated by dependency/API mismatch: {reason}";
        var openIssues = snapshot.OpenIssues
            .Append(issue)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return snapshot with
        {
            Steps = invalidatedSteps,
            OpenIssues = openIssues
        };
    }

    public static string BuildPlanningInstruction(
        ActiveTaskState state,
        PlanStep? currentStep,
        RecoveryCause cause,
        string reason)
    {
        if (!RequiresWholeSegmentReanalysis(cause))
        {
            return string.Empty;
        }

        var originalKinds = string.Join(
            ", ",
            state.Steps
                .OrderBy(step => step.Sequence)
                .Select(step => step.StepKind.ToString()));
        return $"""
            WHOLE-SEGMENT RECOVERY REQUIRED.
            The active segment {state.Plan.SegmentNumber} (plan v{state.Plan.Version}) is not partially complete anymore.
            A downstream build/API mismatch invalidated earlier completion claims in this segment, including completed implementation steps that produced uncompilable code.
            Reanalyze and replace the entire active segment rather than resuming only '{currentStep?.Title ?? "the blocked step"}'.
            Failure evidence: {reason}
            Invalidated segment step kinds: {originalKinds}

            The replacement segment must:
            1. Ensure prerequisites exist before exact local API grounding. If the canonical project has not been scaffolded, place ScaffoldProject first. If the selected package has not been added/restored, place AddDependency after scaffolding and before ApiGrounding. Never require obj/project.assets.json or an installed DLL before those prerequisites can create them.
            2. Then run an ApiGrounding step marked '{RequiredWebGroundingMarker}'. It must use an available MCP web/search tool and open official documentation, repository source/examples, or another authoritative API page for the failing dependency/API. It must then either successfully inspect the real installed assembly public API/metadata or execute a successful minimal API compile probe to establish the concrete types, members, enum values, interface contracts, signatures, and call pattern. Normal inspect_nu_get_package_api best-effort/version metadata is discovery-only and cannot satisfy this requirement.
            3. Re-execute the invalidated implementation work using the grounded API facts. Do not preserve a previous Completed status merely because a source write succeeded.
            4. Build successfully after the corrected implementation.
            5. Re-run every verification stage that was pending or invalidated in the original segment, including RuntimeVerify when present.
            6. Treat syntax-only compiler errors such as unmatched delimiters or malformed literals as local code corrections; this whole-segment web/API recovery policy applies only because the evidence indicates a dependency/type/member/signature mismatch.
            """;
    }

    public static IReadOnlyList<string> ValidateReplacementPlan(
        ActiveTaskState state,
        PlanDraft plan,
        RecoveryCause cause)
    {
        if (!RequiresWholeSegmentReanalysis(cause))
        {
            return [];
        }

        var issues = new List<string>();
        var steps = plan.Steps.ToArray();
        var scaffoldIndex = Array.FindIndex(steps, step => step.Kind == PlanStepKind.ScaffoldProject);
        var dependencyIndex = Array.FindIndex(steps, step => step.Kind == PlanStepKind.AddDependency);
        var groundingIndex = Array.FindIndex(steps, step => step.Kind == PlanStepKind.ApiGrounding);
        var implementIndex = Array.FindIndex(steps, step => step.Kind == PlanStepKind.Implement);
        var buildIndex = Array.FindIndex(steps, step => step.Kind == PlanStepKind.Build);

        if (dependencyIndex >= 0
            && scaffoldIndex < 0
            && !HasEstablishedProject(state))
        {
            issues.Add("The replacement segment adds a dependency but the task has no established project. Add ScaffoldProject before AddDependency.");
        }

        if (groundingIndex < 0)
        {
            issues.Add("The replacement segment has no ApiGrounding step.");
        }
        else
        {
            var groundingText = BuildStepText(steps[groundingIndex]);
            if (!groundingText.Contains(RequiredWebGroundingMarker, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add($"The ApiGrounding step is not marked '{RequiredWebGroundingMarker}'.");
            }
            if (!ContainsAny(groundingText, "web", "search", "official documentation", "official docs", "repository source", "authoritative"))
            {
                issues.Add("The ApiGrounding step does not require objective web/official-source evidence.");
            }
            if (!ContainsAny(
                    groundingText,
                    "inspect_dot_net_assembly_public_api",
                    "inspect_dot_net_assembly_metadata",
                    "real installed assembly",
                    "assembly public api",
                    "assembly metadata",
                    "exact public api inspection",
                    "minimal api compile",
                    "minimal compile probe"))
            {
                issues.Add("The ApiGrounding step does not require successful exact inspection of the real installed assembly API/metadata or a successful minimal API compile probe.");
            }
        }

        if (implementIndex < 0)
        {
            issues.Add("The replacement segment has no Implement step for the invalidated source work.");
        }
        if (buildIndex < 0)
        {
            issues.Add("The replacement segment has no Build step.");
        }
        if (scaffoldIndex >= 0 && dependencyIndex >= 0 && scaffoldIndex > dependencyIndex)
        {
            issues.Add("ScaffoldProject must occur before AddDependency when both prerequisites are present.");
        }
        if (scaffoldIndex >= 0 && groundingIndex >= 0 && scaffoldIndex > groundingIndex)
        {
            issues.Add("ScaffoldProject must occur before ApiGrounding because project.assets.json and package assembly paths cannot exist before scaffolding.");
        }
        if (dependencyIndex >= 0 && groundingIndex >= 0 && dependencyIndex > groundingIndex)
        {
            issues.Add("AddDependency must occur before ApiGrounding when package installation is part of the replacement segment.");
        }
        if (groundingIndex >= 0 && implementIndex >= 0 && groundingIndex > implementIndex)
        {
            issues.Add("ApiGrounding must occur before implementation.");
        }
        if (implementIndex >= 0 && buildIndex >= 0 && implementIndex > buildIndex)
        {
            issues.Add("Build must occur after corrected implementation.");
        }

        var originalRequiresRuntimeVerification = state.Steps.Any(step => step.StepKind == PlanStepKind.RuntimeVerify);
        if (originalRequiresRuntimeVerification
            && !steps.Any(step => step.Kind == PlanStepKind.RuntimeVerify))
        {
            issues.Add("The replacement segment omitted the original RuntimeVerify stage.");
        }

        return issues;
    }

    public static PlanDraft NormalizeReplacementPlan(
        ActiveTaskState state,
        PlanDraft generatedPlan,
        RecoveryCause cause,
        string reason)
    {
        if (!RequiresWholeSegmentReanalysis(cause))
        {
            return generatedPlan;
        }

        var generated = generatedPlan.Steps.ToList();
        var grounding = generated.FirstOrDefault(step => step.Kind == PlanStepKind.ApiGrounding);
        grounding = grounding is null
            ? CreateGroundingStep(reason)
            : EnrichGroundingStep(grounding, reason);

        var selected = new List<PlanStepDraft>();
        var usedGenerated = new HashSet<PlanStepDraft>();
        var generatedGrounding = generated.FirstOrDefault(step => step.Kind == PlanStepKind.ApiGrounding);
        if (generatedGrounding is not null)
        {
            usedGenerated.Add(generatedGrounding);
        }

        // Exact local API evidence depends on artifacts produced by scaffolding and package restore.
        // Preserve those prerequisites when the replacement plan contains them, and restore any
        // unfinished prerequisite from the invalidated active plan before ApiGrounding.
        var dependencyRequiresMissingScaffold = generated.Any(step => step.Kind == PlanStepKind.AddDependency)
                                                && !HasEstablishedProject(state);
        AddPrerequisite(PlanStepKind.ScaffoldProject, dependencyRequiresMissingScaffold);
        AddPrerequisite(PlanStepKind.AddDependency, forceWhenMissing: false);
        selected.Add(grounding);

        foreach (var extra in generated
                     .Where(step => !usedGenerated.Contains(step))
                     .Where(step => step.Kind is not (PlanStepKind.ApiGrounding
                         or PlanStepKind.DependencyResearch
                         or PlanStepKind.ScaffoldProject
                         or PlanStepKind.AddDependency
                         or PlanStepKind.Implement
                         or PlanStepKind.Build
                         or PlanStepKind.RuntimeVerify
                         or PlanStepKind.ArtifactInspect
                         or PlanStepKind.Cleanup
                         or PlanStepKind.FinalReport)))
        {
            selected.Add(extra);
            usedGenerated.Add(extra);
        }

        AddRequiredStep(PlanStepKind.Implement);
        AddRequiredStep(PlanStepKind.Build);

        foreach (var originalStep in state.Steps
                     .Where(step => step.StepKind is PlanStepKind.RuntimeVerify
                         or PlanStepKind.ArtifactInspect
                         or PlanStepKind.Cleanup
                         or PlanStepKind.FinalReport)
                     .OrderBy(step => step.Sequence))
        {
            var generatedMatch = generated.FirstOrDefault(step =>
                step.Kind == originalStep.StepKind
                && !usedGenerated.Contains(step));
            selected.Add(generatedMatch ?? CopyInvalidatedStep(originalStep));
            if (generatedMatch is not null)
            {
                usedGenerated.Add(generatedMatch);
            }
        }

        foreach (var generatedVerification in generated
                     .Where(step => !usedGenerated.Contains(step))
                     .Where(step => step.Kind is PlanStepKind.RuntimeVerify
                         or PlanStepKind.ArtifactInspect
                         or PlanStepKind.Cleanup
                         or PlanStepKind.FinalReport))
        {
            selected.Add(generatedVerification);
            usedGenerated.Add(generatedVerification);
        }

        return generatedPlan with
        {
            PlanningSummary = AppendReason(
                generatedPlan.PlanningSummary,
                "The active segment was rebuilt from any missing project/package prerequisites through exact API grounding, implementation, build, and verification because downstream compiler evidence invalidated its earlier completion claims."),
            SegmentGoal = string.IsNullOrWhiteSpace(generatedPlan.SegmentGoal)
                ? "Ground the failing dependency API, correct the invalidated implementation, build successfully, and repeat segment verification."
                : generatedPlan.SegmentGoal,
            Steps = selected
        };

        void AddPrerequisite(PlanStepKind kind, bool forceWhenMissing)
        {
            var generatedMatch = generated.FirstOrDefault(step =>
                step.Kind == kind
                && !usedGenerated.Contains(step));
            if (generatedMatch is not null)
            {
                selected.Add(generatedMatch);
                usedGenerated.Add(generatedMatch);
                return;
            }

            var unfinishedOriginal = state.Steps
                .Where(step => step.StepKind == kind && step.Status != PlanStepStatus.Completed)
                .OrderBy(step => step.Sequence)
                .FirstOrDefault();
            if (unfinishedOriginal is not null)
            {
                selected.Add(CopyInvalidatedStep(unfinishedOriginal));
                return;
            }

            if (forceWhenMissing)
            {
                selected.Add(CreateFallbackStep(kind));
            }
        }

        void AddRequiredStep(PlanStepKind kind)
        {
            var generatedMatch = generated.FirstOrDefault(step =>
                step.Kind == kind
                && !usedGenerated.Contains(step));
            if (generatedMatch is not null)
            {
                selected.Add(generatedMatch);
                usedGenerated.Add(generatedMatch);
                return;
            }

            var original = state.Steps
                .Where(step => step.StepKind == kind)
                .OrderBy(step => step.Sequence)
                .FirstOrDefault();
            selected.Add(original is null
                ? CreateFallbackStep(kind)
                : CopyInvalidatedStep(original));
        }
    }

    private static bool HasEstablishedProject(ActiveTaskState state)
        => state.Steps.Any(step =>
            (step.StepKind == PlanStepKind.ScaffoldProject
             && step.Status == PlanStepStatus.Completed)
            || (step.StepKind is PlanStepKind.AddDependency
                    or PlanStepKind.Implement
                    or PlanStepKind.Build
                    or PlanStepKind.RuntimeVerify
                && step.Status is not (PlanStepStatus.Pending or PlanStepStatus.Ready)));

    public static bool RequiresWebEvidence(PlanStep step)
        => BuildStepText(step).Contains(RequiredWebGroundingMarker, StringComparison.OrdinalIgnoreCase);

    private static PlanStepDraft CreateGroundingStep(string reason)
        => new(
            "Ground the failing dependency API",
            $"{RequiredWebGroundingMarker}. Use an available MCP web/search tool and open authoritative documentation, repository source/examples, or another official API source for the dependency/API implicated by this compiler failure. Then either successfully inspect the real installed DLL with inspect_dot_net_assembly_public_api/metadata or run a successful minimal API compile probe before editing production code. Normal inspect_nu_get_package_api best-effort/version metadata is discovery-only. Resolve the DLL from the canonical project's obj/project.assets.json and global package folder rather than guessing paths. Verify the concrete types, members, enum values, interface contracts, signatures, and call pattern. Failure context: {reason}",
            [
                "Persisted evidence includes at least one MCP web/search/open_url result from an authoritative dependency/API source.",
                "Persisted evidence includes successful exact inspection of the real installed assembly API/metadata or a successful minimal API compile probe.",
                "Persisted evidence establishes the exact public types, members, enum values, interface contracts, signatures, and required call sequence relevant to the compiler failure.",
                "The grounded facts explain why the prior implementation did not compile and define a materially different correction strategy."
            ],
            PlanStepKind.ApiGrounding);

    private static PlanStepDraft EnrichGroundingStep(PlanStepDraft step, string reason)
    {
        var objective = step.Objective.Contains(RequiredWebGroundingMarker, StringComparison.OrdinalIgnoreCase)
            ? step.Objective
            : $"{RequiredWebGroundingMarker}. {step.Objective} Use an available MCP web/search tool and open an authoritative dependency/API source. Then either successfully inspect the real installed DLL with inspect_dot_net_assembly_public_api/metadata or run a successful minimal API compile probe before implementation. inspect_nu_get_package_api best-effort/version metadata is discovery-only. Resolve the DLL from the canonical project's obj/project.assets.json rather than guessing paths. Failure context: {reason}";
        var criteria = step.SuccessCriteria
            .Append("Persisted evidence includes at least one MCP web/search/open_url result from an authoritative dependency/API source.")
            .Append("Persisted evidence includes successful exact inspection of the real installed assembly API/metadata or a successful minimal API compile probe.")
            .Append("Persisted evidence establishes the concrete public types, members, enum values, interface contracts, signatures, and call pattern required by the corrected implementation.")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return step with
        {
            Kind = PlanStepKind.ApiGrounding,
            Objective = objective,
            SuccessCriteria = criteria
        };
    }

    private static PlanStepDraft CopyInvalidatedStep(PlanStep step)
        => new(
            "Re-execute: " + step.Title,
            "Reassess and repeat this invalidated active-segment step using the newly grounded dependency/API facts. " + step.Objective,
            ParseCriteria(step.SuccessCriteriaJson),
            step.StepKind);

    private static PlanStepDraft CreateFallbackStep(PlanStepKind kind)
        => kind switch
        {
            PlanStepKind.ScaffoldProject => new PlanStepDraft(
                "Create the canonical project prerequisite",
                "Create or verify the canonical .NET project before adding packages or resolving obj/project.assets.json.",
                [
                    "The canonical project file exists in the required project directory.",
                    "The project target framework is verified before dependency acquisition."
                ],
                PlanStepKind.ScaffoldProject),
            PlanStepKind.Implement => new PlanStepDraft(
                "Correct the invalidated implementation",
                "Modify the source code using the verified dependency/API members and signatures established by the recovery grounding step.",
                [
                    "Source code uses only grounded public API members and signatures.",
                    "The implementation preserves the original task requirements and no longer relies on the rejected API assumptions."
                ],
                PlanStepKind.Implement),
            PlanStepKind.Build => new PlanStepDraft(
                "Build the corrected application",
                "Compile the corrected project and capture objective successful build evidence.",
                ["The canonical project builds successfully with zero compiler errors."],
                PlanStepKind.Build),
            _ => new PlanStepDraft(
                "Repeat recovery verification",
                "Repeat the invalidated verification stage and capture objective evidence.",
                ["The required verification succeeds with persisted objective evidence."],
                kind)
        };

    private static IReadOnlyList<string> ParseCriteria(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json, AgentJson.Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool TargetsInstalledPackage(
        PlanStepDraft step,
        IReadOnlyList<string> installedPackageIds)
    {
        var text = BuildStepText(step);
        return installedPackageIds.Any(packageId =>
            text.Contains(packageId, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildStepText(PlanStepDraft step)
        => step.Title + " " + step.Objective + " " + string.Join(' ', step.SuccessCriteria);

    private static string BuildStepText(PlanStep step)
        => step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;

    private static string AppendReason(string? existing, string addition)
        => string.IsNullOrWhiteSpace(existing)
            ? addition
            : existing.TrimEnd() + Environment.NewLine + addition;

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
