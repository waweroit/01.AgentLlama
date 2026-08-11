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

public sealed class UnsafeToolRecoveryTests
{
    [Fact]
    public async Task Recovery_DoesNotRepeatUnknownWriteToolCall()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.UnsafeRecovery", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "planner.txt"), "plan");
        File.WriteAllText(Path.Combine(prompts, "agent-system.txt"), "agent");
        File.WriteAllText(Path.Combine(prompts, "step-executor.txt"), "step");
        File.WriteAllText(Path.Combine(prompts, "structured-response-repair.txt"), "repair");

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Unsafe recovery",
                "write once",
                workspace,
                new PlanDraft("write once", [new PlanStepDraft("Write", "write external state", ["written"])]),
                "{}",
                CancellationToken.None);
            await store.SetStepRunningAsync(state.Task.Id, state.Steps[0].Id, CancellationToken.None);
            state = (await store.LoadActiveTaskAsync(state.Task.Id, CancellationToken.None))!;
            var descriptor = new McpToolDescriptor(
                "fake",
                "write",
                "fake__write",
                "Writes external state",
                "{\"type\":\"object\"}",
                false,
                false);
            var callId = await store.RecordToolCallRequestedAsync(
                state.Task.Id,
                state.SessionId,
                state.Steps[0].Id,
                "external-write-1",
                descriptor,
                "{}",
                CancellationToken.None);
            await store.MarkToolCallDispatchedAsync(callId, CancellationToken.None);

            var mcp = new TrackingMcp(descriptor);
            var coordinator = new TaskExecutionCoordinator(
                store,
                new FailIfCalledLlm(),
                mcp,
                new FixedTokenCounter(),
                new DenyPermission(),
                new PromptCatalog(prompts),
                new LlamaAgentSettings(),
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            await coordinator.RecoverAtStartupAsync(CancellationToken.None);

            var recovered = await store.LoadActiveTaskAsync(state.Task.Id, CancellationToken.None);
            Assert.NotNull(recovered);
            Assert.Equal(TaskRunStatus.Paused, recovered.Task.Status);
            Assert.Equal(2, recovered.SessionSequence);
            Assert.Equal(0, mcp.CallCount);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Status FROM ToolCalls WHERE Id=$id;";
            command.Parameters.AddWithValue("$id", callId);
            Assert.Equal("UnknownAfterRestart", Convert.ToString(await command.ExecuteScalarAsync()));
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

    private sealed class TrackingMcp(McpToolDescriptor descriptor) : IMcpToolService
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([descriptor]);

        public Task<McpToolResult> CallToolAsync(string stableToolName, string argumentsJson, CancellationToken cancellationToken)
        {
            CallCount++;
            throw new InvalidOperationException("Unsafe write must not be retried.");
        }
    }

    private sealed class FailIfCalledLlm : ILlmAgentService
    {
        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("LLM should not be called for blocked unsafe recovery.");
    }

    private sealed class FixedTokenCounter : ITokenCounter
    {
        public Task<int> CountChatInputTokensAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellationToken)
            => Task.FromResult(100);
    }

    private sealed class DenyPermission : IToolPermissionService
    {
        public Task<ToolPermissionDecision> RequestAsync(ToolPermissionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(ToolPermissionDecision.Deny);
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


