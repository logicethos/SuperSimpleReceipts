using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace SSReceipts.Core.Agent;

/// <summary>
/// Alternative client for a self-hosted Agent SDK HTTP server
/// (POST /v1/session, POST /v1/session/{id}, GET /v1/session/{id}/stream).
/// The SDK bridge is the primary path. Use this when SSRECEIPTS_AGENT_URL is set
/// and the transport is "http".
/// </summary>
public sealed class HttpAgentSdkClient : IAgentClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly Func<CancellationToken, Task<string?>> _token;
    private readonly ApprovalBroker _approvals;
    private string? _sessionId;
    private string? _continuation;
    private int _nextIndex;

    public HttpAgentSdkClient(HttpClient http, string baseUrl, Func<CancellationToken, Task<string?>> token, ApprovalBroker approvals)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
        _token = token;
        _approvals = approvals;
    }

    public string Mode => "http";

    public async IAsyncEnumerable<AgentEvent> SendAsync(string message, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var bearer = await _token(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(bearer))
        {
            yield return new AgentEvent(AgentEventKind.Error, "No Cursor credential is available for the HTTP agent.");
            yield break;
        }

        JsonDocument? started = null;
        AgentEvent? startError = null;
        try
        {
            started = _sessionId is null
                ? await PostAsync("/v1/session", new { message, title = "SSReceipts" }, bearer, cancellationToken).ConfigureAwait(false)
                : await PostAsync($"/v1/session/{_sessionId}", new { continuationToken = _continuation, message }, bearer, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentHttpException ex)
        {
            startError = new AgentEvent(AgentEventKind.Error, ex.Message);
        }
        if (startError is not null)
        {
            yield return startError;
            yield break;
        }

        using (started!)
        {
            var root = started.RootElement;
            _sessionId = root.TryGetProperty("sessionId", out var sid) ? sid.GetString() : _sessionId;
            if (root.TryGetProperty("continuationToken", out var token)) _continuation = token.GetString();
        }

        if (string.IsNullOrEmpty(_sessionId))
        {
            yield return new AgentEvent(AgentEventKind.Error, "The agent did not return a session id.");
            yield break;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/v1/session/{_sessionId}/stream?startIndex={_nextIndex}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            yield return new AgentEvent(AgentEventKind.Error, $"The agent stream returned {(int)response.StatusCode}.");
            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) yield break;
        if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("index", out var index) && index.TryGetInt32(out var n))
                _nextIndex = Math.Max(_nextIndex, n + 1);
            var type = root.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
            var data = root.TryGetProperty("data", out var dataValue) ? dataValue : default;

            if (type == "message.appended")
            {
                var delta = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("delta", out var deltaValue)
                    ? deltaValue.GetString()
                    : null;
                if (!string.IsNullOrEmpty(delta)) yield return new AgentEvent(AgentEventKind.Text, delta);
            }
            else if (type is "actions.requested" or "action.result")
            {
                yield return new AgentEvent(AgentEventKind.Status, type == "actions.requested" ? "Running a tool" : "Tool finished");
            }
            else if (type == "action.approval_requested")
            {
                var callId = ReadString(data, "callId") ?? ReadString(data, "toolCallId") ?? Guid.NewGuid().ToString("n");
                var name = ReadString(data, "name") ?? ReadString(data, "toolName") ?? "tool";
                var detail = data.ValueKind == JsonValueKind.Object ? data.GetRawText() : name;
                var approved = await _approvals.RequestAsync(new PendingApproval
                {
                    CallId = callId,
                    ExecuteLocally = false,
                    Mutation = new AgentMutation(name, name, detail)
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
                await PostDecisionAsync(bearer, callId, approved, cancellationToken).ConfigureAwait(false);
                yield return new AgentEvent(AgentEventKind.Status, approved ? "Approved" : "Denied");
            }
            else if (type is "session.waiting" or "session.completed" or "session.failed" or "turn.failed")
            {
                if (type is "session.failed" or "turn.failed")
                    yield return new AgentEvent(AgentEventKind.Error, ReadString(data, "message") ?? type);
                yield return new AgentEvent(AgentEventKind.Settled, type);
                if (type != "turn.failed") yield break;
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task PostDecisionAsync(string bearer, string callId, bool approved, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_sessionId)) return;
        try
        {
            using var document = await PostAsync(
                $"/v1/session/{_sessionId}/approvals/{Uri.EscapeDataString(callId)}",
                new { decision = approved ? "approve" : "deny" },
                bearer,
                cancellationToken).ConfigureAwait(false);
        }
        catch (AgentHttpException ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    private async Task<JsonDocument> PostAsync(string path, object body, string bearer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode == System.Net.HttpStatusCode.Conflict
                ? "The agent rejected the continuation token. Send the message again."
                : $"The agent returned {(int)response.StatusCode}.";
            throw new AgentHttpException(message);
        }
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
    }

    private static string? ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private sealed class AgentHttpException : Exception
    {
        public AgentHttpException(string message) : base(message) { }
    }
}
