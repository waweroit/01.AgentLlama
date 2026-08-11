using System.Text.Json;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class GoalNormalizationTests
{
    [Fact]
    public async Task NormalizeAsync_UsesLlmForNonEnglishGoalAndPreservesProtectedLiterals()
    {
        var promptDirectory = CreatePromptDirectory();
        try
        {
            const string original = "Utwórz aplikację .NET 10 w C:\\Temp\\App i nie używaj `ManagementObjectSearcher`.";
            const string normalized = "Create a .NET 10 application in C:\\Temp\\App and do not use `ManagementObjectSearcher`.";
            var llm = new RecordingLlmAgentService(
                JsonSerializer.Serialize(new { normalizedGoal = normalized }));
            var service = new GoalNormalizationService(
                llm,
                new PromptCatalog(promptDirectory),
                new NullLogger());

            var result = await service.NormalizeAsync(original, CancellationToken.None);

            Assert.Equal(normalized, result);
            Assert.Equal([LlmCallPurpose.GoalNormalization], llm.Purposes);
        }
        finally
        {
            Directory.Delete(promptDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task NormalizeAsync_RepairsResponseThatDropsProtectedLiteral()
    {
        var promptDirectory = CreatePromptDirectory();
        try
        {
            const string original = "Utwórz projekt .NET 10 w C:\\Temp\\Agent i zachowaj `TSLA`.";
            const string normalized = "Create a .NET 10 project in C:\\Temp\\Agent and preserve `TSLA`.";
            var llm = new RecordingLlmAgentService(
                JsonSerializer.Serialize(new { normalizedGoal = "Create a project." }),
                JsonSerializer.Serialize(new { normalizedGoal = normalized }));
            var service = new GoalNormalizationService(
                llm,
                new PromptCatalog(promptDirectory),
                new NullLogger());

            var result = await service.NormalizeAsync(original, CancellationToken.None);

            Assert.Equal(normalized, result);
            Assert.Equal(
                [LlmCallPurpose.GoalNormalization, LlmCallPurpose.StructuredRepair],
                llm.Purposes);
        }
        finally
        {
            Directory.Delete(promptDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task NormalizeAsync_NormalizesEnglishGoalThroughTheSameCanonicalPipeline()
    {
        var promptDirectory = CreatePromptDirectory();
        try
        {
            const string goal = "Build the project and run the tests.";
            var llm = new RecordingLlmAgentService(
                JsonSerializer.Serialize(new { normalizedGoal = goal }));
            var service = new GoalNormalizationService(
                llm,
                new PromptCatalog(promptDirectory),
                new NullLogger());

            var result = await service.NormalizeAsync(goal, CancellationToken.None);

            Assert.Equal(goal, result);
            Assert.Equal([LlmCallPurpose.GoalNormalization], llm.Purposes);
        }
        finally
        {
            Directory.Delete(promptDirectory, recursive: true);
        }
    }

    private static string CreatePromptDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "llama-agent-normalizer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "goal-normalizer.txt"),
            "Return JSON with normalizedGoal in canonical English and preserve protected literals.");
        return directory;
    }

    private sealed class RecordingLlmAgentService(params string[] responses) : ILlmAgentService
    {
        private readonly Queue<string> _responses = new(responses);

        public List<LlmCallPurpose> Purposes { get; } = [];

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
            => CompleteAsync(
                messages,
                tools,
                requireJsonObject,
                LlmCallPurpose.General,
                cancellationToken);

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            LlmCallPurpose purpose,
            CancellationToken cancellationToken)
        {
            Purposes.Add(purpose);
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("The LLM must not be called for this test case.");
            }

            var content = _responses.Dequeue();
            return Task.FromResult(new LlmCompletionResult(
                content,
                [],
                "stop",
                null,
                null,
                content));
        }
    }

    private sealed class NullLogger : IAppLogger
    {
        public ValueTask WriteAsync(
            AppLogLevel level,
            string category,
            string message,
            Exception? exception = null,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}

