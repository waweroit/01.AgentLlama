using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Domain;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.Infrastructure.Tests;

public sealed class SqliteChatHistoryStoreTests
{
    [Fact]
    public async Task Store_CreatesThreadAndPersistsOrderedMessages()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.ChatTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var backupPath = Path.Combine(root, "backups");

        try
        {
            var initializer = new SqliteDatabaseInitializer(databasePath, backupPath, enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);
            var store = new SqliteChatHistoryStore(databasePath);

            var thread = await store.GetOrCreateDefaultThreadAsync(CancellationToken.None);
            var sameThread = await store.GetOrCreateDefaultThreadAsync(CancellationToken.None);
            Assert.Equal(thread, sameThread);

            await store.AppendMessageAsync(
                thread.TaskRunId,
                thread.SessionId,
                MessageRole.User,
                "Hello",
                null,
                CancellationToken.None);
            await store.AppendMessageAsync(
                thread.TaskRunId,
                thread.SessionId,
                MessageRole.Assistant,
                "Hi",
                2,
                CancellationToken.None);

            var messages = await store.LoadMessagesAsync(thread.TaskRunId, CancellationToken.None);
            Assert.Collection(
                messages,
                first =>
                {
                    Assert.Equal(1, first.Sequence);
                    Assert.Equal(MessageRole.User, first.Role);
                    Assert.Equal("Hello", first.Content);
                },
                second =>
                {
                    Assert.Equal(2, second.Sequence);
                    Assert.Equal(MessageRole.Assistant, second.Role);
                    Assert.Equal("Hi", second.Content);
                    Assert.Equal(2, second.TokenCount);
                });

            var newThread = await store.CreateNewThreadAsync(CancellationToken.None);
            Assert.NotEqual(thread.TaskRunId, newThread.TaskRunId);
            Assert.NotEqual(thread.SessionId, newThread.SessionId);
            Assert.Empty(await store.LoadMessagesAsync(newThread.TaskRunId, CancellationToken.None));
            Assert.Equal(newThread, await store.GetOrCreateDefaultThreadAsync(CancellationToken.None));
            Assert.Equal(2, (await store.LoadMessagesAsync(thread.TaskRunId, CancellationToken.None)).Count);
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
