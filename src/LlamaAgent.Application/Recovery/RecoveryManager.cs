using System.Text.Json;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Recovery;

public interface IRecoveryManager
{
    RecoveryPlan BuildPlan(
        ActiveTaskState state,
        PlanStep? currentStep,
        string reason,
        RecoveryCause? overrideCause = null);
}

public sealed record RecoveryPlan(
    RecoveryCause Cause,
    TaskRuntimePhase Phase,
    bool ShouldReplan,
    string Instruction,
    string RecoveryStateJson);

public sealed class RecoveryManager(IRecoveryCauseClassifier? causeClassifier = null) : IRecoveryManager
{
    private readonly IRecoveryCauseClassifier _causeClassifier = causeClassifier ?? new RecoveryCauseClassifier();

    public RecoveryPlan BuildPlan(
        ActiveTaskState state,
        PlanStep? currentStep,
        string reason,
        RecoveryCause? overrideCause = null)
    {
        var cause = overrideCause ?? _causeClassifier.Classify(reason);
        var phase = RecoveryCauseClassifier.MapToPhase(cause);
        var shouldReplan = RecoveryCauseClassifier.ShouldReplan(cause);
        var instruction = RecoveryPromptBuilder.Build(cause, currentStep, reason, shouldReplan);
        var recoveryStateJson = JsonSerializer.Serialize(
            new
            {
                cause = cause.ToString(),
                phase = phase.ToString(),
                shouldReplan,
                currentStep = currentStep is null
                    ? null
                    : new
                    {
                        currentStep.Id,
                        currentStep.Title,
                        currentStep.StepKind,
                        currentStep.AttemptCount,
                        currentStep.LastError
                    },
                reason,
                instruction
            },
            AgentJson.Options);

        return new RecoveryPlan(cause, phase, shouldReplan, instruction, recoveryStateJson);
    }
}

public static class RecoveryPromptBuilder
{
    public static string Build(
        RecoveryCause cause,
        PlanStep? currentStep,
        string reason,
        bool shouldReplan)
    {
        var stepText = currentStep is null
            ? "No current step is available."
            : $"Current step: {currentStep.Title} (kind={currentStep.StepKind}, attempt={currentStep.AttemptCount}).";
        var action = cause switch
        {
            RecoveryCause.LlmUnavailable or RecoveryCause.LlmLoading =>
                "Wait for the LLM service and retry the same step. Do not revise the plan.",
            RecoveryCause.McpUnavailable =>
                "Wait for MCP/tool service recovery and retry the same step. Do not revise the implementation strategy.",
            RecoveryCause.ContextOverflow =>
                "Reduce context, use evidence ledger and smaller tool schemas, then retry the same step.",
            RecoveryCause.DependencyApiMismatch =>
                "Invalidate and replace the active segment. Start with objective API grounding using an available MCP web/search/open_url tool and an authoritative dependency source, confirm concrete public members/signatures through API inspection or a minimal compile probe, then repeat implementation, build, and every invalidated verification stage.",
            RecoveryCause.RequirementViolation =>
                "Correct the artifact or strategy that violated requirements. Do not complete the step with rejected evidence.",
            RecoveryCause.UnknownWriteOutcome =>
                "Pause for a human decision before repeating any non-idempotent write.",
            RecoveryCause.UserInputRequired =>
                "Pause and ask for the required human input.",
            RecoveryCause.RepeatedNoOp or RecoveryCause.RepeatedToolFailure or RecoveryCause.RepeatedStrategyFailure =>
                "Change strategy. Do not repeat the same no-op/tool/strategy pattern.",
            _ => shouldReplan
                ? "Replan only the current strategy gap and preserve completed evidence."
                : "Retry conservatively using persisted evidence and checkpoints."
        };

        return $"""
            RECOVERY CAUSE: {cause}
            {stepText}
            Reason: {reason}
            Required recovery behavior: {action}
            """;
    }

