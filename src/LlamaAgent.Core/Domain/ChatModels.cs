namespace LlamaAgent.Core.Domain;

public enum MessageRole
{
    System,
    User,
    Assistant,
    Tool,
    Internal
}

public sealed record ChatThread(
    string TaskRunId,
    string SessionId,
    string Title,
    DateTimeOffset CreatedAt);

public sealed record StoredMessage(
    string Id,
    string TaskRunId,
    string SessionId,
    long Sequence,
    MessageRole Role,
    string Content,
    int? TokenCount,
    DateTimeOffset CreatedAt,
    string? ToolCallId = null);

public sealed record LlmStreamChunk(
    string ContentDelta,
    bool IsCompleted,
    string? FinishReason = null,
    int? PromptTokens = null,
    int? CompletionTokens = null);
