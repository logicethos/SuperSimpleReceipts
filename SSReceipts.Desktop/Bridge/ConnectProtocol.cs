using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SSReceipts.Desktop.Bridge;

public sealed class SdkBridgeException : Exception
{
    public string? SdkErrorCode { get; }
    public string? RequestId { get; }
    public TimeSpan? RetryAfter { get; }
    public string ConnectCode { get; }

    public SdkBridgeException(string connectCode, string message, string? sdkErrorCode = null, string? requestId = null, TimeSpan? retryAfter = null)
        : base(message)
    {
        ConnectCode = connectCode;
        SdkErrorCode = sdkErrorCode;
        RequestId = requestId;
        RetryAfter = retryAfter;
    }

    public bool IsRateLimit => SdkErrorCode == "RATE_LIMIT_EXCEEDED";
    public bool IsUsageLimit => SdkErrorCode == "USAGE_LIMIT_EXCEEDED";
    public bool IsPlanRequired => SdkErrorCode == "PLAN_REQUIRED";
    public bool IsBusy => SdkErrorCode == "AGENT_BUSY";
}

public static class SdkErrorDetailsDecoder
{
    public static SdkBridgeException FromConnectBody(string body, int statusCode)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = document.RootElement;
            var code = root.TryGetProperty("code", out var codeValue) ? codeValue.GetString() ?? "unknown" : "unknown";
            var message = root.TryGetProperty("message", out var messageValue) ? messageValue.GetString() ?? "The bridge call failed." : "The bridge call failed.";
            string? sdkCode = null;
            string? requestId = null;
            TimeSpan? retry = null;
            if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                foreach (var detail in details.EnumerateArray())
                {
                    var type = detail.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
                    if (type is not null && !type.Contains("SdkErrorDetails", StringComparison.Ordinal)) continue;
                    if (detail.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
                    {
                        var bytes = Convert.FromBase64String(value.GetString() ?? "");
                        (sdkCode, requestId, var decodedMessage, retry) = Decode(bytes);
                        if (!string.IsNullOrWhiteSpace(decodedMessage)) message = decodedMessage;
                    }
                }
            }
            return new SdkBridgeException(code, UserMessage(sdkCode, message, requestId), sdkCode, requestId, retry);
        }
        catch (Exception)
        {
            return new SdkBridgeException("unknown", $"The bridge call failed ({statusCode}).");
        }
    }

    public static (string? Code, string? RequestId, string? Message, TimeSpan? RetryAfter) Decode(ReadOnlySpan<byte> data)
    {
        string? requestId = null;
        string? message = null;
        string? code = null;
        TimeSpan? retry = null;
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 0x7);
            switch (wire)
            {
                case 0:
                    var number = ReadVarint(data, ref offset);
                    if (field == 2) code = CodeName(number);
                    break;
                case 2:
                    var length = (int)ReadVarint(data, ref offset);
                    var slice = data.Slice(offset, length);
                    offset += length;
                    if (field == 1) requestId = Encoding.UTF8.GetString(slice);
                    else if (field == 3) message = Encoding.UTF8.GetString(slice);
                    else if (field == 6) retry = DecodeDuration(slice);
                    break;
                case 1:
                    offset += 8;
                    break;
                case 5:
                    offset += 4;
                    break;
                default:
                    return (code, requestId, message, retry);
            }
        }
        return (code, requestId, message, retry);
    }

    private static TimeSpan DecodeDuration(ReadOnlySpan<byte> data)
    {
        long seconds = 0;
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 0x7);
            if (wire == 0)
            {
                var number = ReadVarint(data, ref offset);
                if (field == 1) seconds = (long)number;
            }
            else if (wire == 2)
            {
                var length = (int)ReadVarint(data, ref offset);
                offset += length;
            }
            else break;
        }
        if (seconds < 0) seconds = 0;
        if (seconds > 60) seconds = 60;
        return TimeSpan.FromSeconds(seconds);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong result = 0;
        var shift = 0;
        while (offset < data.Length && shift < 64)
        {
            var byteValue = data[offset++];
            result |= (ulong)(byteValue & 0x7F) << shift;
            if ((byteValue & 0x80) == 0) return result;
            shift += 7;
        }
        return result;
    }

    public static string? CodeName(ulong value) => value switch
    {
        1 => "UNAUTHORIZED",
        2 => "API_KEY_NOT_FOUND",
        3 => "PLAN_REQUIRED",
        4 => "ROLE_FORBIDDEN",
        5 => "FEATURE_UNAVAILABLE",
        6 => "AGENT_NOT_FOUND",
        7 => "RUN_NOT_FOUND",
        8 => "VALIDATION_ERROR",
        9 => "INVALID_MODEL",
        14 => "USAGE_LIMIT_EXCEEDED",
        15 => "AGENT_BUSY",
        18 => "RATE_LIMIT_EXCEEDED",
        19 => "UPSTREAM_ERROR",
        20 => "INTERNAL_ERROR",
        21 => "CLIENT_CANCELLED",
        _ => value == 0 ? null : $"UNKNOWN_{value}"
    };

    public static string UserMessage(string? code, string message, string? requestId)
    {
        var text = code switch
        {
            "RATE_LIMIT_EXCEEDED" => "Cursor rate-limited this request. " + message,
            "USAGE_LIMIT_EXCEEDED" => "The Cursor account hit a usage limit. " + message,
            "PLAN_REQUIRED" => "This Cursor plan does not include that feature. " + message,
            "AGENT_BUSY" => "The agent is already running. Wait for it to finish. " + message,
            "UNAUTHORIZED" or "API_KEY_NOT_FOUND" => "The Cursor API key was rejected. Use a user or service-account key. Team Admin keys are not supported. " + message,
            _ => message
        };
        if (!string.IsNullOrWhiteSpace(requestId)) text += $" Request {requestId}.";
        return text;
    }
}

public static class ConnectStream
{
    public static async IAsyncEnumerable<JsonElement> ReadAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var header = new byte[5];
        while (true)
        {
            var read = await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
            if (!read) yield break;
            var flags = header[0];
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            if (length < 0 || length > 16_000_000) throw new InvalidOperationException("The bridge sent a stream frame of unexpected size.");
            var payload = new byte[length];
            if (!await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The bridge stream ended mid-frame.");
            if ((flags & 0x02) != 0)
            {
                using var end = JsonDocument.Parse(payload);
                if (end.RootElement.TryGetProperty("error", out var error))
                {
                    var body = error.ValueKind == JsonValueKind.Object ? error.GetRawText() : "{}";
                    throw SdkErrorDetailsDecoder.FromConnectBody(body, 200);
                }
                yield break;
            }
            using var document = JsonDocument.Parse(payload);
            yield return document.RootElement.Clone();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken).ConfigureAwait(false);
            if (read == 0) return filled == 0 && buffer.Length > 0 ? false : throw Incomplete();
            filled += read;
        }
        return true;
    }

    private static InvalidOperationException Incomplete() => new("The bridge stream closed before a full frame.");
}
