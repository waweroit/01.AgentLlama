using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Agent;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.Infrastructure.Tests;

public sealed class SqliteDatabaseInitializerTests
{
    [Fact]
    public async Task InitializeAsync_CreatesSchemaAndEnablesIntegrityCheck()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.Tests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            var result = await initializer.InitializeAsync(CancellationToken.None);

            Assert.True(result.IsReady);
            Assert.Equal(8, result.SchemaVersion);
            Assert.Equal("ok", result.IntegrityStatus, ignoreCase: true);
            Assert.True(File.Exists(databasePath));

            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('TaskRuns','Plans','PlanSteps','AgentSessions','Messages','ToolCalls','Checkpoints','RollingSummaries','SemanticMemories','TaskRequirementContracts','TaskArtifacts','TaskRuntimeEvents','StepContextRolloverState','TaskReviewRequests','TaskReviewResponses');";
                var tableCount = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(15, tableCount);

                command.CommandText = "PRAGMA table_info(TaskRuns);";
                var taskColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    taskColumns.Add(reader.GetString(1));
                }

                Assert.Contains("LlmCallCount", taskColumns);
                Assert.Contains("ToolCallCount", taskColumns);
                Assert.Contains("RecoveryAttemptsWithoutProgress", taskColumns);
                Assert.Contains("LastProgressFingerprint", taskColumns);
                Assert.Contains("LastProgressAt", taskColumns);
            }

            SqliteConnection.ClearAllPools();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task InitializeAsync_MigratesVersionOneDatabaseToRollingPlanSchema_AndCreatesBackup()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.MigrationTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        Directory.CreateDirectory(backupPath);

        try
        {
            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE SchemaVersions(
                        Version INTEGER NOT NULL PRIMARY KEY,
                        AppliedAt TEXT NOT NULL);
                    INSERT INTO SchemaVersions(Version, AppliedAt)
                    VALUES(1, '2026-01-01T00:00:00.0000000+00:00');

                    CREATE TABLE Plans(
                        Id TEXT PRIMARY KEY,
                        TaskRunId TEXT NOT NULL,
                        Version INTEGER NOT NULL,
                        Goal TEXT NOT NULL,
                        Status TEXT NOT NULL,
                        CreatedAt TEXT NOT NULL,
                        SupersededAt TEXT NULL,
                        ReasonForRevision TEXT NULL);
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            var result = await initializer.InitializeAsync(CancellationToken.None);

            Assert.Equal(8, result.SchemaVersion);
            Assert.Equal("ok", result.IntegrityStatus, ignoreCase: true);
            Assert.Single(Directory.EnumerateFiles(backupPath, "*.db"));

            await using var verification = new SqliteConnection($"Data Source={databasePath}");
            await verification.OpenAsync();
            await using var columnCommand = verification.CreateCommand();
            columnCommand.CommandText = "PRAGMA table_info(Plans);";
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var reader = await columnCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(1));
            }

            Assert.Contains("SegmentNumber", columns);
            Assert.Contains("IsFinalSegment", columns);
            Assert.Contains("SegmentGoal", columns);
            Assert.Contains("NextPlanningHint", columns);
            Assert.Contains("ProgressSnapshotJson", columns);
            Assert.Contains("Fingerprint", columns);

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
    public async Task InitializeAsync_ReconcilesRunningSessionForTerminalTask()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.SessionReconcileTests", Guid.NewGuid().ToString("N"));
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
                "Terminal task",
                "complete task with stale session",
                workspace,
                new PlanDraft(
                    "complete task with stale session",
                    [new PlanStepDraft("Finish", "finish", ["finished"])]),
                "{}",
                CancellationToken.None);

            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "UPDATE TaskRuns SET Status='Completed', FinishedAt=$now WHERE Id=$taskId;";
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                command.Parameters.AddWithValue("$taskId", state.Task.Id);
                await command.ExecuteNonQueryAsync();
            }

            await initializer.InitializeAsync(CancellationToken.None);

            await using var verification = new SqliteConnection($"Data Source={databasePath}");
            await verification.OpenAsync();
            await using var verify = verification.CreateCommand();
            verify.CommandText = "SELECT Status, EndReason, FinishedAt FROM AgentSessions WHERE Id=$sessionId;";
            verify.Parameters.AddWithValue("$sessionId", state.SessionId);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Completed", reader.GetString(0));
            Assert.Equal("TaskCompleted", reader.GetString(1));
            Assert.False(reader.IsDBNull(2));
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
