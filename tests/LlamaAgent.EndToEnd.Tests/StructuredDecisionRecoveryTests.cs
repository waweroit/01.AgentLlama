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

public sealed class StructuredDecisionRecoveryTests
{
    [Fact]
    public async Task InvalidDecisionAndRepairs_DoNotFailTask_WhenNextRoundIsValid()
    {
        var root = CreateRoot();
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

            var settings = CreateSettings();
            settings.Agent.StructuredDecisionRepairAttempts = 2;
            settings.Agent.MaxInvalidStructuredDecisionRounds = 3;
            var stateStore = new SqliteAgentStateStore(databasePath);
            var llm = new RecoveringDecisionLlm();
            var coordinator = CreateCoordinator(
                stateStore,
                llm,
                promptDirectory,
                settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Structured recovery",
                "complete after repairing invalid JSON",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(5, llm.CallCount);
            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Single(finalState.Steps);
            Assert.Equal(PlanStepStatus.Completed, finalState.Steps[0].Status);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RepeatedInvalidDecisions_BlockStep_InsteadOfFailingTask()
    {
        var root = CreateRoot();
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

            var settings = CreateSettings();
            settings.Agent.StructuredDecisionRepairAttempts = 1;
            settings.Agent.MaxInvalidStructuredDecisionRounds = 2;
            settings.Agent.AutomaticRecoveryEnabled = false;
            var stateStore = new SqliteAgentStateStore(databasePath);
            var coordinator = CreateCoordinator(
                stateStore,
                new AlwaysInvalidDecisionLlm(),
                promptDirectory,
                settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Structured block",
                "block safely after repeated invalid JSON",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Blocked, update.TaskStatus);
            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Equal(TaskRunStatus.Blocked, finalState.Task.Status);
            Assert.Equal(PlanStepStatus.Blocked, finalState.Steps[0].Status);
            Assert.Contains("valid structured decision", finalState.Task.FailureReason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static TaskExecutionCoordinator CreateCoordinator(
        IAgentStateStore stateStore,
        ILlmAgentService llm,
        string promptDirectory,
        LlamaAgentSettings settings)
        => new(
            stateStore,
            llm,
            new EmptyMcpToolService(),
            new FixedTokenCounter(),
            new AllowPermissionService(),
            new PromptCatalog(promptDirectory),
            settings,
            new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveTerminalState(
        TaskExecutionCoordinator coordinator)
    {
        var terminal = new TaskCompletionSource<TaskExecutionUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Blocked)
            {
                terminal.TrySetResult(update);
            }
        };
        return terminal;
    }

    private static LlamaAgentSettings CreateSettings()
    {
        var settings = new LlamaAgentSettings();
        settings.Context.ContextSizeOverride = 32768;
        settings.Agent.MaxTurnsPerStep = 10;
        return settings;
    }

    private static string CreateRoot()
        => Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.StructuredDecisionTests",
            Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute the step.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return a runtime decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON and return JSON only.");
    }

    private static LlmCompletionResult PlanResult()
        => Result("""
            {
              "goal":"structured decision test",
              "planningSummary":"test",
              "steps":[
                {
                  "title":"Finish",
                  "objective":"finish without an external tool",
                  "successCriteria":["valid completion decision"]
                }
              ]
            }
            """);

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private sealed class RecoveringDecisionLlm : ILlmAgentService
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
                1 => PlanResult(),
                2 or 3 or 4 => Result("{\"message\":\"decision property is missing\"}"),
                5 => Result("""
                    {
                      "decision":"complete_task",
                      "message":"Completed after structured recovery.",
                      "stepResult":{
                        "summary":"No external tool was required.",
                        "successCriteriaMet":true,
                        "evidenceRefs":["no-tool:structured-recovery-test"]
                      },
                      "planRevision":null,
                      "memoryCandidates":[]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class AlwaysInvalidDecisionLlm : ILlmAgentService
    {
        private int _callCount;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return Task.FromResult(call == 1
                ? PlanResult()
                : Result("{\"message\":\"still no decision\"}"));
        }
    }

    private sealed class EmptyMcpToolService : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("No tool call is expected.");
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


