using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public interface IPlanResponseRepairer
{
    Task<PlanDraft> ParseWithRepairAsync(
        string content,
        int expectedSegmentNumber,
        string? progressSnapshotJson,
        string context,
        PlanningMode planningMode,
        int rollingHorizonMaxSteps,
        CancellationToken cancellationToken);
}

public sealed class PlanResponseRepairer(
    ILlmAgentService llmAgentService,
    PromptCatalog prompts,
    IPlanningService planningService) : IPlanResponseRepairer
{
    public async Task<PlanDraft> ParseWithRepairAsync(
        string content,
        int expectedSegmentNumber,
        string? progressSnapshotJson,
        string context,
        PlanningMode planningMode,
        int rollingHorizonMaxSteps,
        CancellationToken cancellationToken)
    {
        try
        {
            return Prepare(
                AgentResponseParser.ParsePlan(content),
                expectedSegmentNumber,
                progressSnapshotJson,
                planningMode,
                rollingHorizonMaxSteps);
        }
        catch (Exception firstError) when (firstError is JsonException or InvalidDataException)
        {
            var repair = new List<ChatMessage>
            {
                new("system", prompts.Read("structured-response-repair.txt")),
                new("user", $"""
                    Repair the {context}.
                    Required properties: goal, planningSummary, segmentGoal, isFinalSegment, nextPlanningHint, segmentNumber, steps[].
                    Each step requires title, objective and at least one successCriteria item.
                    Expected segmentNumber: {expectedSegmentNumber}.
                    Maximum steps in RollingHorizon mode: {rollingHorizonMaxSteps}.
                    Invalid response:
                    {content}
                    Validation error: {firstError.Message}
                    """)
            };
            var repaired = await llmAgentService.CompleteAsync(repair, [], true, cancellationToken).ConfigureAwait(false);
            return Prepare(
                AgentResponseParser.ParsePlan(repaired.Content),
                expectedSegmentNumber,
                progressSnapshotJson,
                planningMode,
                rollingHorizonMaxSteps);
        }
    }

    private PlanDraft Prepare(
        PlanDraft draft,
        int expectedSegmentNumber,
        string? progressSnapshotJson,
        PlanningMode planningMode,
        int rollingHorizonMaxSteps)
        => planningService.PreparePlanDraft(
            draft,
            expectedSegmentNumber,
            progressSnapshotJson,
            planningMode,
            rollingHorizonMaxSteps);
}
