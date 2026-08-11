using System.Text.Json;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Runtime;

public interface IContextWindowManager
{
    List<ChatMessage> CompressContextMessages(
        IReadOnlyList<ChatMessage> messages,
        int recentMessageCount);

    IReadOnlyList<ContinuationMessage> BuildBoundedRecentMessages(
        IReadOnlyList<ChatMessage> messages);

    string SerializeBoundedContinuationPacket(
        object primaryPacket,
        object compactPacket,
        string packetKind);

    Task<int> ResolveContextSizeAsync(
        ILlmAgentService llmAgentService,
        IAppLogger logger,
        CancellationToken cancellationToken);

    Task<int> CountTokensSafeAsync(
        ITokenCounter tokenCounter,
        IAppLogger logger,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        CancellationToken cancellationToken);
}

public sealed class ContextWindowManager(LlamaAgentSettings settings) : IContextWindowManager
{
    private int? _resolvedContextSize;

    public List<ChatMessage> CompressContextMessages(
        IReadOnlyList<ChatMessage> messages,
        int recentMessageCount)
    {
        if (messages.Count <= recentMessageCount + 3)
        {
            return messages.ToList();
        }

        var protectedPrefix = messages.Take(3).ToArray();
        var recent = messages.TakeLast(recentMessageCount).ToArray();
        var omittedCount = messages.Count - protectedPrefix.Length - recent.Length;
        if (omittedCount <= 0)
        {
            return messages.ToList();
        }

        var omitted = messages
            .Skip(protectedPrefix.Length)
            .Take(omittedCount)
            .Select(message =>
            {
                var content = message.Content.Length <= 600
                    ? message.Content
                    : message.Content[..600] + " [truncated]";
                return $"[{message.Role}] {content}";
            });
        var summary = "COMPRESSED PRIOR CONTEXT\n"
                      + "The following older messages were compacted by the runtime. Full versions remain in SQLite.\n"
                      + string.Join("\n---\n", omitted);

        var result = new List<ChatMessage>(protectedPrefix.Length + recent.Length + 1);
        result.AddRange(protectedPrefix);
        result.Add(new ChatMessage("system", summary));
        result.AddRange(recent);
        return result;
    }

    public IReadOnlyList<ContinuationMessage> BuildBoundedRecentMessages(
        IReadOnlyList<ChatMessage> messages)
        => messages
            .Where(message => !IsContinuationPayload(message.Content))
            .TakeLast(6)
            .Select(message => new ContinuationMessage(
                message.Role,
                TruncateForContext(message.Content, 2000)))
            .ToArray();

    public string SerializeBoundedContinuationPacket(
        object primaryPacket,
        object compactPacket,
        string packetKind)
    {
        var maximumChars = settings.Context.ContinuationPacketMaxChars;
        var primaryJson = JsonSerializer.Serialize(primaryPacket, AgentJson.Options);
        if (primaryJson.Length <= maximumChars)
        {
            return primaryJson;
        }

        var compactJson = JsonSerializer.Serialize(compactPacket, AgentJson.Options);
        if (compactJson.Length <= maximumChars)
        {
            return compactJson;
        }

        throw new InvalidDataException(
            $"The compact {packetKind} packet contains {compactJson.Length} characters and exceeds the configured limit of {maximumChars}.");
    }

    public async Task<int> ResolveContextSizeAsync(
        ILlmAgentService llmAgentService,
        IAppLogger logger,
        CancellationToken cancellationToken)
    {
        if (settings.Context.ContextSizeOverride > 0)
        {
            return settings.Context.ContextSizeOverride;
        }
        if (_resolvedContextSize is int cached)
        {
            return cached;
        }

        if (llmAgentService is ILlmServerPropertiesService propertiesService)
        {
            try
            {
                var properties = await propertiesService.GetPropertiesAsync(cancellationToken).ConfigureAwait(false);
                if (properties.ContextSize is int detected && detected > 0)
                {
                    _resolvedContextSize = detected;
                    await logger.WriteAsync(
                        AppLogLevel.Information,
                        "CONTEXT",
                        $"Detected llama-server context size: {detected} tokens.",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return detected;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
            {
                await logger.WriteAsync(
                    AppLogLevel.Warning,
                    "CONTEXT",
                    $"Could not detect llama-server context size from /props: {ex.Message}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        _resolvedContextSize = 32768;
        return _resolvedContextSize.Value;
    }

    public async Task<int> CountTokensSafeAsync(
        ITokenCounter tokenCounter,
        IAppLogger logger,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        CancellationToken cancellationToken)
    {
        try
        {
            return await tokenCounter.CountChatInputTokensAsync(messages, tools, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
        {
            var characterCount = messages.Sum(message => message.Content.Length)
                                 + tools.Sum(tool => tool.Name.Length + tool.Description.Length + tool.InputSchemaJson.Length);
            var estimate = Math.Max(1, (int)Math.Ceiling(characterCount / 3.2));
            await logger.WriteAsync(
                AppLogLevel.Warning,
                "CONTEXT",
                $"Exact token count unavailable; conservative estimate {estimate} used. {ex.Message}",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return estimate;
        }
    }

    private static bool IsContinuationPayload(string content)
        => content.StartsWith("CONTINUATION PACKET", StringComparison.OrdinalIgnoreCase)
           || content.StartsWith("RECOVERY STATE", StringComparison.OrdinalIgnoreCase)
           || content.StartsWith("CONTINUATION PACKET OMITTED", StringComparison.OrdinalIgnoreCase);

    private static string TruncateForContext(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength];
}

public sealed record ContinuationMessage(string Role, string Content);
