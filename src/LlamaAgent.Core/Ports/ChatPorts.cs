using LlamaAgent.Core.Domain;

namespace LlamaAgent.Core.Ports;

public interface IChatHistoryStore
{
    Task<ChatThread> GetOrCreateDefaultThreadAsync(CancellationToken cancellationToken);
    Task<ChatThread> CreateNewThreadAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredMessage>> LoadMessagesAsync(string taskRunId, CancellationToken cancellationToken);
    Task<StoredMessage> AppendMessageAsync(
        string taskRunId,
        string sessionId,
        MessageRole role,
        string content,
        int? tokenCount,
        CancellationToken cancellationToken);
}

public interface ILlmChatService
{
    IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(
        IReadOnlyList<StoredMessage> messages,
        CancellationToken cancellationToken);
}
