using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public interface IFinalGoalAuditRunner
{
    Task<FinalGoalAuditResult> RunAsync(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        CancellationToken cancellationToken);
}

public sealed class FinalGoalAuditRunner(
    ILlmAgentService llmAgentService,
    ITokenCounter tokenCounter,
    PromptCatalog prompts,
    LlamaAgentSettings settings,
    IAppLogger logger,
    IRequirementService requirementService,
    IProgressSnapshotService progressSnapshotService,
    IContextWindowManager contextWindowManager,
    IFinalGoalAuditor finalGoalAuditor,
    IDeterministicFinalGoalVerifier? deterministicFinalGoalVerifier = null) : IFinalGoalAuditRunner
{
    public async Task<FinalGoalAuditResult> RunAsync(
        ActiveTaskState state,
        RollingProgressSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var requirementContract = await requirementService.LoadOrExtractAsync(state, cancellationToken).ConfigureAwait(false);
        var deterministicVerification = (deterministicFinalGoalVerifier ?? new DeterministicFinalGoalVerifier())
            .Verify(state, snapshot, requirementContract);
        if (deterministicVerification.Conclusive && deterministicVerification.Result is not null)
        {
            await logger.WriteAsync(
                AppLogLevel.Information,
                "AUDIT",
                $"Task {state.Task.Id} passed deterministic final verification without an LLM audit. {deterministicVerification.Reason}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return deterministicVerification.Result;
        }

        await logger.WriteAsync(
            AppLogLevel.Debug,
            "AUDIT",
            $"Task {state.Task.Id} requires an LLM final audit. Deterministic verification was inconclusive: {deterministicVerification.Reason}",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var emergencyMode = false;
        var snapshotJson = progressSnapshotService.BuildPlannerSnapshotJson(snapshot, settings.Context, emergencyMode);

        List<ChatMessage> BuildRequest()
            =>
            [
                new("system", prompts.Read("final-goal-audit.txt")),
                new("system", requirementService.BuildInstruction(requirementContract)),
                new("user", $"""
                    ORIGINAL GOAL:
                    {TruncateForContext(state.Task.NormalizedGoal, emergencyMode ? 4000 : 12000)}

                    WORKSPACE:
                    {TruncateForContext(state.Task.WorkspacePath, 1200)}

                    PROGRESS SNAPSHOT JSON:
                    {snapshotJson}
                    """)
            ];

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
                $"Final-audit request for task {state.Task.Id} exceeded the input budget and was rebuilt in emergency compact mode ({requestTokens}/{inputBudget} tokens).",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        if (requestTokens > inputBudget)
        {
            throw new InvalidDataException(
                $"Final-audit request remains above the safe input budget after emergency compression ({requestTokens}/{inputBudget} tokens).");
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
                $"llama-server rejected the final-audit context for task {state.Task.Id}; retrying once with the emergency snapshot.",
                ex,
                cancellationToken).ConfigureAwait(false);
            response = await llmAgentService.CompleteAsync(request, [], true, cancellationToken).ConfigureAwait(false);
        }

        return await finalGoalAuditor.ParseWithRepairAsync(response.Content, snapshot, cancellationToken)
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

