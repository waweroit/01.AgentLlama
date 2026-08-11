using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Runtime;

public enum TaskRuntimeEventType
{
    TaskStarted,
    PlanGenerated,
    StepStarted,
    LlmRequested,
    LlmCompleted,
    ToolRequested,
    ToolCompleted,
    DecisionRejected,
    StepCompleted,
    RecoveryStarted,
    PlanSegmentCompleted,
    FinalAuditCompleted,
    TaskCompleted
}

public sealed record TaskRuntimeEvent(
    TaskRuntimeEventType Type,
    string TaskRunId,
    string? StepId = null,
    string? ToolCallId = null,
    TaskRuntimePhase Phase = TaskRuntimePhase.Idle,
    string? Message = null,
    DateTimeOffset? CreatedAt = null,
    string? ToolName = null,
    string? Decision = null,
    RecoveryCause? RecoveryCause = null,
    string? RequirementId = null,
    bool? RequirementPassed = null,
    EvidenceTrustLevel? EvidenceTrustLevel = null,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    long? DurationMilliseconds = null,
    string? ErrorCode = null,
    string? ProgressFingerprint = null,
    bool IsRepeated = false,
    string? WorkflowKind = null);
