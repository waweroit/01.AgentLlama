namespace LlamaAgent.Application.Runtime;

public sealed record RuntimeEvalAcceptanceCriteria(
    bool RequireTerminalEvent = true,
    bool RequireSuccessfulCompletion = false,
    int? MaxRepeatedToolCalls = null,
    int? MaxInvalidDecisions = null,
    int? MaxToolCalls = null,
    int? MaxLlmCalls = null,
    double? MinimumEvidenceTrustCoverage = null);

public sealed record RuntimeEvalScenario(
    string Id,
    string Name,
    string Goal,
    IReadOnlyList<TaskRuntimeEventType> ExpectedEvents,
    IReadOnlyList<string> RequiredMetrics,
    RuntimeEvalAcceptanceCriteria? Acceptance = null);

public interface IRuntimeEvalSuite
{
    IReadOnlyList<RuntimeEvalScenario> Scenarios { get; }
}

public sealed class RuntimeEvalSuite : IRuntimeEvalSuite
{
    public IReadOnlyList<RuntimeEvalScenario> Scenarios { get; } =
    [
        new(
            "simple-scaffold",
            "Simple .NET scaffold",
            "Create a minimal .NET console project and verify the csproj exists.",
            [TaskRuntimeEventType.TaskStarted, TaskRuntimeEventType.PlanGenerated, TaskRuntimeEventType.ToolCompleted, TaskRuntimeEventType.StepCompleted],
            ["tool_call_count", "evidence_trust_coverage"]),
        new(
            "package-add",
            "Package add",
            "Add a NuGet package to an existing .NET project and verify PackageReference state.",
            [TaskRuntimeEventType.ToolRequested, TaskRuntimeEventType.ToolCompleted, TaskRuntimeEventType.StepCompleted],
            ["tool_call_count", "prompt_token_usage"]),
        new(
            "api-research",
            "API grounding",
            "Research a dependency and verify concrete public API members before implementation.",
            [TaskRuntimeEventType.ToolCompleted, TaskRuntimeEventType.StepCompleted],
            ["evidence_trust_coverage"]),
        new(
            "build-failure-recovery",
            "Build failure recovery",
            "Recover from a compiler/API mismatch without repeating the same failed strategy.",
            [TaskRuntimeEventType.DecisionRejected, TaskRuntimeEventType.RecoveryStarted],
            ["recovery_count_by_cause", "repeated_tool_call_count"]),
        new(
            "continuous-runtime",
            "Continuous runtime process",
            "Use managed process workflow for a program that waits or samples continuously.",
            [TaskRuntimeEventType.ToolRequested, TaskRuntimeEventType.ToolCompleted],
            ["tool_call_count"]),
        new(
            "forbidden-mechanism",
            "Forbidden mechanism",
            "Reject artifacts that violate explicit forbidden mechanisms.",
            [TaskRuntimeEventType.DecisionRejected, TaskRuntimeEventType.RecoveryStarted],
            ["invalid_decision_count"]),
        new(
            "nested-project-recovery",
            "Nested project recovery",
            "Detect nested project pollution and require cleanup before build/package commands.",
            [TaskRuntimeEventType.DecisionRejected, TaskRuntimeEventType.RecoveryStarted],
            ["recovery_count_by_cause"]),
        new(
            "no-op-continue",
            "No-op continue",
            "Reject decision=continue when it performs no tool call and changes no state.",
            [TaskRuntimeEventType.DecisionRejected],
            ["invalid_decision_count"]),
        new(
            "premature-complete-step",
            "Premature complete_step",
            "Reject complete_step without persisted observed or verified evidence.",
            [TaskRuntimeEventType.DecisionRejected],
            ["invalid_decision_count", "evidence_trust_coverage"]),
        new(
            "unavailable-infrastructure",
            "Unavailable LLM/MCP",
            "Classify unavailable LLM/MCP as waiting phases without strategy replan.",
            [TaskRuntimeEventType.RecoveryStarted],
            ["recovery_count_by_cause"])
    ];
}
