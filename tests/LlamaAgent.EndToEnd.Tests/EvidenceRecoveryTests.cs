using System.Text.Json;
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

public sealed class EvidenceRecoveryTests
{
    [Fact]
    public async Task Resume_RestoresPersistedEvidenceAndRepairsUnknownReferenceWithoutFailingTask()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.EvidenceRecovery", Guid.NewGuid().ToString("N"));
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
            var stateStore = new SqliteAgentStateStore(databasePath);
            var plan = new PlanDraft(
                "Finish using persisted evidence",
                [new PlanStepDraft("Verify", "Complete from an earlier tool result", ["Existing evidence is referenced exactly"])]);
            var state = await stateStore.CreateTaskWithPlanAsync(
                "Evidence recovery",
                "Finish using persisted evidence",
                workspace,
                plan,
                "{}",
                CancellationToken.None);
            var step = Assert.Single(state.Steps);
            await stateStore.SetStepRunningAsync(state.Task.Id, step.Id, CancellationToken.None);

            var descriptor = new McpToolDescriptor(
                "fake",
                "read",
                "fake__read",
                "Read state",
                "{\"type\":\"object\",\"properties\":{}}",
                true,
                true);
            var evidenceId = await stateStore.RecordToolCallRequestedAsync(
                state.Task.Id,
                state.SessionId,
                step.Id,
                "external-before-restart",
                descriptor,
                "{}",
                CancellationToken.None);
            await stateStore.MarkToolCallDispatchedAsync(evidenceId, CancellationToken.None);
            await stateStore.CompleteToolCallAsync(
                evidenceId,
                new McpToolResult(descriptor.StableName, "verified", "verified", false, 5),
                CancellationToken.None);
            await stateStore.SetTaskStatusAsync(
                state.Task.Id,
                TaskRunStatus.Failed,
                "Simulated previous process failure.",
                CancellationToken.None);

            var settings = new LlamaAgentSettings();
            settings.Context.ContextSizeOverride = 32768;
            var llm = new EvidenceRepairLlm(evidenceId);
            var coordinator = new TaskExecutionCoordinator(
                stateStore,
                llm,
                new FakeMcpToolService(descriptor),
                new FixedTokenCounter(),
                new AllowPermissionService(),
                new PromptCatalog(promptDirectory),
                settings,
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            var terminal = new TaskCompletionSource<TaskExecutionUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
            coordinator.Updated += (_, update) =>
            {
                if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Blocked)
                {
                    terminal.TrySetResult(update);
                }
            };

            await coordinator.ResumeTaskAsync(state.Task.Id, CancellationToken.None);
            var finalUpdate = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, finalUpdate.TaskStatus);
            Assert.Equal(2, llm.CallCount);
            Assert.True(llm.RepairPromptContainedPersistedEvidence);
            var knownEvidence = await stateStore.LoadKnownEvidenceIdsAsync(state.Task.Id, step.Id, CancellationToken.None);
            Assert.Contains(evidenceId, knownEvidence);
            var finalState = await stateStore.LoadActiveTaskAsync(state.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Equal(PlanStepStatus.Completed, Assert.Single(finalState.Steps).Status);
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

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return a plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute one step at a time.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Return a structured decision.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON.");
    }

    private sealed class EvidenceRepairLlm(string persistedEvidenceId) : ILlmAgentService
    {
        private int _callCount;
        public int CallCount => _callCount;
        public bool RepairPromptContainedPersistedEvidence { get; private set; }

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 2)
            {
                RepairPromptContainedPersistedEvidence = messages.Any(message =>
                    message.Content.Contains(persistedEvidenceId, StringComparison.Ordinal)
                    && message.Content.Contains("Known persisted evidence IDs", StringComparison.Ordinal));
            }

            var evidence = call switch
            {
                1 => "tool-invented-reference",
                2 => persistedEvidenceId,
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            };
            var content = JsonSerializer.Serialize(new
            {
                decision = "complete_task",
                message = "Completed from persisted evidence.",
                stepResult = new
                {
                    summary = "The prior result verifies the step.",
                    successCriteriaMet = true,
                    evidenceRefs = new[] { evidence }
                },
                planRevision = (object?)null,
                memoryCandidates = Array.Empty<object>()
            });
            return Task.FromResult(new LlmCompletionResult(content, [], "stop", 100, 20, "{}"));
        }
    }

    private sealed class FakeMcpToolService(McpToolDescriptor descriptor) : IMcpToolService
    {
        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>([descriptor]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
            => throw new InvalidOperationException("No new tool call should be needed.");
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
}


