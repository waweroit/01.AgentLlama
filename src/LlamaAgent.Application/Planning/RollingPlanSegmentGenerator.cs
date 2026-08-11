using System.Text.Json;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public interface IRollingPlanSegmentGenerator
{
    Task<PlanDraft> GenerateAsync(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        string? nextPlanningHint,
        int segmentNumber,
        CancellationToken cancellationToken);
}

public sealed class RollingPlanSegmentGenerator(
    ILlmAgentService llmAgentService,
    ITokenCounter tokenCounter,
    PromptCatalog prompts,
    LlamaAgentSettings settings,
    IAppLogger logger,
    IRequirementService requirementService,
    IPlannerCapabilitySummarizer plannerCapabilitySummarizer,
    IProgressSnapshotService progressSnapshotService,
    IContextWindowManager contextWindowManager,
    IPlanResponseRepairer planResponseRepairer) : IRollingPlanSegmentGenerator
{
    public async Task<PlanDraft> GenerateAsync(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        string? nextPlanningHint,
        int segmentNumber,
        CancellationToken cancellationToken)
    {
        var requirementContract = await requirementService.LoadOrExtractAsync(state, cancellationToken).ConfigureAwait(false);
        var capabilitySummary = await plannerCapabilitySummarizer.BuildAsync(state.Task.NormalizedGoal, cancellationToken).ConfigureAwait(false);
        var emergencyMode = false;
        var snapshotJson = progressSnapshotService.BuildPlannerSnapshotJson(snapshot, settings.Context, emergencyMode);

        List<ChatMessage> BuildRequest()
        {
            var goal = TruncateForContext(state.Task.NormalizedGoal, emergencyMode ? 4000 : 12000);
            var workspace = TruncateForContext(state.Task.WorkspacePath, 1200);
            var hint = TruncateForContext(
                nextPlanningHint ?? "No explicit hint. Infer the smallest useful next stage from open issues and completed work.",
                emergencyMode ? 1500 : 4000);
            var capabilities = emergencyMode
                ? TruncateForContext(capabilitySummary, 5000)
                : capabilitySummary;
            return
            [
                new("system", prompts.Read("planner.txt")),
                new("system", capabilities),
                new("system", requirementService.BuildInstruction(requirementContract)),
                new("system", $"""
                    Planning mode: RollingHorizon.
                    Generate segmentNumber={segmentNumber} only.
                    Use 1-3 steps for a simple next stage and no more than {settings.Agent.RollingHorizonMaxSteps} steps.
                    Do not repeat completed work from the progress snapshot.
                    Every step must create new measurable progress or verify an unresolved requirement.
                    Set isFinalSegment=true only when this segment can satisfy every remaining requirement and finish with objective verification.
                    A non-final segment must include nextPlanningHint.
                    """),
                new("user", $"""
                    ORIGINAL GOAL:
                    {goal}

                    WORKSPACE:
                    {workspace}

                    PREVIOUS PLANNER HINT:
                    {hint}

                    PROGRESS SNAPSHOT JSON:
                    {snapshotJson}

                    EVIDENCE LEDGER JSON:
                    {JsonSerializer.Serialize(snapshot.EvidenceLedger, AgentJson.Options)}
                    """)
            ];
        }

        var request = BuildRequest();
        var contextSize = await contextWindowManager.ResolveContextSizeAsync(
                llmAgentService,
                logger,
                cancellationToken)
            .ConfigureAwait(false);
        var inputBudget = Math.Max(
            1024,
            contextSize - settings.Context.ReservedOutputTokens - settings.Context.SafetyMarginTokens);
        var requestTokens = await contextWindowManager.CountTokensSafeAsync(
                tokenCounter,
                logger,
                request,
                [],
                cancellationToken)
            .ConfigureAwait(false);
        if (requestTokens > inputBudget)
        {
            emergencyMode = true;
            snapshotJson = progressSnapshotService.BuildPlannerSnapshotJson(snapshot, settings.Context, emergencyMode);
            request = BuildRequest();
            requestTokens = await contextWindowManager.CountTokensSafeAsync(
                    tokenCounter,
                    logger,
                    request,
                    [],
                    cancellationToken)
                .ConfigureAwait(false);
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "CONTEXT",
                $"Rolling planner request for task {state.Task.Id}, segment {segmentNumber} exceeded the input budget and was rebuilt in emergency compact mode ({requestTokens}/{inputBudget} tokens).",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        if (requestTokens > inputBudget)
        {
            throw new InvalidDataException(
                $"Rolling planner request remains above the safe input budget after emergency compression ({requestTokens}/{inputBudget} tokens)."
                + " Reduce PlannerEmergencySnapshotMaxChars or the planner prompt before retrying.");
        }

        LlmCompletionResult response;
        try
        {
            response = await llmAgentService.CompleteAsync(request, [], true, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (!emergencyMode && IsContextSizeFailure(ex))
        {
            emergencyMode = true;
            snapshotJson = progressSnapshotService.BuildPlannerSnapshotJson(snapshot, settings.Context, emergencyMode);
            request = BuildRequest();
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "CONTEXT",
                $"llama-server rejected the rolling planner context for task {state.Task.Id}; retrying once with the emergency snapshot.",
                ex,
                cancellationToken).ConfigureAwait(false);
            response = await llmAgentService.CompleteAsync(request, [], true, cancellationToken).ConfigureAwait(false);
        }

        return await planResponseRepairer.ParseWithRepairAsync(
                response.Content,
                segmentNumber,
                snapshotJson,
                $"rolling plan segment {segmentNumber}",
                settings.Agent.PlanningMode,
                settings.Agent.RollingHorizonMaxSteps,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsContextSizeFailure(HttpRequestException exception)
        => exception.Message.Contains("exceed_context_size", StringComparison.OrdinalIgnoreCase)
           || exception.Message.Contains("exceeds the available context size", StringComparison.OrdinalIgnoreCase)
           || exception.Message.Contains("context size", StringComparison.OrdinalIgnoreCase)
              && exception.Message.Contains("tokens", StringComparison.OrdinalIgnoreCase);

    private static string TruncateForContext(string value, int maximumLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maximumLength)
        {
            return value;
        }

        return value[..maximumLength] + " [truncated]";
    }
}

