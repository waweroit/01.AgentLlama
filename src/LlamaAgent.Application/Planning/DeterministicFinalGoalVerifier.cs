using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Planning;

public sealed record DeterministicFinalVerification(
    bool Conclusive,
    FinalGoalAuditResult? Result,
    string Reason);

public interface IDeterministicFinalGoalVerifier
{
    DeterministicFinalVerification Verify(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        TaskRequirementContract requirementContract);
}

public sealed class DeterministicFinalGoalVerifier : IDeterministicFinalGoalVerifier
{
    private static readonly HashSet<PlanStepKind> SupportedKinds =
    [
        PlanStepKind.AddDependency,
        PlanStepKind.WebResearch,
        PlanStepKind.Build,
        PlanStepKind.RuntimeVerify,
        PlanStepKind.ArtifactInspect,
        PlanStepKind.Cleanup
    ];

    public DeterministicFinalVerification Verify(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        TaskRequirementContract requirementContract)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(requirementContract);

        if (!IsDeterministicWorkflow(state.Steps))
        {
            return Inconclusive("The active plan was not produced by DirectWorkflow or StructuredWorkflow.");
        }
        if (state.Steps.Count == 0 || state.Steps.Any(step => step.Status != PlanStepStatus.Completed))
        {
            return Inconclusive("Not every deterministic workflow step is completed.");
        }
        if (state.Steps.Any(step => !SupportedKinds.Contains(new PlanStepKindClassifier().Classify(step))))
        {
            return Inconclusive("The deterministic plan contains a step kind that requires semantic final review.");
        }
        if (snapshot.OpenIssues.Count > 0)
        {
            return Inconclusive("The progress snapshot still contains open issues.");
        }

        var ledger = snapshot.EvidenceLedger;
        if (ledger is null)
        {
            return Inconclusive("The progress snapshot has no evidence ledger.");
        }
        if (ledger.OpenIssues.Count > 0
            || ledger.RequirementViolations.Count > 0
            || ledger.RejectedArtifacts.Count > 0)
        {
            return Inconclusive("The evidence ledger contains unresolved issues or rejected evidence.");
        }
        if (requirementContract.RequiredArtifacts.Count > 0
            || requirementContract.RequiredBehaviors.Count > 0
            || requirementContract.ForbiddenMechanisms.Count > 0
            || requirementContract.RuntimeAssertions.Count > 0)
        {
            return Inconclusive("The requirement contract contains artifact, behavior, forbidden-mechanism, or runtime assertions that require a semantic audit.");
        }
        if (requirementContract.RequiredFinalReportFields.Any(field =>
                !field.Equals("summary", StringComparison.OrdinalIgnoreCase)
                && !field.Equals("evidenceRefs", StringComparison.OrdinalIgnoreCase)))
        {
            return Inconclusive("The final report requires fields beyond the deterministic summary and evidence references.");
        }

