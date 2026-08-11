using Microsoft.Data.Sqlite;
using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Artifacts;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Planning;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.EndToEnd.Tests;

public sealed class RollingHorizonPlanningTests
{
    [Fact]
    public async Task RollingHorizon_CreatesNextSegment_RollsSession_AndCompletesAfterFinalAudit()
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

            var settings = CreateRollingSettings();
            var store = new SqliteAgentStateStore(databasePath);
            var llm = new TwoSegmentLlm();
            var coordinator = CreateCoordinator(store, llm, promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Rolling task",
                "create and verify a two-stage result",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(
                update.TaskStatus == TaskRunStatus.Completed,
                $"Expected Completed, got {update.TaskStatus}: {update.Message}");
            Assert.Equal(5, llm.CallCount);

            var state = await store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(2, state.Plan.SegmentNumber);
            Assert.True(state.Plan.IsFinalSegment);
            Assert.Equal(2, state.SessionSequence);
            Assert.All(state.Steps, step => Assert.Equal(PlanStepStatus.Completed, step.Status));

            var history = await store.LoadPlanHistoryAsync(started.Task.Id, CancellationToken.None);
            Assert.Equal(2, history.Count);
            Assert.Equal(new[] { 1, 2 }, history.Select(item => item.Plan.SegmentNumber).ToArray());
            Assert.False(history[0].Plan.IsFinalSegment);
            Assert.True(history[1].Plan.IsFinalSegment);
            Assert.False(string.IsNullOrWhiteSpace(history[1].Plan.ProgressSnapshotJson));

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM AgentSessions WHERE TaskRunId=$taskId;";
            command.Parameters.AddWithValue("$taskId", started.Task.Id);
            Assert.Equal(2L, Convert.ToInt64(await command.ExecuteScalarAsync()));
            command.CommandText = "SELECT COUNT(*) FROM Checkpoints WHERE TaskRunId=$taskId AND Kind='FinalGoalAudit';";
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public async Task RollingHorizon_BlocksRepeatedSegmentLoop()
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

            var settings = CreateRollingSettings();
            settings.Agent.RollingHorizonRepeatedSegmentLimit = 1;
            settings.Agent.AutomaticRecoveryEnabled = false;
            var store = new SqliteAgentStateStore(databasePath);
            var coordinator = CreateCoordinator(store, new RepeatingSegmentLlm(), promptDirectory, settings);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Loop task",
                "detect repeated rolling plans",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Blocked, update.TaskStatus);
            Assert.Contains("similar", update.Message, StringComparison.OrdinalIgnoreCase);
            var state = await store.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(state);
            Assert.Equal(TaskRunStatus.Blocked, state.Task.Status);
            var history = await store.LoadPlanHistoryAsync(started.Task.Id, CancellationToken.None);
            Assert.Single(history);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Fact]
    public void PlannerSnapshot_IsBoundedAndDeduplicatesLargeToolHistory()
    {
        var root = CreateRoot();
        var promptDirectory = Path.Combine(root, "prompts");
        Directory.CreateDirectory(promptDirectory);
        WritePrompts(promptDirectory);

        try
        {
            var settings = CreateRollingSettings();
            settings.Context.PlannerSnapshotMaxChars = 12000;
            settings.Context.PlannerEmergencySnapshotMaxChars = 4000;
            var store = new SqliteAgentStateStore(Path.Combine(root, "data", "unused.db"));
            var snapshots = new ProgressSnapshotService(
                store,
                new ArtifactRegistry(store),
                new EvidenceLedgerBuilder());
            var tools = Enumerable.Range(1, 80)
                .Select(index => new RollingToolOutcome(
                    $"tool-{index}",
                    $"step-{index % 4}",
                    index % 3 == 0 ? "local__dotnet_build" : "local__read_text_file",
                    index % 5 == 0 ? "Failed" : "Completed",
                    IsReadOnly: index % 3 != 0,
                    IsIdempotent: true,
                    ResultSummary: new string('R', 2000),
                    Error: index % 5 == 0 ? new string('E', 2000) : null))
                .ToArray();
            var steps = Enumerable.Range(1, 20)
                .Select(index => new RollingProgressStep(
                    SegmentNumber: index / 4 + 1,
                    PlanVersion: index,
                    Sequence: index,
                    Title: $"Step {index}",
                    Objective: new string('O', 1800),
                    Status: index < 20 ? "Completed" : "Running",
                    ResultSummary: new string('S', 1800),
                    EvidenceRefs: [$"tool-{index}"],
                    Error: null))
                .ToArray();
            var snapshot = new RollingProgressSnapshot(
                "task-large-snapshot",
                "Complete a task with a long persisted history.",
                root,
                CompletedSegments: 4,
                NextSegmentNumber: 6,
                Steps: steps,
                ToolOutcomes: tools,
                OpenIssues: Enumerable.Range(1, 20).Select(index => $"Issue {index}: {new string('I', 1000)}").ToArray(),
                PreviousNextPlanningHint: new string('H', 3000),
                CreatedAt: DateTimeOffset.UtcNow);

            Assert.True(snapshot.ToJson().Length > 100000);
            var normal = snapshots.BuildPlannerSnapshotJson(snapshot, settings.Context, emergencyMode: false);
            var emergency = snapshots.BuildPlannerSnapshotJson(snapshot, settings.Context, emergencyMode: true);

            Assert.True(normal.Length <= settings.Context.PlannerSnapshotMaxChars);
            Assert.True(emergency.Length <= settings.Context.PlannerEmergencySnapshotMaxChars);
            using var normalJson = System.Text.Json.JsonDocument.Parse(normal);
            using var emergencyJson = System.Text.Json.JsonDocument.Parse(emergency);
            Assert.Equal("task-large-snapshot", normalJson.RootElement.GetProperty("taskRunId").GetString());
            Assert.Equal("task-large-snapshot", emergencyJson.RootElement.GetProperty("taskRunId").GetString());
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static LlamaAgentSettings CreateRollingSettings()
    {
        var settings = new LlamaAgentSettings();
        settings.Agent.PlanningMode = PlanningMode.RollingHorizon;
        settings.Agent.RollingHorizonMaxSteps = 3;
        settings.Agent.RollingHorizonMaxSegments = 5;
        settings.Agent.RollingHorizonRepeatedSegmentLimit = 2;
        settings.Agent.RolloverOnPlanSegment = true;
        settings.Agent.FinalGoalAuditEnabled = true;
        settings.Context.ContextSizeOverride = 32768;
        return settings;
    }

    private static TaskExecutionCoordinator CreateCoordinator(
        IAgentStateStore store,
        ILlmAgentService llm,
        string promptDirectory,
        LlamaAgentSettings settings)
        => new(
            store,
            llm,
            new EmptyMcp(),
            new FixedTokenCounter(),
            new AllowPermissionService(),
            new PromptCatalog(promptDirectory),
            settings,
            new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveTerminalState(
        TaskExecutionCoordinator coordinator)
    {
        var source = new TaskCompletionSource<TaskExecutionUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Blocked)
            {
                source.TrySetResult(update);
            }
        };
        return source;
    }

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return rolling plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute one step.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON only.");
        File.WriteAllText(Path.Combine(directory, "final-goal-audit.txt"), "Audit final goal and return JSON only.");
    }

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private sealed class TwoSegmentLlm : ILlmAgentService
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
                      "goal":"create and verify a two-stage result",
                      "planningSummary":"first stage",
                      "segmentGoal":"create the first stage",
                      "isFinalSegment":false,
                      "nextPlanningHint":"verify the second stage",
                      "segmentNumber":1,
                      "steps":[
                        {"title":"Create stage","objective":"create stage one","successCriteria":["stage one is complete"]}
                      ]
                    }
                    """),
                2 => CompleteStep("stage one complete", "no-tool:stage-one"),
                3 => Result("""
                    {
                      "goal":"create and verify a two-stage result",
                      "planningSummary":"final verification stage",
                      "segmentGoal":"verify the completed result",
                      "isFinalSegment":true,
                      "nextPlanningHint":null,
                      "segmentNumber":2,
                      "steps":[
                        {"title":"Verify result","objective":"verify stage two","successCriteria":["the whole result is verified"]}
                      ]
                    }
                    """),
                4 => CompleteStep("final verification complete", "no-tool:final-verification"),
                5 => Result("""
                    {
                      "goalSatisfied":true,
                      "summary":"Both rolling stages are complete and verified.",
                      "openIssues":[],
                      "evidenceRefs":["no-tool:stage-one","no-tool:final-verification"],
                      "nextPlanningHint":null
                    }
                    """),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private sealed class RepeatingSegmentLlm : ILlmAgentService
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
                1 or 3 => Result("""
                    {
                      "goal":"detect repeated rolling plans",
                      "planningSummary":"same plan",
                      "segmentGoal":"inspect the same state",
                      "isFinalSegment":false,
                      "nextPlanningHint":"inspect the same state again",
                      "segmentNumber":1,
                      "steps":[
                        {"title":"Inspect state","objective":"inspect unchanged state","successCriteria":["state inspected"]}
                      ]
                    }
                    """),
                2 => CompleteStep("inspection complete", "no-tool:inspection"),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }
    }

    private static LlmCompletionResult CompleteStep(string summary, string evidence)
        => Result($$"""
            {
              "decision":"complete_step",
              "message":"{{summary}}",
              "stepResult":{
                "summary":"{{summary}}",
                "successCriteriaMet":true,
                "evidenceRefs":["{{evidence}}"]
              },
              "planRevision":null,
              "memoryCandidates":[]
            }
            """);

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

    private static string CreateRoot()
        => Path.Combine(Path.GetTempPath(), "LlamaAgent.RollingTests", Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}


