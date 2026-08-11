using LlamaAgent.Core.Domain;

namespace LlamaAgent.Application.Steps;

public enum StepExecutionOutcomeKind
{
    StepCompleted,
    PlanRevised,
    TaskCompleted,
    PausedForUser,
    RecoverableFailure,
    WaitingForService,
    Cancelled
}

public enum StepLoopOutcome
{
    StepCompleted,
    TaskEnded
}

public sealed record StepExecutionOutcome(
    StepExecutionOutcomeKind Kind,
    string Message,
    RecoveryCause? RecoveryCause = null,
    TaskRuntimePhase RuntimePhase = TaskRuntimePhase.RunningStep);
