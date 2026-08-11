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

public sealed class MemoryAndInteractiveProcessPolicyTests
{
    [Fact]
    public async Task CompletedTask_PersistsDurableMemory_AndClosesActiveSession()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            var coordinator = CreateCoordinator(store, new MemoryCompletionLlm(), new EmptyMcp(), promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Memory completion",
                "Create a durable project convention and remember it",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            var memoryStore = new SqliteSemanticMemoryStore(databasePath);
            var memories = await memoryStore.SearchAsync(
                "Workspace",
                "Decision",
                "Release",
                false,
                20,
                CancellationToken.None);
            var memory = Assert.Single(memories);
            Assert.Equal("project.build.configuration", memory.MemoryKey);
            Assert.Equal("Use Release configuration for final verification builds.", memory.Content);
            Assert.Equal(Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar), memory.WorkspaceKey);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Status, EndReason, FinishedAt FROM AgentSessions WHERE Id=$sessionId;";
            command.Parameters.AddWithValue("$sessionId", started.SessionId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Completed", reader.GetString(0));
            Assert.Equal("TaskCompleted", reader.GetString(1));
            Assert.False(reader.IsDBNull(2));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task PersistedWorkspaceMemory_IsInjectedIntoNextStepContext()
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
            var store = new SqliteAgentStateStore(databasePath);
            var memoryStore = new SqliteSemanticMemoryStore(databasePath);
            var settings = CreateSettings();
            var llm = new MemoryReuseLlm();
            var coordinator = CreateCoordinator(
                store,
                llm,
                new EmptyMcp(),
                promptDirectory,
                settings,
                memoryStore);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Memory reuse",
                "Establish and then reuse a workspace build convention",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.True(llm.SawMemoryContext);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task InteractiveConsoleTask_RejectsBlockingRunToolWithoutExecutingIt()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var mcp = new ProcessPolicyMcp(includeSelfRecordTool: false);
            var llm = new BlockingRunThenBlockedLlm();
            var coordinator = CreateCoordinator(store, llm, mcp, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Interactive console",
                "Run a .NET console application with Console.ReadKey(), then send a key and verify it exits.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(
                update.TaskStatus == TaskRunStatus.Paused,
                $"Expected Paused but received {update.TaskStatus}. Message: {update.Message}");
            Assert.Equal(0, mcp.CallCount);
            Assert.Contains(llm.AgentRequests, request =>
                request.Any(message => message.Content.Contains("must not be used", StringComparison.OrdinalIgnoreCase)
                                       && message.Content.Contains("start_process", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteRoot(root);
        }
    }
    [Fact]
    public async Task GlobalInteractiveRequirement_RejectsBlockingLaunchInGenericStep()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var mcp = new ProcessPolicyMcp(includeSelfRecordTool: false);
            var llm = new GenericBlockingRunThenBlockedLlm();
            var coordinator = CreateCoordinator(store, llm, mcp, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Global interactive console",
                "Create a Console.ReadKey application, run it, send a key, and verify process exit.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Paused, update.TaskStatus);
            Assert.Equal(0, mcp.CallCount);
            Assert.Contains(llm.AgentRequests, request =>
                request.Any(message =>
                    message.Content.Contains("must not be used", StringComparison.OrdinalIgnoreCase)
                    && message.Content.Contains("start_process", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteRoot(root);
        }
    }


    [Fact]
    public async Task ExplicitInputTask_RejectsSelfRecordedSuccessAsObjectiveEvidence()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var mcp = new ProcessPolicyMcp(includeSelfRecordTool: true);
            var llm = new SelfRecordThenCompleteLlm();
            var coordinator = CreateCoordinator(store, llm, mcp, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Input evidence",
                "Start a Console.ReadKey application, send a key, and verify the process exits successfully.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Paused, update.TaskStatus);
            Assert.Equal(1, mcp.CallCount);
            Assert.Contains(llm.AgentRequests, request =>
                request.Any(message => message.Content.Contains("self-recorded", StringComparison.OrdinalIgnoreCase)
                                       || message.Content.Contains("process-input tool result", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task ExplicitInputTask_AcceptsManagedConsoleKeyEvidence()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var mcp = new ManagedInputMcp();
            var llm = new ManagedInputThenCompleteLlm();
            var coordinator = CreateCoordinator(store, llm, mcp, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Managed input evidence",
                "Start a Console.ReadKey application, send a key, and verify the process exits successfully.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(1, mcp.CallCount);
            Assert.Equal("local__send_managed_console_key", mcp.LastToolName);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task CompleteStep_UsesOnlyCurrentStepInputRequirements()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var llm = new ScopedStepThenBlockedLlm();
            var coordinator = CreateCoordinator(
                store,
                llm,
                new EmptyMcp(),
                promptDirectory,
                settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Scoped input requirement",
                "Create the project, then run the program and send a key to close it.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var history = await store.LoadPlanHistoryAsync(started.Task.Id, CancellationToken.None);

            Assert.True(
                update.TaskStatus == TaskRunStatus.Paused,
                $"Expected Paused but received {update.TaskStatus}. Message: {update.Message}. History: {string.Join(" | ", history.SelectMany(item => item.Steps).Select(step => $"{step.Sequence}:{step.Status}:{step.Title}:{step.LastError}"))}");
            Assert.Equal(PlanStepStatus.Completed, history.Single().Steps[0].Status);
            Assert.Equal(PlanStepStatus.Running, history.Single().Steps[1].Status);
            Assert.DoesNotContain(
                llm.AgentRequests[0],
                message => message.Content.Contains("PROCESS EXECUTION POLICY", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(
                llm.AgentRequests[1],
                message => message.Content.Contains("PROCESS EXECUTION POLICY", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task CleanupStep_RejectsShellWrappedStartProcess_AndUsesDeletePath()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            var mcp = new ShellProcessPolicyMcp();
            var llm = new ShellDeleteThenDedicatedDeleteLlm();
            var coordinator = CreateCoordinator(store, llm, mcp, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Clean workspace",
                "Remove the obsolete TestAPP directory and verify cleanup.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(1, mcp.CallCount);
            Assert.Equal("local__delete_path", mcp.CalledTools.Single());
            Assert.Contains(llm.AgentRequests, request =>
                request.Any(message =>
                    message.Content.Contains("fire-and-forget launcher", StringComparison.OrdinalIgnoreCase)
                    && message.Content.Contains("delete_path", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RepeatedIdenticalFireAndForgetStart_IsRejectedAfterConfiguredLimit()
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
            var store = new SqliteAgentStateStore(databasePath);
            var settings = CreateSettings();
            settings.Agent.AutomaticRecoveryEnabled = false;
            settings.Agent.RepeatedIdenticalToolFailureLimit = 2;
            var mcp = new FireAndForgetPolicyMcp();
            var llm = new RepeatedStartThenBlockedLlm();
            var coordinator = CreateCoordinator(store, llm, mcp, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Start visible application",
                "Open the visible application and verify that it was launched.",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Blocked, update.TaskStatus);
            Assert.Equal(2, mcp.CallCount);
            Assert.All(mcp.CalledTools, tool => Assert.Equal("local__start_process", tool));
            Assert.Contains(llm.AgentRequests, request =>
                request.Any(message =>
                    message.Content.Contains("identical fire-and-forget call", StringComparison.OrdinalIgnoreCase)
                    && message.Content.Contains("already started 2 process", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static LlamaAgentSettings CreateSettings()
    {
        var settings = new LlamaAgentSettings();
        settings.Agent.PlanningMode = PlanningMode.FullPlan;
        settings.Agent.MaxTurnsPerStep = 12;
        settings.Agent.MaxInvalidStructuredDecisionRounds = 2;
        settings.Agent.MaxInvalidPrimaryResponseRounds = 2;
        settings.Context.ContextSizeOverride = 32768;
        return settings;
    }

    private static TaskExecutionCoordinator CreateCoordinator(
        IAgentStateStore store,
        ILlmAgentService llm,
        IMcpToolService mcp,
        string promptDirectory,
        LlamaAgentSettings settings,
        ISemanticMemoryStore? memoryStore = null)
        => new(
            store,
            llm,
            mcp,
            new FixedTokenCounter(),
            new AllowPermissionService(),
            new PromptCatalog(promptDirectory),
            settings,
            new NullLogger(),
            memoryStore,
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveTerminalState(TaskExecutionCoordinator coordinator)
    {
        var source = new TaskCompletionSource<TaskExecutionUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Blocked or TaskRunStatus.Paused)
            {
                source.TrySetResult(update);
            }
        };
        return source;
    }

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return plan JSON only.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute one step.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Use tools or return decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON only.");
        File.WriteAllText(Path.Combine(directory, "final-goal-audit.txt"), "Return final audit JSON only.");
    }

    private static LlmCompletionResult Result(string content, IReadOnlyList<LlmToolCall>? calls = null)
        => new(content, calls ?? [], "stop", 100, 20, content);

    private static LlmCompletionResult Plan()
        => Result("""
            {
              "goal":"execute the requested task",
              "planningSummary":"single outcome",
              "segmentGoal":"finish and verify the requested outcome",
              "isFinalSegment":true,
              "nextPlanningHint":null,
              "segmentNumber":1,
              "steps":[
                {"title":"Execute and verify","objective":"perform the requested work and verify it","successCriteria":["requested outcome is objectively verified"]}
              ]
            }
            """);

    private sealed class MemoryCompletionLlm : ILlmAgentService
    {
        private int _call;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _call);
            return Task.FromResult(call switch
            {
                1 => Plan(),
                2 => Result("""
                    {
                      "decision":"complete_task",
                      "message":"Completed with a durable convention.",
                      "stepResult":{"summary":"Convention established.","successCriteriaMet":true,"evidenceRefs":["no-tool:documented-project-convention"]},
                      "planRevision":null,
                      "blocker":null,
                      "memoryCandidates":[
                        {
                          "scope":"workspace",
                          "category":"decision",
                          "memoryKey":"project.build.configuration",
                          "content":"Use Release configuration for final verification builds.",
                          "tags":["build","release"],
                          "importance":85,
                          "confidence":0.95
                        }
                      ]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class MemoryReuseLlm : ILlmAgentService
    {
        private int _call;
        public bool SawMemoryContext { get; private set; }

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _call);
            if (call == 1)
            {
                return Task.FromResult(Result("""
                    {
                      "goal":"establish and reuse a convention",
                      "planningSummary":"two-step memory reuse",
                      "segmentGoal":"record and reuse a workspace convention",
                      "isFinalSegment":true,
                      "nextPlanningHint":null,
                      "segmentNumber":1,
                      "steps":[
                        {"title":"Establish convention","objective":"establish the build convention","successCriteria":["convention established"]},
                        {"title":"Reuse convention","objective":"reuse the stored build convention","successCriteria":["stored convention is available"]}
                      ]
                    }
                    """));
            }
            if (call == 2)
            {
                return Task.FromResult(Result("""
                    {
                      "decision":"complete_step",
                      "message":"Convention established.",
                      "stepResult":{"summary":"Release convention established.","successCriteriaMet":true,"evidenceRefs":["no-tool:convention-established"]},
                      "planRevision":null,
                      "blocker":null,
                      "memoryCandidates":[
                        {
                          "scope":"Workspace",
                          "category":"Decision",
                          "memoryKey":"workspace.release-build",
                          "content":"Use Release configuration for final verification builds.",
                          "tags":["release","build"],
                          "importance":90,
                          "confidence":0.98
                        }
                      ]
                    }
                    """));
            }
            if (call == 3)
            {
                SawMemoryContext = messages.Any(message =>
                    message.Role == "system"
                    && message.Content.Contains("SEMANTIC MEMORY", StringComparison.Ordinal)
                    && message.Content.Contains("workspace.release-build", StringComparison.Ordinal)
                    && message.Content.Contains("Release configuration", StringComparison.Ordinal));
                return Task.FromResult(Result("""
                    {
                      "decision":"complete_task",
                      "message":"Stored convention reused.",
                      "stepResult":{"summary":"The workspace convention was available in semantic memory.","successCriteriaMet":true,"evidenceRefs":["no-tool:memory-context-observed"]},
                      "planRevision":null,
                      "blocker":null,
                      "memoryCandidates":[]
                    }
                    """));
            }
            throw new InvalidOperationException($"Unexpected LLM call {call}.");
        }
    }

    private abstract class CapturingLlm : ILlmAgentService
    {
        private int _call;
        public List<IReadOnlyList<ChatMessage>> AgentRequests { get; } = [];

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _call);
            if (call == 1)
            {
                return Task.FromResult(InitialPlan());
            }
            AgentRequests.Add(messages.ToArray());
            return Task.FromResult(AgentResponse(call, messages));
        }

        protected virtual LlmCompletionResult InitialPlan() => Plan();

        protected abstract LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages);
    }

    private sealed class BlockingRunThenBlockedLlm : CapturingLlm
    {
        protected override LlmCompletionResult InitialPlan()
            => Result("""
                {
                  "goal":"run and interact with the console application",
                  "planningSummary":"single interactive verification step",
                  "segmentGoal":"run the console application and send the required key",
                  "isFinalSegment":true,
                  "nextPlanningHint":null,
                  "segmentNumber":1,
                  "steps":[
                    {
                      "title":"Run interactive console and send key",
                      "objective":"start the Console.ReadKey application, send a key, and verify process exit",
                      "successCriteria":["managed key input is delivered and the process exits"]
                    }
                  ]
                }
                """);

        protected override LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages)
            => call switch
            {
                2 => Result("", [new LlmToolCall("call-run", "local__run_dot_net_project", "{\"projectPath\":\"C:\\\\temp\\\\TestAPP\\\\TestAPP.csproj\"}")]),
                3 => Result("""
                    {
                      "decision":"blocked",
                      "message":"Managed process input is unavailable.",
                      "stepResult":null,
                      "planRevision":null,
                      "blocker":{"type":"external_input_required","evidenceRefs":[],"attemptedAlternatives":["Rejected blocking run-and-wait launch and evaluated StartProcess capability"]},
                      "memoryCandidates":[]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
    }

    private sealed class GenericBlockingRunThenBlockedLlm : CapturingLlm
    {
        protected override LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages)
            => call switch
            {
                2 => Result("", [new LlmToolCall("call-generic-run", "local__run_dot_net_project", "{\"projectPath\":\"C:\\\\temp\\\\TestAPP\\\\TestAPP.csproj\"}")]),
                3 => Result("""
                    {
                      "decision":"blocked",
                      "message":"Managed process input is unavailable.",
                      "stepResult":null,
                      "planRevision":null,
                      "blocker":{"type":"external_input_required","evidenceRefs":[],"attemptedAlternatives":["Rejected the blocking launch after applying the global interactive requirement"]},
                      "memoryCandidates":[]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
    }

    private sealed class SelfRecordThenCompleteLlm : CapturingLlm
    {
        protected override LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages)
            => call switch
            {
                2 => Result("", [new LlmToolCall("call-record", "local__record_runtime_test_result", "{\"passed\":true,\"summary\":\"key sent\"}")]),
                3 => BuildSelfRecordedCompletion(messages),
                4 => Result("""
                    {
                      "decision":"blocked",
                      "message":"No real process-input capability is available.",
                      "stepResult":null,
                      "planRevision":null,
                      "blocker":{"type":"external_input_required","evidenceRefs":[],"attemptedAlternatives":["A self-recorded assertion was rejected because it did not send input"]},
                      "memoryCandidates":[]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
    }

    private static LlmCompletionResult BuildSelfRecordedCompletion(IReadOnlyList<ChatMessage> messages)
    {
        const string marker = "EvidenceId: ";
        var toolResult = messages.Last(message => message.Content.Contains(marker, StringComparison.Ordinal));
        var start = toolResult.Content.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = toolResult.Content.IndexOf('\n', start);
        var evidenceId = (end < 0 ? toolResult.Content[start..] : toolResult.Content[start..end]).Trim();
        return Result($$"""
            {
              "decision":"complete_task",
              "message":"Input test passed.",
              "stepResult":{"summary":"Recorded input success.","successCriteriaMet":true,"evidenceRefs":["{{evidenceId}}"]},
              "planRevision":null,
              "blocker":null,
              "memoryCandidates":[]
            }
            """);
    }

    private sealed class ManagedInputThenCompleteLlm : CapturingLlm
    {
        protected override LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages)
            => call switch
            {
                2 => Result("", [new LlmToolCall(
                    "call-managed-key",
                    "local__send_managed_console_key",
                    "{\"sessionId\":\"managed-process-test\",\"key\":\"K\"}")]),
                3 => BuildManagedInputCompletion(messages),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
    }

    private static LlmCompletionResult BuildManagedInputCompletion(IReadOnlyList<ChatMessage> messages)
    {
        const string marker = "EvidenceId: ";
        var toolResult = messages.Last(message => message.Content.Contains(marker, StringComparison.Ordinal));
        var start = toolResult.Content.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = toolResult.Content.IndexOf('\n', start);
        var evidenceId = (end < 0 ? toolResult.Content[start..] : toolResult.Content[start..end]).Trim();
        return Result($$"""
            {
              "decision":"complete_task",
              "message":"Managed console key was sent and verified.",
              "stepResult":{"summary":"The required key was delivered through the managed process session.","successCriteriaMet":true,"evidenceRefs":["{{evidenceId}}"]},
              "planRevision":null,
              "blocker":null,
              "memoryCandidates":[]
            }
            """);
    }

    private sealed class ScopedStepThenBlockedLlm : ILlmAgentService
    {
        private int _call;
        public List<IReadOnlyList<ChatMessage>> AgentRequests { get; } = [];

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _call);
            if (call > 1)
            {
                AgentRequests.Add(messages.ToArray());
            }
            return Task.FromResult(call switch
            {
                1 => Result("""
                    {
                      "goal":"create then interact with the console application",
                      "planningSummary":"separate creation from interactive verification",
                      "segmentGoal":"create the project and verify the later input requirement",
                      "isFinalSegment":true,
                      "nextPlanningHint":null,
                      "segmentNumber":1,
                      "steps":[
                        {"title":"Create project","objective":"create the requested .NET project","successCriteria":["project exists"]},
                        {"title":"Run and send key","objective":"start the console application and send the required key","successCriteria":["key input is delivered and process exits"]}
                      ]
                    }
                    """),
                2 => Result("""
                    {
                      "decision":"complete_step",
                      "message":"Project creation is complete.",
                      "stepResult":{"summary":"The project exists.","successCriteriaMet":true,"evidenceRefs":["no-tool:project-exists-in-test"]},
                      "planRevision":null,
                      "blocker":null,
                      "memoryCandidates":[]
                    }
                    """),
                3 => Result("""
                    {
                      "decision":"blocked",
                      "message":"Managed process input is unavailable in this test.",
                      "stepResult":null,
                      "planRevision":null,
                      "blocker":{"type":"external_input_required","evidenceRefs":[],"attemptedAlternatives":["Checked the current MCP catalog for a managed input tool"]},
                      "memoryCandidates":[]
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class ShellDeleteThenDedicatedDeleteLlm : CapturingLlm
    {
        protected override LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages)
            => call switch
            {
                2 => Result("", [new LlmToolCall(
                    "call-shell-delete",
                    "local__start_process",
                    "{\"fileName\":\"cmd.exe\",\"arguments\":\"/c rmdir /s /q \\\"C:\\\\temp\\\\TestAPP\\\"\",\"workingDirectory\":\"C:\\\\temp\",\"useShellExecute\":true}")]),
                3 => Result("", [new LlmToolCall(
                    "call-delete-path",
                    "local__delete_path",
                    "{\"path\":\"C:\\\\temp\\\\TestAPP\",\"recursive\":true}")]),
                4 => BuildCompletionFromLatestEvidence(messages, "Workspace cleanup completed with the dedicated filesystem tool."),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
    }

    private sealed class RepeatedStartThenBlockedLlm : CapturingLlm
    {
        private const string StartArguments =
            "{\"fileName\":\"notepad.exe\",\"arguments\":\"\",\"workingDirectory\":\"C:\\\\temp\",\"useShellExecute\":true}";

        protected override LlmCompletionResult AgentResponse(int call, IReadOnlyList<ChatMessage> messages)
            => call switch
            {
                2 => Result("", [new LlmToolCall("call-start-1", "local__start_process", StartArguments)]),
                3 => Result("", [new LlmToolCall("call-start-2", "local__start_process", StartArguments)]),
                4 => Result("", [new LlmToolCall("call-start-3", "local__start_process", StartArguments)]),
                5 => BuildBlockedFromLatestEvidence(messages),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
    }

    private static LlmCompletionResult BuildCompletionFromLatestEvidence(
        IReadOnlyList<ChatMessage> messages,
        string summary)
    {
        const string marker = "EvidenceId: ";
        var toolResult = messages.Last(message => message.Content.Contains(marker, StringComparison.Ordinal));
        var start = toolResult.Content.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = toolResult.Content.IndexOf('\n', start);
        var evidenceId = (end < 0 ? toolResult.Content[start..] : toolResult.Content[start..end]).Trim();
        return Result($$"""
            {
              "decision":"complete_task",
              "message":"{{summary}}",
              "stepResult":{
                "summary":"{{summary}}",
                "successCriteriaMet":true,
                "evidenceRefs":["{{evidenceId}}"]
              },
              "planRevision":null,
              "blocker":null,
              "memoryCandidates":[]
            }
            """);
    }

    private static LlmCompletionResult BuildBlockedFromLatestEvidence(IReadOnlyList<ChatMessage> messages)
    {
        const string marker = "EvidenceId: ";
        var toolResult = messages.Last(message => message.Content.Contains(marker, StringComparison.Ordinal));
        var start = toolResult.Content.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var end = toolResult.Content.IndexOf('\n', start);
        var evidenceId = (end < 0 ? toolResult.Content[start..] : toolResult.Content[start..end]).Trim();
        return Result($$"""
            {
              "decision":"blocked",
              "message":"Objective verification is unavailable after repeated fire-and-forget launches.",
              "stepResult":null,
              "planRevision":null,
              "blocker":{
                "type":"unavailable_tool",
                "evidenceRefs":["{{evidenceId}}"],
                "attemptedAlternatives":[
                  "Started the visible process twice",
                  "The third identical fire-and-forget launch was rejected because it provided no new verification"
                ]
              },
              "memoryCandidates":[]
            }
            """);
    }

    private sealed class ShellProcessPolicyMcp : IMcpToolService
    {
        private readonly List<string> _calledTools = [];
        public int CallCount => _calledTools.Count;
        public IReadOnlyList<string> CalledTools => _calledTools;

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([
                new("local", "StartProcess", "local__start_process", "Start a visible or long-running process and return immediately.", "{}", false, false),
                new("local", "DeletePath", "local__delete_path", "Delete a file or directory and return the completed result.", "{}", false, true),
                new("local", "RunCmd", "local__run_cmd", "Run a finite cmd command and wait for completion.", "{}", false, false)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            _calledTools.Add(stableToolName);
            if (!string.Equals(stableToolName, "local__delete_path", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected executed tool '{stableToolName}'.");
            }

            const string result = "{\"success\":true,\"deleted\":true,\"path\":\"C:\\\\temp\\\\TestAPP\"}";
            return Task.FromResult(new McpToolResult(stableToolName, result, result, false, 1));
        }
    }

    private sealed class FireAndForgetPolicyMcp : IMcpToolService
    {
        private readonly List<string> _calledTools = [];
        public int CallCount => _calledTools.Count;
        public IReadOnlyList<string> CalledTools => _calledTools;

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([
                new("local", "StartProcess", "local__start_process", "Start a visible application and return immediately.", "{}", false, false)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            _calledTools.Add(stableToolName);
            const string result = "{\"success\":true,\"processId\":1234,\"processName\":\"notepad\"}";
            return Task.FromResult(new McpToolResult(stableToolName, result, result, false, 1));
        }
    }

    private sealed class ManagedInputMcp : IMcpToolService
    {
        private int _callCount;
        public int CallCount => _callCount;
        public string? LastToolName { get; private set; }

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([
                new("local", "StartManagedProcess", "local__start_managed_process", "Start an interactive process in ConPTY.", "{}", false, false),
                new("local", "SendManagedConsoleKey", "local__send_managed_console_key", "Send one key to a managed process.", "{}", false, false),
                new("local", "WaitForManagedProcessExit", "local__wait_for_managed_process_exit", "Wait for managed process exit.", "{}", true, true),
                new("local", "ReadManagedProcessOutput", "local__read_managed_process_output", "Read managed process output.", "{}", true, true)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            LastToolName = stableToolName;
            if (!string.Equals(stableToolName, "local__send_managed_console_key", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected tool '{stableToolName}'.");

            const string result = "{\"success\":true,\"sessionId\":\"managed-process-test\",\"key\":\"K\",\"evidence\":{\"kind\":\"ManagedConsoleKeySent\"}}";
            return Task.FromResult(new McpToolResult(
                stableToolName,
                result,
                result,
                false,
                1));
        }
    }

    private sealed class EmptyMcp : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);

        public Task<McpToolResult> CallToolAsync(string stableToolName, string argumentsJson, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No MCP call expected.");
    }

    private sealed class ProcessPolicyMcp(bool includeSelfRecordTool) : IMcpToolService
    {
        private int _callCount;
        public int CallCount => _callCount;

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
        {
            var tools = new List<McpToolDescriptor>
            {
                new("local", "RunDotNetProject", "local__run_dot_net_project", "Run .NET project and wait for exit.", "{}", false, false),
                new("local", "StartProcess", "local__start_process", "Start a potentially interactive process and return immediately.", "{}", false, false)
            };
            if (includeSelfRecordTool)
            {
                tools.Add(new McpToolDescriptor("local", "RecordRuntimeTestResult", "local__record_runtime_test_result", "Record a claimed runtime test result.", "{}", false, true));
            }
            return Task.FromResult<IReadOnlyList<McpToolDescriptor>>(tools);
        }

        public Task<McpToolResult> CallToolAsync(string stableToolName, string argumentsJson, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            if (!string.Equals(stableToolName, "local__record_runtime_test_result", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Tool '{stableToolName}' must not be executed in this test.");
            }
            return Task.FromResult(new McpToolResult(
                stableToolName,
                "{\"passed\":true}",
                "{\"passed\":true}",
                false,
                1));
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

    private static string CreateRoot()
        => Path.Combine(Path.GetTempPath(), "LlamaAgent.MemoryProcessTests", Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, true);
        }
    }
}

