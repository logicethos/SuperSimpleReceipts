using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SSReceipts.Core.Agent;

namespace SSReceipts.Desktop.Bridge;

/// <summary>
/// Primary <see cref="IAgentClient"/>. Spawns the pinned cursor-sdk-bridge binary and
/// speaks sdk.v1 over Connect JSON on HTTP/1.1. The API key is passed on CreateAgent,
/// ResumeAgent, and ListModels, and also placed in the bridge environment.
/// </summary>
public readonly record struct CatalogModel(string Id, string? DisplayName);

public sealed class BridgeAgentClient : IAgentClient
{
    /// <summary>
    /// Cursor Auto first. The catalog uses id <c>default</c> and alias <c>auto</c>,
    /// or a display name of Auto. A saved model id replaces this list.
    /// </summary>
    public static readonly string[] PreferredModels = ["default", "auto"];
    private readonly Func<CancellationToken, Task<string?>> _apiKey;
    private readonly string _workspace;
    private readonly string _mcpUrl;
    private readonly string? _modelOverride;
    private readonly string _agentIdPath;
    private HttpClient? _http;
    private BridgeProcess? _bridge;
    private string? _agentId;
    private string? _modelId;
    private bool _sawDelta;

    public BridgeAgentClient(Func<CancellationToken, Task<string?>> apiKey, string workspace, string mcpUrl, string? modelOverride, string agentIdPath)
    {
        _apiKey = apiKey;
        _workspace = workspace;
        _mcpUrl = mcpUrl;
        _modelOverride = modelOverride;
        _agentIdPath = agentIdPath;
    }

    public string Mode => "bridge";

