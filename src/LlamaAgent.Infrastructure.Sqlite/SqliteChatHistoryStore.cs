using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Infrastructure.Sqlite;

public sealed class SqliteChatHistoryStore(string databasePath) : IChatHistoryStore
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = true
    }.ConnectionString;

    public async Task<ChatThread> GetOrCreateDefaultThreadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = """
                SELECT Id, ActiveSessionId, Title, CreatedAt
                FROM TaskRuns
                WHERE OriginalGoal = '__default_chat__' AND ActiveSessionId IS NOT NULL
                ORDER BY CreatedAt DESC
                LIMIT 1;
                """;
            await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return new ChatThread(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return await CreateThreadWithinConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChatThread> CreateNewThreadAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await CreateThreadWithinConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ChatThread> CreateThreadWithinConnectionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var taskRunId = "chat-" + Guid.NewGuid().ToString("N");
        var sessionId = "session-" + Guid.NewGuid().ToString("N");
        var createdAt = DateTimeOffset.UtcNow;
        var title = $"Chat {DateTime.Now:yyyy-MM-dd HH:mm:ss}";

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO TaskRuns(
                Id, Title, OriginalGoal, NormalizedGoal, WorkspacePath, Status,
                CreatedAt, StartedAt, ActiveSessionId, RowVersion)
            VALUES(
                $id, $title, '__default_chat__', '', $workspace, 'Running',
                $createdAt, $createdAt, $sessionId, 0);
            """;
        command.Parameters.AddWithValue("$id", taskRunId);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$workspace", Environment.CurrentDirectory);
        command.Parameters.AddWithValue("$createdAt", createdAt.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        command.CommandText = """
            INSERT INTO AgentSessions(
                Id, TaskRunId, ParentSessionId, Sequence, Status, StartReason,
                StartedAt, InitialContextTokens)
            VALUES(
                $sessionId, $taskRunId, NULL, 1, 'Running', 'NewChat',
                $createdAt, 0);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$taskRunId", taskRunId);
        command.Parameters.AddWithValue("$createdAt", createdAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new ChatThread(taskRunId, sessionId, title, createdAt);
    }

    public async Task<IReadOnlyList<StoredMessage>> LoadMessagesAsync(
        string taskRunId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, TaskRunId, SessionId, Sequence, Role, Content, TokenCount, CreatedAt
            FROM Messages
            WHERE TaskRunId = $taskRunId
            ORDER BY Sequence;
            """;
        command.Parameters.AddWithValue("$taskRunId", taskRunId);
        var messages = new List<StoredMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            messages.Add(new StoredMessage(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                Enum.Parse<MessageRole>(reader.GetString(4), ignoreCase: true),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                DateTimeOffset.Parse(reader.GetString(7), System.Globalization.CultureInfo.InvariantCulture)));
        }
        return messages;
    }

    public async Task<StoredMessage> AppendMessageAsync(
        string taskRunId,
        string sessionId,
        MessageRole role,
        string content,
        int? tokenCount,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "SELECT COALESCE(MAX(Sequence), 0) + 1 FROM Messages WHERE TaskRunId = $taskRunId;";
        command.Parameters.AddWithValue("$taskRunId", taskRunId);
        var sequence = Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);

        var id = "message-" + Guid.NewGuid().ToString("N");
        var createdAt = DateTimeOffset.UtcNow;
        command.CommandText = """
            INSERT INTO Messages(
                Id, TaskRunId, SessionId, Sequence, Role, Content, TokenCount,
                CreatedAt, IsIncludedInCurrentContext)
            VALUES(
                $id, $taskRunId, $sessionId, $sequence, $role, $content, $tokenCount,
                $createdAt, 1);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$taskRunId", taskRunId);
        command.Parameters.AddWithValue("$sessionId", sessionId);
        command.Parameters.AddWithValue("$sequence", sequence);
        command.Parameters.AddWithValue("$role", role.ToString());
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$tokenCount", tokenCount is null ? DBNull.Value : tokenCount.Value);
        command.Parameters.AddWithValue("$createdAt", createdAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new StoredMessage(id, taskRunId, sessionId, sequence, role, content, tokenCount, createdAt);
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
}
