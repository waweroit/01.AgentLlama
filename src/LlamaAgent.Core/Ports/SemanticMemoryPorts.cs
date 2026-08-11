using LlamaAgent.Core.Domain;

namespace LlamaAgent.Core.Ports;

public interface ISemanticMemoryStore
{
    Task<IReadOnlyList<SemanticMemoryRecord>> SearchAsync(
        string? scope,
        string? category,
        string? text,
        bool includeInactive,
        int limit,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SemanticMemoryRecord>> LoadContextAsync(
        string taskRunId,
        string workspaceKey,
        int limit,
        CancellationToken cancellationToken);

    Task UpdateAsync(
        string id,
        string content,
        int importance,
        bool isPinned,
        bool isActive,
        CancellationToken cancellationToken);

    Task DeleteAsync(string id, CancellationToken cancellationToken);
}
