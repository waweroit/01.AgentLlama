using LlamaAgent.Application.Agent;
using LlamaAgent.Application.Chat;
using LlamaAgent.Application.Configuration;
using LlamaAgent.Application.Dependencies;
using LlamaAgent.Application.Evidence;
using LlamaAgent.Application.Prompts;
using LlamaAgent.Application.Requirements;
using LlamaAgent.Application.Runtime;
using LlamaAgent.Application.Startup;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;
using LlamaAgent.Infrastructure.Llm;
using LlamaAgent.Infrastructure.Logging;
using LlamaAgent.Infrastructure.Mcp;
using LlamaAgent.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LlamaAgent.WinForms;

internal static class Program
{
    private const string MutexName = "Local\\LlamaAgent.SingleInstance";

    [STAThread]
    private static int Main(string[] args)
    {
        if (TryParseCliOptions(args, out var cliOptions, out var cliError))
        {
            try
            {
                return RunCliAsync(cliOptions).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
        if (cliError is not null)
        {
            Console.Error.WriteLine(cliError);
            return 2;
        }

        ApplicationConfiguration.Initialize();
        System.Windows.Forms.Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, args) =>
            WriteFatalDiagnostic("ui-thread-exception.log", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteFatalDiagnostic("appdomain-exception.log", args.ExceptionObject as Exception
                ?? new InvalidOperationException(Convert.ToString(args.ExceptionObject, System.Globalization.CultureInfo.InvariantCulture)));

        using var mutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "LlamaAgent is already running.",
                "LlamaAgent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 1;
        }

        try
        {
            using var services = BuildServices();
            System.Windows.Forms.Application.Run(services.GetRequiredService<MainForm>());
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.ToString(),
                "LlamaAgent startup error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }
    }

    private static async Task<int> RunCliAsync(CliOptions options)
    {
        using var cancellation = new CancellationTokenSource(options.Timeout);
        Console.CancelKeyPress += (_, args) =>
        {
            args.Cancel = true;
            cancellation.Cancel();
        };

        using var services = BuildServices();
        var startup = await services.GetRequiredService<StartupCoordinator>()
            .InitializeAsync(cancellation.Token)
            .ConfigureAwait(false);
        if (!startup.Llm.IsAvailable || !startup.Mcp.IsAvailable)
        {
            Console.Error.WriteLine($"Runtime is not fully available. LLM={startup.Llm.Status}, MCP={startup.Mcp.Status}");
            return 3;
        }

        var goal = await File.ReadAllTextAsync(options.TaskFilePath, cancellation.Token)
            .ConfigureAwait(false);
        var coordinator = services.GetRequiredService<TaskExecutionCoordinator>();
        var completion = new TaskCompletionSource<TaskExecutionUpdate>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Updated += (_, update) =>
        {
            Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {update.TaskStatus}: {update.Message}");
            if (update.TaskStatus is TaskRunStatus.Completed
                or TaskRunStatus.Failed
                or TaskRunStatus.Blocked
                or TaskRunStatus.Cancelled
                or TaskRunStatus.Paused
                or TaskRunStatus.PausedNeedsReview)
            {
                completion.TrySetResult(update);
            }
        };

        var state = await coordinator.StartTaskAsync(
                options.Title,
                goal,
                options.WorkspacePath,
                cancellation.Token)
            .ConfigureAwait(false);
        Console.WriteLine($"Started task {state.Task.Id}: {state.Task.Title}");
        if (!options.WaitForCompletion)
        {
            return 0;
        }

        using var registration = cancellation.Token.Register(() =>
            completion.TrySetCanceled(cancellation.Token));
        try
        {
            var final = await completion.Task.ConfigureAwait(false);
            Console.WriteLine($"Final status: {final.TaskStatus}");
            return final.TaskStatus == TaskRunStatus.Completed ? 0 : 4;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"Timed out waiting for task {state.Task.Id} after {options.Timeout}.");
            return 124;
        }
    }

    private static bool TryParseCliOptions(
        string[] args,
        out CliOptions options,
        out string? error)
    {
        options = new CliOptions();
        error = null;
        if (args.Length == 0)
        {
            return false;
        }
        if (args.Contains("--help", StringComparer.OrdinalIgnoreCase)
            || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            error = "Usage: llama-agent.exe --run-task-file <path> [--title <title>] [--workspace <path>] [--wait] [--timeout-minutes <n>]";
            return false;
        }

        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            string NextValue()
            {
                if (index + 1 >= args.Length)
                {
                    throw new InvalidDataException($"Missing value for {arg}.");
                }
                return args[++index];
            }

            switch (arg.ToLowerInvariant())
            {
                case "--run-task-file":
                    options.TaskFilePath = Path.GetFullPath(NextValue());
                    break;
                case "--title":
                    options.Title = NextValue();
                    break;
                case "--workspace":
                    options.WorkspacePath = Path.GetFullPath(NextValue());
                    break;
                case "--wait":
                    options.WaitForCompletion = true;
                    break;
                case "--timeout-minutes":
                    if (!double.TryParse(
                            NextValue(),
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var minutes)
                        || minutes <= 0)
                    {
                        throw new InvalidDataException("--timeout-minutes must be a positive number.");
                    }
                    options.Timeout = TimeSpan.FromMinutes(minutes);
                    break;
                default:
                    error = $"Unknown argument: {arg}";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(options.TaskFilePath))
        {
            error = "--run-task-file is required for CLI task mode.";
            return false;
        }
        if (!File.Exists(options.TaskFilePath))
        {
            error = $"Task file does not exist: {options.TaskFilePath}";
            return false;
        }
        if (!Directory.Exists(options.WorkspacePath))
        {
            error = $"Workspace does not exist: {options.WorkspacePath}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(options.Title))
        {
            options.Title = Path.GetFileNameWithoutExtension(options.TaskFilePath);
        }
        return true;
    }

    private sealed class CliOptions
    {
        public string TaskFilePath { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string WorkspacePath { get; set; } = Environment.CurrentDirectory;
        public bool WaitForCompletion { get; set; }
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(60);
    }

    private static ServiceProvider BuildServices()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var settings = SettingsLoader.Load(baseDirectory);
        var logDirectory = SettingsLoader.ResolvePath(baseDirectory, settings.Logging.LogDirectory);
        var databasePath = SettingsLoader.ResolvePath(baseDirectory, settings.Storage.DatabasePath);
        var backupDirectory = SettingsLoader.ResolvePath(baseDirectory, settings.Storage.BackupDirectory);
        var promptDirectory = Path.Combine(baseDirectory, "prompts");
        var logger = new FileAppLogger(logDirectory);
        var llmClient = new LlamaServerClient(settings.Llm);
        var llamaProcessManager = new LlamaServerProcessManager(settings.Llm, logger);
        var mcpClient = new McpServerClient(settings.Mcp, logger);

        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(logger);
        services.AddSingleton<IAppLogger>(logger);
        services.AddSingleton<ILogEventSource>(logger);
        services.AddSingleton<ILlmProcessManager>(llamaProcessManager);
        services.AddSingleton<ILlmHealthService>(llmClient);
        services.AddSingleton<ILlmServerPropertiesService>(llmClient);
        services.AddSingleton<ILlmExecutionSettingsScope>(llmClient);
        services.AddSingleton<ITokenCounter>(llmClient);
        services.AddSingleton<ILlmChatService>(llmClient);
        services.AddSingleton<ILlmAgentService>(llmClient);
        services.AddSingleton<IMcpHealthService>(mcpClient);
        services.AddSingleton<IMcpToolService>(mcpClient);
        services.AddSingleton<IMcpCatalogSnapshotProvider>(mcpClient);
        services.AddSingleton<IStorageInitializer>(new SqliteDatabaseInitializer(
            databasePath,
            backupDirectory,
            settings.Storage.EnableWal));
        services.AddSingleton<IChatHistoryStore>(new SqliteChatHistoryStore(databasePath));
        services.AddSingleton<IAgentStateStore>(new SqliteAgentStateStore(databasePath));
        services.AddSingleton<IRuntimeEventSink, AgentStateRuntimeEventSink>();
        services.AddSingleton<ISemanticMemoryStore>(new SqliteSemanticMemoryStore(databasePath));
        services.AddSingleton<ITaskRequirementExtractor, TaskRequirementExtractor>();
        services.AddSingleton<IRequirementConstraintValidator, RequirementConstraintValidator>();
        services.AddSingleton<IEvidencePolicy, EvidencePolicy>();
        services.AddSingleton<IDependencyResearchPolicy, DependencyResearchPolicy>();
        services.AddSingleton(new PromptCatalog(promptDirectory));
        services.AddSingleton<WinFormsToolPermissionService>();
        services.AddSingleton<IToolPermissionService>(provider => provider.GetRequiredService<WinFormsToolPermissionService>());
        services.AddSingleton<StartupCoordinator>();
        services.AddSingleton<ChatCoordinator>();
        services.AddSingleton<TaskExecutionCoordinator>();
        services.AddSingleton<ITaskRuntimeFacade, TaskRuntime>();
        services.AddSingleton<MainForm>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static void WriteFatalDiagnostic(string fileName, Exception exception)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, fileName), exception.ToString());
        }
        catch
        {
            // Diagnostic logging must not recursively fail the process.
        }
    }
}
