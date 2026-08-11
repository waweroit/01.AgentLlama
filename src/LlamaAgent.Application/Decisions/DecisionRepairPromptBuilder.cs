namespace LlamaAgent.Application.Decisions;

public interface IDecisionRepairPromptBuilder
{
    string Build(string validationError);

    string BuildStrictDecisionInstruction(
        string validationError,
        IReadOnlyCollection<string> knownEvidence,
        string decisionJsonSchemaInstruction);

    string BuildEvidenceRepairInstruction(
        string validationError,
        IReadOnlyCollection<string> knownEvidence);

    string BuildBlockingRepairInstruction(
        string validationError,
        IReadOnlyCollection<string> knownEvidence);

    string BuildPlanRevisionRepairInstruction(
        string validationError,
        string originalGoal,
        int segmentNumber,
        int maximumSteps);
}

public sealed class DecisionRepairPromptBuilder : IDecisionRepairPromptBuilder
{
    public string Build(string validationError)
        => $"""
            DECISION REPAIR REQUIRED
            The previous response was rejected by runtime guardrails:
            {validationError}

            Return one valid JSON decision. Cite persisted evidence exactly, emit a native tool_call if more evidence is needed, or report a real blocker.
            """;

    public string BuildStrictDecisionInstruction(
        string validationError,
        IReadOnlyCollection<string> knownEvidence,
        string decisionJsonSchemaInstruction)
    {
        var evidenceInstruction = knownEvidence.Count == 0
            ? "No persisted evidence IDs are currently available. Use a tool, return continue/blocked, or use no-tool:reason only when completion genuinely requires no external evidence."
            : "Available persisted evidence IDs: " + string.Join(", ", knownEvidence);

        return "The previous response was not a valid runtime decision and was rejected without failing the task."
               + Environment.NewLine
               + "Validation error: " + validationError
               + Environment.NewLine
               + evidenceInstruction
               + Environment.NewLine
               + decisionJsonSchemaInstruction;
    }

    public string BuildEvidenceRepairInstruction(
        string validationError,
        IReadOnlyCollection<string> knownEvidence)
    {
        var available = knownEvidence.Count == 0
            ? "No persisted tool evidence is currently available. Use a tool or return continue/blocked. Use a no-tool:* marker only when the success criteria can genuinely be verified without an MCP result."
            : "Known persisted evidence IDs: " + string.Join(", ", knownEvidence);
        return "Your completion decision was rejected, but the task continues. "
               + validationError
               + Environment.NewLine
               + available
               + Environment.NewLine
               + "Return a corrected structured decision. Do not invent or transform evidence IDs; copy an ID exactly as provided in a TOOL RESULT message.";
    }

    public string BuildBlockingRepairInstruction(
        string validationError,
        IReadOnlyCollection<string> knownEvidence)
    {
        var evidenceInstruction = knownEvidence.Count == 0
            ? "No persisted evidence is available. Continue working or use a tool instead of claiming a technical blocker."
            : "Known persisted evidence IDs: " + string.Join(", ", knownEvidence);
        return "The terminal blocker decision was rejected and the task continues."
               + Environment.NewLine
               + "Validation error: " + validationError
               + Environment.NewLine
               + evidenceInstruction
               + Environment.NewLine
               + "Return continue, emit a native tool_call, or return blocked/fail_task with a complete evidence-backed blocker object.";
    }

    public string BuildPlanRevisionRepairInstruction(
        string validationError,
        string originalGoal,
        int segmentNumber,
        int maximumSteps)
        => $$"""
            The revise_plan decision was rejected, but the current plan remains active and the task continues.
            Validation error: {{validationError}}

            Return exactly one runtime decision JSON object. To revise the plan, use this complete shape:
            {
              "decision": "revise_plan",
              "message": "why the current segment must be replaced",
              "stepResult": null,
              "planRevision": {
                "goal": "{{originalGoal}}",
                "planningSummary": "short rationale for the replacement segment",
                "segmentGoal": "measurable goal of the replacement segment",
                "isFinalSegment": false,
                "nextPlanningHint": "what to evaluate after this segment",
                "segmentNumber": {{segmentNumber}},
                "steps": [
                  {
                    "kind": "Generic|ScaffoldProject|AddDependency|DependencyResearch|ApiGrounding|Implement|Build|RuntimeVerify|ArtifactInspect|Cleanup|FinalReport|WebResearch",
                    "title": "step title",
                    "objective": "specific executable objective",
                    "successCriteria": ["objective measurable criterion"]
                  }
                ]
              },
              "memoryCandidates": []
            }

            The replacement must contain between 1 and {{maximumSteps}} steps.
            In RollingHorizon mode, segmentGoal is required. When isFinalSegment is false, nextPlanningHint is also required.
            Do not return revise_plan with planRevision=null. If no replacement is needed, return continue, blocked, complete_step, or complete_task as appropriate.
            """;
}
