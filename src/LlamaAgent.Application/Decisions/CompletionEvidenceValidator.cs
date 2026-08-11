using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Decisions;

public interface ICompletionEvidenceValidator
{
    Task<string?> ValidateAsync(
        AgentDecisionResponse decision,
        IReadOnlyCollection<string> knownEvidence,
        ActiveTaskState state,
        PlanStep currentStep,
        CancellationToken cancellationToken);

    string? Validate(
        StepResult? result,
        EvidenceLedger ledger,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes);
}

public sealed class CompletionEvidenceValidator(
    IAgentStateStore? stateStore = null,
    IRequirementService? requirementService = null,
    IDependencyResearchPolicy? dependencyResearchPolicy = null) : ICompletionEvidenceValidator
{
    public async Task<string?> ValidateAsync(
        AgentDecisionResponse decision,
        IReadOnlyCollection<string> knownEvidence,
        ActiveTaskState state,
        PlanStep currentStep,
        CancellationToken cancellationToken)
    {
        if (stateStore is null || requirementService is null)
        {
            throw new InvalidOperationException(
                "CompletionEvidenceValidator requires state store and requirement service for runtime validation.");
        }

        if (decision.StepResult is null || !decision.StepResult.SuccessCriteriaMet)
        {
            return "complete_step requires successCriteriaMet=true and a stepResult.";
        }
        if (decision.StepResult.EvidenceRefs.Count == 0)
        {
            return "complete_step requires evidenceRefs or an explicit no-tool evidence marker.";
        }

        var persistedReferences = decision.StepResult.EvidenceRefs
            .Where(reference => !reference.StartsWith("no-tool", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var reference in persistedReferences)
        {
            if (!knownEvidence.Contains(reference))
            {
                return $"Unknown evidence reference '{reference}'.";
            }
        }

        var outcomes = persistedReferences.Length == 0
            ? []
            : await stateStore.LoadToolOutcomesAsync(state.Task.Id, cancellationToken).ConfigureAwait(false);
        var requirementContract = await requirementService.LoadOrExtractAsync(state, cancellationToken).ConfigureAwait(false);
        var includeTaskLevelRequirements = decision.Decision == AgentControlDecision.CompleteTask;
        var outcomesById = outcomes.ToDictionary(outcome => outcome.Id, StringComparer.Ordinal);
        var referencedOutcomes = new List<RollingToolOutcome>();
        foreach (var reference in persistedReferences)
        {
            if (!outcomesById.TryGetValue(reference, out var outcome))
            {
                return $"Persisted evidence '{reference}' could not be loaded for validation.";
            }
            if (!string.Equals(outcome.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                return $"Evidence '{reference}' comes from tool '{outcome.ToolName}' with status '{outcome.Status}', not Completed.";
            }
            if (string.Equals(outcome.ArtifactValidation, "Rejected", StringComparison.OrdinalIgnoreCase))
            {
                return $"Evidence '{reference}' modified an artifact that was rejected by explicit task constraints. Correct the artifact before completing the step.";
            }
            referencedOutcomes.Add(outcome);
        }

        if (referencedOutcomes.Count > 0
            && referencedOutcomes.All(outcome => GetEvidenceTrustLevel(outcome) <= EvidenceTrustLevel.SelfReported))
        {
            return "Self-recorded assertions are not objective evidence. Cite the tool that observed the real build, output, input action, process state or external effect.";
        }

        var dependencyResearchError = (dependencyResearchPolicy ?? new DependencyResearchPolicy())
            .GetCompletionValidationError(state, currentStep, referencedOutcomes);
        if (dependencyResearchError is not null)
        {
            return dependencyResearchError;
        }

        if (new LlamaAgent.Application.Planning.PlanStepKindClassifier().Classify(currentStep)
            == PlanStepKind.ApiGrounding)
        {
            var unsupportedApiClaim = ApiFailureFactExtractor.FindUnsupportedPositiveClaim(
                decision.StepResult.Summary,
                outcomes,
                referencedOutcomes);
            if (unsupportedApiClaim is not null)
            {
                return unsupportedApiClaim;
            }
        }

        foreach (var requiredEvidence in includeTaskLevelRequirements ? requirementContract.RequiredEvidence : [])
        {
            if (!referencedOutcomes.Any(outcome =>
                    IsTrustAtLeast(GetEvidenceTrustLevel(outcome), requiredEvidence.MinimumTrustLevel)))
            {
                return $"Requirement '{requiredEvidence.Id}' needs {requiredEvidence.MinimumTrustLevel} evidence: {requiredEvidence.Description}";
            }
        }

        if (includeTaskLevelRequirements
            && requirementContract.RuntimeAssertions.Count > 0
            && !referencedOutcomes.Any(outcome =>
                IsTrustAtLeast(GetEvidenceTrustLevel(outcome), EvidenceTrustLevel.Observed)
                && !ContainsAny(outcome.ToolName, "record_runtime_test_result", "record_requirement_review")))
        {
            return "Runtime requirements cannot be satisfied only by self-reported evidence. Cite observed or verified runtime output/process evidence.";
        }

        if (RequiresExplicitProcessInput(state, currentStep, includeTaskLevelRequirements))
        {
            var inputEvidence = referencedOutcomes.Any(outcome => ContainsAny(
                outcome.ToolName,
                "write_managed_process_input",
                "send_managed_console_key",
                "send_process_input",
                "send_console_key",
                "write_standard_input",
                "press_console_key"));
            if (!inputEvidence)
            {
                return "The task explicitly requires sending input to the running process. Completion requires a Completed process-input tool result; waiting, timing out, StartProcess alone, or a self-recorded test result is insufficient.";
            }
        }

        return null;
    }

    public string? Validate(
        StepResult? result,
        EvidenceLedger ledger,
        IReadOnlyList<RollingToolOutcome> referencedOutcomes)
    {
        if (result is null)
        {
            return "Completion requires stepResult.";
        }
        if (!result.SuccessCriteriaMet)
        {
            return "Completion requires successCriteriaMet=true.";
        }
        if (result.EvidenceRefs.Count == 0)
        {
            return "Completion requires persisted evidence refs.";
        }
        var known = ledger.KnownEvidenceIds.ToHashSet(StringComparer.Ordinal);
        var unknown = result.EvidenceRefs.Where(reference => !known.Contains(reference)).ToArray();
        if (unknown.Length > 0)
        {
            return "Unknown evidence refs: " + string.Join(", ", unknown.Take(8)) + ".";
        }
        if (referencedOutcomes.All(outcome => outcome.TrustLevel <= EvidenceTrustLevel.SelfReported))
        {
            return "SelfReported evidence is insufficient for completion requiring runtime/build/artifact proof.";
        }

        return null;
    }

    private static EvidenceTrustLevel GetEvidenceTrustLevel(RollingToolOutcome outcome)
        => outcome.TrustLevel == EvidenceTrustLevel.Informational
            ? new EvidencePolicy().Classify(outcome.ToolName, outcome.Status, outcome.ResultSummary, outcome.Error)
            : outcome.TrustLevel;

    private static bool IsTrustAtLeast(EvidenceTrustLevel actual, EvidenceTrustLevel minimum)
        => actual >= minimum;

    private static bool RequiresExplicitProcessInput(
        ActiveTaskState state,
        PlanStep step,
        bool includeOriginalGoal = true)
    {
        var text = (includeOriginalGoal ? state.Task.NormalizedGoal + " " : string.Empty)
                   + step.Title + " " + step.Objective + " " + step.SuccessCriteriaJson;
        return ContainsAny(
            text,
            "send a key",
            "send key",
            "send input",
            "provide input",
            "type text");
    }

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}

