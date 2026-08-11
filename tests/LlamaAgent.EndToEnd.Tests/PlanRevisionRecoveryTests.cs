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

public sealed class PlanRevisionRecoveryTests
{
    [Fact]
    public async Task MissingPlanRevision_IsRejectedThenCorrectedWithoutFailingTask()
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
            settings.Agent.MaxInvalidStructuredDecisionRounds = 3;
            var stateStore = new SqliteAgentStateStore(databasePath);
            var llm = new MissingThenValidRevisionLlm();
            var coordinator = CreateCoordinator(stateStore, llm, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Plan revision recovery",
                "Replace the initial step and complete the replacement",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(4, llm.CallCount);
            Assert.True(llm.ReceivedRevisionCorrectionInstruction);

            var history = await stateStore.LoadPlanHistoryAsync(started.Task.Id, CancellationToken.None);
            Assert.Equal(2, history.Count);
            Assert.Equal("Superseded", history[0].Plan.Status);
            Assert.Equal("Active", history[1].Plan.Status);
            Assert.Equal("Replacement step", Assert.Single(history[1].Steps).Title);
            Assert.Equal(PlanStepStatus.Completed, history[1].Steps[0].Status);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RepeatedMissingPlanRevision_BlocksInsteadOfFailingTask()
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
            settings.Agent.MaxInvalidStructuredDecisionRounds = 2;
            settings.Agent.AutomaticRecoveryEnabled = false;
            var stateStore = new SqliteAgentStateStore(databasePath);
            var coordinator = CreateCoordinator(
                stateStore,
                new AlwaysMissingRevisionLlm(),
                promptDirectory,
                settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Plan revision block",
                "Block safely after repeated invalid plan revisions",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Blocked, update.TaskStatus);
            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Equal(TaskRunStatus.Blocked, finalState.Task.Status);
            Assert.NotEqual(TaskRunStatus.Failed, finalState.Task.Status);
            Assert.Equal(PlanStepStatus.Blocked, finalState.Steps[0].Status);
            Assert.Contains("valid revise_plan", finalState.Task.FailureReason, StringComparison.OrdinalIgnoreCase);

            var history = await stateStore.LoadPlanHistoryAsync(started.Task.Id, CancellationToken.None);
            Assert.Single(history);
            Assert.Equal("Active", history[0].Plan.Status);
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

    private static LlamaAgentSettings CreateSettings()
    {
        var settings = new LlamaAgentSettings();
        settings.Context.ContextSizeOverride = 32768;
        settings.Agent.MaxTurnsPerStep = 10;
        settings.Agent.StructuredDecisionRepairAttempts = 1;
        return settings;
    }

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

    private static string CreateRoot()
        => Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.PlanRevisionTests",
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
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute the current step.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON and return JSON only.");
    }

    private static LlmCompletionResult InitialPlan()
        => Result("""
            {
              "goal":"replace the initial plan",
              "planningSummary":"initial plan",
              "steps":[
                {
                  "title":"Initial step",
                  "objective":"request a replacement plan",
                  "successCriteria":["replacement is installed"]
                }
              ]
            }
            """);

    private static LlmCompletionResult MissingRevision()
        => Result("""
            {
              "decision":"revise_plan",
              "message":"The current plan should be replaced.",
              "stepResult":null,
              "planRevision":null,
              "memoryCandidates":[]
            }
            """);

    private static LlmCompletionResult ValidRevision()
        => Result("""
            {
              "decision":"revise_plan",
              "message":"Install a valid replacement plan.",
              "stepResult":null,
              "planRevision":{
                "goal":"replace the initial plan",
                "planningSummary":"valid replacement",
                "segmentGoal":"complete the replacement step",
                "isFinalSegment":true,
                "nextPlanningHint":null,
                "segmentNumber":1,
                "steps":[
                  {
                    "title":"Replacement step",
                    "objective":"finish using the corrected plan",
                    "successCriteria":["replacement step completes"]
                  }
                ]
              },
              "memoryCandidates":[]
            }
            """);

    private static LlmCompletionResult Completion()
        => Result("""
            {
              "decision":"complete_task",
              "message":"Replacement plan completed.",
              "stepResult":{
                "summary":"The replacement step completed without external operations.",
                "successCriteriaMet":true,
                "evidenceRefs":["no-tool:plan-revision-regression"]
              },
              "planRevision":null,
              "memoryCandidates":[]
            }
            """);

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private sealed class MissingThenValidRevisionLlm : ILlmAgentService
    {
        private int _callCount;
        public int CallCount => _callCount;
        public bool ReceivedRevisionCorrectionInstruction { get; private set; }

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 3)
            {
                ReceivedRevisionCorrectionInstruction = messages.Any(message =>
                    message.Content.Contains("current plan remains active", StringComparison.OrdinalIgnoreCase)
                    && message.Content.Contains("planRevision", StringComparison.Ordinal)
                    && message.Content.Contains("between 1 and", StringComparison.OrdinalIgnoreCase));
                if (!ReceivedRevisionCorrectionInstruction)
                {
                    throw new InvalidOperationException("The model did not receive the plan-revision correction schema.");
                }
            }

            return Task.FromResult(call switch
            {
                1 => InitialPlan(),
                2 => MissingRevision(),
                3 => ValidRevision(),
                4 => Completion(),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class AlwaysMissingRevisionLlm : ILlmAgentService
    {
        private int _callCount;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return Task.FromResult(call == 1 ? InitialPlan() : MissingRevision());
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


