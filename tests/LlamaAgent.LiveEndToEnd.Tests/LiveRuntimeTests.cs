using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;
using LlamaAgent.Infrastructure.Llm;
using LlamaAgent.Infrastructure.Logging;
using LlamaAgent.Infrastructure.Mcp;
using LlamaAgent.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace LlamaAgent.LiveEndToEnd.Tests;

public sealed class LiveRuntimeTests
{
    private const string LiveEnvironmentVariable = "LLAMA_AGENT_RUN_LIVE_TESTS";

    [Fact]
    public async Task LlamaCpp_HealthCompletionAndStreaming_WorkAgainstRealServer()
    {
        if (!LiveTestsEnabled())
        {
            return;
        }

        var settings = CreateSettings();
        using var client = new LlamaServerClient(settings.Llm);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        var health = await client.CheckAsync(cancellation.Token);
        Assert.True(health.IsAvailable, health.Detail);

        var completion = await client.CompleteAsync(
            [new ChatMessage("user", "Reply with exactly: LIVE_OK")],
            [],
            requireJsonObject: false,
            cancellation.Token);
        Assert.Contains("LIVE_OK", completion.Content, StringComparison.Ordinal);

        var recoveredTail = await client.CompleteAsync(
            [
                new ChatMessage("system", "When the conversation continues, reply with exactly: TAIL_OK"),
                new ChatMessage("user", "Prepare to reply with TAIL_OK."),
                new ChatMessage("assistant", "draft one"),
                new ChatMessage("assistant", "draft two")
            ],
            [],
            requireJsonObject: false,
            cancellation.Token);
        Assert.Contains("TAIL_OK", recoveredTail.Content, StringComparison.Ordinal);

        var storedMessage = new StoredMessage(
            "message-live",
            "task-live",
            "session-live",
            1,
            MessageRole.User,
            "Reply with exactly: STREAM_OK",
            null,
            DateTimeOffset.UtcNow);
        var streamed = new System.Text.StringBuilder();
        await foreach (var chunk in client.StreamChatAsync([storedMessage], cancellation.Token))
        {
            streamed.Append(chunk.ContentDelta);
        }
        Assert.Contains("STREAM_OK", streamed.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpAggregator_MergesTwoServersAndInvokesReadOnlyTool()
    {
        if (!LiveTestsEnabled())
        {
            return;
        }

        var root = CreateTemporaryRoot();
        try
        {
            var logger = new FileAppLogger(Path.Combine(root, "logs"));
            var settings = CreateSettings();
            settings.Mcp.Servers =
            [
                CreateMcpServer("alpha"),
                CreateMcpServer("beta")
            ];

            using var client = new McpServerClient(settings.Mcp, logger);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var health = await client.CheckAsync(cancellation.Token);
            Assert.True(health.IsAvailable, health.Detail);

            var tools = await client.ListToolsAsync(cancellation.Token);
            Assert.Contains(tools, tool => tool.StableName == "alpha__server_info");
            Assert.Contains(tools, tool => tool.StableName == "beta__server_info");

            var snapshots = await client.GetCatalogSnapshotsAsync(cancellation.Token);
            Assert.Equal(2, snapshots.Count);
            Assert.All(snapshots, snapshot => Assert.Contains("\"status\":\"ready\"", snapshot.ToolsJson));

            var result = await client.CallToolAsync("alpha__server_info", "{}", cancellation.Token);
            Assert.False(result.IsError, result.FullResult);
            Assert.Contains("LocalDevMcpServer", result.FullResult, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task AgentLoop_CompletesRealOneStepTaskWithMcpEvidence()
    {
        if (!LiveTestsEnabled())
        {
            return;
        }

        var root = CreateTemporaryRoot();
        var workspace = Path.Combine(root, "workspace");
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        Directory.CreateDirectory(workspace);

        try
        {
            var settings = CreateSettings();
            settings.Agent.MaxTurnsPerStep = 12;
            settings.Agent.MaxStepAttempts = 3;
            settings.Agent.PlanningMode = PlanningMode.RollingHorizon;
            settings.Agent.RollingHorizonMaxSteps = 3;
            settings.Agent.RollingHorizonMaxSegments = 3;
            settings.Agent.RollingHorizonRepeatedSegmentLimit = 2;
            settings.Agent.RolloverOnPlanSegment = true;
            settings.Agent.FinalGoalAuditEnabled = true;
            settings.Mcp.Servers = [CreateMcpServer("live")];

            var logger = new FileAppLogger(Path.Combine(root, "logs"));
            using var llm = new LlamaServerClient(settings.Llm);
            using var mcp = new McpServerClient(settings.Mcp, logger);
            var initializer = new SqliteDatabaseInitializer(
                databasePath,
                Path.Combine(root, "backups"),
                enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);

            var store = new SqliteAgentStateStore(databasePath);
            var coordinator = new TaskExecutionCoordinator(
                store,
                llm,
                mcp,
                llm,
                new AllowAllToolPermissionService(),
                new PromptCatalog(Path.Combine(AppContext.BaseDirectory, "prompts")),
                settings,
                logger);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            var state = await coordinator.StartTaskAsync(
                "Live server information",
                "Use RollingHorizon planning and create exactly one final segment containing exactly one step. In that step call the MCP tool live__server_info exactly once. Treat the non-empty successful tool result as evidence, complete the step, and let the runtime final audit confirm the whole task. Do not call any writing tool.",
                workspace,
                cancellation.Token);

            while (!cancellation.IsCancellationRequested)
            {
                await Task.Delay(500, cancellation.Token);
                state = await coordinator.LoadTaskAsync(state.Task.Id, cancellation.Token)
                    ?? throw new InvalidOperationException("Live task disappeared from SQLite.");
                if (state.Task.Status is TaskRunStatus.Completed
                    or TaskRunStatus.Failed
                    or TaskRunStatus.Blocked
                    or TaskRunStatus.Cancelled)
                {
                    break;
                }
            }

            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);
            Assert.Equal(PlanningMode.RollingHorizon, settings.Agent.PlanningMode);
            Assert.Equal(1, state.Plan.SegmentNumber);
            Assert.True(state.Plan.IsFinalSegment);
            Assert.All(state.Steps, step => Assert.Equal(PlanStepStatus.Completed, step.Status));

            await using var verification = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await verification.OpenAsync(cancellation.Token);

            await using var toolCommand = verification.CreateCommand();
            toolCommand.CommandText = "SELECT COUNT(*) FROM ToolCalls WHERE TaskRunId=$taskId AND Status='Completed';";
            toolCommand.Parameters.AddWithValue("$taskId", state.Task.Id);
            Assert.True(Convert.ToInt64(await toolCommand.ExecuteScalarAsync(cancellation.Token)) >= 1);

            await using var snapshotCommand = verification.CreateCommand();
            snapshotCommand.CommandText = "SELECT COUNT(*) FROM McpServerSnapshots WHERE SessionId=$sessionId;";
            snapshotCommand.Parameters.AddWithValue("$sessionId", state.SessionId);
            Assert.Equal(1L, Convert.ToInt64(await snapshotCommand.ExecuteScalarAsync(cancellation.Token)));

            await using var auditCommand = verification.CreateCommand();
            auditCommand.CommandText = "SELECT COUNT(*) FROM Checkpoints WHERE TaskRunId=$taskId AND Kind='FinalGoalAudit';";
            auditCommand.Parameters.AddWithValue("$taskId", state.Task.Id);
            Assert.Equal(1L, Convert.ToInt64(await auditCommand.ExecuteScalarAsync(cancellation.Token)));

            await using var planCommand = verification.CreateCommand();
            planCommand.CommandText = "SELECT SegmentNumber, IsFinalSegment, SegmentGoal, Fingerprint FROM Plans WHERE Id=$planId;";
            planCommand.Parameters.AddWithValue("$planId", state.Plan.Id);
            await using var planReader = await planCommand.ExecuteReaderAsync(cancellation.Token);
            Assert.True(await planReader.ReadAsync(cancellation.Token));
            Assert.Equal(1, planReader.GetInt32(0));
            Assert.Equal(1, planReader.GetInt32(1));
            Assert.False(planReader.IsDBNull(2));
            Assert.False(planReader.IsDBNull(3));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task AgentLoop_CompletesInteractiveReadKeyTaskThroughManagedMcpProcess()
    {
        if (!LiveTestsEnabled())
        {
            return;
        }

        var root = CreateTemporaryRoot();
        var workspace = Path.Combine(root, "workspace");
        var projectDirectory = Path.Combine(workspace, "ReadKeyApp");
        var projectPath = Path.Combine(projectDirectory, "ReadKeyApp.csproj");
        var executablePath = Path.Combine(projectDirectory, "bin", "Release", "net8.0", "ReadKeyApp.exe");
        var databasePath = Path.Combine(root, "data", "llama-agent.db");
        Directory.CreateDirectory(projectDirectory);
        File.WriteAllText(
            projectPath,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net8.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(
            Path.Combine(projectDirectory, "Program.cs"),
            """
            Console.WriteLine("READY");
            var key = Console.ReadKey(intercept: true);
            Console.WriteLine();
            Console.WriteLine($"KEY:{key.KeyChar}");
            """);

        try
        {
            using (var build = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"build \"{projectPath}\" -c Release --nologo",
                    WorkingDirectory = projectDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            })
            {
                Assert.True(build.Start());
                var outputTask = build.StandardOutput.ReadToEndAsync();
                var errorTask = build.StandardError.ReadToEndAsync();
                await build.WaitForExitAsync();
                var buildOutput = await outputTask;
                var buildError = await errorTask;
                Assert.True(
                    build.ExitCode == 0,
                    $"ReadKeyApp build failed. ExitCode={build.ExitCode}\nSTDOUT:\n{buildOutput}\nSTDERR:\n{buildError}");
            }
            Assert.True(File.Exists(executablePath), $"Expected executable was not created: {executablePath}");

            var settings = CreateSettings();
            settings.Agent.PlanningMode = PlanningMode.FullPlan;
            settings.Agent.MaxTurnsPerStep = 40;
            settings.Agent.MaxStepAttempts = 3;
            settings.Agent.AutomaticRecoveryEnabled = false;
            settings.Agent.FinalGoalAuditEnabled = false;
            settings.Mcp.Servers = [CreateMcpServer("live")];

            var logger = new FileAppLogger(Path.Combine(root, "logs"));
            using var llm = new LlamaServerClient(settings.Llm);
            using var mcp = new McpServerClient(settings.Mcp, logger);
            var initializer = new SqliteDatabaseInitializer(
                databasePath,
                Path.Combine(root, "backups"),
                enableWal: true);
            await initializer.InitializeAsync(CancellationToken.None);

            var store = new SqliteAgentStateStore(databasePath);
            var coordinator = new TaskExecutionCoordinator(
                store,
                llm,
                mcp,
                llm,
                new AllowAllToolPermissionService(),
                new PromptCatalog(Path.Combine(AppContext.BaseDirectory, "prompts")),
                settings,
                logger);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            var state = await coordinator.StartTaskAsync(
                "Live managed Console.ReadKey verification",
                $"""
                Create exactly one final plan segment with exactly one execution step.
                Do not modify any file. The application is already built at:
                {executablePath}

                Objectively verify the interactive console workflow using only managed MCP process tools:
                1. Start the exact executable with start_managed_process.
                2. Read output and confirm READY.
                3. Send the single console key K with send_managed_console_key.
                4. Wait for managed process exit and require exitCode 0.
                5. Read final output and confirm KEY:K.
                6. Stop/remove the managed process session with stop_managed_process.

                Do not use StartProcess, RunDotNetProject, RunExecutableWithOutputExpectation, cmd, PowerShell,
                timeout-based evidence, or record_runtime_test_result. Complete the task only with persisted evidence
                IDs from the successful managed-process tool calls.
                """,
                workspace,
                cancellation.Token);

            while (!cancellation.IsCancellationRequested)
            {
                await Task.Delay(500, cancellation.Token);
                state = await coordinator.LoadTaskAsync(state.Task.Id, cancellation.Token)
                    ?? throw new InvalidOperationException("Live managed-process task disappeared from SQLite.");
                if (state.Task.Status is TaskRunStatus.Completed
                    or TaskRunStatus.Failed
                    or TaskRunStatus.Blocked
                    or TaskRunStatus.Paused
                    or TaskRunStatus.Cancelled)
                {
                    break;
                }
            }

            Assert.Equal(TaskRunStatus.Completed, state.Task.Status);

            await using var verification = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await verification.OpenAsync(cancellation.Token);
            await using var command = verification.CreateCommand();
            command.CommandText = """
                SELECT ToolName, Status, COALESCE(ResultText, '')
                FROM ToolCalls
                WHERE TaskRunId=$taskId
                ORDER BY RequestedAt;
                """;
            command.Parameters.AddWithValue("$taskId", state.Task.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellation.Token);
            var calls = new List<(string ToolName, string Status, string ResultText)>();
            while (await reader.ReadAsync(cancellation.Token))
            {
                calls.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }

            Assert.Contains(calls, call => call.ToolName.EndsWith("__start_managed_process", StringComparison.Ordinal)
                                           && call.Status == "Completed");
            Assert.Contains(calls, call => call.ToolName.EndsWith("__read_managed_process_output", StringComparison.Ordinal)
                                           && call.Status == "Completed"
                                           && call.ResultText.Contains("READY", StringComparison.Ordinal));
            Assert.Contains(calls, call => call.ToolName.EndsWith("__send_managed_console_key", StringComparison.Ordinal)
                                           && call.Status == "Completed");
            Assert.Contains(calls, call => call.ToolName.EndsWith("__wait_for_managed_process_exit", StringComparison.Ordinal)
                                           && call.Status == "Completed"
                                           && ResultHasExitCode(call.ResultText, 0));
            Assert.Contains(calls, call => call.ToolName.EndsWith("__read_managed_process_output", StringComparison.Ordinal)
                                           && call.Status == "Completed"
                                           && call.ResultText.Contains("KEY:K", StringComparison.Ordinal));
            Assert.Contains(calls, call => call.ToolName.EndsWith("__stop_managed_process", StringComparison.Ordinal)
                                           && call.Status == "Completed");
            Assert.DoesNotContain(calls, call => call.ToolName.EndsWith("__run_dot_net_project", StringComparison.Ordinal));
            Assert.DoesNotContain(calls, call => call.ToolName.EndsWith("__start_process", StringComparison.Ordinal)
                                                 && !call.ToolName.EndsWith("__start_managed_process", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private static bool ResultHasExitCode(string resultText, int expectedExitCode)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(resultText);
            return document.RootElement.TryGetProperty("exitCode", out var exitCode)
                   && exitCode.ValueKind == System.Text.Json.JsonValueKind.Number
                   && exitCode.TryGetInt32(out var value)
                   && value == expectedExitCode;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static LlamaAgentSettings CreateSettings()
        => new()
        {
            Llm = new LlmSettings
            {
                BaseUrl = "http://127.0.0.1:8081/v1",
                Model = "qwen3-coder-30b",
                Temperature = 0,
                TopP = 0.8,
                MaxOutputTokens = 4096,
                RequestTimeoutSeconds = 600
            },
            Mcp = new McpSettings
            {
                Servers = [CreateMcpServer("live")]
            }
        };

    private static McpServerSettings CreateMcpServer(string name)
        => new()
        {
            Name = name,
            BaseUrl = "http://127.0.0.1:5056/mcp",
            Enabled = true,
            RequestTimeoutSeconds = 120,
            ReconnectMaxAttempts = 5,
            ReconnectInitialDelayMilliseconds = 100,
            ReconnectMaxDelayMilliseconds = 1000
        };

    private static bool LiveTestsEnabled()
        => string.Equals(
            Environment.GetEnvironmentVariable(LiveEnvironmentVariable),
            "1",
            StringComparison.Ordinal);

    private static string CreateTemporaryRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.LiveTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTemporaryRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class AllowAllToolPermissionService : IToolPermissionService
    {
        public Task<ToolPermissionDecision> RequestAsync(
            ToolPermissionRequest request,
            CancellationToken cancellationToken)
            => Task.FromResult(ToolPermissionDecision.AllowOnce);
    }
}