        var evidenceRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in state.Steps)
        {
            var stepEvidence = ReadEvidenceRefs(step.EvidenceJson);
            if (stepEvidence.Count == 0)
            {
                return Inconclusive($"Completed step '{step.Title}' has no persisted evidence references.");
            }
            foreach (var evidenceRef in stepEvidence)
            {
                evidenceRefs.Add(evidenceRef);
            }

            var outcomes = snapshot.ToolOutcomes
                .Where(outcome => string.Equals(outcome.StepId, step.Id, StringComparison.Ordinal)
                                  && string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                                  && string.IsNullOrWhiteSpace(outcome.Error)
                                  && !string.Equals(outcome.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (!VerifyStep(step, outcomes, ledger))
            {
                return Inconclusive($"Completed step '{step.Title}' lacks the expected objective tool evidence.");
            }
        }

        foreach (var requiredEvidence in requirementContract.RequiredEvidence)
        {
            var evidence = ResolveRequiredEvidence(requiredEvidence, ledger);
            if (evidence is null || evidence.TrustLevel < requiredEvidence.MinimumTrustLevel)
            {
                return Inconclusive($"Required evidence '{requiredEvidence.Id}' is not available at the required trust level.");
            }
            evidenceRefs.Add(evidence.Id);
        }

        if (evidenceRefs.Count == 0
            || evidenceRefs.Any(reference => !ledger.KnownEvidenceIds.Contains(reference, StringComparer.Ordinal)
                                             && !reference.StartsWith("no-tool:", StringComparison.Ordinal)))
        {
            return Inconclusive("The deterministic completion references unknown evidence.");
        }

        return new DeterministicFinalVerification(
            true,
            new FinalGoalAuditResult(
                true,
                $"Deterministic {ReadWorkflowKind(state.Steps)} completed {state.Steps.Count} verified step(s) with no open issues.",
                [],
                evidenceRefs.OrderBy(value => value, StringComparer.Ordinal).ToArray()),
            "All supported requirements were satisfied by persisted objective evidence.");
    }

    private static bool VerifyStep(
        PlanStep step,
        IReadOnlyList<RollingToolOutcome> outcomes,
        EvidenceLedger ledger)
    {
        var kind = new PlanStepKindClassifier().Classify(step);
        var text = step.Title + " " + step.Objective;
        return kind switch
        {
            PlanStepKind.Build when ContainsAny(text, "test", "tests", "test suite")
                => outcomes.Any(outcome => ContainsAny(outcome.ToolName + " " + outcome.ResultSummary, "dotnet_test", "dotnet test", "test")
                                           && outcome.TrustLevel >= EvidenceTrustLevel.Verified),
            PlanStepKind.Build
                => outcomes.Any(outcome => ContainsAny(outcome.ToolName + " " + outcome.ResultSummary, "dotnet_build", "dotnet build", "build", "compile")
                                           && outcome.TrustLevel >= EvidenceTrustLevel.Verified)
                   || ledger.LatestSuccessfulBuild is { TrustLevel: >= EvidenceTrustLevel.Verified },
            PlanStepKind.RuntimeVerify
                => ledger.LatestRuntimeObservation is { TrustLevel: >= EvidenceTrustLevel.Observed },
            PlanStepKind.WebResearch
                => outcomes.Any(outcome => ContainsAny(
                                               outcome.ToolName,
                                               "web_research_",
                                               "web_search_",
                                               "web_open_url",
                                               "open_url",
                                               "search_web",
                                               "internet")
                                           && !string.IsNullOrWhiteSpace(outcome.ResultSummary)
                                           && outcome.TrustLevel >= EvidenceTrustLevel.Observed),
            PlanStepKind.ArtifactInspect
                => outcomes.Any(outcome => outcome.IsReadOnly && outcome.TrustLevel >= EvidenceTrustLevel.Observed),
            PlanStepKind.AddDependency
                => outcomes.Any(outcome => ContainsAny(outcome.ToolName + " " + outcome.ResultSummary, "restore", "package", "nuget", "dependency")
                                           && outcome.TrustLevel >= EvidenceTrustLevel.Observed),
            PlanStepKind.Cleanup
                => outcomes.Count > 0,
            _ => false
        };
    }

    private static EvidenceItem? ResolveRequiredEvidence(
        RequiredEvidence requirement,
        EvidenceLedger ledger)
        => requirement.Id switch
        {
            "evidence-build" => ledger.LatestSuccessfulBuild,
            "evidence-runtime" => ledger.LatestRuntimeObservation,
            _ => null
        };

    private static bool IsDeterministicWorkflow(IReadOnlyList<PlanStep> steps)
        => steps.Count > 0 && steps.All(step => ReadWorkflowKind([step]) is not null);

    private static string? ReadWorkflowKind(IReadOnlyList<PlanStep> steps)
    {
        var kinds = steps
            .Select(step => ReadAllowedPhases(step.MetadataJson)
                .FirstOrDefault(phase => phase.StartsWith("workflow:", StringComparison.Ordinal)))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return kinds.Length == 1 ? kinds[0]!["workflow:".Length..] : null;
    }

    private static IReadOnlyList<string> ReadAllowedPhases(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return [];
        }
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.TryGetProperty("allowedToolPhases", out var phases)
                   && phases.ValueKind == JsonValueKind.Array
                ? phases.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(value => value.Length > 0)
                    .ToArray()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ReadEvidenceRefs(string? evidenceJson)
    {
        if (string.IsNullOrWhiteSpace(evidenceJson))
        {
            return [];
        }
        try
        {
            using var document = JsonDocument.Parse(evidenceJson);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                return document.RootElement.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(value => value.Length > 0)
                    .ToArray();
            }
            if (document.RootElement.TryGetProperty("evidenceRefs", out var evidenceRefs)
                && evidenceRefs.ValueKind == JsonValueKind.Array)
            {
                return evidenceRefs.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(value => value.Length > 0)
                    .ToArray();
            }
        }
        catch (JsonException)
        {
        }
        return [];
    }

    private static DeterministicFinalVerification Inconclusive(string reason)
        => new(false, null, reason);

    private static bool ContainsAny(string? value, params string[] fragments)
        => fragments.Any(fragment => value?.Contains(fragment, StringComparison.OrdinalIgnoreCase) == true);
}
