using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SSReceipts.Desktop.Bridge;

public sealed class BridgeEndpoint
{
    public required string Url { get; init; }
    public required string Token { get; init; }
    public required int Pid { get; init; }
}

public sealed class BridgeProcess : IAsyncDisposable
{
    public const string PinnedVersion = "1.5.2";
    private readonly Process _process;
    private readonly string _token;
    private readonly Task _stderr;

    private BridgeProcess(Process process, BridgeEndpoint endpoint, Task stderr)
    {
        _process = process;
        Endpoint = endpoint;
        _token = endpoint.Token;
        _stderr = stderr;
    }

    public BridgeEndpoint Endpoint { get; }

    public static string? LocateBinary()
    {
        var env = Environment.GetEnvironmentVariable("CURSOR_SDK_BRIDGE_BIN");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var name = OperatingSystem.IsWindows() ? "cursor-sdk-bridge.exe" : "cursor-sdk-bridge";
        var beside = Path.Combine(AppContext.BaseDirectory, "bridge", name);
        if (File.Exists(beside)) return beside;
        return null;
    }

    public static async Task<BridgeProcess> StartAsync(string workspace, string? apiKey, CancellationToken cancellationToken)
    {
        var binary = LocateBinary() ?? throw new InvalidOperationException(
            $"cursor-sdk-bridge {PinnedVersion} was not found. Run SSReceipts.Desktop/publish/fetch-bridge.sh. " +
            "Windows on arm64 has no published bridge binary.");
        Directory.CreateDirectory(workspace);
        var stateRoot = Path.Combine(workspace, "bridge-state");
        Directory.CreateDirectory(stateRoot);
        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = workspace
        };
        start.ArgumentList.Add("--workspace");
        start.ArgumentList.Add(workspace);
        start.ArgumentList.Add("--state-root");
        start.ArgumentList.Add(stateRoot);
        if (!string.IsNullOrWhiteSpace(apiKey))
            start.Environment["CURSOR_API_KEY"] = apiKey;
        start.Environment["CURSOR_SDK_CLIENT_LANGUAGE"] = "csharp";
        var process = Process.Start(start) ?? throw new InvalidOperationException("The bridge process did not start.");
        var stderr = new StringBuilder();
        var ready = new TaskCompletionSource<BridgeEndpoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = Task.Run(async () =>
        {
            while (process.StandardError.Peek() >= -1)
            {
                var line = await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null) break;
                const string prefix = "cursor-sdk-bridge ready ";
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    if (!ready.Task.IsCompleted)
                    {
                        try { ready.TrySetResult(ParseReady(line[prefix.Length..])); }
                        catch (Exception ex) { ready.TrySetException(ex); }
                    }
                    continue;
                }
                if (line.Contains("authToken", StringComparison.OrdinalIgnoreCase) || line.Contains("api_key", StringComparison.OrdinalIgnoreCase))
                    continue;
                lock (stderr)
                {
                    if (stderr.Length < 4000) stderr.AppendLine(line);
                }
            }
            ready.TrySetException(new InvalidOperationException("The bridge exited before it was ready. " + Trim(stderr)));
        }, cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        BridgeEndpoint endpoint;
        try
        {
            endpoint = await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw new InvalidOperationException("The bridge did not become ready. " + ex.Message, ex);
        }

        return new BridgeProcess(process, endpoint, pump);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint.Url.TrimEnd('/') + "/sdk.v1.SdkBridgeControlService/Shutdown");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
            request.Content = new StringContent("""{"graceSeconds":1}""", Encoding.UTF8, "application/json");
            request.Headers.TryAddWithoutValidation("Connect-Protocol-Version", "1");
            await http.SendAsync(request).ConfigureAwait(false);
        }
        catch
        {
            // Fall through to kill.
        }

        try
        {
            if (!_process.WaitForExit(5000)) _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process is already gone.
        }
        _process.Dispose();
    }

    private static BridgeEndpoint ParseReady(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidOperationException("Unsupported bridge discovery schema.");
        if (root.GetProperty("transport").GetString() != "tcp" || root.GetProperty("protocol").GetString() != "connect")
            throw new InvalidOperationException("The bridge offered an unexpected transport.");
        var url = root.GetProperty("url").GetString() ?? throw new InvalidOperationException("The bridge did not report a URL.");
        var token = ReadToken(root);
        var pid = root.TryGetProperty("pid", out var pidValue) ? pidValue.GetInt32() : 0;
        return new BridgeEndpoint { Url = url.TrimEnd('/'), Token = token, Pid = pid };
    }

    private static string ReadToken(JsonElement root)
    {
        if (root.TryGetProperty("authToken", out var inline) && inline.ValueKind == JsonValueKind.String)
        {
            var value = inline.GetString();
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        var path = root.GetProperty("authTokenFile").GetString() ?? throw new InvalidOperationException("The bridge did not report an auth token file.");
        return File.ReadAllText(path).Trim();
    }

    private static string Trim(StringBuilder builder)
    {
        lock (builder) return builder.Length == 0 ? "" : builder.ToString();
    }
}
