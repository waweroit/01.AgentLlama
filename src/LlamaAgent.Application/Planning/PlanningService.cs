using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;

namespace LlamaAgent.Application.Planning;

public interface IPlanningService
{
    PlanDraft PreparePlanDraft(
        PlanDraft draft,
        int expectedSegmentNumber,
        string? progressSnapshotJson,
        PlanningMode planningMode,
        int rollingHorizonMaxSteps);

    string? GetConstraintValidationError(
        TaskRequirementContract contract,
        PlanDraft draft);
}

public sealed class PlanningService(IPlanStepKindClassifier? classifier = null) : IPlanningService
{
    private readonly IPlanStepKindClassifier _classifier = classifier ?? new PlanStepKindClassifier();

    public PlanDraft PreparePlanDraft(
        PlanDraft draft,
        int expectedSegmentNumber,
        string? progressSnapshotJson,
        PlanningMode planningMode,
        int rollingHorizonMaxSteps)
    {
        var isStructuredImplementationWorkflow = draft.Steps.Any(step =>
            step.AllowedToolPhases?.Contains(
                "workflow:" + TaskWorkflowKind.StructuredImplementationWorkflow,
                StringComparer.Ordinal) == true);
        var maximumSteps = isStructuredImplementationWorkflow
            ? 8
            : planningMode == PlanningMode.RollingHorizon
                ? rollingHorizonMaxSteps
                : 20;
        if (draft.Steps.Count is < 1 || draft.Steps.Count > maximumSteps)
        {
            throw new InvalidDataException(
                $"Plan segment must contain between 1 and {maximumSteps} steps, but contains {draft.Steps.Count}.");
        }
        if (planningMode == PlanningMode.RollingHorizon
            && string.IsNullOrWhiteSpace(draft.SegmentGoal))
        {
            throw new InvalidDataException("Plan segment requires a non-empty segmentGoal.");
        }
        if (planningMode == PlanningMode.RollingHorizon
            && !draft.IsFinalSegment
            && string.IsNullOrWhiteSpace(draft.NextPlanningHint))
        {
            throw new InvalidDataException("A non-final rolling segment requires nextPlanningHint.");
        }

        var typedSteps = draft.Steps
            .Select(step => step with { Kind = _classifier.Classify(step) })
            .ToArray();
        ValidateSemanticStepKinds(typedSteps);
        ValidateDependencyApiGroundingSequence(typedSteps);

        var normalized = draft with
        {
            Steps = typedSteps,
            SegmentNumber = expectedSegmentNumber,
            SegmentGoal = string.IsNullOrWhiteSpace(draft.SegmentGoal) ? draft.Goal : draft.SegmentGoal,
            IsFinalSegment = planningMode == PlanningMode.FullPlan || draft.IsFinalSegment,
            ProgressSnapshotJson = progressSnapshotJson
        };
        return normalized with { Fingerprint = PlanningFingerprint.Create(normalized) };
    }

    private static void ValidateSemanticStepKinds(IReadOnlyList<PlanStepDraft> steps)
    {
        foreach (var step in steps)
        {
            var inferred = PlanStepKindClassifier.ClassifyText(
                step.Title,
                step.Objective,
                string.Join(' ', step.SuccessCriteria));
            if (inferred == LlamaAgent.Core.Domain.PlanStepKind.Generic
                || inferred == step.Kind)
            {
                continue;
            }

            var contradictory = (step.Kind, inferred) switch
            {
                (LlamaAgent.Core.Domain.PlanStepKind.ApiGrounding, LlamaAgent.Core.Domain.PlanStepKind.Implement) => true,
                (LlamaAgent.Core.Domain.PlanStepKind.Implement, LlamaAgent.Core.Domain.PlanStepKind.ApiGrounding) => true,
                (LlamaAgent.Core.Domain.PlanStepKind.ScaffoldProject, LlamaAgent.Core.Domain.PlanStepKind.Implement) => true,
                (LlamaAgent.Core.Domain.PlanStepKind.AddDependency, LlamaAgent.Core.Domain.PlanStepKind.Implement) => true,
                (LlamaAgent.Core.Domain.PlanStepKind.Build, LlamaAgent.Core.Domain.PlanStepKind.Implement) => true,
                _ => false
            };
            if (contradictory)
            {
                throw new InvalidDataException(
                    $"Plan step '{step.Title}' declares kind {step.Kind}, but its title/objective/criteria describe {inferred}. "
                    + "Split mixed work into correctly typed steps instead of bypassing runtime policies with a mismatched StepKind.");
            }
        }
    }

    private static void ValidateDependencyApiGroundingSequence(IReadOnlyList<PlanStepDraft> steps)
    {
        for (var dependencyIndex = 0; dependencyIndex < steps.Count; dependencyIndex++)
        {
            if (steps[dependencyIndex].Kind != LlamaAgent.Core.Domain.PlanStepKind.AddDependency)
            {
                continue;
            }

            var implementationIndex = -1;
            for (var index = dependencyIndex + 1; index < steps.Count; index++)
            {
                if (steps[index].Kind == LlamaAgent.Core.Domain.PlanStepKind.Implement)
                {
                    implementationIndex = index;
                    break;
                }
            }

            if (implementationIndex < 0)
            {
                continue;
            }

            var hasApiGrounding = steps
                .Skip(dependencyIndex + 1)
                .Take(implementationIndex - dependencyIndex - 1)
                .Any(step => step.Kind == LlamaAgent.Core.Domain.PlanStepKind.ApiGrounding);
            if (!hasApiGrounding)
            {
                throw new InvalidDataException(
                    "A segment that adds an external dependency and then implements against it must include an ApiGrounding step after AddDependency and before Implement. "
                    + "Inspect the installed package assembly public API or complete a successful minimal compile probe before writing production code.");
            }
        }
    }

    public string? GetConstraintValidationError(
        TaskRequirementContract contract,
        PlanDraft draft)
    {
        if (contract.ForbiddenMechanisms.Count == 0)
        {
            return null;
        }

        var planLines = new List<string>
        {
            draft.Goal,
            draft.PlanningSummary ?? string.Empty,
            draft.SegmentGoal ?? string.Empty,
            draft.NextPlanningHint ?? string.Empty
        };
        foreach (var step in draft.Steps)
        {
            planLines.Add(step.Title);
            planLines.Add(step.Objective);
            planLines.AddRange(step.SuccessCriteria);
        }

        foreach (var forbidden in contract.ForbiddenMechanisms)
        {
            foreach (var line in planLines.Where(line => !IsConstraintAvoidanceLine(line)))
            {
                var matchedPattern = forbidden.MatchPatterns.FirstOrDefault(pattern =>
                    line.Contains(pattern, StringComparison.OrdinalIgnoreCase));
                if (matchedPattern is not null)
                {
                    return $"Plan revision proposes forbidden mechanism '{matchedPattern}' ({forbidden.Description}). Revise the plan to satisfy the explicit task constraints instead.";
                }
            }
        }

        return null;
    }

    private static bool IsConstraintAvoidanceLine(string line)
        => ContainsAny(
            line,
            "avoid",
            "do not",
            "don't",
            "without",
            "forbidden",
            "prohibit",
            "exclude");

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
