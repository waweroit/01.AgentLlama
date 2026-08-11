using Microsoft.Data.Sqlite;
using LlamaAgent.Core.Agent;
using LlamaAgent.Infrastructure.Sqlite;

namespace LlamaAgent.Infrastructure.Tests;

public sealed class SqliteSemanticMemoryStoreTests
{
    [Fact]
    public async Task MemoryStore_SearchesUpdatesAndDeletesRecords()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.MemoryTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspace = Path.Combine(root, "workspace");
        Directory.CreateDirectory(workspace);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var stateStore = new SqliteAgentStateStore(databasePath);
            var state = await stateStore.CreateTaskWithPlanAsync(
                "Memory",
                "remember build command",
                workspace,
                new PlanDraft("remember build command", [new PlanStepDraft("Store", "store memory", ["stored"])]),
                "{}",
                CancellationToken.None);
            await stateStore.CompleteStepAsync(
                state.Task.Id,
                state.Steps[0].Id,
                new StepResult("stored", true, ["no-tool:memory"]),
                [new MemoryCandidate("Task", "Decision", "task.build-command", "dotnet build", ["build"], 80, 0.9)],
                CancellationToken.None);

            var memoryStore = new SqliteSemanticMemoryStore(databasePath);
            var records = await memoryStore.SearchAsync("Task", "Decision", "build", false, 20, CancellationToken.None);
            var record = Assert.Single(records);
            Assert.Equal("dotnet build", record.Content);

            await memoryStore.UpdateAsync(record.Id, "dotnet build -c Release", 95, true, true, CancellationToken.None);
            records = await memoryStore.SearchAsync(null, null, "Release", false, 20, CancellationToken.None);
            record = Assert.Single(records);
            Assert.True(record.IsPinned);
            Assert.Equal(95, record.Importance);

            await memoryStore.DeleteAsync(record.Id, CancellationToken.None);
            records = await memoryStore.SearchAsync(null, null, "Release", true, 20, CancellationToken.None);
            Assert.Empty(records);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task MemoryStore_LoadContext_IsolatesWorkspaceAndTaskScopes()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.MemoryContextTests", Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        var workspaceA = Path.Combine(root, "workspace-a");
        var workspaceB = Path.Combine(root, "workspace-b");
        Directory.CreateDirectory(workspaceA);
        Directory.CreateDirectory(workspaceB);

        try
        {
            await new SqliteDatabaseInitializer(databasePath, Path.Combine(root, "backups"), true)
                .InitializeAsync(CancellationToken.None);
            var stateStore = new SqliteAgentStateStore(databasePath);
            var taskA = await stateStore.CreateTaskWithPlanAsync(
                "Task A",
                "store scoped memory",
                workspaceA,
                new PlanDraft("store scoped memory", [new PlanStepDraft("Store", "store", ["stored"])]),
                "{}",
                CancellationToken.None);
            await stateStore.CompleteStepAsync(
                taskA.Task.Id,
                taskA.Steps[0].Id,
                new StepResult("stored", true, ["no-tool:scope-a"]),
                [
                    new MemoryCandidate("Global", "Environment", "global.runtime", ".NET 10 is installed", ["dotnet"], 60, 0.9),
                    new MemoryCandidate("Workspace", "Decision", "workspace.a", "Workspace A uses Release", ["release"], 80, 0.9),
                    new MemoryCandidate("Task", "OpenIssue", "task.a", "Task A needs verification", ["verify"], 70, 0.8)
                ],
                CancellationToken.None);

            var taskB = await stateStore.CreateTaskWithPlanAsync(
                "Task B",
                "store other workspace memory",
                workspaceB,
                new PlanDraft("store other workspace memory", [new PlanStepDraft("Store", "store", ["stored"])]),
                "{}",
                CancellationToken.None);
            await stateStore.CompleteStepAsync(
                taskB.Task.Id,
                taskB.Steps[0].Id,
                new StepResult("stored", true, ["no-tool:scope-b"]),
                [new MemoryCandidate("Workspace", "Decision", "workspace.b", "Workspace B uses Debug", ["debug"], 90, 0.9)],
                CancellationToken.None);

            var memoryStore = new SqliteSemanticMemoryStore(databasePath);
            var context = await memoryStore.LoadContextAsync(
                taskA.Task.Id,
                workspaceA,
                20,
                CancellationToken.None);

            Assert.Contains(context, memory => memory.MemoryKey == "global.runtime");
            Assert.Contains(context, memory => memory.MemoryKey == "workspace.a");
            Assert.Contains(context, memory => memory.MemoryKey == "task.a");
            Assert.DoesNotContain(context, memory => memory.MemoryKey == "workspace.b");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }
}
