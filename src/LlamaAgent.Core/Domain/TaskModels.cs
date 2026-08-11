namespace LlamaAgent.Core.Domain;

public enum TaskRunStatus
{
    Draft,
    Planning,
    Running,
    Paused,
    Blocked,
    Completed,
    Failed,
    Cancelled,
    Recovering,
    PausedNeedsReview
}

public enum TaskExecutionBudgetKind
{
    LlmCall,
    ToolCall
}

public sealed record TaskExecutionBudgetSnapshot(
    bool Allowed,
    TaskExecutionBudgetKind? ExceededKind,
    string? ExceededReason,
    int LlmCalls,
    int ToolCalls,
    int ConsecutiveRecoveryAttemptsWithoutProgress,
    string? ProgressFingerprint,
    DateTimeOffset? StartedAt);

public sealed record RecoveryProgressRegistration(
    int ConsecutiveAttempts,
    bool ProgressChanged,
    string ProgressFingerprint);

public sealed record ContextRolloverRegistration(
    int ConsecutiveRollovers,
    bool ProgressChanged,
    string ProgressFingerprint,
    int InputTokens);

public enum TaskReviewAction
{
    ApplyGuidanceAndResume,
    RevisePlanWithGuidance,
    ResumeUnchanged,
    CancelTask
}

public sealed record TaskReviewRequest(
    string Id,
    string TaskRunId,
    string? StepId,
    string ReasonCode,
    string Summary,
    TaskReviewAction RecommendedAction,
    IReadOnlyList<TaskReviewAction> AvailableActions,
    bool RequiredInput,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ResolvedAt = null);

public sealed record TaskReviewResponse(
    string Id,
    string ReviewRequestId,
    string TaskRunId,
    TaskReviewAction SelectedAction,
    string UserMessage,
    DateTimeOffset CreatedAt);

public enum TaskRuntimePhase
{
    Idle,
    Planning,
    RunningStep,
    PlanningNextSegment,
    AuditingFinalGoal,
    Recovering,
    WaitingForLlm,
    WaitingForMcp,
    WaitingForUser,
    PausedByUser,
    Cancelling,
    Completed,
    Failed
}

public enum PlanStepStatus
{
    Pending,
    Ready,
    Running,
    Completed,
    Failed,
    Blocked,
    Skipped,
    Cancelled
}

public enum PlanStepKind
{
    Generic,
    ScaffoldProject,
    AddDependency,
    DependencyResearch,
    ApiGrounding,
    Implement,
    Build,
    RuntimeVerify,
    ArtifactInspect,
    Cleanup,
    FinalReport,
    WebResearch
}

public enum AgentSessionStartReason
{
    NewTask,
    ApplicationRestart,
    ContextRollover,
    ManualResume,
    ErrorRecovery
}

public enum ToolCallStatus
{
    Pending,
    AwaitingPermission,
    Dispatched,
    Completed,
    Failed,
    Denied,
    Cancelled,
    UnknownAfterRestart
}

public enum CheckpointKind
{
    TaskStarted,
    PlanningCompleted,
    BeforeToolCall,
    AfterToolCall,
    StepCompleted,
    SessionRollover,
    PlanSegmentCompleted,
    PlanSegmentPlanned,
    FinalGoalAudit,
    TaskPaused,
    TaskCompleted,
    Failure,
    ApplicationShutdown,
    Recovery
}

public enum RecoveryCause
{
    LlmUnavailable,
    LlmLoading,
    LlmInvalidResponse,
    McpUnavailable,
    ToolTimeout,
    ContextOverflow,
    CompilerFailure,
    DependencyApiMismatch,
    RequirementViolation,
    RepeatedNoOp,
    RepeatedToolFailure,
    RepeatedStrategyFailure,
    UnknownWriteOutcome,
    UserInputRequired,
    Unknown
}

public sealed record TaskRun(
    string Id,
    string Title,
    string OriginalGoal,
    string NormalizedGoal,
    string WorkspacePath,
    TaskRunStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null,
    string? ActivePlanId = null,
    string? ActiveSessionId = null,
    string? LastCheckpointId = null,
    string? FailureReason = null,
    long RowVersion = 0);

public sealed record Plan(
    string Id,
    string TaskRunId,
    int Version,
    string Goal,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SupersededAt = null,
    string? ReasonForRevision = null,
    int SegmentNumber = 1,
    bool IsFinalSegment = true,
    string? SegmentGoal = null,
    string? NextPlanningHint = null,
    string? ProgressSnapshotJson = null,
    string? Fingerprint = null);

public sealed record PlanStep(
    string Id,
    string PlanId,
    int Sequence,
    string Title,
    string Objective,
    string SuccessCriteriaJson,
    PlanStepStatus Status,
    string AssignedRole = "Agent",
    int AttemptCount = 0,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? FinishedAt = null,
    string? LastError = null,
    string? ResultSummary = null,
    string? EvidenceJson = null,
    PlanStepKind StepKind = PlanStepKind.Generic,
    string? MetadataJson = null);

public sealed record TaskArtifact(
    string Id,
    string TaskRunId,
    string ArtifactType,
    string CanonicalPath,
    string MetadataJson,
    bool IsCurrent,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
