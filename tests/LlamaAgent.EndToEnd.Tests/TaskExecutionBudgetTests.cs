using LlamaAgent.Application.Runtime;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;
using LlamaAgent.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class TaskExecutionBudgetTests
{
    [Fact]
    public async Task BudgetedLlmService_StopsBeforeDispatchAfterWholeTaskLimit()
    {
        var fixture = await BudgetFixture.CreateAsync();
        try
        {
            var settings = new LlamaAgentSettings();
            settings.Agent.MaxTaskLlmCalls = 1;
            settings.Agent.MaxTaskDurationMinutes = 180;
            var inner = new CountingLlmService();
            var budgeted = new BudgetedLlmAgentService(inner, fixture.Store, settings);

            using var scope = TaskExecutionBudgetScope.BeginTask(fixture.State.Task.Id);
            await budgeted.CompleteAsync([new ChatMessage("user", "first")], [], true, CancellationToken.None);
            var error = await Assert.ThrowsAsync<TaskExecutionBudgetExceededException>(() =>
                budgeted.CompleteAsync([new ChatMessage("user", "second")], [], true, CancellationToken.None));

            Assert.Equal(1, inner.CallCount);
            Assert.Equal(TaskExecutionBudgetKind.LlmCall, error.Snapshot.ExceededKind);
            Assert.Equal(1, error.Snapshot.LlmCalls);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public async Task BudgetedMcpService_StopsBeforeDispatchAfterWholeTaskLimit()
    {
        var fixture = await BudgetFixture.CreateAsync();
        try
        {
            var settings = new LlamaAgentSettings();
            settings.Agent.MaxTaskToolCalls = 1;
            settings.Agent.MaxTaskDurationMinutes = 180;
            var inner = new CountingMcpService();
            var budgeted = new BudgetedMcpToolService(inner, fixture.Store, settings);

            using var scope = TaskExecutionBudgetScope.BeginTask(fixture.State.Task.Id);
            await budgeted.CallToolAsync("fake__read", "{}", CancellationToken.None);
            var error = await Assert.ThrowsAsync<TaskExecutionBudgetExceededException>(() =>
                budgeted.CallToolAsync("fake__read", "{}", CancellationToken.None));

            Assert.Equal(1, inner.CallCount);
            Assert.Equal(TaskExecutionBudgetKind.ToolCall, error.Snapshot.ExceededKind);
            Assert.Equal(1, error.Snapshot.ToolCalls);
        }
        finally
        {
            fixture.Dispose();
        }
    }

    [Fact]
    public void DefaultEfficiencyBudgets_MatchConfiguredStartingPoint()
    {
        var settings = new LlamaAgentSettings();

        Assert.Equal(20, settings.Agent.MaxTurnsPerStep);
        Assert.Equal(25, settings.Agent.MaxCumulativeToolCallsPerStep);
        Assert.Equal(10, settings.Agent.MaxStepAttempts);
        Assert.Equal(5, settings.Agent.RollingHorizonMaxSteps);
        Assert.Equal(12, settings.Agent.RollingHorizonMaxSegments);
        Assert.Equal(10, settings.Agent.RollingHorizonRepeatedSegmentLimit);
        Assert.Equal(2, settings.Agent.AutomaticRecoveryReplanAfterAttempts);
        Assert.Equal(2, settings.Agent.AutomaticRecoveryRepeatedPlanLimit);
        Assert.Equal(150, settings.Agent.MaxTaskLlmCalls);
        Assert.Equal(250, settings.Agent.MaxTaskToolCalls);
        Assert.Equal(5, settings.Agent.MaxRecoveryAttemptsWithoutProgress);
        Assert.Equal(180, settings.Agent.MaxTaskDurationMinutes);
        Assert.Equal(0.3, settings.Llm.SamplingProfiles.Planner.Temperature);
        Assert.Equal(0.9, settings.Llm.SamplingProfiles.Planner.TopP);
        Assert.Equal(0.15, settings.Llm.SamplingProfiles.Executor.Temperature);
        Assert.Equal(0.8, settings.Llm.SamplingProfiles.Executor.TopP);
        Assert.Equal(0.0, settings.Llm.SamplingProfiles.StructuredRepair.Temperature);
        Assert.Equal(0.7, settings.Llm.SamplingProfiles.StructuredRepair.TopP);
        Assert.Equal(0.1, settings.Llm.SamplingProfiles.FinalAudit.Temperature);
        Assert.Equal(0.8, settings.Llm.SamplingProfiles.FinalAudit.TopP);
        Assert.Equal(0.5, settings.Llm.SamplingProfiles.Chat.Temperature);
        Assert.Equal(0.9, settings.Llm.SamplingProfiles.Chat.TopP);
    }

    [Fact]
    public async Task PurposeBoundLlmService_ForwardsConfiguredCallPurpose()
    {
        var inner = new CountingLlmService();
        var planner = new PurposeBoundLlmAgentService(inner, LlmCallPurpose.Planner);

        await planner.CompleteAsync(
            [new ChatMessage("user", "plan")],
            [],
            requireJsonObject: true,
            CancellationToken.None);

        Assert.Equal(LlmCallPurpose.Planner, inner.LastPurpose);
    }

    private sealed class CountingLlmService : ILlmAgentService
    {
        public int CallCount { get; private set; }
        public LlmCallPurpose LastPurpose { get; private set; } = LlmCallPurpose.General;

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
            CallCount++;
            LastPurpose = purpose;
            return Task.FromResult(new LlmCompletionResult("{}", [], "stop", 1, 1, "{}"));
        }
    }

    private sealed class CountingMcpService : IMcpToolService
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new McpToolResult(stableToolName, "ok", "ok", false, 1));
        }
    }

    private sealed class BudgetFixture(
        string root,
        SqliteAgentStateStore store,
        ActiveTaskState state) : IDisposable
    {
        public SqliteAgentStateStore Store { get; } = store;
        public ActiveTaskState State { get; } = state;

        public static async Task<BudgetFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.BudgetWrapperTests", Guid.NewGuid().ToString("N"));
            var databasePath = Path.Combine(root, "data", "agent.db");
            var workspace = Path.Combine(root, "workspace");
            Directory.CreateDirectory(workspace);
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Budget wrapper",
                "exercise budget wrapper",
                workspace,
                new PlanDraft(
                    "exercise budget wrapper",
                    [new PlanStepDraft("Run", "Run once", ["one call"])]),
                "{}",
                CancellationToken.None);
            await store.InitializeTaskExecutionBudgetAsync(state.Task.Id, 0, 0, CancellationToken.None);
            return new BudgetFixture(root, store, state);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
