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

public sealed class NarratedToolCallRecoveryTests
{
    [Fact]
    public async Task NarratedToolIntent_IsRepromptedWithTools_ThenNativeToolCallCompletesTask()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.NarratedToolTests",
            Guid.NewGuid().ToString("N"));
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

            var settings = new LlamaAgentSettings();
            settings.Context.ContextSizeOverride = 32768;
            settings.Agent.MaxTurnsPerStep = 10;
            settings.Agent.MaxInvalidStructuredDecisionRounds = 3;

            var stateStore = new SqliteAgentStateStore(databasePath);
            var llm = new NarratedThenNativeToolLlm();
            var mcp = new PatchToolService();
            var coordinator = new TaskExecutionCoordinator(
                stateStore,
                llm,
                mcp,
                new FixedTokenCounter(),
                new AllowPermissionService(),
                new PromptCatalog(promptDirectory),
                settings,
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Narrated tool recovery",
                "Apply one patch and verify completion",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(4, llm.CallCount);
            Assert.True(llm.NativeRetryReceivedToolDefinitions);
            Assert.True(llm.NativeRetryReceivedCorrectionInstruction);
            Assert.Equal(1, mcp.CallCount);

            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Single(finalState.Steps);
            Assert.Equal(PlanStepStatus.Completed, finalState.Steps[0].Status);

            await using var connection = new SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM ToolCalls WHERE TaskRunId=$taskId AND Status='Completed';";
            command.Parameters.AddWithValue("$taskId", started.Task.Id);
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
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
    public async Task GenericNarratedResearchIntent_IsRepromptedWithWebTool_ThenNativeToolCallCompletesTask()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.NarratedToolTests",
            Guid.NewGuid().ToString("N"));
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

            var settings = new LlamaAgentSettings();
            settings.Context.ContextSizeOverride = 32768;
            settings.Agent.MaxTurnsPerStep = 10;
            settings.Agent.MaxInvalidStructuredDecisionRounds = 3;

            var stateStore = new SqliteAgentStateStore(databasePath);
            var llm = new NarratedResearchThenNativeWebToolLlm();
            var mcp = new WebSearchToolService();
            var coordinator = new TaskExecutionCoordinator(
                stateStore,
                llm,
                mcp,
                new FixedTokenCounter(),
                new AllowPermissionService(),
                new PromptCatalog(promptDirectory),
                settings,
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Narrated web research recovery",
                "Find an online package example before implementation",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(4, llm.CallCount);
            Assert.True(llm.NativeRetryReceivedWebToolDefinition);
            Assert.True(llm.NativeRetryReceivedCorrectionInstruction);
            Assert.Equal(1, mcp.CallCount);

            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Single(finalState.Steps);
            Assert.Equal(PlanStepStatus.Completed, finalState.Steps[0].Status);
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
    public async Task PseudoFunctionWebSearch_IsAutoRepairedAndExecutedWithoutReprompt()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.NarratedToolTests",
            Guid.NewGuid().ToString("N"));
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

            var settings = new LlamaAgentSettings();
            settings.Context.ContextSizeOverride = 32768;
            settings.Agent.MaxTurnsPerStep = 10;
            settings.Agent.MaxInvalidStructuredDecisionRounds = 3;

            var stateStore = new SqliteAgentStateStore(databasePath);
            var llm = new PseudoFunctionWebSearchLlm();
            var mcp = new WebSearchToolService();
            var coordinator = new TaskExecutionCoordinator(
                stateStore,
                llm,
                mcp,
                new FixedTokenCounter(),
                new AllowPermissionService(),
                new PromptCatalog(promptDirectory),
                settings,
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            var terminal = ObserveTerminalState(coordinator);

            await coordinator.StartTaskAsync(
                "Pseudo web search recovery",
                "Research .NET CPU temperature methods before implementation",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Completed, update.TaskStatus);
            Assert.Equal(3, llm.CallCount);
            Assert.Equal(1, mcp.CallCount);
            Assert.Contains(".NET CPU temperature reading methods", mcp.LastArgumentsJson, StringComparison.OrdinalIgnoreCase);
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
    public async Task RepeatedNarratedToolIntent_BlocksInsteadOfLoopingForever()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "LlamaAgent.NarratedToolTests",
            Guid.NewGuid().ToString("N"));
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

            var settings = new LlamaAgentSettings();
            settings.Context.ContextSizeOverride = 32768;
            settings.Agent.MaxTurnsPerStep = 10;
            settings.Agent.MaxInvalidStructuredDecisionRounds = 2;
            settings.Agent.AutomaticRecoveryEnabled = false;

            var stateStore = new SqliteAgentStateStore(databasePath);
            var coordinator = new TaskExecutionCoordinator(
                stateStore,
                new AlwaysNarratedToolLlm(),
                new PatchToolService(),
                new FixedTokenCounter(),
                new AllowPermissionService(),
                new PromptCatalog(promptDirectory),
                settings,
                new NullLogger(),
            goalNormalizationService: PassThroughGoalNormalizationService.Instance);
            var terminal = ObserveTerminalState(coordinator);

            var started = await coordinator.StartTaskAsync(
                "Narrated tool block",
                "Block after repeated narrated tool intent",
                workspace,
                CancellationToken.None);
            var update = await terminal.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(TaskRunStatus.Blocked, update.TaskStatus);
            var finalState = await stateStore.LoadActiveTaskAsync(started.Task.Id, CancellationToken.None);
            Assert.NotNull(finalState);
            Assert.Equal(TaskRunStatus.Blocked, finalState.Task.Status);
            Assert.Contains("without emitting a native tool call", finalState.Task.FailureReason, StringComparison.OrdinalIgnoreCase);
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

    private static TaskCompletionSource<TaskExecutionUpdate> ObserveTerminalState(
        TaskExecutionCoordinator coordinator)
    {
        var terminal = new TaskCompletionSource<TaskExecutionUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            if (update.TaskStatus is TaskRunStatus.Completed or TaskRunStatus.Failed or TaskRunStatus.Blocked)
            {
                terminal.TrySetResult(update);
            }
        };
        return terminal;
    }

    private static void WritePrompts(string directory)
    {
        File.WriteAllText(Path.Combine(directory, "planner.txt"), "Return plan JSON.");
        File.WriteAllText(Path.Combine(directory, "agent-system.txt"), "Execute the step.");
        File.WriteAllText(Path.Combine(directory, "step-executor.txt"), "Use native tools or return decision JSON.");
        File.WriteAllText(Path.Combine(directory, "structured-response-repair.txt"), "Repair JSON and return JSON only.");
    }

    private static LlmCompletionResult PlanResult()
        => Result("""
            {
              "goal":"apply a patch",
              "planningSummary":"one step",
              "steps":[
                {
                  "title":"Apply patch",
                  "objective":"use fake__apply_exact_patch once",
                  "successCriteria":["tool returns success"]
                }
              ]
            }
            """);

    private static LlmCompletionResult WebResearchPlanResult()
        => Result("""
            {
              "goal":"find an online package example",
              "planningSummary":"one web evidence step",
              "steps":[
                {
                  "title":"Find example online",
                  "objective":"use web search once and complete with the resulting evidence",
                  "successCriteria":["web search tool returns objective evidence"]
                }
              ]
            }
            """);

    private static LlmCompletionResult Result(string content)
        => new(content, [], "stop", 100, 20, content);

    private sealed class NarratedThenNativeToolLlm : ILlmAgentService
    {
        private int _callCount;
        public int CallCount => _callCount;
        public bool NativeRetryReceivedToolDefinitions { get; private set; }
        public bool NativeRetryReceivedCorrectionInstruction { get; private set; }

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return Task.FromResult(call switch
            {
                1 => PlanResult(),
                2 => Result("Calling fake__apply_exact_patch."),
                3 => CreateNativeToolCall(messages, tools, requireJsonObject),
                4 => Result(CreateCompletionDecision(messages)),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }

        private LlmCompletionResult CreateNativeToolCall(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject)
        {
            NativeRetryReceivedToolDefinitions = tools.Any(tool =>
                string.Equals(tool.Name, "fake__apply_exact_patch", StringComparison.Ordinal));
            NativeRetryReceivedCorrectionInstruction = messages.Any(message =>
                message.Content.Contains("tool was NOT executed", StringComparison.OrdinalIgnoreCase)
                && message.Content.Contains("emit the native tool call", StringComparison.OrdinalIgnoreCase));
            if (!NativeRetryReceivedToolDefinitions || requireJsonObject)
            {
                throw new InvalidOperationException("Narrated tool recovery incorrectly entered JSON-only repair without tools.");
            }

            return new LlmCompletionResult(
                string.Empty,
                [new LlmToolCall(
                    "external-patch-1",
                    "fake__apply_exact_patch",
                    "{\"path\":\"Program.cs\",\"patch\":\"test\"}")],
                "tool_calls",
                100,
                20,
                "{}");
        }

        private static string CreateCompletionDecision(IReadOnlyList<ChatMessage> messages)
        {
            var toolMessage = messages.Last(message =>
                message.Content.Contains("EvidenceId:", StringComparison.Ordinal));
            var evidenceId = toolMessage.Content
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .First(line => line.StartsWith("EvidenceId:", StringComparison.Ordinal))["EvidenceId:".Length..]
                .Trim();
            return JsonSerializer.Serialize(new
            {
                decision = "complete_task",
                message = "Patch completed.",
                stepResult = new
                {
                    summary = "Patch tool completed successfully.",
                    successCriteriaMet = true,
                    evidenceRefs = new[] { evidenceId }
                },
                planRevision = (object?)null,
                memoryCandidates = Array.Empty<object>()
            });
        }
    }

    private sealed class AlwaysNarratedToolLlm : ILlmAgentService
    {
        private int _callCount;

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return Task.FromResult(call == 1
                ? PlanResult()
                : Result("Calling fake__apply_exact_patch."));
        }
    }

    private sealed class NarratedResearchThenNativeWebToolLlm : ILlmAgentService
    {
        private int _callCount;
        public int CallCount => _callCount;
        public bool NativeRetryReceivedWebToolDefinition { get; private set; }
        public bool NativeRetryReceivedCorrectionInstruction { get; private set; }

        public Task<LlmCompletionResult> CompleteAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject,
            CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _callCount);
            return Task.FromResult(call switch
            {
                1 => WebResearchPlanResult(),
                2 => Result("Let me find a simpler example or look at the package documentation directly."),
                3 => CreateNativeToolCall(messages, tools, requireJsonObject),
                4 => Result(CreateCompletionDecision(messages)),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }

        private LlmCompletionResult CreateNativeToolCall(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools,
            bool requireJsonObject)
        {
            NativeRetryReceivedWebToolDefinition = tools.Any(tool =>
                string.Equals(tool.Name, "local__web_search_duck_duck_go", StringComparison.Ordinal));
            NativeRetryReceivedCorrectionInstruction = messages.Any(message =>
                message.Content.Contains("tool was NOT executed", StringComparison.OrdinalIgnoreCase)
                && message.Content.Contains("emit the native tool call", StringComparison.OrdinalIgnoreCase));
            if (!NativeRetryReceivedWebToolDefinition || requireJsonObject)
            {
                throw new InvalidOperationException("Narrated research recovery incorrectly entered JSON-only repair without tools.");
            }

            return new LlmCompletionResult(
                string.Empty,
                [new LlmToolCall(
                    "external-web-1",
                    "local__web_search_duck_duck_go",
                    "{\"query\":\"LibreHardwareMonitorLib CPU temperature example\"}")],
                "tool_calls",
                100,
                20,
                "{}");
        }

        private static string CreateCompletionDecision(IReadOnlyList<ChatMessage> messages)
        {
            var toolMessage = messages.Last(message =>
                message.Content.Contains("EvidenceId:", StringComparison.Ordinal));
            var evidenceId = toolMessage.Content
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .First(line => line.StartsWith("EvidenceId:", StringComparison.Ordinal))["EvidenceId:".Length..]
                .Trim();
            return JsonSerializer.Serialize(new
            {
                decision = "complete_task",
                message = "Web research completed.",
                stepResult = new
                {
                    summary = "Web search returned package example evidence.",
                    successCriteriaMet = true,
                    evidenceRefs = new[] { evidenceId }
                },
                planRevision = (object?)null,
                memoryCandidates = Array.Empty<object>()
            });
        }
    }

    private sealed class PseudoFunctionWebSearchLlm : ILlmAgentService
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
                1 => WebResearchPlanResult(),
                2 => Result("<function=local__web_search_duck_duck_go> <parameter=query> .NET CPU temperature reading methods </parameter> </function> <tool_call>"),
                3 => Result(CreateCompletionDecision(messages)),
                _ => throw new InvalidOperationException($"Unexpected LLM call {call}.")
            });
        }

        private static string CreateCompletionDecision(IReadOnlyList<ChatMessage> messages)
        {
            var toolMessage = messages.Last(message =>
                message.Content.Contains("EvidenceId:", StringComparison.Ordinal));
            var evidenceId = toolMessage.Content
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .First(line => line.StartsWith("EvidenceId:", StringComparison.Ordinal))["EvidenceId:".Length..]
                .Trim();
            return JsonSerializer.Serialize(new
            {
                decision = "complete_task",
                message = "Web research completed.",
                stepResult = new
                {
                    summary = "Web search returned package example evidence.",
                    successCriteriaMet = true,
                    evidenceRefs = new[] { evidenceId }
                },
                planRevision = (object?)null,
                memoryCandidates = Array.Empty<object>()
            });
        }
    }

    private sealed class PatchToolService : IMcpToolService
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>(
            [
                new McpToolDescriptor(
                    "fake",
                    "apply_exact_patch",
                    "fake__apply_exact_patch",
                    "Apply an exact patch",
                    "{\"type\":\"object\"}",
                    false,
                    false)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new McpToolResult(
                stableToolName,
                "patch applied",
                "patch applied",
                false,
                5));
        }
    }

    private sealed class WebSearchToolService : IMcpToolService
    {
        public int CallCount { get; private set; }
        public string LastArgumentsJson { get; private set; } = string.Empty;

        public Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<McpToolDescriptor>>(
            [
                new McpToolDescriptor(
                    "local",
                    "web_search_duck_duck_go",
                    "local__web_search_duck_duck_go",
                    "Search the web",
                    "{\"type\":\"object\"}",
                    true,
                    true)
            ]);

        public Task<McpToolResult> CallToolAsync(
            string stableToolName,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastArgumentsJson = argumentsJson;
            return Task.FromResult(new McpToolResult(
                stableToolName,
                "Official docs and package examples found for LibreHardwareMonitorLib.",
                "Official docs and package examples found for LibreHardwareMonitorLib.",
                false,
                5));
        }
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


