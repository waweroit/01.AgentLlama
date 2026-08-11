using LlamaAgent.Core.Configuration;

namespace LlamaAgent.Core.Ports;

public sealed record ServiceHealth(bool IsAvailable, string Status, string? Detail = null);

public sealed record StorageInitializationResult(
    bool IsReady,
    string DatabasePath,
    int SchemaVersion,
    string IntegrityStatus);

public interface IStorageInitializer
{
    Task<StorageInitializationResult> InitializeAsync(CancellationToken cancellationToken);
}

public interface ILlmHealthService
{
    Task<ServiceHealth> CheckAsync(CancellationToken cancellationToken);
}

public sealed record LlmServerProperties(int? ContextSize, string? ModelName, string RawJson);

public interface ILlmServerPropertiesService
{
    Task<LlmServerProperties> GetPropertiesAsync(CancellationToken cancellationToken);
}

public interface ILlmProcessManager
{
    Task EnsureStartedAsync(CancellationToken cancellationToken);
}

public interface IMcpHealthService
{
    Task<ServiceHealth> CheckAsync(CancellationToken cancellationToken);
}

public interface ILlmExecutionSettingsScope
{
    LlmSettings ActiveSettings { get; }

    IDisposable Push(LlmSettings settings);
}

public interface ITokenCounter
{
    Task<int> CountChatInputTokensAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        CancellationToken cancellationToken);
}

public sealed record ChatMessage(string Role, string Content, string? ToolCallId = null);

public sealed record ToolDefinition(string Name, string Description, string InputSchemaJson);
