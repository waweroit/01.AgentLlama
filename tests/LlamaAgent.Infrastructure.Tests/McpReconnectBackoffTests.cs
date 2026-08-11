using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Logging;
using LlamaAgent.Infrastructure.Logging;
using LlamaAgent.Infrastructure.Mcp;

namespace LlamaAgent.Infrastructure.Tests;

public sealed class McpReconnectBackoffTests
{
    [Fact]
    public async Task CheckAsync_LogsExponentialReconnectSchedule_WhenServerIsUnavailable()
    {
        var root = Path.Combine(Path.GetTempPath(), "LlamaAgent.McpBackoffTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var logger = new FileAppLogger(Path.Combine(root, "logs"));
            var entries = new List<AppLogEntry>();
            logger.EntryWritten += (_, entry) => entries.Add(entry);
            var settings = new McpSettings
            {
                Servers =
                [
                    new McpServerSettings
                    {
                        Name = "offline",
                        BaseUrl = "http://127.0.0.1:65534/mcp",
                        Enabled = true,
                        RequestTimeoutSeconds = 5,
                        ReconnectMaxAttempts = 3,
                        ReconnectInitialDelayMilliseconds = 50,
                        ReconnectMaxDelayMilliseconds = 100
                    }
                ]
            };

            using var client = new McpServerClient(settings, logger);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var health = await client.CheckAsync(cancellation.Token);

            Assert.False(health.IsAvailable);
            var reconnectEntries = entries
                .Where(entry => entry.Category == "MCP"
                                && entry.Message.Contains("reconnect scheduled", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.Equal(2, reconnectEntries.Length);
            Assert.Contains(reconnectEntries, entry => entry.Message.Contains("delay=50ms", StringComparison.Ordinal));
            Assert.Contains(reconnectEntries, entry => entry.Message.Contains("delay=100ms", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
