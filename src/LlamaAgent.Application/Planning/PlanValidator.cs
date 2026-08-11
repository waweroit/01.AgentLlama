using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Planning;

public interface IPlanValidator
{
    string? Validate(PlanDraft draft, int maximumSteps);
}

public sealed class PlanValidator : IPlanValidator
{
    public string? Validate(PlanDraft draft, int maximumSteps)
    {
        if (draft.Steps.Count is < 1)
        {
            return "Plan must contain at least one step.";
        }
        if (draft.Steps.Count > maximumSteps)
        {
            return $"Plan must contain no more than {maximumSteps} steps.";
        }
        var untyped = draft.Steps
            .Where(step => step.Kind == LlamaAgent.Core.Domain.PlanStepKind.Generic)
            .Select(step => step.Title)
            .Take(5)
            .ToArray();
        return untyped.Length == draft.Steps.Count
            ? "Plan contains only Generic step kinds; planner should assign typed StepKind where possible."
            : null;
    }
}
