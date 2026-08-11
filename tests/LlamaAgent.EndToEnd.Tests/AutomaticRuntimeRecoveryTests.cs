using Microsoft.Data.Sqlite;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Recovery;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class AutomaticRuntimeRecoveryTests
{
    [Fact]
    public async Task TransientRuntimeFailure_AutomaticallyRecoversAndCompletesWithoutResume()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        WritePrompts(prompts);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);

            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            var coordinator = CreateCoordinator(
                store,
                new TransientFailureThenCompletionLlm(),
                prompts,
                settings);
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(coordinator, statuses);

            var started = await coordinator.StartTaskAsync(
                "Automatic recovery",
                "Recover automatically and complete",
                workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.Contains(TaskRunStatus.Recovering, statuses);
            Assert.DoesNotContain(TaskRunStatus.Failed, statuses);
            Assert.DoesNotContain(TaskRunStatus.Blocked, statuses);

            var state = await store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
            Assert.Null(state.Task.FailureReason);
            Assert.NotNull(state.Task.FinishedAt);
            Assert.True(state.SessionSequence >= 2);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Checkpoints WHERE TaskRunId=$taskId AND Kind='Recovery';";
            command.Parameters.AddWithValue("$taskId", started.Task.Id);
            Assert.True(Convert.ToInt64(await command.ExecuteScalarAsync()) >= 1);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task InitialPlanningFailure_RetriesAutomaticallyAndCompletes()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        WritePrompts(prompts);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);

            var store = new SqliteAgentStateStore(databasePath);
            var llm = new InitialPlanningFailureThenCompletionLlm();
            var coordinator = CreateCoordinator(store, llm, prompts, CreateSettings());
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(coordinator, statuses);

            var started = await coordinator.StartTaskAsync(
                "Initial planning retry",
                "Retry planning and complete",
                workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.Equal(3, llm.CallCount);
            var state = await store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task FailedTaskAtStartup_AutomaticallyResumesAndCompletesWithoutManualResume()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        WritePrompts(prompts);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var created = await store.CreateTaskWithPlanAsync(
                "Persisted failure",
                "Complete after application restart",
                workspace,
                PlanDraft(),
                "{}",
                CancellationToken.None);
            await store.SetStepRunningAsync(created.Task.Id, created.Steps[0].Id, CancellationToken.None);
            await store.SetTaskStatusAsync(
                created.Task.Id,
                TaskRunStatus.Failed,
                "Simulated prior runtime failure.",
                CancellationToken.None);

            var coordinator = CreateCoordinator(
                store,
                new CompletionOnlyLlm(),
                prompts,
                CreateSettings());
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(coordinator, statuses);

            await coordinator.RecoverAtStartupAsync(CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.Contains(TaskRunStatus.Recovering, statuses);
            var state = await store.LoadActiveTaskAsync(created.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
            Assert.Null(state.Task.FailureReason);
            Assert.True(state.SessionSequence >= 2);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task ExternalInputPausedTask_AutomaticallyResumesWhenManagedInputCapabilityAppears()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        WritePrompts(prompts);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var created = await store.CreateTaskWithPlanAsync(
                "Capability pause",
                "Complete after the missing MCP capability becomes available",
                workspace,
                PlanDraft(),
                "{}",
                CancellationToken.None);
            await store.SetStepRunningAsync(created.Task.Id, created.Steps[0].Id, CancellationToken.None);
            await store.SetTaskStatusAsync(
                created.Task.Id,
                TaskRunStatus.Paused,
                "external_input_required: managed process input was unavailable",
                CancellationToken.None);

            var coordinator = CreateCoordinator(
                store,
                new CompletionOnlyLlm(),
                prompts,
                CreateSettings(),
                new ManagedInputCapabilityMcp());
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(coordinator, statuses);

            await coordinator.RecoverAtStartupAsync(CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.Contains(TaskRunStatus.Recovering, statuses);
            Assert.Contains(TaskRunStatus.Running, statuses);
            var state = await store.LoadActiveTaskAsync(created.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
            Assert.Null(state.Task.FailureReason);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RepeatedInvalidPlanRevision_AutomaticallyRecoversAndCompletesWithoutResume()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        WritePrompts(prompts);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);

            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.MaxInvalidStructuredDecisionRounds = 1;
            var coordinator = CreateCoordinator(
                store,
                new InvalidRevisionThenCompletionLlm(),
                prompts,
                settings);
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(coordinator, statuses);

            var started = await coordinator.StartTaskAsync(
                "Invalid revision recovery",
                "Recover from revise_plan without planRevision",
                workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.Contains(TaskRunStatus.Recovering, statuses);
            Assert.DoesNotContain(TaskRunStatus.Failed, statuses);
            Assert.DoesNotContain(TaskRunStatus.Blocked, statuses);
            var state = await store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
            Assert.True(state.SessionSequence >= 2);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RecoveryProgressKey_ChangesOnNewEvidenceAndStepCompletion()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            var created = await store.CreateTaskWithPlanAsync(
                "Recovery progress key",
                "Reset recovery when durable tool evidence or a completed step changes",
                workspace,
                PlanDraft(),
                "{}",
                CancellationToken.None);
            await store.SetStepRunningAsync(created.Task.Id, created.Steps[0].Id, CancellationToken.None);
            var service = new AutomaticRecoveryService(store, settings, new NullLogger(), null!, null!, null!, null!);
            var initialState = await store.LoadActiveTaskAsync(created.Task.Id, CancellationToken.None);
            Assert.NotNull(initialState);
            var beforeTool = await service.BuildProgressKeyAsync(initialState, CancellationToken.None);

            var descriptor = new McpToolDescriptor(
                "fake",
                "read",
                "fake__read",
                "Read state",
                "{\"type\":\"object\"}",
                true,
                true);
            var toolCallId = await store.RecordToolCallRequestedAsync(
                created.Task.Id,
                initialState.SessionId,
                initialState.Steps[0].Id,
                "external-read",
                descriptor,
                "{}",
                CancellationToken.None);
            await store.MarkToolCallDispatchedAsync(toolCallId, CancellationToken.None);
            await store.CompleteToolCallAsync(
                toolCallId,
                new McpToolResult(descriptor.StableName, "observed", "observed", false, 1),
                CancellationToken.None);

            var afterToolState = await store.LoadActiveTaskAsync(created.Task.Id, CancellationToken.None);
            Assert.NotNull(afterToolState);
            var afterTool = await service.BuildProgressKeyAsync(afterToolState, CancellationToken.None);
            Assert.NotEqual(beforeTool, afterTool);

            await store.CompleteStepAsync(
                created.Task.Id,
                initialState.Steps[0].Id,
                new StepResult("completed", true, ["no-tool:completed"]),
                [],
                CancellationToken.None);
            var afterStepState = await store.LoadActiveTaskAsync(created.Task.Id, CancellationToken.None);
            Assert.NotNull(afterStepState);
            var afterStep = await service.BuildProgressKeyAsync(afterStepState, CancellationToken.None);
            Assert.NotEqual(afterTool, afterStep);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task UserReviewGuidance_IsPersistedAndDeliveredInNewSessionBeforeResume()
    {
        var root = CreateRoot();
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var prompts = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(prompts);
        WritePrompts(prompts);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var created = await store.CreateTaskWithPlanAsync(
                "Review flow",
                "complete after user guidance",
                workspace,
                PlanDraft(),
                System.Text.Json.JsonSerializer.Serialize(CreateSettings(), AgentJson.Options),
                CancellationToken.None);
            const string guidance = "Reuse the verified API facts and continue directly with implementation.";
            await store.CreateTaskReviewRequestAsync(
                created.Task.Id,
                created.Steps[0].Id,
                RecoveryCause.ContextOverflow.ToString(),
                "Context packing needs explicit guidance.",
                TaskReviewAction.ApplyGuidanceAndResume,
                [TaskReviewAction.ApplyGuidanceAndResume, TaskReviewAction.ResumeUnchanged],
                requiredInput: true,
                CancellationToken.None);
            await store.SetTaskStatusAsync(
                created.Task.Id,
                TaskRunStatus.PausedNeedsReview,
                "Context packing needs explicit guidance.",
                CancellationToken.None);

            var llm = new ReviewGuidanceCompletionLlm(guidance);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var coordinator = CreateCoordinator(store, llm, prompts, settings);
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(coordinator, statuses);

            await coordinator.SubmitReviewAndResumeAsync(
                created.Task.Id,
                TaskReviewAction.ApplyGuidanceAndResume,
                guidance,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.True(llm.SawGuidance);
            Assert.Null(await store.LoadOpenTaskReviewRequestAsync(created.Task.Id, CancellationToken.None));
            var state = await store.LoadActiveTaskAsync(created.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.True(state.SessionSequence >= 2);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*)
                FROM AgentSessions
                WHERE TaskRunId=$taskId AND StartReason='UserReview';
                """;
            command.Parameters.AddWithValue("$taskId", created.Task.Id);
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static TaskExecutionCoordinator CreateCoordinator(
        IAgentStateStore store,
        ILlmAgentService llm,
        string promptDirectory,
        LlamaAgentSettings settings,
        IMcpToolService? mcpToolService = null)
        => new(
            store,
            llm,
            mcpToolService ?? new EmptyMcpToolService(),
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
        settings.Agent.AutomaticRecoveryEnabled = true;
        settings.Agent.AutomaticRecoveryInitialDelaySeconds = 0;
        settings.Agent.AutomaticRecoveryMaxDelaySeconds = 1;
        settings.Agent.AutomaticRecoveryReplanAfterAttempts = 5;
        settings.Agent.AutoResume = true;
        settings.Agent.ResumeRequiresConfirmation = false;
        return settings;
    }

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveCompletion(
        TaskExecutionCoordinator coordinator,
        List<TaskRunStatus> statuses)
    {
        var terminal = new TaskCompletionSource<TaskExecutionUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            lock (statuses)
            {
                statuses.Add(update.TaskStatus);
            }
            if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Cancelled or TaskRunStatus.Paused)
            {
                terminal.TrySetResult(update);
            }
        };
        return terminal;
    }

    private static PlanDraft PlanDraft()
        => new(
            "automatic recovery test",
            [
                new PlanStepDraft(
                    "Finish",
                    "Complete the task without an external tool.",
                    ["A valid completion decision is persisted."])
            ],
            "single step");

    private static LlmCompletionResult PlanResult()
        => Result("""
            {
              "goal":"automatic recovery test",
              "planningSummary":"single step",
              "steps":[
                {
                  "title":"Finish",
                  "objective":"Complete the task without an external tool.",
                  "successCriteria":["A valid completion decision is persisted."]
                }
              ]
            }
            """);

    private static LlmCompletionResult CompletionResult()
        => Result("""
            {
              "decision":"complete_task",
              "message":"Task completed after automatic recovery.",
              "stepResult":{
                "summary":"The task completed without requiring an external tool.",
                "successCriteriaMet":true,
                "evidenceRefs":["no-tool:automatic-recovery-test"]
              },
              "planRevision":null,
              "memoryCandidates":[]
            }
            """);

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private sealed class ReviewGuidanceCompletionLlm(string expectedGuidance) : ILlmAgentService
    {
        public bool SawGuidance { get; private set; }

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            SawGuidance = messages.Any(message =>
                message.Content.Contains(expectedGuidance, StringComparison.Ordinal));
            return Task.FromResult(CompletionResult());
        }
    }

    private sealed class InitialPlanningFailureThenCompletionLlm : ILlmAgentService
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
            return call switch
            {
                1 => Task.FromException<LlmCompletionResult>(new HttpRequestException("Simulated transient planning failure.")),
                2 => Task.FromResult(PlanResult()),
                3 => Task.FromResult(CompletionResult()),
                _ => Task.FromException<LlmCompletionResult>(new InvalidOperationException($"Unexpected LLM call {call}."))
            };
        }
    }

    private sealed class TransientFailureThenCompletionLlm : ILlmAgentService
    {
        private int _callCount;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return call switch
            {
                1 => Task.FromResult(PlanResult()),
                2 => Task.FromException<LlmCompletionResult>(new HttpRequestException("Simulated transient llama-server failure.")),
                3 => Task.FromResult(CompletionResult()),
                _ => Task.FromException<LlmCompletionResult>(new InvalidOperationException($"Unexpected LLM call {call}."))
            };
        }
    }

    private sealed class InvalidRevisionThenCompletionLlm : ILlmAgentService
    {
        private int _callCount;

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
                2 => Result("""
                    {
                      "decision":"revise_plan",
                      "message":"A replacement plan is required.",
                      "stepResult":null,
                      "planRevision":null,
                      "memoryCandidates":[]
                    }
                    """),
                3 => CompletionResult(),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class CompletionOnlyLlm : ILlmAgentService
    {
        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
            => Task.FromResult(CompletionResult());
    }

    private sealed class ManagedInputCapabilityMcp : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([
                new(
                    "local",
                    "SendManagedConsoleKey",
                    "local__send_managed_console_key",
                    "Send a key to a managed ConPTY process.",
                    "{}",
                    false,
                    false)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("No MCP tool call expected in capability recovery test.");
    }

    private sealed class EmptyMcpToolService : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("No MCP tool call is expected.");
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

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute the step.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return a runtime decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON and return JSON only.");
    }

    private static string CreateRoot()
        => Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.AutomaticRecoveryTests",
            Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}


