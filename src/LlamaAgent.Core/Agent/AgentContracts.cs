using System.Text.Json;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Core.Agent;

public enum AgentControlDecision
{
    Continue,
    CompleteStep,
    RevisePlan,
    Blocked,
    CompleteTask,
    FailTask
}

public sealed record PlanStepDraft(
    string Title,
    string Objective,
    IReadOnlyList<string> SuccessCriteria,
    PlanStepKind Kind = PlanStepKind.Generic,
    IReadOnlyList<string>? AllowedToolPhases = null);

public sealed record PlanDraft(
    string Goal,
    IReadOnlyList<PlanStepDraft> Steps,
    string? PlanningSummary = null,
    string? SegmentGoal = null,
    bool IsFinalSegment = true,
    string? NextPlanningHint = null,
    int SegmentNumber = 1,
    string? ProgressSnapshotJson = null,
    string? Fingerprint = null);

public sealed record PlanSegmentHistory(
    Plan Plan,
    IReadOnlyList<PlanStep> Steps);

public sealed record FinalGoalAuditResult(
    bool GoalSatisfied,
    string Summary,
    IReadOnlyList<string> OpenIssues,
    IReadOnlyList<string> EvidenceRefs,
    string? NextPlanningHint = null);

public enum EvidenceTrustLevel
{
    Informational,
    SelfReported,
    Observed,
    Verified
}

public sealed record RequiredArtifact(
    string Id,
    string Description,
    string? PathHint = null);

public sealed record BehaviorRequirement(
    string Id,
    string Description);

public sealed record ForbiddenMechanism(
    string Id,
    string Description,
    IReadOnlyList<string> MatchPatterns);

public sealed record RuntimeAssertion(
    string Id,
    string Description,
    EvidenceTrustLevel MinimumTrustLevel = EvidenceTrustLevel.Observed);

public sealed record RequiredEvidence(
    string Id,
    string Description,
    EvidenceTrustLevel MinimumTrustLevel);

public sealed record TaskRequirementContract(
    IReadOnlyList<RequiredArtifact> RequiredArtifacts,
    IReadOnlyList<BehaviorRequirement> RequiredBehaviors,
    IReadOnlyList<ForbiddenMechanism> ForbiddenMechanisms,
    IReadOnlyList<RuntimeAssertion> RuntimeAssertions,
    IReadOnlyList<RequiredEvidence> RequiredEvidence,
    IReadOnlyList<string> RequiredFinalReportFields);

public sealed record EvidenceItem(
    string Id,
    string Kind,
    string Summary,
    EvidenceTrustLevel TrustLevel,
    string? StepId = null,
    string? ToolName = null,
    DateTimeOffset? ObservedAt = null);

public sealed record RequirementViolation(
    string RequirementId,
    string Description,
    string? EvidenceRef = null);

public sealed record DependencyApiFacts(
    string PackageId,
    string PackageVersion,
    IReadOnlyList<string> VerifiedTypes,
    IReadOnlyList<string> VerifiedMembers,
    IReadOnlyList<string> EvidenceRefs);

public sealed record PackageResearchFinding(
    string PackageId,
    string? PackageVersion,
    string Summary,
    IReadOnlyList<string> EvidenceRefs);

public sealed record RejectedArtifact(
    string ArtifactType,
    string CanonicalPath,
    string Reason,
    string? EvidenceRef = null);

public sealed record RejectedStrategy(
    string Fingerprint,
    string Reason,
    IReadOnlyList<string> EvidenceRefs);

public sealed record EvidenceLedger(
    EvidenceItem? LatestSuccessfulBuild,
    EvidenceItem? LatestBuildFailure,
    EvidenceItem? CurrentSourceRevision,
    EvidenceItem? LatestRuntimeObservation,
    EvidenceItem? LatestRuntimeFailure,
    IReadOnlyList<DependencyApiFacts> VerifiedApiFacts,
    IReadOnlyList<PackageResearchFinding> PackageResearchFindings,
    IReadOnlyList<RequirementViolation> RequirementViolations,
    IReadOnlyList<RejectedArtifact> RejectedArtifacts,
    IReadOnlyList<RejectedStrategy> RejectedStrategies,
    IReadOnlyList<string> OpenIssues,
    IReadOnlyList<string> KnownEvidenceIds);

