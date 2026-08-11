using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Decisions;

public enum DecisionRoute
{
    Continue,
    CompleteStep,
    RevisePlan,
    Blocked,
    CompleteTask,
    FailTask
}

public interface IDecisionRouter
{
    DecisionRoute Route(AgentDecisionResponse decision);
}

public sealed class DecisionRouter : IDecisionRouter
{
    public DecisionRoute Route(AgentDecisionResponse decision)
        => decision.Decision switch
        {
            AgentControlDecision.Continue => DecisionRoute.Continue,
            AgentControlDecision.CompleteStep => DecisionRoute.CompleteStep,
            AgentControlDecision.RevisePlan => DecisionRoute.RevisePlan,
            AgentControlDecision.Blocked => DecisionRoute.Blocked,
            AgentControlDecision.CompleteTask => DecisionRoute.CompleteTask,
            AgentControlDecision.FailTask => DecisionRoute.FailTask,
            _ => DecisionRoute.Continue
        };
}
