using System.Text;
using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Infrastructure.Sqlite;

public sealed class SqliteSemanticMemoryStore(string databasePath) : ISemanticMemoryStore
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = true
    }.ConnectionString;

    public async Task<IReadOnlyList<SemanticMemoryRecord>> SearchAsync(
        string? scope,
        string? category,
        string? text,
        bool includeInactive,
        int limit,
        CancellationToken cancellationToken)
    {
        var sql = new StringBuilder("""
            SELECT Id, Scope, WorkspaceKey, TaskRunId, Category, MemoryKey, Content,
                   TagsJson, Importance, Confidence, SourceType, SourceId,
                   CreatedAt, UpdatedAt, ExpiresAt, IsPinned, IsActive
            FROM SemanticMemories
            WHERE 1=1
            """);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        if (!string.IsNullOrWhiteSpace(scope))
        {
            sql.AppendLine(" AND Scope=$scope");
            command.Parameters.AddWithValue("$scope", scope);
        }
        if (!string.IsNullOrWhiteSpace(category))
        {
            sql.AppendLine(" AND Category=$category");
            command.Parameters.AddWithValue("$category", category);
        }
        if (!string.IsNullOrWhiteSpace(text))
        {
            sql.AppendLine(" AND (MemoryKey LIKE $text ESCAPE '\\' OR Content LIKE $text ESCAPE '\\' OR TagsJson LIKE $text ESCAPE '\\')");
            command.Parameters.AddWithValue("$text", "%" + EscapeLike(text.Trim()) + "%");
        }
        if (!includeInactive)
        {
            sql.AppendLine(" AND IsActive=1");
        }
        sql.AppendLine(" ORDER BY IsPinned DESC, Importance DESC, UpdatedAt DESC LIMIT $limit;");
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        command.CommandText = sql.ToString();

        var records = new List<SemanticMemoryRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(new SemanticMemoryRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetInt32(8),
                reader.GetDouble(9),
                reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                ParseDate(reader, 12)!.Value,
                ParseDate(reader, 13)!.Value,
                ParseDate(reader, 14),
                reader.GetInt32(15) != 0,
                reader.GetInt32(16) != 0));
        }
        return records;
    }

    public async Task<IReadOnlyList<SemanticMemoryRecord>> LoadContextAsync(
        string taskRunId,
        string workspaceKey,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceKey);
        var normalizedWorkspace = Path.GetFullPath(workspaceKey)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Scope, WorkspaceKey, TaskRunId, Category, MemoryKey, Content,
                   TagsJson, Importance, Confidence, SourceType, SourceId,
                   CreatedAt, UpdatedAt, ExpiresAt, IsPinned, IsActive
            FROM SemanticMemories
            WHERE IsActive=1
              AND (VerificationStatus='Verified' OR TaskRunId=$taskId)
              AND (ExpiresAt IS NULL OR ExpiresAt > $now)
              AND (
                    Scope='Global'
                    OR (Scope='Workspace' AND WorkspaceKey=$workspaceKey)
                    OR (Scope='Task' AND (TaskRunId=$taskId OR WorkspaceKey=$taskId))
                  )
            ORDER BY IsPinned DESC, Importance DESC, Confidence DESC, UpdatedAt DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$workspaceKey", normalizedWorkspace);
        command.Parameters.AddWithValue("$taskId", taskRunId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));

        var records = new List<SemanticMemoryRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(ReadRecord(reader));
        }
        return records;
    }

    public async Task UpdateAsync(
        string id,
        string content,
        int importance,
        bool isPinned,
        bool isActive,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE SemanticMemories
            SET Content=$content, Importance=$importance, IsPinned=$pinned,
                IsActive=$active, UpdatedAt=$updatedAt
            WHERE Id=$id;
            """;
        command.Parameters.AddWithValue("$content", content.Trim());
        command.Parameters.AddWithValue("$importance", Math.Clamp(importance, 0, 100));
        command.Parameters.AddWithValue("$pinned", isPinned ? 1 : 0);
        command.Parameters.AddWithValue("$active", isActive ? 1 : 0);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new KeyNotFoundException($"Memory '{id}' was not found.");
        }
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM SemanticMemories WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", id);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new KeyNotFoundException($"Memory '{id}' was not found.");
        }
    }

    private static SemanticMemoryRecord ReadRecord(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt32(8),
            reader.GetDouble(9),
            reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            ParseDate(reader, 12)!.Value,
            ParseDate(reader, 13)!.Value,
            ParseDate(reader, 14),
            reader.GetInt32(15) != 0,
            reader.GetInt32(16) != 0);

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

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private static DateTimeOffset? ParseDate(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(reader.GetString(ordinal), System.Globalization.CultureInfo.InvariantCulture);
}