public sealed record ConstraintValidationResult(
    bool Accepted,
    IReadOnlyList<RequirementViolation> Violations,
    string Message);

public sealed record ToolExecutionResult(
    string ToolName,
    string ArgumentsJson,
    string ResultForContext,
    bool IsError,
    string? EvidenceRef = null);

public enum ToolResponseFormat
{
    Concise,
    Detailed
}

public sealed record StepResult(
    string Summary,
    bool SuccessCriteriaMet,
    IReadOnlyList<string> EvidenceRefs);

public sealed record BlockerReport(
    string Type,
    IReadOnlyList<string> EvidenceRefs,
    IReadOnlyList<string> AttemptedAlternatives);

public sealed record MemoryCandidate(
    string Scope,
    string Category,
    string MemoryKey,
    string Content,
    IReadOnlyList<string> Tags,
    int Importance,
    double Confidence);

public sealed record AgentDecisionResponse(
    AgentControlDecision Decision,
    string Message,
    StepResult? StepResult,
    PlanDraft? PlanRevision,
    IReadOnlyList<MemoryCandidate> MemoryCandidates,
    BlockerReport? Blocker = null);

public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

public sealed record LlmCompletionResult(
    string Content,
    IReadOnlyList<LlmToolCall> ToolCalls,
    string? FinishReason,
    int? PromptTokens,
    int? CompletionTokens,
    string RawResponse);

public enum LlmCallPurpose
{
    General,
    GoalNormalization,
    Planner,
    Executor,
    StructuredRepair,
    FinalAudit,
    Chat
}

public interface ILlmAgentService
{
    Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        CancellationToken cancellationToken);

    Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        LlmCallPurpose purpose,
        CancellationToken cancellationToken)
        => CompleteAsync(messages, tools, requireJsonObject, cancellationToken);
}

public enum McpToolSideEffect
{
    Unknown,
    None,
    LocalWrite,
    ExternalWrite,
    Destructive
}

public enum McpToolCost
{
    Low,
    Medium,
    High
}

public enum McpToolLatency
{
    Low,
    Medium,
    High
}

public sealed record McpToolDescriptor(
    string ServerName,
    string ExternalName,
    string StableName,
    string Description,
    string InputSchemaJson,
    bool IsReadOnly,
    bool IsIdempotent,
    IReadOnlyList<string>? Capabilities = null,
    McpToolSideEffect SideEffect = McpToolSideEffect.Unknown,
    McpToolCost Cost = McpToolCost.Medium,
    McpToolLatency Latency = McpToolLatency.Medium)
{
    public IReadOnlyList<string> EffectiveCapabilities => Capabilities ?? [];
}

public sealed record McpToolResult(
    string StableToolName,
    string FullResult,
    string ResultForContext,
    bool IsError,
    long DurationMilliseconds);

public sealed record RecoverableToolCall(
    string Id,
    string TaskRunId,
    string SessionId,
    string StepId,
    string ExternalCallId,
    string StableToolName,
    string ArgumentsJson,
    bool IsReadOnly,
    bool IsIdempotent);

public sealed record ToolAttemptSummary(
    string Id,
    string? StepId,
    string ToolName,
    string ArgumentsJson,
    string Status,
    string? Error,
    string ArtifactValidation = "Accepted",
    string? ResultSummary = null);

public interface IMcpToolService
{
    Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken);
    Task<McpToolResult> CallToolAsync(
        string stableToolName,
        string argumentsJson,
        CancellationToken cancellationToken);
}

public sealed record McpServerCatalogSnapshot(
    string ServerName,
    string ServerUrl,
    string ToolsJson);

public interface IMcpCatalogSnapshotProvider
{
    Task<IReadOnlyList<McpServerCatalogSnapshot>> GetCatalogSnapshotsAsync(
        CancellationToken cancellationToken);
}

public sealed record ActiveTaskState(
    TaskRun Task,
    Plan Plan,
    IReadOnlyList<PlanStep> Steps,
    string SessionId,
    int SessionSequence,
    IReadOnlyList<StoredMessage> RecentMessages);

