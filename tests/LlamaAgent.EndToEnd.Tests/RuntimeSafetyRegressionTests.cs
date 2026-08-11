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

public sealed class RuntimeSafetyRegressionTests
{
    [Fact]
    public async Task ProsePrimaryResponses_DoNotInvokeJsonRepair_AndRecoverAutomatically()
    {
        var setup = await CreateSetupAsync(new ProseThenCompletionLlm(), new EmptyMcp(), new FixedTokenCounter());
        try
        {
            setup.Settings.Agent.MaxInvalidPrimaryResponseRounds = 3;
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(setup.Coordinator, statuses);

            var started = await setup.Coordinator.StartTaskAsync(
                "Primary response guard",
                "Finish after rejecting prose-only control responses",
                setup.Workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var llm = Assert.IsType<ProseThenCompletionLlm>(setup.Llm);
            Assert.True(
                completed.TaskStatus == TaskRunStatus.Completed,
                $"Expected Completed but got {completed.TaskStatus}: {completed.Message}");
            Assert.Equal(0, llm.RepairCallCount);
            Assert.Equal(5, llm.CallCount);
            Assert.Contains(TaskRunStatus.Recovering, statuses);

            var state = await setup.Store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
            Assert.True(state.SessionSequence >= 2);
        }
        finally
        {
            DeleteRoot(setup.Root);
        }
    }

    [Fact]
    public async Task GenericBlockedDecisionWithoutEvidence_IsRejectedAndRecovered()
    {
        var setup = await CreateSetupAsync(new InvalidBlockerThenCompletionLlm(), new EmptyMcp(), new FixedTokenCounter());
        try
        {
            setup.Settings.Agent.MaxInvalidStructuredDecisionRounds = 1;
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(setup.Coordinator, statuses);

            await setup.Coordinator.StartTaskAsync(
                "Blocker validation",
                "Reject an unsupported terminal blocker and continue",
                setup.Workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(
                completed.TaskStatus == TaskRunStatus.Completed,
                $"Expected Completed but got {completed.TaskStatus}: {completed.Message}");
            Assert.Contains(TaskRunStatus.Recovering, statuses);
            Assert.DoesNotContain(TaskRunStatus.Failed, statuses);
        }
        finally
        {
            DeleteRoot(setup.Root);
        }
    }

    [Fact]
    public async Task RepeatedIdenticalFailedToolCall_IsExecutedOnlyTwice_ThenRecoveryChangesStrategy()
    {
        var mcp = new AlwaysFailingPatchMcp();
        var setup = await CreateSetupAsync(new RepeatedToolThenCompletionLlm(), mcp, new FixedTokenCounter());
        try
        {
            setup.Settings.Agent.RepeatedIdenticalToolFailureLimit = 2;
            setup.Settings.Agent.MaxInvalidPrimaryResponseRounds = 3;
            var statuses = new List<TaskRunStatus>();
            var terminal = ObserveCompletion(setup.Coordinator, statuses);

            await setup.Coordinator.StartTaskAsync(
                "Repeated tool guard",
                "Do not execute an identical failed write forever",
                setup.Workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, completed.TaskStatus);
            Assert.Equal(2, mcp.CallCount);
            Assert.Contains(TaskRunStatus.Recovering, statuses);
        }
        finally
        {
            DeleteRoot(setup.Root);
        }
    }

    [Fact]
    public async Task ContextRolloverPacket_IsFlatBoundedAndOnlyActiveSessionMessagesAreLoaded()
    {
        var tokenCounter = new RolloverOnceTokenCounter();
        var setup = await CreateSetupAsync(new CompletionOnlyLlm(), new EmptyMcp(), tokenCounter);
        try
        {
            setup.Settings.Agent.AutomaticRecoveryEnabled = false;
            setup.Settings.Context.ContinuationPacketMaxChars = 8192;
            var terminal = ObserveCompletion(setup.Coordinator, []);

            var started = await setup.Coordinator.StartTaskAsync(
                "Bounded rollover",
                "Complete after one context rollover",
                setup.Workspace,
                CancellationToken.None);
            var completed = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(
                completed.TaskStatus == TaskRunStatus.Completed,
                $"Expected Completed but got {completed.TaskStatus}: {completed.Message}");
            var state = await setup.Store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(2, state.SessionSequence);
            Assert.All(state.RecentMessages, message => Assert.Equal(state.SessionId, message.SessionId));

            var continuationMessage = state.RecentMessages
                .Single(message => message.Role == MessageRole.Internal);
            Assert.StartsWith("CONTINUATION PACKET\n", continuationMessage.Content, StringComparison.Ordinal);
            var packetJson = continuationMessage.Content[(continuationMessage.Content.IndexOf('\n') + 1)..];
            Assert.True(packetJson.Length <= setup.Settings.Context.ContinuationPacketMaxChars);
            Assert.DoesNotContain("CONTINUATION PACKET", packetJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RECOVERY STATE", packetJson, StringComparison.OrdinalIgnoreCase);

            await using var connection = new SqliteConnection($"Data Source={setup.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*), MAX(length(ContinuationPacketJson))
                FROM AgentSessions
                WHERE TaskRunId=$taskId;
                """;
            command.Parameters.AddWithValue("$taskId", started.Task.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(2L, reader.GetInt64(0));
            Assert.True(reader.GetInt64(1) <= setup.Settings.Context.ContinuationPacketMaxChars);
        }
        finally
        {
            DeleteRoot(setup.Root);
        }
    }

    private static async Task<TestSetup> CreateSetupAsync(
        ILlmAgentService llm,
        IMcpToolService mcp,
        ITokenCounter tokenCounter)
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.RuntimeSafety", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        var promptDirectory = Path.Combine(root, "prompts");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(promptDirectory);
        WritePrompts(promptDirectory);

        await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
            .InitializeAsync(CancellationToken.None);
        var store = new SqliteAgentStateStore(databasePath);
        var settings = CreateSettings();
        var coordinator = new TaskExecutionCoordinator(
            store,
            llm,
            mcp,
            tokenCounter,
            new AllowPermissionService(),
            new PromptCatalog(promptDirectory),
            settings,
            new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
        return new TestSetup(root, databasePath, workspace, store, settings, coordinator, llm);
    }

    private static LlamaAgentSettings CreateSettings()
    {
        var settings = new LlamaAgentSettings();
        settings.Context.ContextSizeOverride = 32768;
        settings.Agent.MaxTurnsPerStep = 20;
        settings.Agent.MaxInvalidPrimaryResponseRounds = 3;
        settings.Agent.MaxInvalidStructuredDecisionRounds = 3;
        settings.Agent.StructuredDecisionRepairAttempts = 3;
        settings.Agent.RepeatedIdenticalToolFailureLimit = 2;
        settings.Agent.AutomaticRecoveryEnabled = true;
        settings.Agent.AutomaticRecoveryInitialDelaySeconds = 0;
        settings.Agent.AutomaticRecoveryMaxDelaySeconds = 1;
        settings.Agent.AutomaticRecoveryReplanAfterAttempts = 5;
        return settings;
    }

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveCompletion(
        TaskExecutionCoordinator coordinator,
        List<TaskRunStatus> statuses)
    {
        var terminal = new TaskCompletionSource<TaskExecutionUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            lock (statuses)
            {
                statuses.Add(update.TaskStatus);
            }
            if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Cancelled or TaskRunStatus.Paused or TaskRunStatus.Blocked or TaskRunStatus.Failed)
            {
                terminal.TrySetResult(update);
            }
        };
        return terminal;
    }

    private static LlmCompletionResult PlanResult()
        => Result("""
            {
              "goal":"runtime safety regression",
              "planningSummary":"single protected step",
              "segmentGoal":"complete the protected runtime step",
              "isFinalSegment":true,
              "nextPlanningHint":null,
              "segmentNumber":1,
              "steps":[
                {
                  "title":"Finish safely",
                  "objective":"complete the protected runtime step",
                  "successCriteria":["the runtime reaches a valid completion"]
                }
              ]
            }
            """);

    private static LlmCompletionResult CompletionResult()
        => Result("""
            {
              "decision":"complete_task",
              "message":"Runtime safety scenario completed.",
              "stepResult":{
                "summary":"The protected scenario completed after recovery.",
                "successCriteriaMet":true,
                "evidenceRefs":["no-tool:runtime-safety"]
              },
              "planRevision":null,
              "blocker":null,
              "memoryCandidates":[]
            }
            """);

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private sealed class ProseThenCompletionLlm : ILlmAgentService
    {
        private int _callCount;
        private int _repairCallCount;
        public int CallCount => _callCount;
        public int RepairCallCount => _repairCallCount;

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
            if (requireJsonObject)
            {
                Interlocked.Increment(ref _repairCallCount);
                return Task.FromResult(Result("""
                    {
                      "decision":"fail_task",
                      "message":"Repair must not create this terminal decision.",
                      "stepResult":null,
                      "planRevision":null,
                      "blocker":null,
                      "memoryCandidates":[]
                    }
                    """));
            }

            return Task.FromResult(call switch
            {
                2 or 3 or 4 => Result("Reading the content of the .csproj file to check for any issues."),
                _ => CompletionResult()
            });
        }
    }

    private sealed class InvalidBlockerThenCompletionLlm : ILlmAgentService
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
                      "decision":"blocked",
                      "message":"The task cannot be completed due to limitations.",
                      "stepResult":null,
                      "planRevision":null,
                      "blocker":null,
                      "memoryCandidates":[]
                    }
                    """),
                3 => CompletionResult(),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class RepeatedToolThenCompletionLlm : ILlmAgentService
    {
        private int _callCount;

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
            if (call is >= 2 and <= 6)
            {
                var toolCall = new LlmToolCall("external-" + call, "fake__patch", "{\"path\":\"Program.cs\",\"oldText\":\"LF\",\"newText\":\"CRLF\"}");
                return Task.FromResult(new LlmCompletionResult("", [toolCall], "tool_calls", 100, 10, "tool"));
            }
            if (call == 7)
            {
                return Task.FromResult(CompletionResult());
            }
            throw new InvalidOperationException($"Unexpected LLM call {call}.");
        }
    }

    private sealed class CompletionOnlyLlm : ILlmAgentService
    {
        private int _callCount;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (messages.Any(message => message.Content.Contains("\"goalSatisfied\"", StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(Result("""
                    {
                      "goalSatisfied":true,
                      "summary":"Runtime safety scenario completed after rollover.",
                      "openIssues":[],
                      "evidenceRefs":["no-tool:runtime-safety"],
                      "requirements":[],
                      "nextPlanningHint":null
                    }
                    """));
            }
            return Task.FromResult(call switch
            {
                1 => PlanResult(),
                >= 2 => CompletionResult(),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class AlwaysFailingPatchMcp : IMcpToolService
    {
        private int _callCount;
        public int CallCount => _callCount;

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>(
            [
                new McpToolDescriptor(
                    "fake",
                    "patch",
                    "fake__patch",
                    "Apply an exact text patch.",
                    "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"oldText\":{\"type\":\"string\"},\"newText\":{\"type\":\"string\"}},\"required\":[\"path\",\"oldText\",\"newText\"]}",
                    false,
                    false)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(new McpToolResult(
                stableToolName,
                "TEXT_NOT_FOUND",
                "TEXT_NOT_FOUND: file uses CRLF but oldText uses LF.",
                true,
                1));
        }
    }

    private sealed class EmptyMcp : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("No MCP call expected.");
    }

    private sealed class FixedTokenCounter : ITokenCounter
    {
        public Task<int> CountChatInputTokensAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellationToken)
            => Task.FromResult(500);
    }

    private sealed class RolloverOnceTokenCounter : ITokenCounter
    {
        private int _stepRequestCount;

        public Task<int> CountChatInputTokensAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            CancellationToken cancellationToken)
        {
            var isStepExecutionRequest = messages.Any(message =>
                message.Content.Contains("CURRENT STEP", StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(isStepExecutionRequest && Interlocked.Increment(ref _stepRequestCount) == 1
                ? 30000
                : 500);
        }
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
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON only without changing semantics.");
        File.WriteAllText(Path.Combine(directory, "final-goal-audit.txt"), "Return final audit JSON only.");
    }

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record TestSetup(
        string Root,
        string DatabasePath,
        string Workspace,
        SqliteAgentStateStore Store,
        LlamaAgentSettings Settings,
        TaskExecutionCoordinator Coordinator,
        ILlmAgentService Llm);
}


