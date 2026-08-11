using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LlamaAgent.Core.Agent;
using LlamaAgent.Core.Configuration;
using LlamaAgent.Core.Domain;
using LlamaAgent.Core.Ports;

namespace LlamaAgent.Infrastructure.Llm;

public sealed class LlamaServerClient : ILlmHealthService, ILlmServerPropertiesService, ILlmExecutionSettingsScope, ITokenCounter, ILlmChatService, ILlmAgentService, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly LlmSettings _settings;
    private readonly AsyncLocal<LlmSettings?> _executionSettings = new();
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private bool _disposed;

    public LlamaServerClient(LlmSettings settings)
    {
        _settings = CloneSettings(settings);
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 5, 3600))
        };
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }
    }

    public LlmSettings ActiveSettings => _executionSettings.Value ?? _settings;

    public IDisposable Push(LlmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var previous = _executionSettings.Value;
        _executionSettings.Value = CloneSettings(settings);
        return new SettingsScope(() => _executionSettings.Value = previous);
    }

    public async Task<ServiceHealth> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var gate = await EnterAsync(cancellationToken).ConfigureAwait(false);
            var attempts = new List<string>();
            var endpoints = new[]
            {
                (Uri: BuildServerEndpoint("health"), Name: "/health"),
                (Uri: BuildApiEndpoint("health"), Name: "/v1/health"),
                (Uri: BuildApiEndpoint("models"), Name: "/v1/models")
            };
            foreach (var endpoint in endpoints)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.Uri);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                attempts.Add($"{endpoint.Name}={(int)response.StatusCode}");
                if (response.IsSuccessStatusCode)
                {
                    return new ServiceHealth(true, "llama-server ready", string.Join(", ", attempts));
                }
            }
            return new ServiceHealth(false, "llama-server unavailable", string.Join(", ", attempts));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return new ServiceHealth(false, "llama-server unavailable", ex.Message);
        }
    }

    public async Task<LlmServerProperties> GetPropertiesAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var gate = await EnterAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildServerEndpoint("props"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(raw);
        var contextSize = FindFirstInteger(document.RootElement, "n_ctx", "context_size", "ctx_size", "n_ctx_train");
        var modelName = FindFirstString(document.RootElement, "model", "model_name", "name");
        return new LlmServerProperties(contextSize, modelName, raw);
    }

    public async Task<int> CountChatInputTokensAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var gate = await EnterAsync(cancellationToken).ConfigureAwait(false);

        var payload = BuildChatPayload(
            messages,
            tools,
            stream: null,
            includeGenerationSettings: false,
            includeToolChoice: false);

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildApiEndpoint("chat/completions/input_tokens"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && IsSystemMessageTemplateError(raw))
        {
            payload = BuildChatPayload(
                messages,
                tools,
                stream: null,
                includeGenerationSettings: false,
                includeToolChoice: false,
                systemMessagesAsUser: true);
            using var retryRequest = new HttpRequestMessage(HttpMethod.Post, BuildApiEndpoint("chat/completions/input_tokens"));
            retryRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            retryRequest.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var retryResponse = await _httpClient.SendAsync(retryRequest, cancellationToken).ConfigureAwait(false);
            raw = await retryResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            retryResponse.EnsureSuccessStatusCode();
        }
        else
        {
            response.EnsureSuccessStatusCode();
        }

        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        if (root.TryGetProperty("input_tokens", out var inputTokens))
        {
            return inputTokens.GetInt32();
        }
        if (root.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Number)
        {
            return tokens.GetInt32();
        }
        if (root.TryGetProperty("count", out var count))
        {
            return count.GetInt32();
        }

        throw new InvalidDataException("llama-server token endpoint returned no recognized token count.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _requestGate.Dispose();
        _httpClient.Dispose();
    }

    private async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateLease(_requestGate);
    }

    private Uri BuildApiEndpoint(string relative)
        => new(new Uri(ActiveSettings.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute), relative);

    private Uri BuildServerEndpoint(string relative)
    {
        var baseUri = new Uri(ActiveSettings.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var builder = new UriBuilder(baseUri);
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^3];
        }
        builder.Path = path.TrimEnd('/') + "/" + relative.TrimStart('/');
        return builder.Uri;
    }

    private static int? FindFirstInteger(JsonElement element, params string[] propertyNames)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (propertyNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt32(out var value)
                    && value > 0)
                {
                    return value;
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindFirstInteger(property.Value, propertyNames);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindFirstInteger(item, propertyNames);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        return null;
    }

    private static string? FindFirstString(JsonElement element, params string[] propertyNames)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (propertyNames.Contains(property.Name, StringComparer.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                {
                    return property.Value.GetString();
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindFirstString(property.Value, propertyNames);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindFirstString(item, propertyNames);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        return null;
    }

    private static LlmSettings CloneSettings(LlmSettings settings)
        => JsonSerializer.Deserialize<LlmSettings>(
               JsonSerializer.Serialize(settings, AgentJson.Options),
               AgentJson.Options)
           ?? throw new InvalidDataException("Could not clone LLM settings.");

    private sealed class SettingsScope(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose()
        {
            Interlocked.Exchange(ref _onDispose, null)?.Invoke();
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

    public async IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(
        IReadOnlyList<StoredMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var gate = await EnterAsync(cancellationToken).ConfigureAwait(false);

        var chatMessages = messages
            .Where(message => message.Role is MessageRole.System or MessageRole.User or MessageRole.Assistant or MessageRole.Tool)
            .Select(ToChatMessage)
            .ToArray();
        var payload = BuildChatPayload(
            chatMessages,
            [],
            stream: true,
            includeGenerationSettings: true,
            includeToolChoice: false,
            samplingProfile: ActiveSettings.SamplingProfiles.Chat);

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildApiEndpoint("chat/completions"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException($"llama-server HTTP {(int)response.StatusCode}: {error}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var data = line[5..].Trim();
            if (data == "[DONE]")
            {
                yield return new LlmStreamChunk(string.Empty, true, "stop");
                yield break;
            }

            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                continue;
            }

            var choice = choices[0];
            var delta = string.Empty;
            if (choice.TryGetProperty("delta", out var deltaNode)
                && deltaNode.TryGetProperty("content", out var contentNode)
                && contentNode.ValueKind == JsonValueKind.String)
            {
                delta = contentNode.GetString() ?? string.Empty;
            }

            var finishReason = choice.TryGetProperty("finish_reason", out var finishNode)
                               && finishNode.ValueKind == JsonValueKind.String
                ? finishNode.GetString()
                : null;
            var (promptTokens, completionTokens) = ReadUsage(root);

            if (delta.Length > 0 || finishReason is not null || promptTokens is not null || completionTokens is not null)
            {
                yield return new LlmStreamChunk(
                    delta,
                    finishReason is not null,
                    finishReason,
                    promptTokens,
                    completionTokens);
            }
        }
    }

    public Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        CancellationToken cancellationToken)
        => CompleteAsync(messages, tools, requireJsonObject, LlmCallPurpose.General, cancellationToken);

    public async Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool requireJsonObject,
        LlmCallPurpose purpose,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var samplingProfile = ResolveSamplingProfile(purpose);
        using var gate = await EnterAsync(cancellationToken).ConfigureAwait(false);

        var payload = BuildChatPayload(
            messages,
            tools,
            stream: false,
            includeGenerationSettings: true,
            includeToolChoice: true,
            samplingProfile: samplingProfile);
        if (requireJsonObject)
        {
            payload["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        var response = await SendCompletionPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess && requireJsonObject && response.StatusCode is 400 or 404 or 422)
        {
            payload.Remove("response_format");
            response = await SendCompletionPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        if (!response.IsSuccess && IsSystemMessageTemplateError(response.Body))
        {
            payload = BuildChatPayload(
                messages,
                tools,
                stream: false,
                includeGenerationSettings: true,
                includeToolChoice: true,
                systemMessagesAsUser: true,
                samplingProfile: samplingProfile);
            response = await SendCompletionPayloadAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        if (!response.IsSuccess)
        {
            throw new HttpRequestException($"llama-server HTTP {response.StatusCode}: {response.Body}");
        }
        var raw = response.Body;

        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        var choice = root.GetProperty("choices")[0];
        var messageNode = choice.GetProperty("message");
        var content = messageNode.TryGetProperty("content", out var contentNode)
                      && contentNode.ValueKind == JsonValueKind.String
            ? contentNode.GetString() ?? string.Empty
            : string.Empty;
        var calls = new List<LlmToolCall>();
        if (messageNode.TryGetProperty("tool_calls", out var callsNode)
            && callsNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var callNode in callsNode.EnumerateArray())
            {
                var function = callNode.GetProperty("function");
                calls.Add(new LlmToolCall(
                    callNode.TryGetProperty("id", out var idNode)
                        ? idNode.GetString() ?? Guid.NewGuid().ToString("N")
                        : Guid.NewGuid().ToString("N"),
                    function.GetProperty("name").GetString() ?? string.Empty,
                    function.TryGetProperty("arguments", out var argumentsNode)
                        ? argumentsNode.GetString() ?? "{}"
                        : "{}"));
            }
        }

        var finishReason = choice.TryGetProperty("finish_reason", out var finishNode)
                           && finishNode.ValueKind == JsonValueKind.String
            ? finishNode.GetString()
            : null;
        var (promptTokens, completionTokens) = ReadUsage(root);

        return new LlmCompletionResult(content, calls, finishReason, promptTokens, completionTokens, raw);
    }

    private LlmSamplingProfileSettings? ResolveSamplingProfile(LlmCallPurpose purpose)
        => purpose switch
        {
            LlmCallPurpose.GoalNormalization => ActiveSettings.SamplingProfiles.Planner,
            LlmCallPurpose.Planner => ActiveSettings.SamplingProfiles.Planner,
            LlmCallPurpose.Executor => ActiveSettings.SamplingProfiles.Executor,
            LlmCallPurpose.StructuredRepair => ActiveSettings.SamplingProfiles.StructuredRepair,
            LlmCallPurpose.FinalAudit => ActiveSettings.SamplingProfiles.FinalAudit,
            LlmCallPurpose.Chat => ActiveSettings.SamplingProfiles.Chat,
            _ => null
        };

    private static JsonNode BuildMessageNode(ChatMessage message)
    {
        var node = new JsonObject
        {
            ["role"] = message.Role,
            ["content"] = message.Content
        };
        if (!string.IsNullOrWhiteSpace(message.ToolCallId))
        {
            node["tool_call_id"] = message.ToolCallId;
        }
        return node;
    }

    private JsonObject BuildChatPayload(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolDefinition> tools,
        bool? stream,
        bool includeGenerationSettings,
        bool includeToolChoice,
        bool systemMessagesAsUser = false,
        LlmSamplingProfileSettings? samplingProfile = null)
    {
        var normalizedMessages = systemMessagesAsUser
            ? LlmConversationNormalizer.NormalizeForRequestWithoutSystemRole(messages)
            : LlmConversationNormalizer.NormalizeForRequest(messages);
        var payload = new JsonObject
        {
            ["model"] = ActiveSettings.Model,
            ["messages"] = new JsonArray(normalizedMessages.Select(BuildMessageNode).ToArray())
        };

        if (stream is not null)
        {
            payload["stream"] = stream.Value;
        }
        if (includeGenerationSettings)
        {
            payload["max_tokens"] = ActiveSettings.MaxOutputTokens;
            payload["temperature"] = samplingProfile?.Temperature ?? ActiveSettings.Temperature;
            payload["top_p"] = samplingProfile?.TopP ?? ActiveSettings.TopP;
        }
        if (tools.Count > 0)
        {
            payload["tools"] = BuildToolsNode(tools);
            if (includeToolChoice)
            {
                payload["tool_choice"] = "auto";
            }
        }

        return payload;
    }

    private static bool IsSystemMessageTemplateError(string responseBody)
        => responseBody.Contains(
            "System message must be at the beginning",
            StringComparison.OrdinalIgnoreCase);

    private static JsonArray BuildToolsNode(IReadOnlyList<ToolDefinition> tools)
        => new(tools.Select(tool => (JsonNode)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = JsonNode.Parse(tool.InputSchemaJson) ?? new JsonObject()
            }
        }).ToArray());

    private static (int? PromptTokens, int? CompletionTokens) ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage))
        {
            return (null, null);
        }

        int? promptTokens = null;
        int? completionTokens = null;
        if (usage.TryGetProperty("prompt_tokens", out var promptNode) && promptNode.ValueKind == JsonValueKind.Number)
        {
            promptTokens = promptNode.GetInt32();
        }
        if (usage.TryGetProperty("completion_tokens", out var completionNode) && completionNode.ValueKind == JsonValueKind.Number)
        {
            completionTokens = completionNode.GetInt32();
        }

        return (promptTokens, completionTokens);
    }

    private static ChatMessage ToChatMessage(StoredMessage message)
        => new(
            message.Role switch
            {
                MessageRole.System => "system",
                MessageRole.User => "user",
                MessageRole.Assistant => "assistant",
                MessageRole.Tool => "tool",
                _ => throw new InvalidOperationException($"Unsupported chat role: {message.Role}")
            },
            message.Content,
            message.ToolCallId);

    private async Task<(bool IsSuccess, int StatusCode, string Body)> SendCompletionPayloadAsync(
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildApiEndpoint("chat/completions"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return (response.IsSuccessStatusCode, (int)response.StatusCode, body);
    }
}
