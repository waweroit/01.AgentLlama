using Microsoft.Data.Sqlite;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class ContextRolloverEndToEndTests
{
    [Fact]
    public async Task Coordinator_RollsSessionAndContinuesSameStep()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.RolloverE2E", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var promptDirectory = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(promptDirectory);
        WritePrompts(promptDirectory);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var settings = new LlamaAgentSettings();
            settings.Context.ContextSizeOverride = 1000;
            settings.Context.ReservedOutputTokens = 100;
            settings.Context.SafetyMarginTokens = 50;
            var store = new SqliteAgentStateStore(databasePath);
            var coordinator = new TaskExecutionCoordinator(
                store,
                new RolloverLlm(),
                new EmptyMcp(),
                new RolloverTokenCounter(),
                new AllowPermission(),
                new PromptCatalog(promptDirectory),
                settings,
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            var completion = new TaskCompletionSource<TaskExecutionUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.Updated += (_, update) =>
            {
                if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Blocked)
                {
                    completion.TrySetResult(update);
                }
            };

            var initial = await coordinator.StartTaskAsync("Rollover", "finish one step", workspace, CancellationToken.None);
            var final = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, final.TaskStatus);
            var state = await store.LoadActiveTaskAsync(initial.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(2, state.SessionSequence);
            Assert.Single(state.Steps);
            Assert.Equal(PlanStepStatus.Completed, state.Steps[0].Status);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM AgentSessions WHERE TaskRunId=$taskId;";
            command.Parameters.AddWithValue("$taskId", initial.Task.Id);
            Assert.Equal(2, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
            command.CommandText = "SELECT COUNT(*) FROM RollingSummaries WHERE TaskRunId=$taskId;";
            Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON.");
    }

    private sealed class RolloverLlm : ILlmAgentService
    {
        private int _calls;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            var content = call switch
            {
                1 => """
                    {"goal":"finish one step","planningSummary":"one","steps":[{"title":"Only","objective":"finish","successCriteria":["done"]}]}
                    """,
                2 => """
                    {"decision":"complete_task","message":"Done after rollover.","stepResult":{"summary":"No tool required.","successCriteriaMet":true,"evidenceRefs":["no-tool:rollover"]},"planRevision":null,"memoryCandidates":[]}
                    """,
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
            return Task.FromResult(new LlmCompletionResult(content, [], "stop", 100, 20, "{}"));
        }
    }

    private sealed class RolloverTokenCounter : ITokenCounter
    {
        private int _calls;

        public Task<int> CountChatInputTokensAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellationToken)
            => Task.FromResult(Interlocked.Increment(ref _calls) == 1 ? 800 : 100);
    }

    private sealed class EmptyMcp : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);

        public Task<McpToolResult> CallToolAsync(string stableToolName, string argumentsJson, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No tool should be called.");
    }

    private sealed class AllowPermission : IToolPermissionService
    {
        public Task<ToolPermissionDecision> RequestAsync(ToolPermissionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(ToolPermissionDecision.AllowOnce);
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


