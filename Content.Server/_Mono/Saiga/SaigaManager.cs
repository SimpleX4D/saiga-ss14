using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared._Mono.Saiga;
using Robust.Shared.Configuration;

namespace Content.Server._Mono.Saiga;

/// <summary>
///     Talks to an OpenAI-compatible API (LM Studio, Ollama with OpenAI proxy, etc.)
///     and returns text completions. Server-side only; safe to call from EntitySystems via IoC.
/// </summary>
public sealed class SaigaManager
{
    [Dependency] private readonly IConfigurationManager _cfg = default!;

    private readonly HttpClient _httpClient;

    private ISawmill _sawmill = default!;

    private bool _enabled;
    private string _apiUrl = string.Empty;
    private string _apiKey = string.Empty;
    private string _model = string.Empty;
    private string _systemPrompt = string.Empty;
    private int _timeout;
    private float _temperature;
    private int _maxTokens;
    private string _metricsPath = string.Empty;
    private string _transcriptPath = string.Empty;

    private readonly object _metricsLock = new();

    public SaigaManager()
    {
        // Disable connection pooling to avoid stale connections after errors.
        // LM Studio's embedded server is single-connection and may reset on protocol mismatch.
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            PooledConnectionIdleTimeout = TimeSpan.Zero,
            MaxConnectionsPerServer = 1,
        };
        _httpClient = new HttpClient(handler);
    }

    public void Initialize()
    {
        _sawmill = Logger.GetSawmill("saiga");

        _cfg.OnValueChanged(SaigaCVars.Enabled, v => _enabled = v, true);
        _cfg.OnValueChanged(SaigaCVars.ApiUrl, v => _apiUrl = v.TrimEnd('/'), true);
        _cfg.OnValueChanged(SaigaCVars.ApiKey, v => _apiKey = v, true);
        _cfg.OnValueChanged(SaigaCVars.Model, v => _model = v, true);
        _cfg.OnValueChanged(SaigaCVars.SystemPrompt, v => _systemPrompt = v, true);
        _cfg.OnValueChanged(SaigaCVars.Timeout, v => _timeout = v, true);
        _cfg.OnValueChanged(SaigaCVars.Temperature, v => _temperature = v, true);
        _cfg.OnValueChanged(SaigaCVars.MaxTokens, v => _maxTokens = v, true);
        _cfg.OnValueChanged(SaigaCVars.MetricsPath, v => _metricsPath = v, true);
        _cfg.OnValueChanged(SaigaCVars.TranscriptPath, v => _transcriptPath = v, true);
    }

    /// <summary>
    ///     Appends one JSONL entry per dialogue turn / action when saiga.transcript_path is set.
    ///     Stores the full history (heard text, reply, action, target) for later analysis.
    /// </summary>
    public void LogTranscript(string source, string? speaker, string? heard, string? say, string? action, string? target = null, string? perception = null)
    {
        if (string.IsNullOrEmpty(_transcriptPath))
            return;

        try
        {
            var entry = new Dictionary<string, string?>
            {
                ["time"] = DateTime.UtcNow.ToString("o"),
                ["source"] = source,
                ["speaker"] = speaker,
                ["heard"] = heard,
                ["say"] = say,
                ["action"] = action,
                ["target"] = target,
                ["perception"] = perception,
            };
            var line = JsonSerializer.Serialize(entry) + "\n";
            lock (_metricsLock)
                File.AppendAllText(_transcriptPath, line);
        }
        catch (Exception e)
        {
            _sawmill.Warning($"Saiga transcript write failed: {e.Message}");
        }
    }

    public bool Enabled => _enabled;

    /// <summary>
    ///     Sends a single user prompt and returns the assistant's reply, or null on failure.
    /// </summary>
    public Task<string?> ChatAsync(string userPrompt, string? systemPrompt = null, CancellationToken ct = default)
    {
        var messages = new List<SaigaMessage>
        {
            new("system", systemPrompt ?? _systemPrompt),
            new("user", userPrompt),
        };
        return ChatAsync(messages, ct: ct);
    }

    /// <summary>
    ///     If non-null, the JSON Schema to use with structured output (response_format json_schema).
    ///     Pass this from the caller when jsonFormat=true and you want the model to validate against schema.
    /// </summary>
    public static readonly string? AgentDecisionSchema = """
{
  "$schema": "http://json-schema.org/draft-07/schema#",
  "title": "SaigaAgentDecision",
  "description": "Structured decision of an AI agent in Space Station 14. Returns a reply and an array of sequential actions.",
  "type": "object",
  "properties": {
    "say": { "type": "string", "description": "Short Russian reply from the character." },
    "actions": {
      "type": "array",
      "description": "Sequential actions to execute (max 5).",
      "items": {
        "type": "object",
        "properties": {
          "action": {
            "type": "string",
            "enum": ["none","stop","follow","pickup","pull","drop","store","throw","swap","build","goto"],
            "description": "Pick one:\n• none — do nothing, just reply\n• stop — stand still\n• follow — walk to a person or object. target_name: who/what\n• pickup — grab an item into hand. target_name: what to grab\n• pull — drag an item behind. target_name: what to drag\n• drop — drop the held item on the floor\n• store — put the held item into backpack. target_name: backpack\n• throw — throw the held item at a target. target_name: who\n• swap — switch active hand\n• build — construct a wall (needs a pointing arrow)\n• goto — walk to a fixed point. target_name: where"
          },
          "target_name": { "type": "string", "description": "Name of the target entity from the surroundings list. Empty string if not needed or not found. Do NOT make up names." }
        },
        "required": ["action", "target_name"]
      }
    }
  },
  "required": ["say", "actions"],
  "additionalProperties": false
}
""";

    /// <summary>
    ///     Sends a full message history and returns the assistant's reply, or null on failure.
    ///     If <paramref name="jsonSchema"/> is not null, the request uses response_format with
    ///     json_schema structured output (OpenAI-compatible).
    /// </summary>
    public async Task<string?> ChatAsync(IReadOnlyList<SaigaMessage> messages, bool jsonFormat = false, string source = "saiga", string? endpoint = null, string? jsonSchema = null, CancellationToken ct = default)
    {
        // Per-player override: route to the caller's own endpoint.
        var apiUrl = string.IsNullOrWhiteSpace(endpoint) ? _apiUrl : endpoint.TrimEnd('/');

        // Ensure the URL ends with /v1 (OpenAI-compatible prefix).
        // LM Studio serves on http://host:port/v1/..., while client config may omit the /v1.
        if (!apiUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            apiUrl += "/v1";

        if (!_enabled)
        {
            _sawmill.Warning("Saiga request ignored: saiga.enabled is false");
            return null;
        }

        var reqTime = DateTime.UtcNow;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(_timeout));

            var payload = new OpenAIChatRequest
            {
                Model = _model,
                Messages = messages,
                Temperature = _temperature,
                MaxTokens = _maxTokens,
                ResponseFormat = jsonSchema != null
                    ? new OpenAIResponseFormat
                    {
                        Type = "json_schema",
                        JsonSchema = new OpenAIJsonSchema
                        {
                            Name = "saiga_decision",
                            Strict = true,
                            Schema = JsonDocument.Parse(jsonSchema).RootElement.Clone(),
                        }
                    }
                    : null,
            };

            var json = JsonSerializer.Serialize(payload);
            var requestUrl = $"{apiUrl}/chat/completions";

            _sawmill.Debug(
                $"Sending request to {requestUrl} | " +
                $"HTTP/1.1 | " +
                $"body={json.Length} bytes | " +
                $"model={_model} | " +
                $"hasApiKey={!string.IsNullOrEmpty(_apiKey)} | " +
                $"jsonFormat={jsonFormat}");

            var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
                Version = new Version(1, 1),
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            if (!string.IsNullOrEmpty(_apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            }

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cts.Token);
            }
            catch (HttpRequestException ex) when (ex.InnerException is System.IO.IOException)
            {
                _sawmill.Error(
                    $"Connection failed to {requestUrl}: {ex.Message} | " +
                    $"Inner: {ex.InnerException?.Message} | " +
                    $"The server may be unreachable or using a different port/protocol. " +
                    $"Verify with: curl -v {apiUrl}/models");
                WriteMetric(source, (DateTime.UtcNow - reqTime).TotalMilliseconds, null, jsonFormat, false, 0, ok: false);
                return null;
            }

            var latencyMs = (DateTime.UtcNow - reqTime).TotalMilliseconds;

            _sawmill.Debug(
                $"Response from {requestUrl}: " +
                $"status={(int)response.StatusCode} {response.ReasonPhrase} | " +
                $"latency={latencyMs:F0}ms");

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cts.Token);
                _sawmill.Error(
                    $"Saiga bad status code: {response.StatusCode} | " +
                    $"body={errorBody[..Math.Min(errorBody.Length, 500)]}");
                WriteMetric(source, latencyMs, null, jsonFormat, false, 0, ok: false);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cts.Token);
            var parsed = JsonSerializer.Deserialize<OpenAIChatResponse>(body);

            var reply = parsed?.Choices?[0]?.Message?.Content?.Trim();
            if (string.IsNullOrEmpty(reply))
            {
                _sawmill.Error($"Saiga returned an empty response. Response body preview: {body[..Math.Min(body.Length, 200)]}");
                WriteMetric(source, latencyMs, parsed, jsonFormat, false, 0, ok: false);
                return null;
            }

            var jsonValid = !jsonFormat || IsValidJson(reply);
            WriteMetric(source, latencyMs, parsed, jsonFormat, jsonValid, reply.Length, ok: true);

            _sawmill.Debug($"Saiga reply in {latencyMs / 1000.0:F1}s ({reply.Length} chars) | tokens: {parsed?.Usage?.TotalTokens}");
            return reply;
        }
        catch (TaskCanceledException)
        {
            _sawmill.Error($"Saiga request timed out after {_timeout}s");
            WriteMetric(source, (DateTime.UtcNow - reqTime).TotalMilliseconds, null, jsonFormat, false, 0, ok: false);
            return null;
        }
        catch (Exception e)
        {
            _sawmill.Error($"Saiga request error\n{e}");
            WriteMetric(source, (DateTime.UtcNow - reqTime).TotalMilliseconds, null, jsonFormat, false, 0, ok: false);
            return null;
        }
    }

    private static bool IsValidJson(string s)
    {
        try
        {
            using var _ = JsonDocument.Parse(s);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Appends one CSV row per model request when saiga.metrics_path is set.
    /// </summary>
    private void WriteMetric(string source, double latencyMs, OpenAIChatResponse? r, bool jsonFormat, bool jsonValid, int replyChars, bool ok)
    {
        if (string.IsNullOrEmpty(_metricsPath))
            return;

        try
        {
            var promptTokens = r?.Usage?.PromptTokens ?? 0;
            var evalTokens = r?.Usage?.CompletionTokens ?? 0;

            var sb = new StringBuilder();
            if (!File.Exists(_metricsPath))
                sb.AppendLine("time_iso,source,model,latency_ms,prompt_tokens,eval_tokens,json_format,json_valid,reply_chars,ok");

            sb.Append(DateTime.UtcNow.ToString("o")).Append(',')
                .Append(source).Append(',')
                .Append(_model).Append(',')
                .Append(latencyMs.ToString("F0")).Append(',')
                .Append(promptTokens).Append(',')
                .Append(evalTokens).Append(',')
                .Append(jsonFormat).Append(',')
                .Append(jsonValid).Append(',')
                .Append(replyChars).Append(',')
                .Append(ok).Append('\n');

            lock (_metricsLock)
                File.AppendAllText(_metricsPath, sb.ToString());
        }
        catch (Exception e)
        {
            _sawmill.Warning($"Saiga metrics write failed: {e.Message}");
        }
    }

    // --- DTOs matching the OpenAI /v1/chat/completions schema ---

    private sealed class OpenAIChatRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; init; } = string.Empty;

        [JsonPropertyName("messages")]
        public IReadOnlyList<SaigaMessage> Messages { get; init; } = new List<SaigaMessage>();

        [JsonPropertyName("temperature")]
        public float Temperature { get; init; }

        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; init; }

        [JsonPropertyName("response_format")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OpenAIResponseFormat? ResponseFormat { get; init; }
    }

    private sealed class OpenAIResponseFormat
    {
        [JsonPropertyName("type")]
        public string Type { get; init; } = "text";

        [JsonPropertyName("json_schema")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OpenAIJsonSchema? JsonSchema { get; init; }
    }

    private sealed class OpenAIJsonSchema
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = "";

        [JsonPropertyName("strict")]
        public bool Strict { get; init; } = true;

        [JsonPropertyName("schema")]
        public JsonElement Schema { get; init; }
    }

    private sealed class OpenAIChatResponse
    {
        [JsonPropertyName("choices")]
        public OpenAIChoice[]? Choices { get; init; }

        [JsonPropertyName("usage")]
        public OpenAIUsage? Usage { get; init; }
    }

    private sealed class OpenAIChoice
    {
        [JsonPropertyName("message")]
        public SaigaMessage? Message { get; init; }
    }

    private sealed class OpenAIUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int PromptTokens { get; init; }

        [JsonPropertyName("completion_tokens")]
        public int CompletionTokens { get; init; }

        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; init; }
    }
}

/// <summary>
///     A single chat message in the Saiga conversation.
/// </summary>
public sealed class SaigaMessage
{
    [JsonPropertyName("role")]
    public string Role { get; init; }

    [JsonPropertyName("content")]
    public string Content { get; init; }

    [JsonConstructor]
    public SaigaMessage(string role, string content)
    {
        Role = role;
        Content = content;
    }
}