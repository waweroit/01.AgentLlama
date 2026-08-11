using LlamaAgent.Core.Ports;

namespace LlamaAgent.Core.Agent;

/// <summary>
/// Produces a llama.cpp-compatible chat sequence. Some model templates allow
/// multiple system messages, but Qwen-family templates require a single system
/// message at the beginning. The application also does not use assistant
/// prefill, therefore a request must not end with an assistant turn.
/// </summary>
public static class LlmConversationNormalizer
{
    public const string DefaultContinuationInstruction =
        "Continue from the persisted conversation state. Follow the latest task instruction. "
        + "Use an available tool when external evidence is required; otherwise return the required structured decision JSON.";

    public static IReadOnlyList<ChatMessage> NormalizeForRequest(
        IReadOnlyList<ChatMessage> messages,
        string? continuationInstruction = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var validMessages = messages
            .Where(message => !string.IsNullOrWhiteSpace(message.Role)
                              && !string.IsNullOrWhiteSpace(message.Content))
            .ToList();

        if (validMessages.Count == 0)
        {
            return validMessages;
        }

        var normalized = NormalizeSystemMessages(validMessages);
        if (string.Equals(normalized[^1].Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            normalized.Add(new ChatMessage(
                "user",
                string.IsNullOrWhiteSpace(continuationInstruction)
                    ? DefaultContinuationInstruction
                    : continuationInstruction.Trim()));
        }

        return normalized;
    }

    public static IReadOnlyList<ChatMessage> NormalizeForRequestWithoutSystemRole(
        IReadOnlyList<ChatMessage> messages,
        string? continuationInstruction = null)
    {
        var normalized = NormalizeForRequest(messages, continuationInstruction).ToList();
        if (normalized.Count == 0
            || !string.Equals(normalized[0].Role, "system", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        var systemInstruction = normalized[0].Content.Trim();
        normalized.RemoveAt(0);
        if (systemInstruction.Length == 0)
        {
            return normalized;
        }

        var firstUserIndex = normalized.FindIndex(message =>
            string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase));
        var bridgedInstruction = "SYSTEM INSTRUCTIONS\n"
                                 + systemInstruction
                                 + "\n\nUSER REQUEST\n";
        if (firstUserIndex >= 0)
        {
            var firstUser = normalized[firstUserIndex];
            normalized[firstUserIndex] = firstUser with
            {
                Content = bridgedInstruction + firstUser.Content
            };
        }
        else
        {
            normalized.Insert(0, new ChatMessage("user", bridgedInstruction.TrimEnd()));
        }

        return normalized;
    }

    private static List<ChatMessage> NormalizeSystemMessages(IReadOnlyList<ChatMessage> messages)
    {
        var systemMessages = messages
            .Where(message => string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(message => message.Content.Trim())
            .Where(content => content.Length > 0)
            .ToArray();
        if (systemMessages.Length == 0)
        {
            return messages.ToList();
        }

        var normalized = new List<ChatMessage>(messages.Count - systemMessages.Length + 1)
        {
            new("system", string.Join("\n\n", systemMessages))
        };
        normalized.AddRange(messages.Where(message =>
            !string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase)));
        return normalized;
    }

    public static int CountTrailingAssistantMessages(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var count = 0;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (!string.Equals(messages[index].Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            count++;
        }
        return count;
    }
}
