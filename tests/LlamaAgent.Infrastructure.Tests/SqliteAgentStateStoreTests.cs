using System.Text.Json;
using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.Infrastructure.Tests;

public sealed class SqliteAgentStateStoreTests
{

    [Fact]
    public async Task Store_PersistsOriginalAndNormalizedGoalsSeparately()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.GoalNormalizationTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Tesla quote",
                "Znajdź aktualną cenę akcji Tesla.",
                workspace,
                new PlanDraft(
                    "Find the current Tesla stock price.",
                    [new PlanStepDraft("Research", "Find the current quote.", ["A current price is returned."], PlanStepKind.WebResearch)]),
                "{}",
                CancellationToken.None,
                normalizedGoal: "Find the current Tesla stock price.");

            Assert.Equal("Znajdź aktualną cenę akcji Tesla.", state.Task.OriginalGoal);
            Assert.Equal("Find the current Tesla stock price.", state.Task.NormalizedGoal);
            Assert.Equal("Find the current Tesla stock price.", state.Plan.Goal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_PersistsStepKindAndTaskArtifacts()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.ArtifactTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Artifacts",
                "create project",
                workspace,
                new PlanDraft(
                    "create project",
                    [new PlanStepDraft("Scaffold", "Create .NET project", ["csproj exists"], PlanStepKind.ScaffoldProject)]),
                "{}",
                CancellationToken.None);

            Assert.Equal(PlanStepKind.ScaffoldProject, state.Steps[0].StepKind);

            var artifact = new TaskArtifact(
                "artifact-test",
                state.Task.Id,
                "DotNetProject",
                Path.Combine(workspace, "App"),
                """{"projectFile":"App.csproj"}""",
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            await store.UpsertTaskArtifactAsync(artifact, CancellationToken.None);

            var artifacts = await store.LoadCurrentArtifactsAsync(state.Task.Id, CancellationToken.None);

            var loaded = Assert.Single(artifacts);
            Assert.Equal("DotNetProject", loaded.ArtifactType);
            Assert.Equal(Path.GetFullPath(Path.Combine(workspace, "App")), loaded.CanonicalPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_KeepsCollectionArtifactsButSupersedesCanonicalSingletons()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.ArtifactCollectionTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Artifact collections",
                "create project",
                workspace,
                new PlanDraft(
                    "create project",
                    [new PlanStepDraft("Scaffold", "Create .NET project", ["csproj exists"], PlanStepKind.ScaffoldProject)]),
                "{}",
                CancellationToken.None);
            var now = DateTimeOffset.UtcNow;

            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "source-a", state.Task.Id, "SourceFile", Path.Combine(workspace, "Program.cs"), "{}", true, now, now), CancellationToken.None);
            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "source-b", state.Task.Id, "SourceFile", Path.Combine(workspace, "Worker.cs"), "{}", true, now, now), CancellationToken.None);
            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "metadata-a", state.Task.Id, "PackageApiMetadata", Path.Combine(workspace, "package-a"), "{}", true, now, now), CancellationToken.None);
            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "metadata-b", state.Task.Id, "PackageApiMetadata", Path.Combine(workspace, "package-b"), "{}", true, now, now), CancellationToken.None);
            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "project-a", state.Task.Id, "DotNetProject", Path.Combine(workspace, "AppA"), "{}", true, now, now), CancellationToken.None);
            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "project-b", state.Task.Id, "DotNetProject", Path.Combine(workspace, "AppB"), "{}", true, now, now), CancellationToken.None);

            var artifacts = await store.LoadCurrentArtifactsAsync(state.Task.Id, CancellationToken.None);

            Assert.Equal(2, artifacts.Count(item => item.ArtifactType == "SourceFile"));
            Assert.Equal(2, artifacts.Count(item => item.ArtifactType == "PackageApiMetadata"));
            var canonicalProject = Assert.Single(artifacts, item => item.ArtifactType == "DotNetProject");
            Assert.Equal(Path.GetFullPath(Path.Combine(workspace, "AppB")), canonicalProject.CanonicalPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_SupersedesRepeatedCurrentArtifactAtSameCanonicalPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.ArtifactDedupTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Artifact deduplication",
                "inspect API",
                workspace,
                new PlanDraft(
                    "inspect API",
                    [new PlanStepDraft("Inspect API", "Inspect installed DLL", ["API facts exist"], PlanStepKind.ApiGrounding)]),
                "{}",
                CancellationToken.None);
            var now = DateTimeOffset.UtcNow;
            var assemblyPath = Path.Combine(workspace, "Package.dll");

            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "api-old",
                state.Task.Id,
                "ApiFacts",
                assemblyPath,
                """{"packageId":"Package","packageVersion":"1.0.0","verifiedMembers":["Old.Member"]}""",
                true,
                now,
                now), CancellationToken.None);
            await store.UpsertTaskArtifactAsync(new TaskArtifact(
                "api-new",
                state.Task.Id,
                "ApiFacts",
                assemblyPath,
                """{"packageId":"Package","packageVersion":"1.0.0","verifiedMembers":["New.Member"]}""",
                true,
                now.AddSeconds(1),
                now.AddSeconds(1)), CancellationToken.None);

            var current = await store.LoadCurrentArtifactsAsync(state.Task.Id, CancellationToken.None);
            var apiFacts = Assert.Single(current, artifact => artifact.ArtifactType == "ApiFacts");
            Assert.Equal("api-new", apiFacts.Id);
            Assert.Contains("New.Member", apiFacts.MetadataJson, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_PersistsContextRolloverCountAndResetsItOnDurableProgress()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.ContextRolloverTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Context rollover",
                "execute one step",
                workspace,
                new PlanDraft(
                    "execute one step",
                    [new PlanStepDraft("Execute", "Execute the step", ["completed"], PlanStepKind.Implement)]),
                "{}",
                CancellationToken.None);
            var step = state.Steps[0];

            var first = await store.RegisterContextRolloverAsync(
                state.Task.Id,
                state.Plan.Id,
                step.Id,
                "fingerprint-a",
                39000,
                CancellationToken.None);
            var reopenedStore = new SqliteAgentStateStore(databasePath);
            var second = await reopenedStore.RegisterContextRolloverAsync(
                state.Task.Id,
                state.Plan.Id,
                step.Id,
                "fingerprint-a",
                38500,
                CancellationToken.None);
            var afterProgress = await reopenedStore.RegisterContextRolloverAsync(
                state.Task.Id,
                state.Plan.Id,
                step.Id,
                "fingerprint-b",
                37000,
                CancellationToken.None);

            Assert.Equal(1, first.ConsecutiveRollovers);
            Assert.True(first.ProgressChanged);
            Assert.Equal(2, second.ConsecutiveRollovers);
            Assert.False(second.ProgressChanged);
            Assert.Equal(1, afterProgress.ConsecutiveRollovers);
            Assert.True(afterProgress.ProgressChanged);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_ResetTaskExecutionLimitsStartsFreshAfterUserReview()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.ReviewResetTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Review reset",
                "continue after review",
                workspace,
                new PlanDraft(
                    "continue after review",
                    [new PlanStepDraft("Verify", "Verify output", ["verified"], PlanStepKind.RuntimeVerify)]),
                "{}",
                CancellationToken.None);
            var step = state.Steps[0];

            await store.SetStepRunningAsync(state.Task.Id, step.Id, CancellationToken.None);
            await store.InitializeTaskExecutionBudgetAsync(state.Task.Id, 150, 250, CancellationToken.None);
            await store.RegisterRecoveryAttemptAsync(state.Task.Id, "same-progress", CancellationToken.None);
            await store.RegisterRecoveryAttemptAsync(state.Task.Id, "same-progress", CancellationToken.None);
            await store.RegisterContextRolloverAsync(
                state.Task.Id,
                state.Plan.Id,
                step.Id,
                "same-progress",
                40000,
                CancellationToken.None);
            await store.RegisterContextRolloverAsync(
                state.Task.Id,
                state.Plan.Id,
                step.Id,
                "same-progress",
                39000,
                CancellationToken.None);

            await store.ResetTaskExecutionLimitsAsync(state.Task.Id, step.Id, CancellationToken.None);

            var llm = await store.TryConsumeTaskExecutionBudgetAsync(
                state.Task.Id,
                TaskExecutionBudgetKind.LlmCall,
                maximumCount: 1,
                maximumDurationMinutes: 1,
                CancellationToken.None);
            var tool = await store.TryConsumeTaskExecutionBudgetAsync(
                state.Task.Id,
                TaskExecutionBudgetKind.ToolCall,
                maximumCount: 1,
                maximumDurationMinutes: 1,
                CancellationToken.None);
            var recovery = await store.RegisterRecoveryAttemptAsync(
                state.Task.Id,
                "same-progress",
                CancellationToken.None);
            var rollover = await store.RegisterContextRolloverAsync(
                state.Task.Id,
                state.Plan.Id,
                step.Id,
                "same-progress",
                38000,
                CancellationToken.None);
            var reloaded = await store.LoadActiveTaskAsync(state.Task.Id, CancellationToken.None);

            Assert.True(llm.Allowed);
            Assert.Equal(1, llm.LlmCalls);
            Assert.True(tool.Allowed);
            Assert.Equal(1, tool.ToolCalls);
            Assert.True(recovery.ProgressChanged);
            Assert.Equal(1, recovery.ConsecutiveAttempts);
            Assert.True(rollover.ProgressChanged);
            Assert.Equal(1, rollover.ConsecutiveRollovers);
            Assert.NotNull(reloaded);
            Assert.Equal(0, reloaded.Steps[0].AttemptCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_PersistsAndResolvesTaskReviewRequest()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.TaskReviewTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Review task",
                "complete after review",
                workspace,
                new PlanDraft(
                    "complete after review",
                    [new PlanStepDraft("Execute", "Execute", ["completed"], PlanStepKind.Implement)]),
                "{}",
                CancellationToken.None);
            var step = state.Steps[0];

            var request = await store.CreateTaskReviewRequestAsync(
                state.Task.Id,
                step.Id,
                "RepeatedNoOp",
                "The same operation repeated without progress.",
                TaskReviewAction.ApplyGuidanceAndResume,
                [
                    TaskReviewAction.ApplyGuidanceAndResume,
                    TaskReviewAction.RevisePlanWithGuidance,
                    TaskReviewAction.ResumeUnchanged
                ],
                requiredInput: true,
                CancellationToken.None);
            var reopenedStore = new SqliteAgentStateStore(databasePath);
            var loaded = await reopenedStore.LoadOpenTaskReviewRequestAsync(state.Task.Id, CancellationToken.None);

            Assert.NotNull(loaded);
            Assert.Equal(request.Id, loaded.Id);
            Assert.Equal(step.Id, loaded.StepId);
            Assert.True(loaded.RequiredInput);
            Assert.Contains(TaskReviewAction.RevisePlanWithGuidance, loaded.AvailableActions);

            var response = await reopenedStore.ResolveTaskReviewRequestAsync(
                request.Id,
                state.Task.Id,
                TaskReviewAction.ApplyGuidanceAndResume,
                "Use the existing API evidence and continue with implementation.",
                CancellationToken.None);

            Assert.Equal(request.Id, response.ReviewRequestId);
            Assert.Equal(TaskReviewAction.ApplyGuidanceAndResume, response.SelectedAction);
            Assert.Null(await reopenedStore.LoadOpenTaskReviewRequestAsync(state.Task.Id, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Store_PersistsPlanRolloverAndRecoveryLifecycle()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.StateTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var plan = new PlanDraft(
                "test goal",
                [
                    new PlanStepDraft("Inspect", "Inspect state", ["inspection evidence exists"]),
                    new PlanStepDraft("Verify", "Verify state", ["verification passes"])
                ]);

            var state = await store.CreateTaskWithPlanAsync(
                "Lifecycle",
                "test goal",
                workspace,
                plan,
                "{}",
                CancellationToken.None);
            Assert.Equal(1, state.SessionSequence);
            Assert.Equal(PlanStepStatus.Ready, state.Steps[0].Status);

            await store.SaveMcpServerSnapshotsAsync(
                state.SessionId,
                [
                    new McpServerCatalogSnapshot(
                        "local-a",
                        "http://127.0.0.1:5056/mcp",
                        JsonSerializer.Serialize(new { status = "ready", tools = new[] { "local_a__server_info" } })),
                    new McpServerCatalogSnapshot(
                        "local-b",
                        "http://127.0.0.1:5057/mcp",
                        JsonSerializer.Serialize(new { status = "unavailable", tools = Array.Empty<string>() }))
                ],
                CancellationToken.None);

            await using (var verification = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString()))
            {
                await verification.OpenAsync();
                await using var snapshotCommand = verification.CreateCommand();
                snapshotCommand.CommandText = "SELECT COUNT(*) FROM McpServerSnapshots WHERE SessionId=$sessionId;";
                snapshotCommand.Parameters.AddWithValue("$sessionId", state.SessionId);
                Assert.Equal(2L, Convert.ToInt64(await snapshotCommand.ExecuteScalarAsync()));
            }

            await store.SetStepRunningAsync(state.Task.Id, state.Steps[0].Id, CancellationToken.None);
            await store.CompleteStepAsync(
                state.Task.Id,
                state.Steps[0].Id,
                new StepResult("done", true, ["no-tool:test"]),
                [],
                CancellationToken.None);
            state = (await store.LoadActiveTaskAsync(state.Task.Id, CancellationToken.None))!;
            Assert.Equal(PlanStepStatus.Completed, state.Steps[0].Status);
            Assert.Equal(PlanStepStatus.Ready, state.Steps[1].Status);

            var packet = JsonSerializer.Serialize(new { taskRunId = state.Task.Id, currentStep = state.Steps[1].Id });
            var summary = JsonSerializer.Serialize(new { goal = state.Task.OriginalGoal, currentState = "second step" });
            state = await store.RolloverSessionAsync(
                state.Task.Id,
                packet,
                summary,
                1234,
                CancellationToken.None);
            Assert.Equal(2, state.SessionSequence);

            var descriptor = new McpToolDescriptor(
                "test",
                "read_state",
                "test__read_state",
                "read",
                "{\"type\":\"object\"}",
                true,
                true);
            var toolCallId = await store.RecordToolCallRequestedAsync(
                state.Task.Id,
                state.SessionId,
                state.Steps[1].Id,
                "external-1",
                descriptor,
                "{}",
                CancellationToken.None);
            await store.MarkToolCallDispatchedAsync(toolCallId, CancellationToken.None);

            var unknown = await store.PrepareRecoveryAsync(state.Task.Id, CancellationToken.None);
            var recoverable = Assert.Single(unknown);
            Assert.Equal(toolCallId, recoverable.Id);
            Assert.True(recoverable.IsReadOnly);

            state = await store.StartRecoverySessionAsync(
                state.Task.Id,
                JsonSerializer.Serialize(new { recovered = true }),
                CancellationToken.None);
            Assert.Equal(3, state.SessionSequence);
            Assert.Equal(TaskRunStatus.Running, state.Task.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
    [Fact]
    public async Task Store_PersistsWholeTaskBudgetsAndResetsNoProgressCounterWhenFingerprintChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.BudgetTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true)
                .InitializeAsync(CancellationToken.None);
            var store = new SqliteAgentStateStore(databasePath);
            var state = await store.CreateTaskWithPlanAsync(
                "Budget persistence",
                "verify durable task budgets",
                workspace,
                new PlanDraft(
                    "verify durable task budgets",
                    [new PlanStepDraft("Verify", "Verify budgets", ["budgets persist"])]),
                "{}",
                CancellationToken.None);

            await store.InitializeTaskExecutionBudgetAsync(state.Task.Id, 2, 3, CancellationToken.None);

            var llmAllowed = await store.TryConsumeTaskExecutionBudgetAsync(
                state.Task.Id,
                TaskExecutionBudgetKind.LlmCall,
                maximumCount: 3,
                maximumDurationMinutes: 180,
                CancellationToken.None);
            Assert.True(llmAllowed.Allowed);
            Assert.Equal(3, llmAllowed.LlmCalls);

            var llmRejected = await store.TryConsumeTaskExecutionBudgetAsync(
                state.Task.Id,
                TaskExecutionBudgetKind.LlmCall,
                maximumCount: 3,
                maximumDurationMinutes: 180,
                CancellationToken.None);
            Assert.False(llmRejected.Allowed);
            Assert.Equal(TaskExecutionBudgetKind.LlmCall, llmRejected.ExceededKind);
            Assert.Equal(3, llmRejected.LlmCalls);

            var toolAllowed = await store.TryConsumeTaskExecutionBudgetAsync(
                state.Task.Id,
                TaskExecutionBudgetKind.ToolCall,
                maximumCount: 4,
                maximumDurationMinutes: 180,
                CancellationToken.None);
            Assert.True(toolAllowed.Allowed);
            Assert.Equal(4, toolAllowed.ToolCalls);

            var toolRejected = await store.TryConsumeTaskExecutionBudgetAsync(
                state.Task.Id,
                TaskExecutionBudgetKind.ToolCall,
                maximumCount: 4,
                maximumDurationMinutes: 180,
                CancellationToken.None);
            Assert.False(toolRejected.Allowed);
            Assert.Equal(TaskExecutionBudgetKind.ToolCall, toolRejected.ExceededKind);

            var first = await store.RegisterRecoveryAttemptAsync(state.Task.Id, "fingerprint-a", CancellationToken.None);
            var second = await store.RegisterRecoveryAttemptAsync(state.Task.Id, "fingerprint-a", CancellationToken.None);
            var reset = await store.RegisterRecoveryAttemptAsync(state.Task.Id, "fingerprint-b", CancellationToken.None);

            Assert.True(first.ProgressChanged);
            Assert.Equal(1, first.ConsecutiveAttempts);
            Assert.False(second.ProgressChanged);
            Assert.Equal(2, second.ConsecutiveAttempts);
            Assert.True(reset.ProgressChanged);
            Assert.Equal(1, reset.ConsecutiveAttempts);

            await store.AppendTaskRuntimeEventAsync(
                state.Task.Id,
                "TaskStarted",
                "{\"type\":\"TaskStarted\"}",
                DateTimeOffset.Parse("2026-07-23T08:00:00+00:00"),
                CancellationToken.None);
            await store.AppendTaskRuntimeEventAsync(
                state.Task.Id,
                "TaskCompleted",
                "{\"type\":\"TaskCompleted\"}",
                DateTimeOffset.Parse("2026-07-23T08:01:00+00:00"),
                CancellationToken.None);
            var runtimeEvents = await store.LoadTaskRuntimeEventJsonAsync(state.Task.Id, CancellationToken.None);
            Assert.Equal(
                ["{\"type\":\"TaskStarted\"}", "{\"type\":\"TaskCompleted\"}"],
                runtimeEvents);

            await store.SetTaskStatusAsync(
                state.Task.Id,
                TaskRunStatus.PausedNeedsReview,
                "budget exceeded",
                CancellationToken.None);
            var paused = await store.LoadActiveTaskAsync(state.Task.Id, CancellationToken.None);
            Assert.NotNull(paused);
            Assert.Equal(TaskRunStatus.PausedNeedsReview, paused.Task.Status);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT RuntimePhase, LlmCallCount, ToolCallCount, RecoveryAttemptsWithoutProgress, LastProgressFingerprint FROM TaskRuns WHERE Id=$id;";
            command.Parameters.AddWithValue("$id", state.Task.Id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("WaitingForUser", reader.GetString(0));
            Assert.Equal(3, reader.GetInt32(1));
            Assert.Equal(4, reader.GetInt32(2));
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal("fingerprint-b", reader.GetString(4));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}

