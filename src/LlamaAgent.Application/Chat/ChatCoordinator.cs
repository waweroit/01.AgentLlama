using System.Text;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Chat;

public sealed record ChatSnapshot(ChatThread Thread, IReadOnlyList<StoredMessage> Messages);

public sealed record ChatSendResult(StoredMessage UserMessage, StoredMessage AssistantMessage);

public sealed class ChatCoordinator(
    IChatHistoryStore historyStore,
    ILlmChatService llmChatService,
    IAppLogger logger)
{
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    public async Task<ChatSnapshot> InitializeAsync(CancellationToken cancellationToken)
    {
        var thread = await historyStore.GetOrCreateDefaultThreadAsync(cancellationToken).ConfigureAwait(false);
        var messages = await historyStore.LoadMessagesAsync(thread.TaskRunId, cancellationToken).ConfigureAwait(false);
        return new ChatSnapshot(thread, messages);
    }

    public async Task<ChatSnapshot> CreateNewSessionAsync(CancellationToken cancellationToken)
    {
        if (_sendGate.CurrentCount == 0)
        {
            throw new InvalidOperationException("Cannot create a new session while a response is being generated.");
        }

        var thread = await historyStore.CreateNewThreadAsync(cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Information,
            "UI",
            $"Created a new clean chat session {thread.SessionId}.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ChatSnapshot(thread, []);
    }

    public async Task<ChatSendResult> SendAsync(
        ChatThread thread,
        string userText,
        Func<string, Task> onAssistantDelta,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userText);
        ArgumentNullException.ThrowIfNull(onAssistantDelta);

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var userMessage = await historyStore.AppendMessageAsync(
                thread.TaskRunId,
                thread.SessionId,
                MessageRole.User,
                userText.Trim(),
                tokenCount: null,
                cancellationToken).ConfigureAwait(false);

            await logger.WriteAsync(
                AppLogLevel.Information,
                "LLM",
                $"Starting streamed chat completion for task {thread.TaskRunId}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var history = await historyStore.LoadMessagesAsync(thread.TaskRunId, cancellationToken).ConfigureAwait(false);
            var response = new StringBuilder();
            int? completionTokens = null;
            await foreach (var chunk in llmChatService.StreamChatAsync(history, cancellationToken).ConfigureAwait(false))
            {
                if (chunk.ContentDelta.Length > 0)
                {
                    response.Append(chunk.ContentDelta);
                    await onAssistantDelta(chunk.ContentDelta).ConfigureAwait(false);
                }
                completionTokens = chunk.CompletionTokens ?? completionTokens;
            }

            var assistantText = response.ToString();
            if (string.IsNullOrWhiteSpace(assistantText))
            {
                throw new InvalidDataException("llama-server returned an empty assistant response.");
            }

            var assistantMessage = await historyStore.AppendMessageAsync(
                thread.TaskRunId,
                thread.SessionId,
                MessageRole.Assistant,
                assistantText,
                completionTokens,
                cancellationToken).ConfigureAwait(false);

            await logger.WriteAsync(
                AppLogLevel.Information,
                "LLM",
                $"Streamed chat completion persisted as message {assistantMessage.Id}.",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return new ChatSendResult(userMessage, assistantMessage);
        }
        catch (OperationCanceledException)
        {
            await logger.WriteAsync(AppLogLevel.Warning, "LLM", "Chat generation cancelled.").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await logger.WriteAsync(AppLogLevel.Error, "LLM", "Chat generation failed.", ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _sendGate.Release();
        }
    }
}