    public static string BuildAutomaticInstruction(string reason, PlanStep? currentStep)
    {
        var instructions = new List<string>
        {
            "Continue autonomously. Inspect current external state before repeating writes. Finish the task unless the user pauses or cancels it."
        };
        var stepText = currentStep is null
            ? string.Empty
            : currentStep.Title + " " + currentStep.Objective + " " + currentStep.SuccessCriteriaJson;
        var recoveryText = reason + " " + stepText;

        if (!IsPackageResearchEvidenceLimitViolation(recoveryText)
            && (ContainsAny(
                    recoveryText,
                    "Dependency/API research requires evidence",
                    "official web/docs results",
                    "dotnet package search",
                    "public API inspection",
                    "research completion requires",
                    "package/API verification")
                || DependencyResearchPolicy.IsResearchText(stepText)))
        {
            instructions.Add("Before further implementation, collect objective research evidence using an available MCP web/search/open_url tool, dotnet package search, official documentation, public API inspection, or a minimal API experiment; do not treat install/restore/build logs or prose as research evidence.");
        }

        if (ContainsAny(
                recoveryText,
                "without emitting a native tool call",
                "Response contains no JSON object",
                "native tool_call",
                "prose is not repairable",
                "does not change task state"))
        {
            instructions.Add("If the next action requires the filesystem, shell, browser, web search, or another external capability, emit the native tool_call immediately with valid JSON arguments instead of saying what you will do.");
        }

        if (ContainsAny(
                recoveryText,
                "already has objective evidence",
                "Do not recreate",
                "redundant scaffold",
                "required single .NET project directory",
                "nested project"))
        {
            instructions.Add("Do not recreate, relist, or re-inspect scaffold work that already has evidence; advance to the next unmet objective or complete the step with the existing evidence.");
        }

        if (IsPackageResearchEvidenceLimitViolation(recoveryText))
        {
            instructions.Add("Do not call web/search/open_url again for the same package/dependency step. Complete the research step with the existing evidence refs, or revise the plan to a concrete implementation/API-inspection step if more progress is required.");
        }

        return string.Join(" ", instructions.Distinct(StringComparer.Ordinal));
    }

    public static string BuildRepeatedStepScopeViolationBlockReason(
        string violation,
        string toolName,
        int repeatedRounds)
    {
        if (IsPackageResearchEvidenceLimitViolation(violation))
        {
            return "Model repeatedly kept searching after enough MCP web/package evidence was already available "
                   + $"instead of completing the research step or moving to API inspection/implementation. Rejected tool: {toolName}; rounds: {repeatedRounds}.";
        }

        if (ContainsAny(violation, "already has objective evidence", "Do not recreate", "relist", "re-inspect"))
        {
            return "Model repeatedly selected redundant scaffold verification tools instead of completing the already satisfied step.";
        }

        if (ContainsAny(violation, "required project directory", "required single .NET project directory", "nested project"))
        {
            return "Model repeatedly selected project operations that violate the required project directory contract instead of using the canonical project location.";
        }

        return $"Model repeatedly selected out-of-scope tool '{toolName}' instead of changing task state or completing the current step.";
    }

    public static string BuildStepScopeViolationCorrectionInstruction(
        string violation,
        string toolName,
        IReadOnlyList<string> knownEvidence)
    {
        var evidenceRefs = knownEvidence
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .TakeLast(12)
            .ToArray();
        var evidenceText = evidenceRefs.Length == 0
            ? string.Empty
            : " Known evidence refs for this step: " + string.Join(", ", evidenceRefs) + ".";

        if (IsPackageResearchEvidenceLimitViolation(violation))
        {
            return "The requested web/package research tool call was rejected and was not executed. "
                   + violation
                   + evidenceText
                   + " Next response must complete the package/research step with stepResult evidenceRefs, or revise the plan to implementation/API inspection. "
                   + $"Do not repeat '{toolName}' for this same research question.";
        }

        return "The requested tool call was rejected and was not executed. "
               + violation
               + evidenceText
               + " Next response must be one structured decision JSON object or one native tool call that materially changes state. "
               + $"Do not repeat '{toolName}' with the same out-of-scope intent.";
    }

    private static bool IsPackageResearchEvidenceLimitViolation(string value)
        => ContainsAny(value, "already has enough MCP web/package evidence", "Do not keep searching or opening more URLs");

    private static bool ContainsAny(string value, params string[] fragments)
        => fragments.Any(fragment => value.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
