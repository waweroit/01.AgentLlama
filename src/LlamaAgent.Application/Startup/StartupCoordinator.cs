using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Application.Startup;

public sealed record StartupSnapshot(
    StorageInitializationResult Storage,
    ServiceHealth Llm,
    ServiceHealth Mcp,
    DateTimeOffset CompletedAt);

public sealed class StartupCoordinator(
    IStorageInitializer storageInitializer,
    ILlmProcessManager llmProcessManager,
    ILlmHealthService llmHealthService,
    IMcpHealthService mcpHealthService,
    IAppLogger logger)
{
    public async Task<StartupSnapshot> InitializeAsync(CancellationToken cancellationToken)
    {
        await logger.WriteAsync(AppLogLevel.Information, "HOST", "Initializing LlamaAgent runtime.", cancellationToken: cancellationToken);

        var storage = await storageInitializer.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await logger.WriteAsync(
            AppLogLevel.Information,
            "DATABASE",
            $"SQLite ready. Schema={storage.SchemaVersion}, integrity={storage.IntegrityStatus}, path={storage.DatabasePath}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await llmProcessManager.EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var llmTask = llmHealthService.CheckAsync(cancellationToken);
        var mcpTask = mcpHealthService.CheckAsync(cancellationToken);
        await Task.WhenAll(llmTask, mcpTask).ConfigureAwait(false);

        var llm = await llmTask.ConfigureAwait(false);
        var mcp = await mcpTask.ConfigureAwait(false);

        await logger.WriteAsync(
            llm.IsAvailable ? AppLogLevel.Information : AppLogLevel.Warning,
            "LLM",
            llm.Detail is null ? llm.Status : $"{llm.Status} {llm.Detail}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await logger.WriteAsync(
            mcp.IsAvailable ? AppLogLevel.Information : AppLogLevel.Warning,
            "MCP",
            mcp.Detail is null ? mcp.Status : $"{mcp.Status} {mcp.Detail}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new StartupSnapshot(storage, llm, mcp, DateTimeOffset.UtcNow);
    }
}
