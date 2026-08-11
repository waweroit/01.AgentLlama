using System.Text.Json;
using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Requirements;

public interface IRequirementService
{
    Task<TaskRequirementContract> LoadOrExtractAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken);

    string BuildInstruction(TaskRequirementContract contract);
}

public sealed class RequirementService(
    IAgentStateStore stateStore,
    ITaskRequirementExtractor? extractor = null) : IRequirementService
{
    private readonly ITaskRequirementExtractor _extractor = extractor ?? new TaskRequirementExtractor();

    public async Task<TaskRequirementContract> LoadOrExtractAsync(
        ActiveTaskState state,
        CancellationToken cancellationToken)
    {
        var contract = await stateStore.LoadLatestTaskRequirementContractAsync(
                state.Task.Id,
                cancellationToken)
            .ConfigureAwait(false);
        if (contract is not null)
        {
            return contract;
        }

        contract = _extractor.Extract(state.Task.NormalizedGoal);
        await stateStore.SaveTaskRequirementContractAsync(
            state.Task.Id,
            contract,
            cancellationToken).ConfigureAwait(false);
        return contract;
    }

    public string BuildInstruction(TaskRequirementContract contract)
        => "TASK REQUIREMENT CONTRACT\n"
           + "This durable contract was extracted before planning and must be respected across sessions. "
           + "Literal forbidden mechanism patterns are quick checks against changed artifact contents only; semantic constraints from the original goal must be verified with objective evidence and final audit reasoning. Runtime requirements need observed or verified evidence, not self-reported claims.\n"
           + JsonSerializer.Serialize(contract, AgentJson.Options);
}

