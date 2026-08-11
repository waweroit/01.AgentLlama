using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Core.Tests;

public sealed class LlmConversationNormalizerTests
{
    [Fact]
    public void NormalizeForRequest_AppendsUserContinuation_AfterAssistantTail()
    {
        var messages = new ChatMessage[]
        {
            new("system", "system"),
            new("user", "task"),
            new("assistant", "invalid response one"),
            new("assistant", "invalid response two")
        };

        var normalized = LlmConversationNormalizer.NormalizeForRequest(messages, "resume safely");

        Assert.Equal(5, normalized.Count);
        Assert.Equal("user", normalized[^1].Role);
        Assert.Equal("resume safely", normalized[^1].Content);
        Assert.Equal(2, LlmConversationNormalizer.CountTrailingAssistantMessages(messages));
        Assert.Equal(0, LlmConversationNormalizer.CountTrailingAssistantMessages(normalized));
    }

    [Fact]
    public void NormalizeForRequest_DoesNotAddDuplicate_WhenTailIsAlreadyUser()
    {
        var messages = new ChatMessage[]
        {
            new("system", "system"),
            new("assistant", "previous"),
            new("user", "continue")
        };

        var normalized = LlmConversationNormalizer.NormalizeForRequest(messages);

        Assert.Equal(messages, normalized);
    }

    [Fact]
    public void NormalizeForRequest_CollapsesSystemMessages_ToSingleLeadingSystemMessage()
    {
        var messages = new ChatMessage[]
        {
            new("user", "task"),
            new("system", "late system"),
            new("assistant", "work"),
            new("system", "another system"),
            new("tool", "tool result", "tool-1"),
            new("user", "continue")
        };

        var normalized = LlmConversationNormalizer.NormalizeForRequest(messages);

        Assert.Equal("system", normalized[0].Role);
        Assert.Equal("late system\n\nanother system", normalized[0].Content);
        Assert.Equal(["user", "assistant", "tool", "user"], normalized.Skip(1).Select(message => message.Role));
        Assert.Equal("tool-1", normalized[3].ToolCallId);
        Assert.DoesNotContain(normalized.Skip(1), message =>
            string.Equals(message.Role, "system", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void NormalizeForRequestWithoutSystemRole_BridgesSystemInstructionsIntoFirstUserMessage()
    {
        var messages = new ChatMessage[]
        {
            new("system", "planner rules"),
            new("system", "schema rules"),
            new("user", "Goal:\naaa")
        };

        var normalized = LlmConversationNormalizer.NormalizeForRequestWithoutSystemRole(messages);

        var message = Assert.Single(normalized);
        Assert.Equal("user", message.Role);
        Assert.Contains("SYSTEM INSTRUCTIONS", message.Content, StringComparison.Ordinal);
        Assert.Contains("planner rules", message.Content, StringComparison.Ordinal);
        Assert.Contains("schema rules", message.Content, StringComparison.Ordinal);
        Assert.Contains("USER REQUEST", message.Content, StringComparison.Ordinal);
        Assert.Contains("Goal:\naaa", message.Content, StringComparison.Ordinal);
    }
}