public interface IAgentStateStore
{
    Task<ActiveTaskState> CreateTaskWithPlanAsync(
        string title,
        string originalGoal,
        string workspacePath,
        PlanDraft plan,
        string settingsJson,
        CancellationToken cancellationToken,
        string? normalizedGoal = null);

    Task<ActiveTaskState?> LoadActiveTaskAsync(string taskRunId, CancellationToken cancellationToken);
    Task SaveTaskRequirementContractAsync(
        string taskRunId,
        TaskRequirementContract contract,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task<TaskRequirementContract?> LoadLatestTaskRequirementContractAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<TaskRequirementContract?>(null);
    Task<IReadOnlyList<string>> LoadKnownEvidenceIdsAsync(
        string taskRunId,
        string stepId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<string>>([]);
    Task<IReadOnlyList<TaskRun>> ListTasksAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<PlanSegmentHistory>> LoadPlanHistoryAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<PlanSegmentHistory>>([]);
    Task<IReadOnlyList<RollingToolOutcome>> LoadToolOutcomesAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<RollingToolOutcome>>([]);
    Task<IReadOnlyList<ToolAttemptSummary>> LoadToolAttemptsAsync(
        string taskRunId,
        string stepId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ToolAttemptSummary>>([]);
    Task<IReadOnlyList<ToolAttemptSummary>> LoadTaskToolAttemptsAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ToolAttemptSummary>>([]);
    Task<IReadOnlyList<TaskArtifact>> LoadCurrentArtifactsAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TaskArtifact>>([]);
    Task UpsertTaskArtifactAsync(
        TaskArtifact artifact,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task InitializeTaskExecutionBudgetAsync(
        string taskRunId,
        int initialLlmCalls,
        int initialToolCalls,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task ResetTaskExecutionLimitsAsync(
        string taskRunId,
        string? stepId,
        CancellationToken cancellationToken)
        => InitializeTaskExecutionBudgetAsync(taskRunId, 0, 0, cancellationToken);
    Task<int> CountToolCallsInSessionAsync(
        string taskRunId,
        string sessionId,
        string stepId,
        CancellationToken cancellationToken)
        => Task.FromResult(0);
    Task<TaskExecutionBudgetSnapshot> TryConsumeTaskExecutionBudgetAsync(
        string taskRunId,
        TaskExecutionBudgetKind kind,
        int maximumCount,
        int maximumDurationMinutes,
        CancellationToken cancellationToken)
        => Task.FromResult(new TaskExecutionBudgetSnapshot(
            true,
            null,
            null,
            kind == TaskExecutionBudgetKind.LlmCall ? 1 : 0,
            kind == TaskExecutionBudgetKind.ToolCall ? 1 : 0,
            0,
            null,
            null));
    Task<RecoveryProgressRegistration> RegisterRecoveryAttemptAsync(
        string taskRunId,
        string progressFingerprint,
        CancellationToken cancellationToken)
        => Task.FromResult(new RecoveryProgressRegistration(1, true, progressFingerprint));
    Task<ContextRolloverRegistration> RegisterContextRolloverAsync(
        string taskRunId,
        string planId,
        string stepId,
        string progressFingerprint,
        int inputTokens,
        CancellationToken cancellationToken)
        => Task.FromResult(new ContextRolloverRegistration(1, true, progressFingerprint, inputTokens));
    Task<string?> LoadTaskSettingsSnapshotJsonAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);
    Task<TaskReviewRequest> CreateTaskReviewRequestAsync(
        string taskRunId,
        string? stepId,
        string reasonCode,
        string summary,
        TaskReviewAction recommendedAction,
        IReadOnlyList<TaskReviewAction> availableActions,
        bool requiredInput,
        CancellationToken cancellationToken)
        => Task.FromResult(new TaskReviewRequest(
            "review-" + Guid.NewGuid().ToString("N"),
            taskRunId,
            stepId,
            reasonCode,
            summary,
            recommendedAction,
            availableActions,
            requiredInput,
            "Open",
            DateTimeOffset.UtcNow));
    Task<TaskReviewRequest?> LoadOpenTaskReviewRequestAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<TaskReviewRequest?>(null);
    Task<TaskReviewResponse> ResolveTaskReviewRequestAsync(
        string reviewRequestId,
        string taskRunId,
        TaskReviewAction selectedAction,
        string userMessage,
        CancellationToken cancellationToken)
        => Task.FromResult(new TaskReviewResponse(
            "review-response-" + Guid.NewGuid().ToString("N"),
            reviewRequestId,
            taskRunId,
            selectedAction,
            userMessage,
            DateTimeOffset.UtcNow));
    Task AppendTaskRuntimeEventAsync(
        string taskRunId,
        string eventType,
        string eventJson,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task<IReadOnlyList<string>> LoadTaskRuntimeEventJsonAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<string>>([]);
    Task SetTaskStatusAsync(string taskRunId, TaskRunStatus status, string? failureReason, CancellationToken cancellationToken);
    Task SetTaskRuntimePhaseAsync(
        string taskRunId,
        TaskRuntimePhase phase,
        string? failureReason,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task SetStepRunningAsync(string taskRunId, string stepId, CancellationToken cancellationToken);
    Task CompleteStepAsync(
        string taskRunId,
        string stepId,
        StepResult result,
        IReadOnlyList<MemoryCandidate> memories,
        CancellationToken cancellationToken);
    Task BlockStepAsync(string taskRunId, string stepId, string reason, CancellationToken cancellationToken);
    Task<ActiveTaskState> RevisePlanAsync(
        string taskRunId,
        PlanDraft revisedPlan,
        string reason,
        CancellationToken cancellationToken);
    Task<ActiveTaskState> RolloverSessionAsync(
        string taskRunId,
        string continuationPacketJson,
        string rollingSummaryJson,
        int finalContextTokens,
        CancellationToken cancellationToken);
    Task<ActiveTaskState> RolloverSessionAsync(
        string taskRunId,
        string continuationPacketJson,
        string rollingSummaryJson,
        int finalContextTokens,
        string rolloverReason,
        CancellationToken cancellationToken)
        => RolloverSessionAsync(
            taskRunId,
            continuationPacketJson,
            rollingSummaryJson,
            finalContextTokens,
            cancellationToken);
    Task<StoredMessage> AppendAgentMessageAsync(
        string taskRunId,
        string sessionId,
        MessageRole role,
        string content,
        string? toolCallsJson,
        int? tokenCount,
        CancellationToken cancellationToken);
    Task<string> RecordToolCallRequestedAsync(
        string taskRunId,
        string sessionId,
        string stepId,
        string externalCallId,
        McpToolDescriptor tool,
        string argumentsJson,
        CancellationToken cancellationToken);
    Task MarkToolCallDispatchedAsync(string toolCallId, CancellationToken cancellationToken);
    Task CompleteToolCallAsync(
        string toolCallId,
        McpToolResult result,
        CancellationToken cancellationToken);
    Task SetToolEvidenceTrustLevelAsync(
        string toolCallId,
        EvidenceTrustLevel trustLevel,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task RecordToolArtifactValidationAsync(
        string toolCallId,
        ConstraintValidationResult validation,
        CancellationToken cancellationToken)
        => Task.CompletedTask;
    Task FailToolCallAsync(string toolCallId, string error, CancellationToken cancellationToken);
    Task<IReadOnlyList<RecoverableToolCall>> PrepareRecoveryAsync(
        string taskRunId,
        CancellationToken cancellationToken);
    Task<ActiveTaskState> StartRecoverySessionAsync(
        string taskRunId,
        string recoveryStateJson,
        CancellationToken cancellationToken);
    Task SaveMcpServerSnapshotsAsync(
        string sessionId,
        IReadOnlyList<McpServerCatalogSnapshot> snapshots,
        CancellationToken cancellationToken);
    Task CreateCheckpointAsync(
        string taskRunId,
        string sessionId,
        string planId,
        string? stepId,
        CheckpointKind kind,
        object state,
        int contextTokenCount,
        string? lastToolCallId,
        CancellationToken cancellationToken);
}

public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };
}


