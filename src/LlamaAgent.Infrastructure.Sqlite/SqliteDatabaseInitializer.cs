using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Infrastructure.Sqlite;

public sealed class SqliteDatabaseInitializer(
    string databasePath,
    string backupDirectory,
    bool enableWal) : IStorageInitializer
{
    private const int CurrentSchemaVersion = 8;

    public async Task<StorageInitializationResult> InitializeAsync(CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var databaseExistedBeforeInitialization = File.Exists(fullPath) && new FileInfo(fullPath).Length > 0;
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Database path has no parent directory."));
        Directory.CreateDirectory(Path.GetFullPath(backupDirectory));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        };

        await using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "PRAGMA foreign_keys=ON;", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, "PRAGMA busy_timeout=5000;", cancellationToken).ConfigureAwait(false);
        if (enableWal)
        {
            await ExecuteAsync(connection, "PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        }

        await EnsureVersionTableAsync(connection, cancellationToken).ConfigureAwait(false);
        var version = await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (version < CurrentSchemaVersion && databaseExistedBeforeInitialization)
        {
            await BackupAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        if (version < 1)
        {
            await ApplyMigrationOneAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 1;
        }
        if (version < 2)
        {
            await ApplyMigrationTwoAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 2;
        }
        if (version < 3)
        {
            await ApplyMigrationThreeAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 3;
        }
        if (version < 4)
        {
            await ApplyMigrationFourAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 4;
        }
        if (version < 5)
        {
            await ApplyMigrationFiveAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 5;
        }
        if (version < 6)
        {
            await ApplyMigrationSixAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 6;
        }
        if (version < 7)
        {
            await ApplyMigrationSevenAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 7;
        }
        if (version < 8)
        {
            await ApplyMigrationEightAsync(connection, cancellationToken).ConfigureAwait(false);
            version = 8;
        }

        await ReconcileTerminalTaskSessionsAsync(connection, cancellationToken).ConfigureAwait(false);

        var integrity = await ScalarStringAsync(connection, "PRAGMA quick_check;", cancellationToken).ConfigureAwait(false);
        if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SQLite quick_check failed: {integrity}");
        }

        return new StorageInitializationResult(true, fullPath, version, integrity);
    }

    private async Task BackupAsync(SqliteConnection sourceConnection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = $"llama-agent-{DateTime.Now:yyyyMMdd-HHmmss}.db";
        var destination = Path.Combine(Path.GetFullPath(backupDirectory), name);
        var backupBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = destination,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        await using var backupConnection = new SqliteConnection(backupBuilder.ConnectionString);
        await backupConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        sourceConnection.BackupDatabase(backupConnection);
    }

    private static async Task EnsureVersionTableAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS SchemaVersions (
                Version INTEGER NOT NULL PRIMARY KEY,
                AppliedAt TEXT NOT NULL
            );
            """;
        await ExecuteAsync(connection, sql, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM SchemaVersions;";
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task ApplyMigrationOneAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = MigrationOneSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (1, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationTwoAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = MigrationTwoSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (2, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationThreeAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;

        if (await TableExistsAsync(connection, "TaskRuns", cancellationToken).ConfigureAwait(false))
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS TaskRequirementContracts (
                    Id TEXT PRIMARY KEY,
                    TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
                    Version INTEGER NOT NULL,
                    ContractJson TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UNIQUE(TaskRunId, Version)
                );

                CREATE INDEX IF NOT EXISTS IX_TaskRequirementContracts_Task_Version
                    ON TaskRequirementContracts(TaskRunId, Version DESC);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (await TableExistsAsync(connection, "ToolCalls", cancellationToken).ConfigureAwait(false))
        {
            if (!await ColumnExistsAsync(connection, "ToolCalls", "EvidenceTrustLevel", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE ToolCalls ADD COLUMN EvidenceTrustLevel TEXT NOT NULL DEFAULT 'Informational';";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "ToolCalls", "ArtifactValidation", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE ToolCalls ADD COLUMN ArtifactValidation TEXT NOT NULL DEFAULT 'Accepted';";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "ToolCalls", "ArtifactValidationJson", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE ToolCalls ADD COLUMN ArtifactValidationJson TEXT NULL;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (await TableExistsAsync(connection, "SemanticMemories", cancellationToken).ConfigureAwait(false)
            && !await ColumnExistsAsync(connection, "SemanticMemories", "VerificationStatus", cancellationToken).ConfigureAwait(false))
        {
            command.CommandText = "ALTER TABLE SemanticMemories ADD COLUMN VerificationStatus TEXT NOT NULL DEFAULT 'Verified';";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (3, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationFourAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;

        if (await TableExistsAsync(connection, "TaskRuns", cancellationToken).ConfigureAwait(false)
            && !await ColumnExistsAsync(connection, "TaskRuns", "RuntimePhase", cancellationToken).ConfigureAwait(false))
        {
            command.CommandText = "ALTER TABLE TaskRuns ADD COLUMN RuntimePhase TEXT NOT NULL DEFAULT 'Idle';";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (await TableExistsAsync(connection, "PlanSteps", cancellationToken).ConfigureAwait(false))
        {
            if (!await ColumnExistsAsync(connection, "PlanSteps", "StepKind", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE PlanSteps ADD COLUMN StepKind TEXT NOT NULL DEFAULT 'Generic';";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "PlanSteps", "MetadataJson", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE PlanSteps ADD COLUMN MetadataJson TEXT NULL;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (await TableExistsAsync(connection, "TaskRuns", cancellationToken).ConfigureAwait(false))
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS TaskArtifacts (
                    Id TEXT PRIMARY KEY,
                    TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
                    ArtifactType TEXT NOT NULL,
                    CanonicalPath TEXT NOT NULL,
                    MetadataJson TEXT NOT NULL,
                    IsCurrent INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_TaskArtifacts_Task_Type_Current
                    ON TaskArtifacts(TaskRunId, ArtifactType, IsCurrent);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (4, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationFiveAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;

        if (await TableExistsAsync(connection, "TaskRuns", cancellationToken).ConfigureAwait(false))
        {
            if (!await ColumnExistsAsync(connection, "TaskRuns", "LlmCallCount", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE TaskRuns ADD COLUMN LlmCallCount INTEGER NOT NULL DEFAULT 0;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "TaskRuns", "ToolCallCount", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE TaskRuns ADD COLUMN ToolCallCount INTEGER NOT NULL DEFAULT 0;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "TaskRuns", "RecoveryAttemptsWithoutProgress", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE TaskRuns ADD COLUMN RecoveryAttemptsWithoutProgress INTEGER NOT NULL DEFAULT 0;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "TaskRuns", "LastProgressFingerprint", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE TaskRuns ADD COLUMN LastProgressFingerprint TEXT NULL;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            if (!await ColumnExistsAsync(connection, "TaskRuns", "LastProgressAt", cancellationToken).ConfigureAwait(false))
            {
                command.CommandText = "ALTER TABLE TaskRuns ADD COLUMN LastProgressAt TEXT NULL;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (5, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationSixAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS TaskRuntimeEvents(
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                TaskRunId TEXT NOT NULL,
                EventType TEXT NOT NULL,
                EventJson TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY(TaskRunId) REFERENCES TaskRuns(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_TaskRuntimeEvents_TaskRunId_CreatedAt
                ON TaskRuntimeEvents(TaskRunId, CreatedAt, Id);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (6, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationSevenAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS StepContextRolloverState(
                TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
                PlanId TEXT NOT NULL REFERENCES Plans(Id) ON DELETE CASCADE,
                StepId TEXT NOT NULL REFERENCES PlanSteps(Id) ON DELETE CASCADE,
                ConsecutiveRollovers INTEGER NOT NULL DEFAULT 0,
                LastProgressFingerprint TEXT NOT NULL,
                LastInputTokens INTEGER NOT NULL DEFAULT 0,
                LastRolloverAt TEXT NOT NULL,
                PRIMARY KEY(TaskRunId, PlanId, StepId)
            );
            CREATE INDEX IF NOT EXISTS IX_StepContextRolloverState_Task_Step
                ON StepContextRolloverState(TaskRunId, StepId);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (7, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyMigrationEightAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS TaskReviewRequests(
                Id TEXT PRIMARY KEY,
                TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
                StepId TEXT NULL,
                ReasonCode TEXT NOT NULL,
                Summary TEXT NOT NULL,
                RecommendedAction TEXT NOT NULL,
                AvailableActionsJson TEXT NOT NULL,
                RequiredInput INTEGER NOT NULL DEFAULT 1,
                Status TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                ResolvedAt TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_TaskReviewRequests_Task_Status
                ON TaskReviewRequests(TaskRunId, Status, CreatedAt DESC);

            CREATE TABLE IF NOT EXISTS TaskReviewResponses(
                Id TEXT PRIMARY KEY,
                ReviewRequestId TEXT NOT NULL REFERENCES TaskReviewRequests(Id) ON DELETE CASCADE,
                TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
                SelectedAction TEXT NOT NULL,
                UserMessage TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_TaskReviewResponses_Request
                ON TaskReviewResponses(ReviewRequestId, CreatedAt);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "INSERT INTO SchemaVersions(Version, AppliedAt) VALUES (8, $appliedAt);";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", tableName);
        var count = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        return count > 0;
    }

    private static async Task<bool> ColumnExistsAsync(
        SqliteConnection connection,
        string tableName,
        string columnName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task ReconcileTerminalTaskSessionsAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var tableCheck = connection.CreateCommand();
        tableCheck.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('TaskRuns','AgentSessions');";
        var requiredTableCount = Convert.ToInt32(
            await tableCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (requiredTableCount != 2)
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE AgentSessions
            SET Status='Completed',
                EndReason=COALESCE(
                    EndReason,
                    'Task' || (
                        SELECT TaskRuns.Status
                        FROM TaskRuns
                        WHERE TaskRuns.ActiveSessionId=AgentSessions.Id
                    )),
                FinishedAt=COALESCE(
                    FinishedAt,
                    (
                        SELECT TaskRuns.FinishedAt
                        FROM TaskRuns
                        WHERE TaskRuns.ActiveSessionId=AgentSessions.Id
                    ),
                    $now)
            WHERE Status='Running'
              AND EXISTS (
                  SELECT 1
                  FROM TaskRuns
                  WHERE TaskRuns.ActiveSessionId=AgentSessions.Id
                    AND TaskRuns.Status IN ('Completed', 'Failed', 'Cancelled')
              );
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private const string MigrationOneSql = """
        CREATE TABLE TaskRuns (
            Id TEXT PRIMARY KEY,
            Title TEXT NOT NULL,
            OriginalGoal TEXT NOT NULL,
            NormalizedGoal TEXT NOT NULL,
            WorkspacePath TEXT NOT NULL,
            Status TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            StartedAt TEXT NULL,
            FinishedAt TEXT NULL,
            ActivePlanId TEXT NULL,
            ActiveSessionId TEXT NULL,
            LastCheckpointId TEXT NULL,
            SettingsSnapshotId TEXT NULL,
            FailureReason TEXT NULL,
            RuntimePhase TEXT NOT NULL DEFAULT 'Idle',
            LlmCallCount INTEGER NOT NULL DEFAULT 0,
            ToolCallCount INTEGER NOT NULL DEFAULT 0,
            RecoveryAttemptsWithoutProgress INTEGER NOT NULL DEFAULT 0,
            LastProgressFingerprint TEXT NULL,
            LastProgressAt TEXT NULL,
            RowVersion INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE Plans (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            Version INTEGER NOT NULL,
            Goal TEXT NOT NULL,
            Status TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            SupersededAt TEXT NULL,
            ReasonForRevision TEXT NULL,
            UNIQUE(TaskRunId, Version)
        );

        CREATE TABLE PlanSteps (
            Id TEXT PRIMARY KEY,
            PlanId TEXT NOT NULL REFERENCES Plans(Id) ON DELETE CASCADE,
            Sequence INTEGER NOT NULL,
            Title TEXT NOT NULL,
            Objective TEXT NOT NULL,
            SuccessCriteriaJson TEXT NOT NULL,
            Status TEXT NOT NULL,
            AssignedRole TEXT NOT NULL DEFAULT 'Agent',
            AttemptCount INTEGER NOT NULL DEFAULT 0,
            StartedAt TEXT NULL,
            FinishedAt TEXT NULL,
            LastError TEXT NULL,
            ResultSummary TEXT NULL,
            EvidenceJson TEXT NULL,
            StepKind TEXT NOT NULL DEFAULT 'Generic',
            MetadataJson TEXT NULL,
            UNIQUE(PlanId, Sequence)
        );

        CREATE TABLE AgentSessions (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            ParentSessionId TEXT NULL REFERENCES AgentSessions(Id),
            Sequence INTEGER NOT NULL,
            Status TEXT NOT NULL,
            StartReason TEXT NOT NULL,
            EndReason TEXT NULL,
            StartedAt TEXT NOT NULL,
            FinishedAt TEXT NULL,
            InitialContextTokens INTEGER NOT NULL DEFAULT 0,
            FinalContextTokens INTEGER NULL,
            RollingSummaryId TEXT NULL,
            ContinuationPacketJson TEXT NULL,
            UNIQUE(TaskRunId, Sequence)
        );

        CREATE TABLE Messages (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SessionId TEXT NOT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            Sequence INTEGER NOT NULL,
            Role TEXT NOT NULL,
            Content TEXT NOT NULL,
            ReasoningSummary TEXT NULL,
            ToolCallsJson TEXT NULL,
            TokenCount INTEGER NULL,
            CreatedAt TEXT NOT NULL,
            IsIncludedInCurrentContext INTEGER NOT NULL DEFAULT 1,
            UNIQUE(SessionId, Sequence)
        );

        CREATE TABLE Turns (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SessionId TEXT NOT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            StepId TEXT NULL REFERENCES PlanSteps(Id),
            Sequence INTEGER NOT NULL,
            Status TEXT NOT NULL,
            StartedAt TEXT NOT NULL,
            FinishedAt TEXT NULL
        );

        CREATE TABLE ToolCalls (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SessionId TEXT NOT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            StepId TEXT NULL REFERENCES PlanSteps(Id),
            TurnId TEXT NULL REFERENCES Turns(Id),
            ExternalCallId TEXT NULL,
            ServerId TEXT NOT NULL,
            ToolName TEXT NOT NULL,
            ArgumentsJson TEXT NOT NULL,
            Status TEXT NOT NULL,
            IsReadOnly INTEGER NOT NULL DEFAULT 0,
            IsIdempotent INTEGER NOT NULL DEFAULT 0,
            RequestedAt TEXT NOT NULL,
            DispatchedAt TEXT NULL,
            CompletedAt TEXT NULL,
            ResultText TEXT NULL,
            ResultForContext TEXT NULL,
            ErrorText TEXT NULL,
            DurationMs INTEGER NULL
        );

        CREATE TABLE RollingSummaries (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SessionId TEXT NOT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            Version INTEGER NOT NULL,
            CoversMessageFrom INTEGER NOT NULL,
            CoversMessageTo INTEGER NOT NULL,
            SummaryJson TEXT NOT NULL,
            TokenCount INTEGER NOT NULL,
            CreatedAt TEXT NOT NULL,
            UNIQUE(SessionId, Version)
        );

        CREATE TABLE Checkpoints (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SessionId TEXT NOT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            PlanId TEXT NULL REFERENCES Plans(Id),
            StepId TEXT NULL REFERENCES PlanSteps(Id),
            Sequence INTEGER NOT NULL,
            Kind TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            StateJson TEXT NOT NULL,
            RollingSummaryId TEXT NULL REFERENCES RollingSummaries(Id),
            LastMessageSequence INTEGER NULL,
            LastToolCallId TEXT NULL REFERENCES ToolCalls(Id),
            ContextTokenCount INTEGER NOT NULL DEFAULT 0,
            Checksum TEXT NOT NULL,
            UNIQUE(TaskRunId, Sequence)
        );

        CREATE TABLE SemanticMemories (
            Id TEXT PRIMARY KEY,
            Scope TEXT NOT NULL,
            WorkspaceKey TEXT NULL,
            TaskRunId TEXT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            Category TEXT NOT NULL,
            MemoryKey TEXT NOT NULL,
            Content TEXT NOT NULL,
            TagsJson TEXT NOT NULL,
            Importance INTEGER NOT NULL,
            Confidence REAL NOT NULL,
            SourceType TEXT NOT NULL,
            SourceId TEXT NULL,
            CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL,
            ExpiresAt TEXT NULL,
            IsPinned INTEGER NOT NULL DEFAULT 0,
            IsActive INTEGER NOT NULL DEFAULT 1
        );

        CREATE UNIQUE INDEX IX_SemanticMemories_Dedup
            ON SemanticMemories(Scope, COALESCE(WorkspaceKey, ''), MemoryKey);

        CREATE TABLE Events (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SessionId TEXT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            Sequence INTEGER NOT NULL,
            Category TEXT NOT NULL,
            EventType TEXT NOT NULL,
            DataJson TEXT NOT NULL,
            CreatedAt TEXT NOT NULL
        );

        CREATE TABLE SettingsSnapshots (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            SettingsJson TEXT NOT NULL,
            CreatedAt TEXT NOT NULL
        );

        CREATE TABLE McpServerSnapshots (
            Id TEXT PRIMARY KEY,
            SessionId TEXT NOT NULL REFERENCES AgentSessions(Id) ON DELETE CASCADE,
            ServerName TEXT NOT NULL,
            ServerUrl TEXT NOT NULL,
            ToolsJson TEXT NOT NULL,
            CreatedAt TEXT NOT NULL
        );

        CREATE TABLE TaskArtifacts (
            Id TEXT PRIMARY KEY,
            TaskRunId TEXT NOT NULL REFERENCES TaskRuns(Id) ON DELETE CASCADE,
            ArtifactType TEXT NOT NULL,
            CanonicalPath TEXT NOT NULL,
            MetadataJson TEXT NOT NULL,
            IsCurrent INTEGER NOT NULL DEFAULT 1,
            CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL
        );

        CREATE INDEX IX_TaskRuns_Status ON TaskRuns(Status);
        CREATE INDEX IX_PlanSteps_Plan_Status ON PlanSteps(PlanId, Status);
        CREATE INDEX IX_ToolCalls_Status ON ToolCalls(Status);
        CREATE INDEX IX_Checkpoints_Task_Sequence ON Checkpoints(TaskRunId, Sequence DESC);
        CREATE INDEX IX_Messages_Session_Sequence ON Messages(SessionId, Sequence);
        CREATE INDEX IX_TaskArtifacts_Task_Type_Current ON TaskArtifacts(TaskRunId, ArtifactType, IsCurrent);
        """;

    private const string MigrationTwoSql = """
        ALTER TABLE Plans ADD COLUMN SegmentNumber INTEGER NOT NULL DEFAULT 1;
        ALTER TABLE Plans ADD COLUMN IsFinalSegment INTEGER NOT NULL DEFAULT 1;
        ALTER TABLE Plans ADD COLUMN SegmentGoal TEXT NULL;
        ALTER TABLE Plans ADD COLUMN NextPlanningHint TEXT NULL;
        ALTER TABLE Plans ADD COLUMN ProgressSnapshotJson TEXT NULL;
        ALTER TABLE Plans ADD COLUMN Fingerprint TEXT NULL;
        CREATE INDEX IX_Plans_Task_Segment ON Plans(TaskRunId, SegmentNumber);
        """;

}
