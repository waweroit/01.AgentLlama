using System.Text.Json;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Planning;

public interface IFinalGoalAuditor
{
    Task<FinalGoalAuditResult> ParseWithRepairAsync(
        string content,
        RollingProgressSnapshot snapshot,
        CancellationToken cancellationToken);
}

public sealed class FinalGoalAuditor(
    ILlmAgentService llmAgentService,
    PromptCatalog prompts) : IFinalGoalAuditor
{
    public async Task<FinalGoalAuditResult> ParseWithRepairAsync(
        string content,
        RollingProgressSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            return AgentResponseParser.ParseFinalGoalAudit(content, snapshot);
        }
        catch (Exception firstError) when (firstError is JsonException or InvalidDataException)
        {
            var repair = new List<ChatMessage>
            {
                new("system", prompts.Read("structured-response-repair.txt")),
                new(
                    "user",
                    $"Repair this final goal audit JSON.\n"
                    + "Required schema:\n"
                    + "{\n"
                    + "  \\\"goalSatisfied\\\": true or false,\n"
                    + "  \\\"summary\\\": \\\"non-empty evidence-based summary\\\",\n"
                    + "  \\\"openIssues\\\": [\\\"remaining issue\\\"],\n"
                    + "  \\\"evidenceRefs\\\": [\\\"exact evidence IDs from the snapshot\\\"],\n"
                    + "  \\\"nextPlanningHint\\\": \\\"next stage hint or null\\\"\n"
                    + "}\n"
                    + $"Invalid response:\n{content}\nValidation error: {firstError.Message}")
            };
            var repaired = await llmAgentService.CompleteAsync(repair, [], true, cancellationToken).ConfigureAwait(false);
            return AgentResponseParser.ParseFinalGoalAudit(repaired.Content, snapshot);
        }
    }
}
