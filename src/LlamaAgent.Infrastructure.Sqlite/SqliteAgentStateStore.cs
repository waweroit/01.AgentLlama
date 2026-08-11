using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Domain;

namespace LlamaAgent.Infrastructure.Sqlite;

public sealed class SqliteAgentStateStore(string databasePath) : IAgentStateStore
{
    private const int MaximumPersistedContinuationPacketChars = 262144;
    private const int MaximumLoadedContextMessageChars = 65536;

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = true
    }.ConnectionString;

    public async Task<ActiveTaskState> CreateTaskWithPlanAsync(
        string title,
        string originalGoal,
        string workspacePath,
        PlanDraft plan,
        string settingsJson,
        CancellationToken cancellationToken,
        string? normalizedGoal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalGoal);
        normalizedGoal = string.IsNullOrWhiteSpace(normalizedGoal)
            ? originalGoal.Trim()
            : normalizedGoal.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        if (plan.Steps.Count == 0)
        {
            throw new InvalidDataException("A task plan must contain at least one step.");
        }

        var taskId = "task-" + Guid.NewGuid().ToString("N");
        var planId = "plan-" + Guid.NewGuid().ToString("N");
        var sessionId = "session-" + Guid.NewGuid().ToString("N");
        var settingsId = "settings-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;

        command.CommandText = """
            INSERT INTO SettingsSnapshots(Id, TaskRunId, SettingsJson, CreatedAt)
            VALUES($id, NULL, $settingsJson, $createdAt);
            """;
        command.Parameters.AddWithValue("$id", settingsId);
        command.Parameters.AddWithValue("$settingsJson", settingsJson);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            INSERT INTO TaskRuns(
                Id, Title, OriginalGoal, NormalizedGoal, WorkspacePath, Status,
                CreatedAt, StartedAt, ActivePlanId, ActiveSessionId, SettingsSnapshotId, RowVersion)
            VALUES(
                $id, $title, $originalGoal, $normalizedGoal, $workspace, 'Planning',
                $createdAt, $createdAt, $planId, $sessionId, $settingsId, 0);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", taskId);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$originalGoal", originalGoal.Trim());
        command.Parameters.AddWithValue("$normalizedGoal", normalizedGoal);
        command.Parameters.AddWithValue("$workspace", Path.GetFullPath(workspacePath));
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        command.Parameters.AddWithValue("$planId", planId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$settingsId", settingsId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "UPDATE SettingsSnapshots SET TaskRunId = $taskId WHERE Id = $settingsId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskId);
        command.Parameters.AddWithValue("$settingsId", settingsId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await InsertPlanAsync(command, taskId, planId, 1, plan, now, cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            INSERT INTO AgentSessions(
                Id, TaskRunId, ParentSessionId, Sequence, Status, StartReason,
                StartedAt, InitialContextTokens)
            VALUES($id, $taskId, NULL, 1, 'Running', 'NewTask', $createdAt, 0);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$taskId", taskId);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "UPDATE TaskRuns SET Status='Running', RuntimePhase='RunningStep', RowVersion=RowVersion+1 WHERE Id=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        var state = await LoadActiveTaskAsync(taskId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Created task could not be loaded.");
        await CreateCheckpointAsync(
            taskId,
            sessionId,
            planId,
            null,
            CheckpointKind.PlanningCompleted,
            new { planVersion = 1, stepCount = plan.Steps.Count },
            0,
            null,
            cancellationToken).ConfigureAwait(false);
        return state;
    }

    public async Task<ActiveTaskState?> LoadActiveTaskAsync(string taskRunId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var task = await LoadTaskAsync(connection, taskRunId, cancellationToken).ConfigureAwait(false);
        if (task is null || task.ActivePlanId is null || task.ActiveSessionId is null)
        {
            return null;
        }

        var plan = await LoadPlanAsync(connection, task.ActivePlanId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException($"Active plan '{task.ActivePlanId}' was not found.");
        var steps = await LoadStepsAsync(connection, plan.Id, cancellationToken).ConfigureAwait(false);
        var sessionSequence = await ReadSessionSequenceAsync(connection, task.ActiveSessionId, cancellationToken).ConfigureAwait(false);
        var messages = await LoadRecentMessagesAsync(
            connection,
            taskRunId,
            task.ActiveSessionId,
            30,
            cancellationToken).ConfigureAwait(false);
        return new ActiveTaskState(task, plan, steps, task.ActiveSessionId, sessionSequence, messages);
    }

    public async Task SaveTaskRequirementContractAsync(
        string taskRunId,
        TaskRequirementContract contract,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO TaskRequirementContracts(Id, TaskRunId, Version, ContractJson, CreatedAt)
            VALUES(
                $id,
                $taskId,
                COALESCE((SELECT MAX(Version) + 1 FROM TaskRequirementContracts WHERE TaskRunId=$taskId), 1),
                $contractJson,
                $createdAt);
            """;
        command.Parameters.AddWithValue("$id", "requirements-" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$contractJson", JsonSerializer.Serialize(contract, AgentJson.Options));
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<TaskRequirementContract?> LoadLatestTaskRequirementContractAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ContractJson
            FROM TaskRequirementContracts
            WHERE TaskRunId=$taskId
            ORDER BY Version DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var json = Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<TaskRequirementContract>(json, AgentJson.Options);
    }

    public async Task<IReadOnlyList<string>> LoadKnownEvidenceIdsAsync(
        string taskRunId,
        string stepId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id
            FROM ToolCalls
            WHERE TaskRunId=$taskId
              AND StepId=$stepId
              AND Status IN ('Completed','Failed')
            ORDER BY RequestedAt;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$stepId", stepId);

        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }

    public async Task<IReadOnlyList<TaskRun>> ListTasksAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, OriginalGoal, NormalizedGoal, WorkspacePath, Status,
                   CreatedAt, StartedAt, FinishedAt, ActivePlanId, ActiveSessionId,
                   LastCheckpointId, FailureReason, RowVersion
            FROM TaskRuns
            WHERE OriginalGoal <> '__default_chat__'
            ORDER BY CreatedAt DESC;
            """;
        var result = new List<TaskRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadTask(reader));
        }
        return result;
    }

    public async Task<IReadOnlyList<PlanSegmentHistory>> LoadPlanHistoryAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var plans = new List<Plan>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, TaskRunId, Version, Goal, Status, CreatedAt, SupersededAt, ReasonForRevision,
                       SegmentNumber, IsFinalSegment, SegmentGoal, NextPlanningHint,
                       ProgressSnapshotJson, Fingerprint
                FROM Plans
                WHERE TaskRunId=$taskId
                ORDER BY Version;
                """;
            command.Parameters.AddWithValue("$taskId", taskRunId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                plans.Add(ReadPlan(reader));
            }
        }

        var result = new List<PlanSegmentHistory>(plans.Count);
        foreach (var plan in plans)
        {
            var steps = await LoadStepsAsync(connection, plan.Id, cancellationToken).ConfigureAwait(false);
            result.Add(new PlanSegmentHistory(plan, steps));
        }
        return result;
    }

    public async Task<IReadOnlyList<RollingToolOutcome>> LoadToolOutcomesAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, StepId, ToolName, Status, IsReadOnly, IsIdempotent,
                   substr(ResultForContext, 1, 2000), substr(ErrorText, 1, 2000),
                   EvidenceTrustLevel, ArtifactValidation
            FROM ToolCalls
            WHERE TaskRunId=$taskId
            ORDER BY RequestedAt;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var result = new List<RollingToolOutcome>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new RollingToolOutcome(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4) != 0,
                reader.GetInt32(5) != 0,
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                Enum.TryParse<EvidenceTrustLevel>(reader.GetString(8), ignoreCase: true, out var trustLevel)
                    ? trustLevel
                    : EvidenceTrustLevel.Informational,
                reader.GetString(9)));
        }
        return result;
    }

    public async Task<IReadOnlyList<ToolAttemptSummary>> LoadToolAttemptsAsync(
        string taskRunId,
        string stepId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, StepId, ToolName, ArgumentsJson, Status, substr(ErrorText, 1, 2000), ArtifactValidation, substr(coalesce(ResultForContext, ResultText, ''), 1, 4000)
            FROM ToolCalls
            WHERE TaskRunId=$taskId AND StepId=$stepId
            ORDER BY RequestedAt;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$stepId", stepId);

        var result = new List<ToolAttemptSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ToolAttemptSummary(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? "Accepted" : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return result;
    }

    public async Task<IReadOnlyList<ToolAttemptSummary>> LoadTaskToolAttemptsAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, StepId, ToolName, ArgumentsJson, Status, substr(ErrorText, 1, 2000), ArtifactValidation, substr(coalesce(ResultForContext, ResultText, ''), 1, 4000)
            FROM ToolCalls
            WHERE TaskRunId=$taskId
            ORDER BY RequestedAt;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);

        var result = new List<ToolAttemptSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new ToolAttemptSummary(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? "Accepted" : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return result;
    }

    public async Task<IReadOnlyList<TaskArtifact>> LoadCurrentArtifactsAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, TaskRunId, ArtifactType, CanonicalPath, MetadataJson, IsCurrent, CreatedAt, UpdatedAt
            FROM TaskArtifacts
            WHERE TaskRunId=$taskId AND IsCurrent=1
            ORDER BY ArtifactType, UpdatedAt DESC;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);

        var result = new List<TaskArtifact>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new TaskArtifact(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5) != 0,
                ParseDate(reader, 6)!.Value,
                ParseDate(reader, 7)!.Value));
        }

        return result;
    }

    public async Task UpsertTaskArtifactAsync(
        TaskArtifact artifact,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifact.TaskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifact.ArtifactType);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifact.CanonicalPath);

        var now = DateTimeOffset.UtcNow;
        var artifactId = string.IsNullOrWhiteSpace(artifact.Id)
            ? "artifact-" + Guid.NewGuid().ToString("N")
            : artifact.Id;
        var canonicalPath = Path.GetFullPath(artifact.CanonicalPath);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;

        if (artifact.IsCurrent)
        {
            command.CommandText = """
                UPDATE TaskArtifacts
                SET IsCurrent=0, UpdatedAt=$updatedAt
                WHERE TaskRunId=$taskId
                  AND ArtifactType=$artifactType
                  AND Id<>$id
                  AND (CanonicalPath=$canonicalPath OR $supersedeAllPaths=1);
                """;
            command.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
            command.Parameters.AddWithValue("$taskId", artifact.TaskRunId);
            command.Parameters.AddWithValue("$artifactType", artifact.ArtifactType);
            command.Parameters.AddWithValue("$id", artifactId);
            command.Parameters.AddWithValue("$canonicalPath", canonicalPath);
            command.Parameters.AddWithValue("$supersedeAllPaths", ShouldSupersedeArtifactType(artifact.ArtifactType) ? 1 : 0);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        command.CommandText = """
            INSERT INTO TaskArtifacts(
                Id, TaskRunId, ArtifactType, CanonicalPath, MetadataJson, IsCurrent, CreatedAt, UpdatedAt)
            VALUES(
                $id, $taskId, $artifactType, $canonicalPath, $metadataJson, $isCurrent, $createdAt, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                ArtifactType=excluded.ArtifactType,
                CanonicalPath=excluded.CanonicalPath,
                MetadataJson=excluded.MetadataJson,
                IsCurrent=excluded.IsCurrent,
                UpdatedAt=excluded.UpdatedAt;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", artifactId);
        command.Parameters.AddWithValue("$taskId", artifact.TaskRunId);
        command.Parameters.AddWithValue("$artifactType", artifact.ArtifactType);
        command.Parameters.AddWithValue("$canonicalPath", canonicalPath);
        command.Parameters.AddWithValue("$metadataJson", string.IsNullOrWhiteSpace(artifact.MetadataJson) ? "{}" : artifact.MetadataJson);
        command.Parameters.AddWithValue("$isCurrent", artifact.IsCurrent ? 1 : 0);
        command.Parameters.AddWithValue("$createdAt", (artifact.CreatedAt == default ? now : artifact.CreatedAt).ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task InitializeTaskExecutionBudgetAsync(
        string taskRunId,
        int initialLlmCalls,
        int initialToolCalls,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE TaskRuns
            SET LlmCallCount=$llmCalls,
                ToolCallCount=$toolCalls,
                RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.AddWithValue("$llmCalls", Math.Max(0, initialLlmCalls));
        command.Parameters.AddWithValue("$toolCalls", Math.Max(0, initialToolCalls));
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResetTaskExecutionLimitsAsync(
        string taskRunId,
        string? stepId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE TaskRuns
            SET LlmCallCount=0,
                ToolCallCount=0,
                RecoveryAttemptsWithoutProgress=0,
                LastProgressFingerprint=NULL,
                LastProgressAt=$now,
                StartedAt=$now,
                FailureReason=NULL,
                FinishedAt=NULL,
                RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        command.CommandText = "DELETE FROM StepContextRolloverState WHERE TaskRunId=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stepId))
        {
            command.CommandText = """
                UPDATE PlanSteps
                SET AttemptCount=0,
                    LastError=NULL,
                    FinishedAt=NULL
                WHERE Id=$stepId;
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$stepId", stepId);
            await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountToolCallsInSessionAsync(
        string taskRunId,
        string sessionId,
        string stepId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM ToolCalls
            WHERE TaskRunId=$taskId AND SessionId=$sessionId AND StepId=$stepId;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$stepId", stepId);
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<TaskExecutionBudgetSnapshot> TryConsumeTaskExecutionBudgetAsync(
        string taskRunId,
        TaskExecutionBudgetKind kind,
        int maximumCount,
        int maximumDurationMinutes,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            SELECT LlmCallCount, ToolCallCount, RecoveryAttemptsWithoutProgress,
                   LastProgressFingerprint, StartedAt
            FROM TaskRuns
            WHERE Id=$taskId;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);

        int llmCalls;
        int toolCalls;
        int recoveryAttempts;
        string? progressFingerprint;
        DateTimeOffset? startedAt;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException($"Task '{taskRunId}' was not found while consuming execution budget.");
            }

            llmCalls = reader.GetInt32(0);
            toolCalls = reader.GetInt32(1);
            recoveryAttempts = reader.GetInt32(2);
            progressFingerprint = reader.IsDBNull(3) ? null : reader.GetString(3);
            startedAt = reader.IsDBNull(4)
                ? null
                : DateTimeOffset.Parse(reader.GetString(4), System.Globalization.CultureInfo.InvariantCulture);
        }

        if (startedAt.HasValue
            && DateTimeOffset.UtcNow - startedAt.Value >= TimeSpan.FromMinutes(maximumDurationMinutes))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new TaskExecutionBudgetSnapshot(
                false,
                null,
                $"Task duration budget of {maximumDurationMinutes} minute(s) was reached.",
                llmCalls,
                toolCalls,
                recoveryAttempts,
                progressFingerprint,
                startedAt);
        }

        var currentCount = kind == TaskExecutionBudgetKind.LlmCall ? llmCalls : toolCalls;
        if (currentCount >= maximumCount)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new TaskExecutionBudgetSnapshot(
                false,
                kind,
                $"Task {kind} budget of {maximumCount} was reached.",
                llmCalls,
                toolCalls,
                recoveryAttempts,
                progressFingerprint,
                startedAt);
        }

        var column = kind == TaskExecutionBudgetKind.LlmCall ? "LlmCallCount" : "ToolCallCount";
        command.CommandText = $"UPDATE TaskRuns SET {column}={column}+1, RowVersion=RowVersion+1 WHERE Id=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (kind == TaskExecutionBudgetKind.LlmCall)
        {
            llmCalls++;
        }
        else
        {
            toolCalls++;
        }

        return new TaskExecutionBudgetSnapshot(
            true,
            null,
            null,
            llmCalls,
            toolCalls,
            recoveryAttempts,
            progressFingerprint,
            startedAt);
    }

    public async Task<RecoveryProgressRegistration> RegisterRecoveryAttemptAsync(
        string taskRunId,
        string progressFingerprint,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(progressFingerprint);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            SELECT RecoveryAttemptsWithoutProgress, LastProgressFingerprint
            FROM TaskRuns
            WHERE Id=$taskId;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);

        int previousAttempts;
        string? previousFingerprint;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException($"Task '{taskRunId}' was not found while registering recovery progress.");
            }
            previousAttempts = reader.GetInt32(0);
            previousFingerprint = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        var progressChanged = !string.Equals(previousFingerprint, progressFingerprint, StringComparison.Ordinal);
        var consecutiveAttempts = progressChanged ? 1 : checked(previousAttempts + 1);
        command.CommandText = """
            UPDATE TaskRuns
            SET RecoveryAttemptsWithoutProgress=$attempts,
                LastProgressFingerprint=$fingerprint,
                LastProgressAt=CASE WHEN $progressChanged=1 THEN $now ELSE LastProgressAt END,
                RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$attempts", consecutiveAttempts);
        command.Parameters.AddWithValue("$fingerprint", progressFingerprint);
        command.Parameters.AddWithValue("$progressChanged", progressChanged ? 1 : 0);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RecoveryProgressRegistration(consecutiveAttempts, progressChanged, progressFingerprint);
    }

    public async Task<ContextRolloverRegistration> RegisterContextRolloverAsync(
        string taskRunId,
        string planId,
        string stepId,
        string progressFingerprint,
        int inputTokens,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        ArgumentException.ThrowIfNullOrWhiteSpace(progressFingerprint);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            SELECT ConsecutiveRollovers, LastProgressFingerprint
            FROM StepContextRolloverState
            WHERE TaskRunId=$taskId AND PlanId=$planId AND StepId=$stepId;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$planId", planId);
        command.Parameters.AddWithValue("$stepId", stepId);

        var previousRollovers = 0;
        string? previousFingerprint = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                previousRollovers = reader.GetInt32(0);
                previousFingerprint = reader.GetString(1);
            }
        }

        var progressChanged = !string.Equals(previousFingerprint, progressFingerprint, StringComparison.Ordinal);
        var consecutiveRollovers = progressChanged ? 1 : checked(previousRollovers + 1);
        command.CommandText = """
            INSERT INTO StepContextRolloverState(
                TaskRunId, PlanId, StepId, ConsecutiveRollovers,
                LastProgressFingerprint, LastInputTokens, LastRolloverAt)
            VALUES(
                $taskId, $planId, $stepId, $rollovers,
                $fingerprint, $inputTokens, $now)
            ON CONFLICT(TaskRunId, PlanId, StepId) DO UPDATE SET
                ConsecutiveRollovers=excluded.ConsecutiveRollovers,
                LastProgressFingerprint=excluded.LastProgressFingerprint,
                LastInputTokens=excluded.LastInputTokens,
                LastRolloverAt=excluded.LastRolloverAt;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$planId", planId);
        command.Parameters.AddWithValue("$stepId", stepId);
        command.Parameters.AddWithValue("$rollovers", consecutiveRollovers);
        command.Parameters.AddWithValue("$fingerprint", progressFingerprint);
        command.Parameters.AddWithValue("$inputTokens", Math.Max(0, inputTokens));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new ContextRolloverRegistration(
            consecutiveRollovers,
            progressChanged,
            progressFingerprint,
            Math.Max(0, inputTokens));
    }

    public async Task<string?> LoadTaskSettingsSnapshotJsonAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT snapshot.SettingsJson
            FROM TaskRuns task
            JOIN SettingsSnapshots snapshot ON snapshot.Id=task.SettingsSnapshotId
            WHERE task.Id=$taskId
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        return Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<TaskReviewRequest> CreateTaskReviewRequestAsync(
        string taskRunId,
        string? stepId,
        string reasonCode,
        string summary,
        TaskReviewAction recommendedAction,
        IReadOnlyList<TaskReviewAction> availableActions,
        bool requiredInput,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        if (availableActions.Count == 0)
        {
            throw new ArgumentException("At least one review action is required.", nameof(availableActions));
        }

        var id = "review-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var actions = availableActions.Distinct().ToArray();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE TaskReviewRequests
            SET Status='Superseded', ResolvedAt=$resolvedAt
            WHERE TaskRunId=$taskId AND Status='Open';
            """;
        command.Parameters.AddWithValue("$resolvedAt", now.ToString("O"));
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            INSERT INTO TaskReviewRequests(
                Id, TaskRunId, StepId, ReasonCode, Summary, RecommendedAction,
                AvailableActionsJson, RequiredInput, Status, CreatedAt)
            VALUES(
                $id, $taskId, $stepId, $reasonCode, $summary, $recommendedAction,
                $actions, $requiredInput, 'Open', $createdAt);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$stepId", stepId is null ? DBNull.Value : stepId);
        command.Parameters.AddWithValue("$reasonCode", reasonCode);
        command.Parameters.AddWithValue("$summary", summary);
        command.Parameters.AddWithValue("$recommendedAction", recommendedAction.ToString());
        command.Parameters.AddWithValue("$actions", JsonSerializer.Serialize(actions, AgentJson.Options));
        command.Parameters.AddWithValue("$requiredInput", requiredInput ? 1 : 0);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new TaskReviewRequest(
            id,
            taskRunId,
            stepId,
            reasonCode,
            summary,
            recommendedAction,
            actions,
            requiredInput,
            "Open",
            now);
    }

    public async Task<TaskReviewRequest?> LoadOpenTaskReviewRequestAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, TaskRunId, StepId, ReasonCode, Summary, RecommendedAction,
                   AvailableActionsJson, RequiredInput, Status, CreatedAt, ResolvedAt
            FROM TaskReviewRequests
            WHERE TaskRunId=$taskId AND Status='Open'
            ORDER BY CreatedAt DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var actions = JsonSerializer.Deserialize<TaskReviewAction[]>(reader.GetString(6), AgentJson.Options) ?? [];
        return new TaskReviewRequest(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            Enum.Parse<TaskReviewAction>(reader.GetString(5), ignoreCase: true),
            actions,
            reader.GetInt32(7) != 0,
            reader.GetString(8),
            ParseDate(reader, 9)!.Value,
            ParseDate(reader, 10));
    }

    public async Task<TaskReviewResponse> ResolveTaskReviewRequestAsync(
        string reviewRequestId,
        string taskRunId,
        TaskReviewAction selectedAction,
        string userMessage,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reviewRequestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        var responseId = "review-response-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            SELECT AvailableActionsJson, RequiredInput
            FROM TaskReviewRequests
            WHERE Id=$id AND TaskRunId=$taskId AND Status='Open';
            """;
        command.Parameters.AddWithValue("$id", reviewRequestId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        string actionsJson;
        bool requiredInput;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The task review request is missing or already resolved.");
            }
            actionsJson = reader.GetString(0);
            requiredInput = reader.GetInt32(1) != 0;
        }
        var actions = JsonSerializer.Deserialize<TaskReviewAction[]>(actionsJson, AgentJson.Options) ?? [];
        if (!actions.Contains(selectedAction))
        {
            throw new InvalidOperationException($"Review action '{selectedAction}' is not allowed for this request.");
        }
        if (requiredInput
            && selectedAction is TaskReviewAction.ApplyGuidanceAndResume or TaskReviewAction.RevisePlanWithGuidance
            && string.IsNullOrWhiteSpace(userMessage))
        {
            throw new InvalidOperationException("This review action requires user guidance.");
        }

        command.CommandText = """
            INSERT INTO TaskReviewResponses(
                Id, ReviewRequestId, TaskRunId, SelectedAction, UserMessage, CreatedAt)
            VALUES($id, $reviewId, $taskId, $action, $message, $createdAt);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", responseId);
        command.Parameters.AddWithValue("$reviewId", reviewRequestId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$action", selectedAction.ToString());
        command.Parameters.AddWithValue("$message", userMessage ?? string.Empty);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            UPDATE TaskReviewRequests
            SET Status='Resolved', ResolvedAt=$resolvedAt
            WHERE Id=$reviewId AND TaskRunId=$taskId AND Status='Open';
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$resolvedAt", now.ToString("O"));
        command.Parameters.AddWithValue("$reviewId", reviewRequestId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new TaskReviewResponse(
            responseId,
            reviewRequestId,
            taskRunId,
            selectedAction,
            userMessage ?? string.Empty,
            now);
    }

    public async Task AppendTaskRuntimeEventAsync(
        string taskRunId,
        string eventType,
        string eventJson,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventJson);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO TaskRuntimeEvents(TaskRunId, EventType, EventJson, CreatedAt)
            VALUES($taskId, $eventType, $eventJson, $createdAt);
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$eventType", eventType);
        command.Parameters.AddWithValue("$eventJson", eventJson);
        command.Parameters.AddWithValue("$createdAt", createdAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> LoadTaskRuntimeEventJsonAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EventJson
            FROM TaskRuntimeEvents
            WHERE TaskRunId=$taskId
            ORDER BY CreatedAt, Id;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }
        return result;
    }

    public async Task SetTaskStatusAsync(
        string taskRunId,
        TaskRunStatus status,
        string? failureReason,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var terminal = IsTerminal(status);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE TaskRuns
            SET Status=$status,
                RuntimePhase=$runtimePhase,
                FailureReason=$failureReason,
                FinishedAt=CASE WHEN $terminal=1 THEN $now ELSE NULL END,
                RowVersion=RowVersion+1
            WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$runtimePhase", MapRuntimePhase(status).ToString());
        command.Parameters.AddWithValue("$failureReason", failureReason is null ? DBNull.Value : failureReason);
        command.Parameters.AddWithValue("$terminal", terminal ? 1 : 0);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$id", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        if (terminal)
        {
            command.CommandText = """
                UPDATE AgentSessions
                SET Status='Completed',
                    EndReason=$endReason,
                    FinishedAt=COALESCE(FinishedAt, $now)
                WHERE Id=(SELECT ActiveSessionId FROM TaskRuns WHERE Id=$id)
                  AND Status='Running';
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$endReason", $"Task{status}");
            command.Parameters.AddWithValue("$now", now);
            command.Parameters.AddWithValue("$id", taskRunId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            command.CommandText = """
                UPDATE SemanticMemories
                SET VerificationStatus=$verificationStatus,
                    IsActive=CASE WHEN $verificationStatus='Invalidated' THEN 0 ELSE IsActive END,
                    UpdatedAt=$now
                WHERE TaskRunId=$id
                  AND VerificationStatus='Provisional';
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue(
                "$verificationStatus",
                status == TaskRunStatus.Completed ? "Verified" : "Invalidated");
            command.Parameters.AddWithValue("$now", now);
            command.Parameters.AddWithValue("$id", taskRunId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetTaskRuntimePhaseAsync(
        string taskRunId,
        TaskRuntimePhase phase,
        string? failureReason,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE TaskRuns
            SET RuntimePhase=$phase,
                FailureReason=COALESCE($failureReason, FailureReason),
                RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.AddWithValue("$phase", phase.ToString());
        command.Parameters.AddWithValue("$failureReason", failureReason is null ? DBNull.Value : failureReason);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetStepRunningAsync(string taskRunId, string stepId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE PlanSteps
            SET Status='Running',
                StartedAt=COALESCE(StartedAt, $now),
                FinishedAt=NULL,
                LastError=NULL,
                AttemptCount=AttemptCount+1
            WHERE Id=$stepId;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$stepId", stepId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        command.CommandText = "UPDATE TaskRuns SET Status='Running', RuntimePhase='RunningStep', FailureReason=NULL, FinishedAt=NULL, RowVersion=RowVersion+1 WHERE Id=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteStepAsync(
        string taskRunId,
        string stepId,
        StepResult result,
        IReadOnlyList<MemoryCandidate> memories,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE PlanSteps
            SET Status='Completed', FinishedAt=$now, ResultSummary=$summary,
                EvidenceJson=$evidence, LastError=NULL
            WHERE Id=$stepId;
            """;
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$summary", result.Summary);
        command.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(result.EvidenceRefs, AgentJson.Options));
        command.Parameters.AddWithValue("$stepId", stepId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            UPDATE PlanSteps
            SET Status='Ready'
            WHERE PlanId=(SELECT PlanId FROM PlanSteps WHERE Id=$stepId)
              AND Sequence=(SELECT Sequence + 1 FROM PlanSteps WHERE Id=$stepId)
              AND Status='Pending';
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$stepId", stepId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "SELECT WorkspacePath FROM TaskRuns WHERE Id=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var workspaceKey = Convert.ToString(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture)
            ?? throw new InvalidDataException("Task workspace path was not found while storing memory.");

        foreach (var memory in memories.Take(20))
        {
            var normalizedScope = memory.Scope.Trim();
            var scopedWorkspaceKey = normalizedScope.ToLowerInvariant() switch
            {
                "task" => taskRunId,
                "workspace" => Path.GetFullPath(workspaceKey).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                "global" => null,
                _ => throw new InvalidDataException($"Unsupported semantic memory scope '{memory.Scope}'.")
            };
            command.CommandText = """
                INSERT INTO SemanticMemories(
                    Id, Scope, WorkspaceKey, TaskRunId, Category, MemoryKey, Content,
                    TagsJson, Importance, Confidence, SourceType, SourceId,
                    CreatedAt, UpdatedAt, IsPinned, IsActive, VerificationStatus)
                VALUES(
                    $id, $scope, $workspaceKey, $taskId, $category, $memoryKey, $content,
                    $tags, $importance, $confidence, 'PlanStep', $stepId,
                    $now, $now, 0, 1, 'Provisional')
                ON CONFLICT DO UPDATE SET
                    Content=excluded.Content,
                    TagsJson=excluded.TagsJson,
                    Importance=excluded.Importance,
                    Confidence=excluded.Confidence,
                    SourceType=excluded.SourceType,
                    SourceId=excluded.SourceId,
                    UpdatedAt=excluded.UpdatedAt,
                    IsActive=1,
                    VerificationStatus='Provisional';
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", "memory-" + Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$scope", normalizedScope);
            command.Parameters.AddWithValue("$workspaceKey", scopedWorkspaceKey is null ? DBNull.Value : scopedWorkspaceKey);
            command.Parameters.AddWithValue("$taskId", taskRunId);
            command.Parameters.AddWithValue("$category", memory.Category);
            command.Parameters.AddWithValue("$memoryKey", memory.MemoryKey);
            command.Parameters.AddWithValue("$content", memory.Content);
            command.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(memory.Tags, AgentJson.Options));
            command.Parameters.AddWithValue("$importance", Math.Clamp(memory.Importance, 0, 100));
            command.Parameters.AddWithValue("$confidence", Math.Clamp(memory.Confidence, 0, 1));
            command.Parameters.AddWithValue("$stepId", stepId);
            command.Parameters.AddWithValue("$now", now.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task BlockStepAsync(
        string taskRunId,
        string stepId,
        string reason,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "UPDATE PlanSteps SET Status='Blocked', LastError=$reason WHERE Id=$stepId;";
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$stepId", stepId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        command.CommandText = "UPDATE TaskRuns SET Status='Blocked', RuntimePhase='WaitingForUser', FailureReason=$reason, RowVersion=RowVersion+1 WHERE Id=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$reason", reason);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ActiveTaskState> RevisePlanAsync(
        string taskRunId,
        PlanDraft revisedPlan,
        string reason,
        CancellationToken cancellationToken)
    {
        if (revisedPlan.Steps.Count == 0)
        {
            throw new InvalidDataException("A revised plan must contain at least one step.");
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var task = await LoadTaskAsync(connection, taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Task '{taskRunId}' was not found.");
        if (task.ActivePlanId is null)
        {
            throw new InvalidDataException("Task has no active plan.");
        }
        var oldPlan = await LoadPlanAsync(connection, task.ActivePlanId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Active plan was not found.");
        var newPlanId = "plan-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "UPDATE Plans SET Status='Superseded', SupersededAt=$now WHERE Id=$oldPlanId;";
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$oldPlanId", oldPlan.Id);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        await InsertPlanAsync(command, taskRunId, newPlanId, oldPlan.Version + 1, revisedPlan, now, cancellationToken, reason)
            .ConfigureAwait(false);

        command.CommandText = """
            UPDATE TaskRuns
            SET ActivePlanId=$newPlanId, Status='Running', RuntimePhase='RunningStep', FailureReason=NULL, RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$newPlanId", newPlanId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return await LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Revised task could not be loaded.");
    }

    public Task<ActiveTaskState> RolloverSessionAsync(
        string taskRunId,
        string continuationPacketJson,
        string rollingSummaryJson,
        int finalContextTokens,
        CancellationToken cancellationToken)
        => RolloverSessionAsync(
            taskRunId,
            continuationPacketJson,
            rollingSummaryJson,
            finalContextTokens,
            "ContextRollover",
            cancellationToken);

    public async Task<ActiveTaskState> RolloverSessionAsync(
        string taskRunId,
        string continuationPacketJson,
        string rollingSummaryJson,
        int finalContextTokens,
        string rolloverReason,
        CancellationToken cancellationToken)
    {
        ValidateContinuationPacket(continuationPacketJson);
        using (JsonDocument.Parse(continuationPacketJson))
        {
        }
        using (JsonDocument.Parse(rollingSummaryJson))
        {
        }

        var state = await LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Task '{taskRunId}' was not found.");
        var oldSessionId = state.SessionId;
        var newSessionId = "session-" + Guid.NewGuid().ToString("N");
        var summaryId = "summary-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;

        command.CommandText = """
            SELECT COALESCE(MAX(Version), 0) + 1,
                   COALESCE(MIN(Sequence), 0),
                   COALESCE(MAX(Sequence), 0)
            FROM RollingSummaries
            LEFT JOIN Messages ON Messages.SessionId=$sessionId
            WHERE RollingSummaries.SessionId=$sessionId OR RollingSummaries.SessionId IS NULL;
            """;
        command.Parameters.AddWithValue("$sessionId", oldSessionId);
        int summaryVersion;
        long coversFrom;
        long coversTo;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            summaryVersion = reader.GetInt32(0);
            coversFrom = reader.GetInt64(1);
            coversTo = reader.GetInt64(2);
        }

        command.CommandText = """
            INSERT INTO RollingSummaries(
                Id, TaskRunId, SessionId, Version, CoversMessageFrom, CoversMessageTo,
                SummaryJson, TokenCount, CreatedAt)
            VALUES(
                $id, $taskId, $sessionId, $version, $from, $to,
                $summary, $tokens, $createdAt);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", summaryId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", oldSessionId);
        command.Parameters.AddWithValue("$version", summaryVersion);
        command.Parameters.AddWithValue("$from", coversFrom);
        command.Parameters.AddWithValue("$to", coversTo);
        command.Parameters.AddWithValue("$summary", rollingSummaryJson);
        command.Parameters.AddWithValue("$tokens", finalContextTokens);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            UPDATE AgentSessions
            SET Status='Completed', EndReason=$rolloverReason, FinishedAt=$now,
                FinalContextTokens=$tokens, RollingSummaryId=$summaryId,
                ContinuationPacketJson=$packet
            WHERE Id=$oldSessionId;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$tokens", finalContextTokens);
        command.Parameters.AddWithValue("$summaryId", summaryId);
        command.Parameters.AddWithValue("$packet", continuationPacketJson);
        command.Parameters.AddWithValue("$oldSessionId", oldSessionId);
        command.Parameters.AddWithValue("$rolloverReason", rolloverReason);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            INSERT INTO AgentSessions(
                Id, TaskRunId, ParentSessionId, Sequence, Status, StartReason,
                StartedAt, InitialContextTokens, ContinuationPacketJson)
            VALUES(
                $id, $taskId, $parentId, $sequence, 'Running', $rolloverReason,
                $startedAt, 0, $packet);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", newSessionId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$parentId", oldSessionId);
        command.Parameters.AddWithValue("$sequence", state.SessionSequence + 1);
        command.Parameters.AddWithValue("$startedAt", now.ToString("O"));
        command.Parameters.AddWithValue("$packet", continuationPacketJson);
        command.Parameters.AddWithValue("$rolloverReason", rolloverReason);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "SELECT COALESCE(MAX(Sequence), 0) + 1 FROM Messages WHERE TaskRunId=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var messageSequence = Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);

        command.CommandText = """
            INSERT INTO Messages(
                Id, TaskRunId, SessionId, Sequence, Role, Content, TokenCount,
                CreatedAt, IsIncludedInCurrentContext)
            VALUES(
                $id, $taskId, $sessionId, $sequence, 'Internal', $content, NULL,
                $createdAt, 1);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", "message-" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", newSessionId);
        command.Parameters.AddWithValue("$sequence", messageSequence);
        command.Parameters.AddWithValue("$content", "CONTINUATION PACKET\n" + continuationPacketJson);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            UPDATE TaskRuns
            SET ActiveSessionId=$newSessionId,
                Status='Running',
                RuntimePhase='RunningStep',
                FailureReason=NULL,
                FinishedAt=NULL,
                RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$newSessionId", newSessionId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return await LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Task could not be loaded after session rollover.");
    }

    public async Task<StoredMessage> AppendAgentMessageAsync(
        string taskRunId,
        string sessionId,
        MessageRole role,
        string content,
        string? toolCallsJson,
        int? tokenCount,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT COALESCE(MAX(Sequence), 0) + 1 FROM Messages WHERE TaskRunId=$taskId;";
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var sequence = Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        var id = "message-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        command.CommandText = """
            INSERT INTO Messages(
                Id, TaskRunId, SessionId, Sequence, Role, Content, ToolCallsJson,
                TokenCount, CreatedAt, IsIncludedInCurrentContext)
            VALUES(
                $id, $taskId, $sessionId, $sequence, $role, $content, $toolCalls,
                $tokens, $createdAt, 1);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$sequence", sequence);
        command.Parameters.AddWithValue("$role", role.ToString());
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$toolCalls", toolCallsJson is null ? DBNull.Value : toolCallsJson);
        command.Parameters.AddWithValue("$tokens", tokenCount is null ? DBNull.Value : tokenCount.Value);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new StoredMessage(id, taskRunId, sessionId, sequence, role, content, tokenCount, now);
    }

    public async Task<string> RecordToolCallRequestedAsync(
        string taskRunId,
        string sessionId,
        string stepId,
        string externalCallId,
        McpToolDescriptor tool,
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        var id = "tool-" + Guid.NewGuid().ToString("N");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ToolCalls(
                Id, TaskRunId, SessionId, StepId, ExternalCallId, ServerId,
                ToolName, ArgumentsJson, Status, IsReadOnly, IsIdempotent, RequestedAt)
            VALUES(
                $id, $taskId, $sessionId, $stepId, $externalCallId, $serverId,
                $toolName, $arguments, 'Pending', $readOnly, $idempotent, $requestedAt);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$stepId", stepId);
        command.Parameters.AddWithValue("$externalCallId", externalCallId);
        command.Parameters.AddWithValue("$serverId", tool.ServerName);
        command.Parameters.AddWithValue("$toolName", tool.StableName);
        command.Parameters.AddWithValue("$arguments", argumentsJson);
        command.Parameters.AddWithValue("$readOnly", tool.IsReadOnly ? 1 : 0);
        command.Parameters.AddWithValue("$idempotent", tool.IsIdempotent ? 1 : 0);
        command.Parameters.AddWithValue("$requestedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    public async Task MarkToolCallDispatchedAsync(string toolCallId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ToolCalls
            SET Status='Dispatched', DispatchedAt=$dispatchedAt
            WHERE Id=$id AND Status IN ('Pending','UnknownAfterRestart');
            """;
        command.Parameters.AddWithValue("$dispatchedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", toolCallId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteToolCallAsync(
        string toolCallId,
        McpToolResult result,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ToolCalls
            SET Status=$status, DispatchedAt=COALESCE(DispatchedAt, RequestedAt),
                CompletedAt=$completedAt, ResultText=$resultText,
                ResultForContext=$resultForContext, DurationMs=$duration,
                ErrorText=CASE WHEN $isError=1 THEN $resultText ELSE NULL END
            WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$status", result.IsError ? "Failed" : "Completed");
        command.Parameters.AddWithValue("$completedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$resultText", result.FullResult);
        command.Parameters.AddWithValue("$resultForContext", result.ResultForContext);
        command.Parameters.AddWithValue("$duration", result.DurationMilliseconds);
        command.Parameters.AddWithValue("$isError", result.IsError ? 1 : 0);
        command.Parameters.AddWithValue("$id", toolCallId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetToolEvidenceTrustLevelAsync(
        string toolCallId,
        EvidenceTrustLevel trustLevel,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ToolCalls
            SET EvidenceTrustLevel=$trustLevel
            WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$trustLevel", trustLevel.ToString());
        command.Parameters.AddWithValue("$id", toolCallId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordToolArtifactValidationAsync(
        string toolCallId,
        ConstraintValidationResult validation,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ToolCalls
            SET ArtifactValidation=$status,
                ArtifactValidationJson=$validationJson
            WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$status", validation.Accepted ? "Accepted" : "Rejected");
        command.Parameters.AddWithValue("$validationJson", JsonSerializer.Serialize(validation, AgentJson.Options));
        command.Parameters.AddWithValue("$id", toolCallId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task FailToolCallAsync(string toolCallId, string error, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ToolCalls
            SET Status='Failed', CompletedAt=$completedAt, ErrorText=$error
            WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$completedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$error", error);
        command.Parameters.AddWithValue("$id", toolCallId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RecoverableToolCall>> PrepareRecoveryAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE ToolCalls
            SET Status='UnknownAfterRestart'
            WHERE TaskRunId=$taskId AND Status='Dispatched' AND CompletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            UPDATE TaskRuns
            SET Status='Recovering', RuntimePhase='Recovering', RowVersion=RowVersion+1
            WHERE Id=$taskId AND Status IN ('Running','Recovering');
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            SELECT Id, TaskRunId, SessionId, StepId, ExternalCallId, ToolName,
                   ArgumentsJson, IsReadOnly, IsIdempotent
            FROM ToolCalls
            WHERE TaskRunId=$taskId AND Status='UnknownAfterRestart'
            ORDER BY RequestedAt;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var calls = new List<RecoverableToolCall>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                calls.Add(new RecoverableToolCall(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? string.Empty : reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetInt32(7) != 0,
                    reader.GetInt32(8) != 0));
            }
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return calls;
    }

    public async Task<ActiveTaskState> StartRecoverySessionAsync(
        string taskRunId,
        string recoveryStateJson,
        CancellationToken cancellationToken)
    {
        ValidateContinuationPacket(recoveryStateJson);
        using (JsonDocument.Parse(recoveryStateJson))
        {
        }
        var state = await LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Task '{taskRunId}' was not found.");
        var newSessionId = "session-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            UPDATE AgentSessions
            SET Status='Completed', EndReason='ApplicationRestart', FinishedAt=COALESCE(FinishedAt, $now)
            WHERE Id=$oldSessionId;
            """;
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$oldSessionId", state.SessionId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            INSERT INTO AgentSessions(
                Id, TaskRunId, ParentSessionId, Sequence, Status, StartReason,
                StartedAt, InitialContextTokens, ContinuationPacketJson)
            VALUES(
                $id, $taskId, $parentId, $sequence, 'Running', 'ApplicationRestart',
                $startedAt, 0, $packet);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", newSessionId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$parentId", state.SessionId);
        command.Parameters.AddWithValue("$sequence", state.SessionSequence + 1);
        command.Parameters.AddWithValue("$startedAt", now.ToString("O"));
        command.Parameters.AddWithValue("$packet", recoveryStateJson);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "SELECT COALESCE(MAX(Sequence), 0) + 1 FROM Messages WHERE TaskRunId=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var messageSequence = Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);

        command.CommandText = """
            INSERT INTO Messages(
                Id, TaskRunId, SessionId, Sequence, Role, Content, CreatedAt,
                IsIncludedInCurrentContext)
            VALUES(
                $id, $taskId, $sessionId, $sequence, 'Internal', $content, $createdAt, 1);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", "message-" + Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", newSessionId);
        command.Parameters.AddWithValue("$sequence", messageSequence);
        command.Parameters.AddWithValue("$content", "RECOVERY STATE\n" + recoveryStateJson);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            UPDATE TaskRuns
            SET ActiveSessionId=$sessionId,
                Status='Running',
                RuntimePhase='RunningStep',
                FailureReason=NULL,
                FinishedAt=NULL,
                RowVersion=RowVersion+1
            WHERE Id=$taskId;
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$sessionId", newSessionId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return await LoadActiveTaskAsync(taskRunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Task could not be loaded after recovery session creation.");
    }

    public async Task SaveMcpServerSnapshotsAsync(
        string sessionId,
        IReadOnlyList<McpServerCatalogSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(snapshots);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "DELETE FROM McpServerSnapshots WHERE SessionId=$sessionId;";
        command.Parameters.AddWithValue("$sessionId", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        foreach (var snapshot in snapshots)
        {
            using (JsonDocument.Parse(snapshot.ToolsJson))
            {
            }

            command.CommandText = """
                INSERT INTO McpServerSnapshots(
                    Id, SessionId, ServerName, ServerUrl, ToolsJson, CreatedAt)
                VALUES(
                    $id, $sessionId, $serverName, $serverUrl, $toolsJson, $createdAt);
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", "mcp-snapshot-" + Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$sessionId", sessionId);
            command.Parameters.AddWithValue("$serverName", snapshot.ServerName);
            command.Parameters.AddWithValue("$serverUrl", snapshot.ServerUrl);
            command.Parameters.AddWithValue("$toolsJson", snapshot.ToolsJson);
            command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateCheckpointAsync(
        string taskRunId,
        string sessionId,
        string planId,
        string? stepId,
        CheckpointKind kind,
        object state,
        int contextTokenCount,
        string? lastToolCallId,
        CancellationToken cancellationToken)
    {
        var stateJson = JsonSerializer.Serialize(state, AgentJson.Options);
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stateJson)));
        var checkpointId = "checkpoint-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT COALESCE(MAX(Sequence), 0) + 1 FROM Checkpoints WHERE TaskRunId=$taskId;";
        command.Parameters.AddWithValue("$taskId", taskRunId);
        var sequence = Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);

        command.CommandText = """
            INSERT INTO Checkpoints(
                Id, TaskRunId, SessionId, PlanId, StepId, Sequence, Kind, CreatedAt,
                StateJson, LastToolCallId, ContextTokenCount, Checksum)
            VALUES(
                $id, $taskId, $sessionId, $planId, $stepId, $sequence, $kind, $createdAt,
                $stateJson, $lastToolCallId, $tokens, $checksum);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", checkpointId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$planId", planId);
        command.Parameters.AddWithValue("$stepId", stepId is null ? DBNull.Value : stepId);
        command.Parameters.AddWithValue("$sequence", sequence);
        command.Parameters.AddWithValue("$kind", kind.ToString());
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        command.Parameters.AddWithValue("$stateJson", stateJson);
        command.Parameters.AddWithValue("$lastToolCallId", lastToolCallId is null ? DBNull.Value : lastToolCallId);
        command.Parameters.AddWithValue("$tokens", contextTokenCount);
        command.Parameters.AddWithValue("$checksum", checksum);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = "UPDATE TaskRuns SET LastCheckpointId=$checkpointId, RowVersion=RowVersion+1 WHERE Id=$taskId;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$checkpointId", checkpointId);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        await EnsureOneRowAsync(command, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertPlanAsync(
        SqliteCommand command,
        string taskId,
        string planId,
        int version,
        PlanDraft plan,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken,
        string? reason = null)
    {
        command.CommandText = """
            INSERT INTO Plans(
                Id, TaskRunId, Version, Goal, Status, CreatedAt, ReasonForRevision,
                SegmentNumber, IsFinalSegment, SegmentGoal, NextPlanningHint,
                ProgressSnapshotJson, Fingerprint)
            VALUES(
                $id, $taskId, $version, $goal, 'Active', $createdAt, $reason,
                $segmentNumber, $isFinalSegment, $segmentGoal, $nextPlanningHint,
                $progressSnapshotJson, $fingerprint);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", planId);
        command.Parameters.AddWithValue("$taskId", taskId);
        command.Parameters.AddWithValue("$version", version);
        command.Parameters.AddWithValue("$goal", plan.Goal);
        command.Parameters.AddWithValue("$createdAt", createdAt.ToString("O"));
        command.Parameters.AddWithValue("$reason", reason is null ? DBNull.Value : reason);
        command.Parameters.AddWithValue("$segmentNumber", Math.Max(1, plan.SegmentNumber));
        command.Parameters.AddWithValue("$isFinalSegment", plan.IsFinalSegment ? 1 : 0);
        command.Parameters.AddWithValue("$segmentGoal", plan.SegmentGoal is null ? DBNull.Value : plan.SegmentGoal);
        command.Parameters.AddWithValue("$nextPlanningHint", plan.NextPlanningHint is null ? DBNull.Value : plan.NextPlanningHint);
        command.Parameters.AddWithValue("$progressSnapshotJson", plan.ProgressSnapshotJson is null ? DBNull.Value : plan.ProgressSnapshotJson);
        var fingerprint = string.IsNullOrWhiteSpace(plan.Fingerprint)
            ? PlanningFingerprint.Create(plan)
            : plan.Fingerprint;
        command.Parameters.AddWithValue("$fingerprint", string.IsNullOrWhiteSpace(fingerprint) ? DBNull.Value : fingerprint);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        for (var index = 0; index < plan.Steps.Count; index++)
        {
            var step = plan.Steps[index];
            command.CommandText = """
                INSERT INTO PlanSteps(
                    Id, PlanId, Sequence, Title, Objective, SuccessCriteriaJson,
                    Status, AssignedRole, AttemptCount, StepKind, MetadataJson)
                VALUES(
                    $id, $planId, $sequence, $title, $objective, $criteria,
                    $status, 'Agent', 0, $stepKind, $metadataJson);
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", "step-" + Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("$planId", planId);
            command.Parameters.AddWithValue("$sequence", index + 1);
            command.Parameters.AddWithValue("$title", step.Title);
            command.Parameters.AddWithValue("$objective", step.Objective);
            command.Parameters.AddWithValue("$criteria", JsonSerializer.Serialize(step.SuccessCriteria, AgentJson.Options));
            command.Parameters.AddWithValue("$status", index == 0 ? "Ready" : "Pending");
            command.Parameters.AddWithValue("$stepKind", step.Kind.ToString());
            command.Parameters.AddWithValue(
                "$metadataJson",
                JsonSerializer.Serialize(
                    new { kind = step.Kind.ToString(), allowedToolPhases = step.AllowedToolPhases ?? [] },
                    AgentJson.Options));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<TaskRun?> LoadTaskAsync(
        SqliteConnection connection,
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, OriginalGoal, NormalizedGoal, WorkspacePath, Status,
                   CreatedAt, StartedAt, FinishedAt, ActivePlanId, ActiveSessionId,
                   LastCheckpointId, FailureReason, RowVersion
            FROM TaskRuns WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$id", taskRunId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadTask(reader) : null;
    }

    private static TaskRun ReadTask(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            Enum.Parse<TaskRunStatus>(reader.GetString(5), ignoreCase: true),
            ParseDate(reader, 6)!.Value,
            ParseDate(reader, 7),
            ParseDate(reader, 8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.GetInt64(13));

    private static async Task<Plan?> LoadPlanAsync(
        SqliteConnection connection,
        string planId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, TaskRunId, Version, Goal, Status, CreatedAt, SupersededAt, ReasonForRevision,
                   SegmentNumber, IsFinalSegment, SegmentGoal, NextPlanningHint,
                   ProgressSnapshotJson, Fingerprint
            FROM Plans WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$id", planId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        return ReadPlan(reader);
    }

    private static Plan ReadPlan(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4),
            ParseDate(reader, 5)!.Value,
            ParseDate(reader, 6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetInt32(8),
            reader.GetInt32(9) != 0,
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13));

    private static async Task<IReadOnlyList<PlanStep>> LoadStepsAsync(
        SqliteConnection connection,
        string planId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, PlanId, Sequence, Title, Objective, SuccessCriteriaJson,
                   Status, AssignedRole, AttemptCount, StartedAt, FinishedAt,
                   LastError, ResultSummary, EvidenceJson, StepKind, MetadataJson
            FROM PlanSteps WHERE PlanId=$planId ORDER BY Sequence;
            """;
        command.Parameters.AddWithValue("$planId", planId);
        var steps = new List<PlanStep>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            steps.Add(new PlanStep(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                Enum.Parse<PlanStepStatus>(reader.GetString(6), ignoreCase: true),
                reader.GetString(7),
                reader.GetInt32(8),
                ParseDate(reader, 9),
                ParseDate(reader, 10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13),
                Enum.TryParse<PlanStepKind>(reader.GetString(14), ignoreCase: true, out var stepKind)
                    ? stepKind
                    : PlanStepKind.Generic,
                reader.IsDBNull(15) ? null : reader.GetString(15)));
        }
        return steps;
    }

    private static async Task<int> ReadSessionSequenceAsync(
        SqliteConnection connection,
        string sessionId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Sequence FROM AgentSessions WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", sessionId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Active session was not found.");
        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<IReadOnlyList<StoredMessage>> LoadRecentMessagesAsync(
        SqliteConnection connection,
        string taskRunId,
        string activeSessionId,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, TaskRunId, SessionId, Sequence, Role, Content, TokenCount, CreatedAt
            FROM (
                SELECT Id, TaskRunId, SessionId, Sequence, Role, Content, TokenCount, CreatedAt
                FROM Messages
                WHERE TaskRunId=$taskId
                  AND SessionId=$sessionId
                  AND IsIncludedInCurrentContext=1
                ORDER BY Sequence DESC
                LIMIT $limit
            ) ORDER BY Sequence;
            """;
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", activeSessionId);
        command.Parameters.AddWithValue("$limit", limit);
        var messages = new List<StoredMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var role = Enum.Parse<MessageRole>(reader.GetString(4), ignoreCase: true);
            var content = reader.GetString(5);
            if (role == MessageRole.Internal && content.Length > MaximumLoadedContextMessageChars)
            {
                content = "CONTINUATION PACKET OMITTED BY RUNTIME\n"
                          + $"The persisted packet had {content.Length} characters and exceeded the safe context limit. "
                          + "Recover from the persisted task, plan, step and tool evidence instead of nesting the previous packet.";
            }

            messages.Add(new StoredMessage(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                role,
                content,
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                ParseDate(reader, 7)!.Value));
        }
        return messages;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void ValidateContinuationPacket(string packetJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packetJson);
        if (packetJson.Length > MaximumPersistedContinuationPacketChars)
        {
            throw new InvalidDataException(
                $"Continuation packet contains {packetJson.Length} characters and exceeds the hard persistence limit of {MaximumPersistedContinuationPacketChars}.");
        }
    }

    private static DateTimeOffset? ParseDate(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    private static bool ShouldSupersedeArtifactType(string artifactType)
        => artifactType.Equals("DotNetProject", StringComparison.OrdinalIgnoreCase)
           || artifactType.Equals("AlternateDotNetProject", StringComparison.OrdinalIgnoreCase)
           || artifactType.Equals("ApiProbeProject", StringComparison.OrdinalIgnoreCase)
           || artifactType.Equals("NestedProjectState", StringComparison.OrdinalIgnoreCase)
           || artifactType.Equals("AssemblyResolution", StringComparison.OrdinalIgnoreCase)
           || artifactType.Equals("BuildOutput", StringComparison.OrdinalIgnoreCase)
           || artifactType.Equals("RuntimeProcess", StringComparison.OrdinalIgnoreCase);

    private static bool IsTerminal(TaskRunStatus status)
        => status is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Cancelled;

    private static TaskRuntimePhase MapRuntimePhase(TaskRunStatus status)
        => status switch
        {
            TaskRunStatus.Draft => TaskRuntimePhase.Idle,
            TaskRunStatus.Planning => TaskRuntimePhase.Planning,
            TaskRunStatus.Running => TaskRuntimePhase.RunningStep,
            TaskRunStatus.Paused => TaskRuntimePhase.PausedByUser,
            TaskRunStatus.PausedNeedsReview => TaskRuntimePhase.WaitingForUser,
            TaskRunStatus.Blocked => TaskRuntimePhase.WaitingForUser,
            TaskRunStatus.Recovering => TaskRuntimePhase.Recovering,
            TaskRunStatus.Completed => TaskRuntimePhase.Completed,
            TaskRunStatus.Cancelled => TaskRuntimePhase.Cancelling,
            TaskRunStatus.Failed => TaskRuntimePhase.Failed,
            _ => TaskRuntimePhase.Idle
        };

    private static async Task EnsureOneRowAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Concurrent state change detected: expected exactly one row to be modified.");
        }
    }
}

