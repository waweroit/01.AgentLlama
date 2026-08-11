namespace LlamaAgent.Core.Domain;

public sealed record SemanticMemoryRecord(
    string Id,
    string Scope,
    string? WorkspaceKey,
    string? TaskRunId,
    string Category,
    string MemoryKey,
    string Content,
    string TagsJson,
    int Importance,
    double Confidence,
    string SourceType,
    string? SourceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ExpiresAt,
    bool IsPinned,
    bool IsActive);
