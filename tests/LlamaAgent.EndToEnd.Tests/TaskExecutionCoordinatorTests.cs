using System.Text.Json;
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

public sealed class TaskExecutionCoordinatorTests
{
    [Fact]
    public async Task Coordinator_CompletesTwoStepTaskWithSequentialToolCall()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.E2E", Guid.NewGuid().ToString("N"));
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
            settings.Context.ContextSizeOverride = 32768;
            var stateStore = new SqliteAgentStateStore(databasePath);
            var llm = new ScriptedLlmAgentService();
            var mcp = new FakeMcpToolService();
            var coordinator = new TaskExecutionCoordinator(
                stateStore,
                llm,
                mcp,
                new FixedTokenCounter(),
                new AllowPermissionService(),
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

            var started = await coordinator.StartTaskAsync("E2E", "complete two steps", workspace, CancellationToken.None);
            var finalUpdate = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, finalUpdate.TaskStatus);
            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.All(finalState.Steps, step => Assert.Equal(PlanStepStatus.Completed, step.Status));
            Assert.Equal(1, mcp.CallCount);
            Assert.Equal(4, llm.CallCount);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Status FROM ToolCalls LIMIT 1;";
            Assert.Equal("Completed", Convert.ToString(await command.ExecuteScalarAsync()));
            command.CommandText = "SELECT COUNT(*) FROM Checkpoints WHERE TaskRunId=$taskId;";
            command.Parameters.AddWithValue("$taskId", started.Task.Id);
            var checkpoints = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(checkpoints >= 5);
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
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return a plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute one step at a time.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return tool calls or decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON.");
    }

    private sealed class ScriptedLlmAgentService : ILlmAgentService
    {
        private int _callCount;
        public int CallCount => _callCount;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return Task.FromResult(call switch
            {
                1 => Result("""
                    {
                      "goal":"complete two steps",
                      "planningSummary":"test",
                      "steps":[
                        {"title":"First","objective":"finish without tool","successCriteria":["first done"]},
                        {"title":"Second","objective":"read with tool","successCriteria":["tool evidence"]}
                      ]
                    }
                    """),
                2 => Result("""
                    {
                      "decision":"complete_step",
                      "message":"First complete.",
                      "stepResult":{"summary":"No external operation required.","successCriteriaMet":true,"evidenceRefs":["no-tool:test"]},
                      "planRevision":null,
                      "memoryCandidates":[]
                    }
                    """),
                3 => new LlmCompletionResult(
                    string.Empty,
                    [new LlmToolCall("external-call-1", "fake__read", "{\"path\":\"state.txt\"}")],
                    "tool_calls",
                    100,
                    20,
                    "{}"),
                4 => Result(CreateFinalDecision(messages)),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }

        private static string CreateFinalDecision(IReadOnlyList<ChatMessage> messages)
        {
            var toolMessage = messages.Last(message => message.Content.Contains("EvidenceId:", StringComparison.Ordinal));
            var evidenceLine = toolMessage.Content
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .First(line => line.StartsWith("EvidenceId:", StringComparison.Ordinal));
            var evidenceId = evidenceLine["EvidenceId:".Length..].Trim();
            return JsonSerializer.Serialize(new
            {
                decision = "complete_task",
                message = "Task complete.",
                stepResult = new
                {
                    summary = "Read tool succeeded.",
                    successCriteriaMet = true,
                    evidenceRefs = new[] { evidenceId }
                },
                planRevision = (object?)null,
                memoryCandidates = Array.Empty<object>()
            });
        }

        private static LlmCompletionResult Result(string content)
            => new(content, [], "stop", 100, 20, "{}");
    }

    private sealed class FakeMcpToolService : IMcpToolService
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>(
            [
                new McpToolDescriptor(
                    "fake",
                    "read",
                    "fake__read",
                    "Read state",
                    "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}}}",
                    true,
                    true)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new McpToolResult(stableToolName, "state=ok", "state=ok", false, 5));
        }
    }

    private sealed class FixedTokenCounter : ITokenCounter
    {
        public Task<int> CountChatInputTokensAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellationToken)
            => Task.FromResult(500);
    }

    private sealed class AllowPermissionService : IToolPermissionService
    {
        public Task<ToolPermissionDecision> RequestAsync(
            ToolPermissionRequest request,
            CancellationToken cancellationToken)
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


