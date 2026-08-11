using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Logging;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Infrastructure.Mcp;

public sealed class McpServerClient :
    IMcpHealthService,
    IMcpToolService,
    IMcpCatalogSnapshotProvider,
    IDisposable
{
    private readonly IReadOnlyList<McpServerConnection> _servers;
    private readonly SemaphoreSlim _globalRequestGate = new(1, 1);
    private readonly IAppLogger _logger;
    private bool _disposed;

    public McpServerClient(McpSettings settings, IAppLogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var enabled = settings.Servers.Where(server => server.Enabled).ToArray();
        var duplicateNames = enabled
            .GroupBy(server => SanitizeName(server.Name), StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        if (duplicateNames.Length > 0)
        {
            throw new InvalidDataException(
                $"Enabled MCP server names are not unique after normalization: {string.Join(", ", duplicateNames)}");
        }

        _servers = enabled
            .Select(server => new McpServerConnection(server, logger))
            .ToArray();
    }

    public async Task<ServiceHealth> CheckAsync(CancellationToken cancellationToken)
    {
        if (_servers.Count == 0)
        {
            return new ServiceHealth(false, "MCP not configured", "No enabled MCP servers.");
        }

        using var lease = await EnterGlobalAsync(cancellationToken).ConfigureAwait(false);
        var available = 0;
        var details = new List<string>(_servers.Count);
        foreach (var server in _servers)
        {
            try
            {
                var tools = await server.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
                available++;
                details.Add($"{server.Name}=ready({tools.Count})");
            }
            catch (Exception ex) when (IsServiceFailure(ex, cancellationToken))
            {
                details.Add($"{server.Name}=unavailable({Preview(ex.Message)})");
            }
        }

        return new ServiceHealth(
            available > 0,
            $"MCP {available}/{_servers.Count} servers ready",
            string.Join("; ", details));
    }

    public async Task<IReadOnlyList<McpToolDescriptor>> ListToolsAsync(CancellationToken cancellationToken)
    {
        if (_servers.Count == 0)
        {
            return [];
        }

        using var lease = await EnterGlobalAsync(cancellationToken).ConfigureAwait(false);
        return await LoadAggregatedCatalogWithinGateAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<McpToolResult> CallToolAsync(
        string stableToolName,
        string argumentsJson,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableToolName);
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var lease = await EnterGlobalAsync(cancellationToken).ConfigureAwait(false);
        McpServerConnection? selectedServer = null;
        McpToolDescriptor? descriptor = null;

        foreach (var server in _servers)
        {
            descriptor = server.Catalog.FirstOrDefault(tool =>
                string.Equals(tool.StableName, stableToolName, StringComparison.Ordinal));
            if (descriptor is not null)
            {
                selectedServer = server;
                break;
            }
        }

        if (selectedServer is null || descriptor is null)
        {
            await LoadAggregatedCatalogWithinGateAsync(cancellationToken).ConfigureAwait(false);
            foreach (var server in _servers)
            {
                descriptor = server.Catalog.FirstOrDefault(tool =>
                    string.Equals(tool.StableName, stableToolName, StringComparison.Ordinal));
                if (descriptor is not null)
                {
                    selectedServer = server;
                    break;
                }
            }
        }

        if (selectedServer is null || descriptor is null)
        {
            throw new KeyNotFoundException($"MCP tool '{stableToolName}' is not present in any enabled server catalog.");
        }

        return await selectedServer.CallToolAsync(descriptor, argumentsJson, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<McpServerCatalogSnapshot>> GetCatalogSnapshotsAsync(
        CancellationToken cancellationToken)
    {
        if (_servers.Count == 0)
        {
            return [];
        }

        using var lease = await EnterGlobalAsync(cancellationToken).ConfigureAwait(false);
        var snapshots = new List<McpServerCatalogSnapshot>(_servers.Count);
        foreach (var server in _servers)
        {
            try
            {
                var tools = await server.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
                snapshots.Add(new McpServerCatalogSnapshot(
                    server.Name,
                    server.BaseUrl,
                    JsonSerializer.Serialize(new
                    {
                        status = "ready",
                        capturedAt = DateTimeOffset.UtcNow,
                        tools
                    }, AgentJson.Options)));
            }
            catch (Exception ex) when (IsServiceFailure(ex, cancellationToken))
            {
                snapshots.Add(new McpServerCatalogSnapshot(
                    server.Name,
                    server.BaseUrl,
                    JsonSerializer.Serialize(new
                    {
                        status = "unavailable",
                        capturedAt = DateTimeOffset.UtcNow,
                        error = ex.Message,
                        tools = Array.Empty<McpToolDescriptor>()
                    }, AgentJson.Options)));
            }
        }
        return snapshots;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _globalRequestGate.Dispose();
        foreach (var server in _servers)
        {
            server.Dispose();
        }
    }

    private async Task<IReadOnlyList<McpToolDescriptor>> LoadAggregatedCatalogWithinGateAsync(
        CancellationToken cancellationToken)
    {
        var result = new List<McpToolDescriptor>();
        var failures = new List<Exception>();
        var successfulServers = 0;

        foreach (var server in _servers)
        {
            try
            {
                var catalog = await server.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
                successfulServers++;
                result.AddRange(catalog);
            }
            catch (Exception ex) when (IsServiceFailure(ex, cancellationToken))
            {
                failures.Add(new InvalidOperationException($"MCP server '{server.Name}' failed: {ex.Message}", ex));
                await _logger.WriteAsync(
                    AppLogLevel.Warning,
                    "MCP",
                    $"Server '{server.Name}' catalog is temporarily unavailable: {ex.Message}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        if (successfulServers == 0 && failures.Count > 0)
        {
            throw new AggregateException("No enabled MCP server returned a catalog.", failures);
        }

        var duplicates = result
            .GroupBy(tool => tool.StableName, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        if (duplicates.Length > 0)
        {
            throw new InvalidDataException(
                $"Aggregated MCP catalog contains duplicate stable names: {string.Join(", ", duplicates)}");
        }

        return result;
    }

    private async Task<IDisposable> EnterGlobalAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _globalRequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateLease(_globalRequestGate);
    }

    private static bool IsServiceFailure(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
           && exception is HttpRequestException
               or TaskCanceledException
               or TimeoutException
               or JsonException
               or InvalidDataException
               or AggregateException;

    private static string SanitizeName(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character == '_' ? character : '_');
        }
        return builder.Length == 0 ? "server" : builder.ToString();
    }

    private static string Preview(string value) => value.Length <= 240 ? value : value[..240];

    private sealed class McpServerConnection : IDisposable
    {
        private readonly McpServerSettings _settings;
        private readonly IAppLogger _logger;
        private readonly HttpClient _httpClient;
        private string? _sessionId;
        private bool _initialized;
        private IReadOnlyList<McpToolDescriptor> _catalog = [];
        private long _requestId;
        private bool _disposed;

        public McpServerConnection(McpServerSettings settings, IAppLogger logger)
        {
            _settings = settings;
            _logger = logger;
            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 5, 3600))
            };
        }

        public string Name => _settings.Name;
        public string BaseUrl => _settings.BaseUrl;
        public IReadOnlyList<McpToolDescriptor> Catalog => _catalog;

        public Task<IReadOnlyList<McpToolDescriptor>> GetCatalogAsync(CancellationToken cancellationToken)
            => ExecuteWithBackoffAsync(
                "catalog refresh",
                retrySafe: true,
                async token =>
                {
                    if (_initialized && _catalog.Count > 0)
                    {
                        return _catalog;
                    }
                    await InitializeAsync(token).ConfigureAwait(false);
                    _catalog = await LoadToolsAsync(token).ConfigureAwait(false);
                    return _catalog;
                },
                cancellationToken);

        public Task<McpToolResult> CallToolAsync(
            McpToolDescriptor descriptor,
            string argumentsJson,
            CancellationToken cancellationToken)
        {
            var retrySafe = descriptor.IsReadOnly || descriptor.IsIdempotent;
            return ExecuteWithBackoffAsync(
                $"tools/call {descriptor.ExternalName}",
                retrySafe,
                async token =>
                {
                    await InitializeAsync(token).ConfigureAwait(false);
                    JsonNode arguments;
                    try
                    {
                        arguments = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson)
                            ?? new JsonObject();
                    }
                    catch (JsonException ex)
                    {
                        throw new InvalidDataException(
                            $"Arguments for tool '{descriptor.StableName}' are not valid JSON.", ex);
                    }

                    var payload = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = NextRequestId(),
                        ["method"] = "tools/call",
                        ["params"] = new JsonObject
                        {
                            ["name"] = descriptor.ExternalName,
                            ["arguments"] = arguments
                        }
                    };

                    var stopwatch = Stopwatch.StartNew();
                    var raw = await SendAsync(payload, token).ConfigureAwait(false);
                    EnsureJsonRpcSuccess(raw, "tools/call");
                    var (fullResult, protocolError) = ExtractToolResult(raw);
                    var assessment = StructuredToolResultInspector.Assess(fullResult, descriptor.StableName);
                    var isError = protocolError || assessment.IsFailure;
                    var resultForContext = CompressForContext(fullResult);
                    if (assessment.IsFailure)
                    {
                        resultForContext = $"[Tool outcome classified as failed: {assessment.Reason}]"
                                           + Environment.NewLine
                                           + resultForContext;
                    }
                    return new McpToolResult(
                        descriptor.StableName,
                        fullResult,
                        resultForContext,
                        isError,
                        stopwatch.ElapsedMilliseconds);
                },
                cancellationToken);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _httpClient.Dispose();
        }

        private async Task<T> ExecuteWithBackoffAsync<T>(
            string operation,
            bool retrySafe,
            Func<CancellationToken, Task<T>> action,
            CancellationToken cancellationToken)
        {
            var maximumAttempts = retrySafe
                ? Math.Max(1, _settings.ReconnectMaxAttempts)
                : 1;

            Exception? lastError = null;
            for (var attempt = 1; attempt <= maximumAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var result = await action(cancellationToken).ConfigureAwait(false);
                    if (attempt > 1)
                    {
                        await _logger.WriteAsync(
                            AppLogLevel.Information,
                            "MCP",
                            $"MCP server '{Name}' reconnected successfully during {operation} on attempt {attempt}/{maximumAttempts}.",
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    return result;
                }
                catch (Exception ex) when (IsReconnectable(ex, cancellationToken))
                {
                    lastError = ex;
                    ResetSession();
                    if (attempt >= maximumAttempts)
                    {
                        break;
                    }

                    var delayMilliseconds = CalculateDelayMilliseconds(attempt);
                    var reconnectAt = DateTimeOffset.Now.AddMilliseconds(delayMilliseconds);
                    await _logger.WriteAsync(
                        AppLogLevel.Warning,
                        "MCP",
                        $"MCP reconnect scheduled: server='{Name}', operation='{operation}', nextAttempt={attempt + 1}/{maximumAttempts}, delay={delayMilliseconds}ms, at={reconnectAt:O}, reason={Preview(ex.Message)}",
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    await Task.Delay(delayMilliseconds, cancellationToken).ConfigureAwait(false);
                }
            }

            throw new HttpRequestException(
                $"MCP server '{Name}' failed operation '{operation}' after {maximumAttempts} attempt(s).",
                lastError);
        }

        private int CalculateDelayMilliseconds(int failedAttempt)
        {
            var initial = Math.Clamp(_settings.ReconnectInitialDelayMilliseconds, 50, 60000);
            var maximum = Math.Max(initial, Math.Clamp(_settings.ReconnectMaxDelayMilliseconds, initial, 300000));
            var exponent = Math.Min(20, Math.Max(0, failedAttempt - 1));
            var computed = initial * Math.Pow(2, exponent);
            return (int)Math.Min(maximum, computed);
        }

        private async Task InitializeAsync(CancellationToken cancellationToken)
        {
            if (_initialized)
            {
                return;
            }

            var initialize = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextRequestId(),
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "llama-agent",
                        ["version"] = "0.2.0"
                    }
                }
            };
            var initializeResponse = await SendAsync(initialize, cancellationToken).ConfigureAwait(false);
            EnsureJsonRpcSuccess(initializeResponse, "initialize");

            var initialized = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized"
            };
            await SendAsync(initialized, cancellationToken, notification: true).ConfigureAwait(false);
            _initialized = true;
        }

        private async Task<IReadOnlyList<McpToolDescriptor>> LoadToolsAsync(CancellationToken cancellationToken)
        {
            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextRequestId(),
                ["method"] = "tools/list",
                ["params"] = new JsonObject()
            };
            var response = await SendAsync(payload, cancellationToken).ConfigureAwait(false);
            EnsureJsonRpcSuccess(response, "tools/list");

            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            if (!root.GetProperty("result").TryGetProperty("tools", out var toolsNode)
                || toolsNode.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<McpToolDescriptor>();
            foreach (var toolNode in toolsNode.EnumerateArray())
            {
                var externalName = toolNode.GetProperty("name").GetString() ?? string.Empty;
                if (externalName.Length == 0)
                {
                    continue;
                }

                var description = toolNode.TryGetProperty("description", out var descriptionNode)
                    ? descriptionNode.GetString() ?? string.Empty
                    : string.Empty;
                var inputSchema = toolNode.TryGetProperty("inputSchema", out var schemaNode)
                    ? schemaNode.GetRawText()
                    : "{\"type\":\"object\",\"properties\":{}}";
                var isReadOnly = false;
                var isIdempotent = false;
                var isDestructive = false;
                var isOpenWorld = false;
                if (toolNode.TryGetProperty("annotations", out var annotations)
                    && annotations.ValueKind == JsonValueKind.Object)
                {
                    isReadOnly = ReadBooleanAnnotation(annotations, "readOnlyHint");
                    isIdempotent = ReadBooleanAnnotation(annotations, "idempotentHint") || isReadOnly;
                    isDestructive = ReadBooleanAnnotation(annotations, "destructiveHint");
                    isOpenWorld = ReadBooleanAnnotation(annotations, "openWorldHint");
                }

                var capabilities = InferCapabilities(externalName, description, isReadOnly);
                result.Add(new McpToolDescriptor(
                    Name,
                    externalName,
                    SanitizeName(Name) + "__" + SanitizeName(externalName),
                    description,
                    inputSchema,
                    isReadOnly,
                    isIdempotent,
                    capabilities,
                    InferSideEffect(isReadOnly, isDestructive, isOpenWorld, capabilities),
                    InferCost(capabilities),
                    InferLatency(capabilities)));
            }
            return result;
        }

        private async Task<string> SendAsync(
            JsonObject payload,
            CancellationToken cancellationToken,
            bool notification = false)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var request = new HttpRequestMessage(HttpMethod.Post, _settings.BaseUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");
            if (!string.IsNullOrWhiteSpace(_settings.ApiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
            }
            if (!string.IsNullOrWhiteSpace(_sessionId))
            {
                request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            }

            request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
            {
                _sessionId = values.FirstOrDefault();
            }
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode is 404 or 410)
                {
                    ResetSession();
                }
                throw new HttpRequestException(
                    $"MCP server '{Name}' HTTP {(int)response.StatusCode}: {Preview(body)}");
            }
            if (notification && string.IsNullOrWhiteSpace(body))
            {
                return "{}";
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            return string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)
                ? ExtractSseJson(body)
                : body;
        }

        private void ResetSession()
        {
            _sessionId = null;
            _initialized = false;
            _catalog = [];
        }

        private long NextRequestId() => Interlocked.Increment(ref _requestId);

        private static bool IsReconnectable(Exception exception, CancellationToken cancellationToken)
            => !cancellationToken.IsCancellationRequested
               && exception is HttpRequestException
                   or TaskCanceledException
                   or TimeoutException
                   or JsonException
                   or InvalidDataException;
    }

    private static IReadOnlyList<string> InferCapabilities(
        string toolName,
        string description,
        bool isReadOnly)
    {
        var text = (toolName + " " + description).ToLowerInvariant();
        var capabilities = new HashSet<string>(StringComparer.Ordinal);

        Add("filesystem.read", "read_text", "read file", "list_directory", "list files", "search_files", "search text", "get_path_info");
        Add("filesystem.write", "write_text", "replace_text", "replace_lines", "apply patch", "append_text", "create_directory", "copy_file", "move_path", "rename");
        Add("filesystem.delete", "delete_path", "remove file", "remove directory", "cleanup");
        Add("project.inspect", "inspect_dot_net_project", "detect_solution", "detect_project", "project references", "entry point");
        Add("project.scaffold", "create_dot_net_project", "dotnet new", "scaffold");
        Add("dotnet.restore", "dotnet_restore", "dotnet restore", "restore packages");
        Add("dotnet.build", "dotnet_build", "rebuild_dot_net", "msbuild", "build project", "build solution");
        Add("dotnet.test", "dotnet_test", "run_dot_net_tests", "run tests", "test project");
        Add("dotnet.run", "run_dot_net_project", "dotnet run");
        Add("package.search", "search_nu_get", "package search", "package versions");
        Add("package.add", "add_nu_get", "nu_get_add", "dotnet add package", "install package");
        Add("package.inspect", "inspect_nu_get", "list packages", "package metadata");
        Add("assembly.inspect", "inspect_dot_net_assembly", "public api", "assembly metadata");
        Add("web.search", "web_search", "web research", "duckduckgo", "search web");
        Add("web.open", "web_open_url", "open url", "fetch page");
        Add("web.extract", "web_extract_links", "extract links", "extract page");
        Add("process.start", "start_process", "start_managed_process", "launch process");
        Add("process.read", "read_managed_process", "process output");
        Add("process.input", "write_managed_process_input", "send_managed", "console key", "stdin");
        Add("process.wait", "wait_managed_process", "wait for process");
        Add("process.stop", "stop_managed_process", "stop process", "terminate process");
        Add("command.execute", "run_cmd", "run_command", "run_power_shell", "powershell", "shell command");
        Add("source.format", "format_code", "dotnet format");
        Add("source.compile", "compile_cpp", "compiler");

        if (capabilities.Count == 0)
        {
            capabilities.Add(isReadOnly ? "generic.read" : "generic.execute");
        }
        return capabilities.OrderBy(value => value, StringComparer.Ordinal).ToArray();

        void Add(string capability, params string[] markers)
        {
            if (markers.Any(marker => text.Contains(marker, StringComparison.Ordinal)))
            {
                capabilities.Add(capability);
            }
        }
    }

    private static McpToolSideEffect InferSideEffect(
        bool isReadOnly,
        bool isDestructive,
        bool isOpenWorld,
        IReadOnlyList<string> capabilities)
    {
        if (isReadOnly)
        {
            return McpToolSideEffect.None;
        }
        if (isDestructive || capabilities.Contains("filesystem.delete", StringComparer.Ordinal))
        {
            return McpToolSideEffect.Destructive;
        }
        if (isOpenWorld || capabilities.Any(capability => capability.StartsWith("web.", StringComparison.Ordinal)))
        {
            return McpToolSideEffect.ExternalWrite;
        }
        if (capabilities.Any(capability =>
                capability is "filesystem.write" or "package.add" or "project.scaffold"))
        {
            return McpToolSideEffect.LocalWrite;
        }
        return McpToolSideEffect.Unknown;
    }

    private static McpToolCost InferCost(IReadOnlyList<string> capabilities)
        => capabilities.Any(capability => capability is "dotnet.build" or "dotnet.test" or "source.compile")
            ? McpToolCost.High
            : capabilities.Any(capability =>
                capability.StartsWith("web.", StringComparison.Ordinal)
                || capability.StartsWith("process.", StringComparison.Ordinal)
                || capability == "command.execute")
                ? McpToolCost.Medium
                : McpToolCost.Low;

    private static McpToolLatency InferLatency(IReadOnlyList<string> capabilities)
        => capabilities.Any(capability =>
                capability is "dotnet.build" or "dotnet.test" or "source.compile"
                || capability.StartsWith("web.", StringComparison.Ordinal))
            ? McpToolLatency.High
            : capabilities.Any(capability =>
                capability.StartsWith("process.", StringComparison.Ordinal)
                || capability == "command.execute")
                ? McpToolLatency.Medium
                : McpToolLatency.Low;

    private static bool ReadBooleanAnnotation(JsonElement annotations, string name)
        => annotations.TryGetProperty(name, out var node)
           && node.ValueKind is JsonValueKind.True or JsonValueKind.False
           && node.GetBoolean();

    private static (string Text, bool IsError) ExtractToolResult(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = document.RootElement.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var errorNode)
                      && errorNode.ValueKind is JsonValueKind.True or JsonValueKind.False
                      && errorNode.GetBoolean();
        if (!result.TryGetProperty("content", out var contentNode)
            || contentNode.ValueKind != JsonValueKind.Array)
        {
            return (result.GetRawText(), isError);
        }

        var parts = new List<string>();
        foreach (var item in contentNode.EnumerateArray())
        {
            if (item.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
            {
                parts.Add(textNode.GetString() ?? string.Empty);
            }
            else
            {
                parts.Add(item.GetRawText());
            }
        }
        return (string.Join(Environment.NewLine, parts), isError);
    }

    private static string CompressForContext(string value)
    {
        const int maximumCharacters = 16000;
        if (value.Length <= maximumCharacters)
        {
            return value;
        }
        return value[..maximumCharacters]
               + Environment.NewLine
               + $"[Tool result truncated for context: {value.Length - maximumCharacters} characters remain in SQLite.]";
    }

    private static string ExtractSseJson(string body)
    {
        foreach (var line in body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var data = line[5..].Trim();
                if (data.Length > 0 && data != "[DONE]")
                {
                    return data;
                }
            }
        }
        throw new InvalidDataException("MCP SSE response contains no JSON data event.");
    }

    private static void EnsureJsonRpcSuccess(string json, string method)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("error", out var error))
        {
            throw new InvalidDataException($"MCP {method} failed: {Preview(error.GetRawText())}");
        }
        if (!document.RootElement.TryGetProperty("result", out _) && method != "notifications/initialized")
        {
            throw new InvalidDataException($"MCP {method} returned no result.");
        }
    }

    private sealed class GateLease(SemaphoreSlim gate) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            gate.Release();
        }
    }
}
