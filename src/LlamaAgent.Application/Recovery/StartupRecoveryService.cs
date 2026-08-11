using LlamaAgent.Core.Agent;

namespace LlamaAgent.Application.Recovery;

public interface IStartupRecoveryService
{
    Task<IReadOnlyList<RecoverableToolCall>> PrepareAsync(
        string taskRunId,
        CancellationToken cancellationToken);
}

public sealed class StartupRecoveryService(IAgentStateStore stateStore) : IStartupRecoveryService
{
    public Task<IReadOnlyList<RecoverableToolCall>> PrepareAsync(
        string taskRunId,
        CancellationToken cancellationToken)
        => stateStore.PrepareRecoveryAsync(taskRunId, cancellationToken);
}
