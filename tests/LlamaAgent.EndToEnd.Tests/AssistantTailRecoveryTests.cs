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

public sealed class AssistantTailRecoveryTests
{
    private const string TailError =
        "llama-server HTTP 400: {\"error\":{\"code\":400,\"message\":\"Cannot have 2 or more assistant messages at the end of the list.\",\"type\":\"invalid_request_error\"}}";

    [Fact]
    public async Task AssistantTailHttp400_RebuildsContextAndCompletesTask()
    {
        var root = CreateRoot();
        try
        {
            var setup = await CreateCoordinatorAsync(root, new RejectOnceLlm());
            var terminal = ObserveTerminalState(setup.Coordinator);

            var started = await setup.Coordinator.StartTaskAsync(
                "Assistant tail recovery",
                "recover from llama message ordering error",
                setup.Workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(3, setup.Llm.CallCount);
            Assert.All(setup.Llm.AgentRequestTails, role => Assert.Equal("user", role));
            var state = await setup.StateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RepeatedAssistantTailHttp400_BlocksStepInsteadOfFailingTask()
    {
        var root = CreateRoot();
        try
        {
            var setup = await CreateCoordinatorAsync(root, new AlwaysRejectTailLlm(), automaticRecoveryEnabled: false);
            var terminal = ObserveTerminalState(setup.Coordinator);

            var started = await setup.Coordinator.StartTaskAsync(
                "Assistant tail block",
                "block safely when llama keeps rejecting message order",
                setup.Workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(
                update.TaskStatus == TaskRunStatus.Blocked,
                $"Expected Blocked, got {update.TaskStatus}: {update.Message}");
            var state = await setup.StateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Blocked, state.Task.Status);
            Assert.Equal(PlanStepStatus.Blocked, state.Steps[0].Status);
            Assert.Contains("invalid assistant-message tail", state.Task.FailureReason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static async Task<TestSetup> CreateCoordinatorAsync(
        string root,
        TailLlmBase llm,
        bool automaticRecoveryEnabled = true)
    {
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var promptDirectory = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(promptDirectory);
        WritePrompts(promptDirectory);
        await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
            .InitializeAsync(CancellationToken.None);

        var settings = new LlamaAgentSettings();
        settings.Context.ContextSizeOverride = 32768;
        settings.Agent.MaxTurnsPerStep = 10;
        settings.Agent.AutomaticRecoveryEnabled = automaticRecoveryEnabled;
        settings.Agent.AutomaticRecoveryInitialDelaySeconds = 0;
        var stateStore = new SqliteAgentStateStore(databasePath);
        var coordinator = new TaskExecutionCoordinator(
            stateStore,
            llm,
            new EmptyMcpToolService(),
            new FixedTokenCounter(),
            new AllowPermissionService(),
            new PromptCatalog(promptDirectory),
            settings,
            new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
        return new TestSetup(coordinator, stateStore, llm, workspace);
    }

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveTerminalState(TaskExecutionCoordinator coordinator)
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
              "goal":"assistant tail test",
              "planningSummary":"test",
              "steps":[
                {
                  "title":"Finish",
                  "objective":"finish without external tools",
                  "successCriteria":["valid completion"]
                }
              ]
            }
            """);

    private static LlmCompletionResult CompletionResult()
        => Result("""
            {
              "decision":"complete_task",
              "message":"Recovered and completed.",
              "stepResult":{
                "summary":"Conversation sequence recovered.",
                "successCriteriaMet":true,
                "evidenceRefs":["no-tool:message-sequence-recovery"]
              },
              "planRevision":null,
              "memoryCandidates":[]
            }
            """);

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private abstract class TailLlmBase : ILlmAgentService
    {
        private int _callCount;
        public int CallCount => _callCount;
        public List<string> AgentRequestTails { get; } = [];

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 1)
            {
                return Task.FromResult(PlanResult());
            }
            AgentRequestTails.Add(messages[^1].Role);
            return CompleteAgentRequestAsync(call);
        }

        protected abstract Task<LlmCompletionResult> CompleteAgentRequestAsync(int call);
    }

    private sealed class RejectOnceLlm : TailLlmBase
    {
        protected override Task<LlmCompletionResult> CompleteAgentRequestAsync(int call)
            => call == 2
                ? Task.FromException<LlmCompletionResult>(new HttpRequestException(TailError))
                : Task.FromResult(CompletionResult());
    }

    private sealed class AlwaysRejectTailLlm : TailLlmBase
    {
        protected override Task<LlmCompletionResult> CompleteAgentRequestAsync(int call)
            => Task.FromException<LlmCompletionResult>(new HttpRequestException(TailError));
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

    private sealed record TestSetup(
        TaskExecutionCoordinator Coordinator,
        SqliteAgentStateStore StateStore,
        TailLlmBase Llm,
        string Workspace);

    private static string CreateRoot()
        => Path.Combine(Path.GetTempPath(), "LlamaAgent.AssistantTailTests", Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}