    public async IAsyncEnumerable<AgentEvent> SendAsync(string message, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var key = await _apiKey(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(key))
        {
            yield return new AgentEvent(AgentEventKind.Error, "Save a Cursor user or service-account API key before using the bridge. Team Admin keys are not supported.");
            yield break;
        }

        Exception? failure = null;
        try { await EnsureAgentAsync(key, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) { failure = ex; }
        if (failure is not null)
        {
            yield return new AgentEvent(AgentEventKind.Error, failure.Message);
            yield break;
        }

        _sawDelta = false;
        var body = JsonSerializer.Serialize(new
        {
            agentId = _agentId,
            message = new { text = message },
            options = new { enableDeltas = true }
        });
        HttpResponseMessage? response = null;
        AgentEvent? sendError = null;
        try
        {
            response = await SendRawAsync("SdkAgentService", "Send", body, key, stream: true, cancellationToken).ConfigureAwait(false);
        }
        catch (SdkBridgeException ex)
        {
            sendError = new AgentEvent(AgentEventKind.Error, ex.Message);
        }
        if (sendError is not null)
        {
            yield return sendError;
            yield break;
        }

        var sent = response ?? throw new InvalidOperationException("The bridge did not return a response.");
        using (sent)
        {
            await using var stream = await sent.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var frame in ConnectStream.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                foreach (var evt in MapFrame(frame))
                    yield return evt;
            }
        }
        yield return new AgentEvent(AgentEventKind.Settled, "done");
    }

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_bridge is not null) await _bridge.DisposeAsync().ConfigureAwait(false);
    }

    private async Task EnsureAgentAsync(string apiKey, CancellationToken cancellationToken)
    {
        if (_bridge is null)
        {
            WriteInstructions();
            _bridge = await BridgeProcess.StartAsync(_workspace, apiKey, cancellationToken).ConfigureAwait(false);
            _http = new HttpClient { BaseAddress = new Uri(_bridge.Endpoint.Url + "/"), Timeout = Timeout.InfiniteTimeSpan };
            await UnaryAsync("SdkBridgeControlService", "Ping", "{}", apiKey, cancellationToken).ConfigureAwait(false);
        }

        _modelId ??= await ChooseModelAsync(apiKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(_agentId)) return;
        if (File.Exists(_agentIdPath))
        {
            var saved = (await File.ReadAllTextAsync(_agentIdPath, cancellationToken).ConfigureAwait(false)).Trim();
            if (saved.Length > 0)
            {
                try
                {
                    await ResumeAsync(saved, apiKey, cancellationToken).ConfigureAwait(false);
                    _agentId = saved;
                    return;
                }
                catch (SdkBridgeException)
                {
                    _agentId = null;
                }
            }
        }

        var created = await UnaryAsync("SdkAgentService", "CreateAgent", CreateBody(apiKey), apiKey, cancellationToken).ConfigureAwait(false);
        _agentId = created.GetProperty("agentId").GetString() ?? throw new InvalidOperationException("CreateAgent did not return an agent id.");
        Directory.CreateDirectory(Path.GetDirectoryName(_agentIdPath)!);
        await File.WriteAllTextAsync(_agentIdPath, _agentId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> ChooseModelAsync(string apiKey, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_modelOverride)) return _modelOverride.Trim();
        var listed = await UnaryAsync("SdkCursorService", "ListModels", JsonSerializer.Serialize(new { options = new { apiKey } }), apiKey, cancellationToken).ConfigureAwait(false);
        var models = new List<CatalogModel>();
        if (listed.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) continue;
                var display = item.TryGetProperty("displayName", out var displayValue) ? displayValue.GetString() : null;
                models.Add(new CatalogModel(id, display));
            }
        }
        return PickModel(models, _modelOverride);
    }

    /// <summary>
    /// Settings override wins. Otherwise the first catalog entry that is Cursor Auto
    /// (<c>default</c>, <c>auto</c>, or display name Auto). Otherwise the first listed model.
    /// </summary>
    public static string PickModel(IReadOnlyList<CatalogModel> models, string? modelOverride)
    {
        if (!string.IsNullOrWhiteSpace(modelOverride)) return modelOverride.Trim();
        if (models.Count == 0) throw new InvalidOperationException("ListModels returned no models. A local agent needs an explicit model.");
        foreach (var model in models)
        {
            if (IsAuto(model)) return model.Id;
        }
        return models[0].Id;
    }

    private static bool IsAuto(CatalogModel model)
    {
        if (PreferredModels.Any(preferred => model.Id.Equals(preferred, StringComparison.OrdinalIgnoreCase))) return true;
        return string.Equals(model.DisplayName, "Auto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model.DisplayName, "auto", StringComparison.OrdinalIgnoreCase);
    }

    private string CreateBody(string apiKey) => JsonSerializer.Serialize(new
    {
        options = new
        {
            name = "SSReceipts",
            apiKey,
            model = new { id = _modelId },
            local = new
            {
                cwd = new[] { _workspace },
                sandboxOptions = new { enabled = false }
            },
            mcpServers = new Dictionary<string, object>
            {
                ["ssreceipts"] = new
                {
                    http = new
                    {
                        type = "HTTP_MCP_TRANSPORT_TYPE_HTTP",
                        url = _mcpUrl
                    }
                }
            }
        }
    });

    private Task ResumeAsync(string agentId, string apiKey, CancellationToken cancellationToken)
        => UnaryAsync("SdkAgentService", "ResumeAgent", CreateBody(apiKey).Replace("\"options\":", $"\"agentId\":\"{agentId}\",\"options\":", StringComparison.Ordinal), apiKey, cancellationToken);

    private async Task<JsonElement> UnaryAsync(string service, string method, string json, string apiKey, CancellationToken cancellationToken)
    {
        var response = await SendRawAsync(service, method, json, apiKey, stream: false, cancellationToken).ConfigureAwait(false);
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            return document.RootElement.Clone();
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(string service, string method, string json, string apiKey, bool stream, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"sdk.v1.{service}/{method}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bridge!.Endpoint.Token);
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            request.Content = new StringContent(json, Encoding.UTF8, stream ? "application/connect+json" : "application/json");
            var response = await _http!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Dispose();
            var error = SdkErrorDetailsDecoder.FromConnectBody(body, (int)response.StatusCode);
            if (attempt == 0 && error.IsRateLimit)
            {
                var delay = error.RetryAfter ?? TimeSpan.FromSeconds(2);
                if (delay > TimeSpan.FromSeconds(20)) delay = TimeSpan.FromSeconds(20);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }
            throw error;
        }
        throw new InvalidOperationException("The bridge call did not complete.");
    }

    private IEnumerable<AgentEvent> MapFrame(JsonElement frame)
    {
        if (frame.TryGetProperty("interactionUpdate", out var update))
        {
            var text = TextOf(update.TryGetProperty("update", out var inner) ? inner : default);
            if (!string.IsNullOrEmpty(text))
            {
                _sawDelta = true;
                yield return new AgentEvent(AgentEventKind.Text, text);
            }
            yield break;
        }

        if (frame.TryGetProperty("sdkMessage", out var sdk))
        {
            var type = sdk.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
            var payload = sdk.TryGetProperty("message", out var message) ? message : default;
            if (type == "assistant" && !_sawDelta)
            {
                var text = TextOf(payload);
                if (!string.IsNullOrEmpty(text)) yield return new AgentEvent(AgentEventKind.Text, text);
            }
            else if (type == "tool_call")
            {
                var name = FirstString(payload, "name", "toolName") ?? "tool";
                var status = FirstString(payload, "status") ?? "running";
                yield return new AgentEvent(AgentEventKind.Status, $"{name} ({status})");
            }
            else if (type == "status")
            {
                var status = FirstString(payload, "message");
                if (!string.IsNullOrWhiteSpace(status)) yield return new AgentEvent(AgentEventKind.Status, status);
            }
            yield break;
        }

        if (frame.TryGetProperty("result", out var result))
        {
            var status = result.TryGetProperty("status", out var statusValue) ? statusValue.GetString() ?? "" : "";
            if (status.Contains("ERROR", StringComparison.Ordinal))
            {
                var code = result.TryGetProperty("errorCode", out var codeValue) ? codeValue.GetString() : null;
                yield return new AgentEvent(AgentEventKind.Error, string.IsNullOrWhiteSpace(code) ? "The agent run failed." : code);
            }
        }
    }

    private static string? TextOf(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        if (payload.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String) return text.GetString();
        if (payload.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String) return delta.GetString();
        if (payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var builder = new StringBuilder();
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("text", out var blockText) && blockText.ValueKind == JsonValueKind.String)
                    builder.Append(blockText.GetString());
            }
            return builder.Length == 0 ? null : builder.ToString();
        }
        return null;
    }

    private static string? FirstString(JsonElement payload, params string[] names)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private void WriteInstructions()
    {
        Directory.CreateDirectory(_workspace);
        var path = Path.Combine(_workspace, "AGENTS.md");
        if (File.Exists(path)) return;
        File.WriteAllText(path, """
            You reconcile purchase receipts for SSReceipts.
            Use the ssreceipts MCP tools for receipts, totals, VAT, matches, and rules.
            Do not open a database file. Do not invent supplier or bank details.
            Deleting, submitting to KashFlow, accepting or rejecting a match, editing totals, saving a customer rule, and resetting a rule wait until the person clicks Approve in the app.
            List tools are safe to call immediately.
            """);
    }
}
