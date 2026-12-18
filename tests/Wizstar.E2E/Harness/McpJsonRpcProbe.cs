using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Wizstar.E2E.Harness;

public sealed record ShopCredentialInfo(string AppId, string? AppSecret = null, string? ShopId = null);

public sealed record McpToolDescriptor(
    string Name,
    string? Description,
    string? XRisk,
    JsonElement? InputSchema,
    JsonElement RawTool);

public sealed record McpRpcResponse(
    HttpStatusCode StatusCode,
    string? ContentType,
    string? SessionId,
    string? ProtocolVersion,
    JsonElement? JsonRpcRoot,
    JsonElement? Result,
    JsonElement? Error,
    string RawBody)
{
    public bool IsRpcSuccess => (int)StatusCode is >= 200 and < 300 && Error is null && Result is not null;
}

public sealed record McpToolCallResult(
    McpRpcResponse Rpc,
    bool IsError,
    string Text,
    JsonElement? ToolEnvelopeJson);

public sealed class McpJsonRpcProbe : IDisposable
{
    public const string DefaultProtocolVersion = "2025-06-18";

    public static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly string? _hmacKeyId;
    private readonly string? _hmacSecret;
    private ShopCredentialInfo? _shopCredential;
    private int _nextId;

    public McpJsonRpcProbe(
        string baseUrl,
        string? hmacKeyId = null,
        string? hmacSecret = null,
        ShopCredentialInfo? shopCredential = null,
        TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        BaseUrl = baseUrl.TrimEnd('/');
        _hmacKeyId = hmacKeyId;
        _hmacSecret = hmacSecret;
        _shopCredential = shopCredential;

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(BaseUrl + "/"),
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
    }

    public string BaseUrl { get; }
    public string? SessionId { get; private set; }
    public string ProtocolVersion { get; private set; } = DefaultProtocolVersion;

    public void SetShopCredential(ShopCredentialInfo? credential) => _shopCredential = credential;
    public void ResetSession() => SessionId = null;

    public static string EncodeBase64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static string EncodeShopCredential(ShopCredentialInfo credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var payload = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["appId"] = credential.AppId,
        };
        if (!string.IsNullOrWhiteSpace(credential.AppSecret))
        {
            payload["appSecret"] = credential.AppSecret;
        }
        if (!string.IsNullOrWhiteSpace(credential.ShopId))
        {
            payload["shopId"] = credential.ShopId;
        }

        var json = JsonSerializer.Serialize(payload, WireJsonOptions);
        return EncodeBase64Url(Encoding.UTF8.GetBytes(json));
    }

    public static string BuildHmacAuthorizationHeader(
        string method,
        string path,
        ReadOnlySpan<byte> rawBody,
        string keyId,
        string secret,
        long? timestampSeconds = null,
        string? nonce = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        var ts = timestampSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var reqNonce = string.IsNullOrWhiteSpace(nonce) ? Guid.NewGuid().ToString("N") : nonce;
        var bodyHash = Convert.ToHexString(SHA256.HashData(rawBody)).ToLowerInvariant();
        var canonical = $"{method.ToUpperInvariant()}\n{path}\n{ts}\n{reqNonce}\n{bodyHash}\n{keyId}";

        var sigBytes = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(canonical));
        var sig = EncodeBase64Url(sigBytes);
        return $"MCP-HMAC keyId={keyId},ts={ts},nonce={reqNonce},sig={sig}";
    }

    public async Task<(HttpStatusCode StatusCode, string RawBody, JsonElement? Json)> CheckHealthzAsync(
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "healthz");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        JsonElement? json = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                json = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                json = null;
            }
        }

        return (resp.StatusCode, body, json);
    }

    public async Task<McpRpcResponse> InitializeAsync(
        string protocolVersion = DefaultProtocolVersion,
        CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = new
        {
            jsonrpc = "2.0",
            id,
            method = "initialize",
            @params = new
            {
                protocolVersion,
                capabilities = new { tools = new { } },
                clientInfo = new { name = "Wizstar.E2E", version = "0.1.0" },
            },
        };

        var rpc = await PostMcpPayloadAsync(payload, expectedId: id, includeSession: false, ct: ct);
        if (!string.IsNullOrWhiteSpace(rpc.SessionId))
        {
            SessionId = rpc.SessionId;
        }
        if (!string.IsNullOrWhiteSpace(rpc.ProtocolVersion))
        {
            ProtocolVersion = rpc.ProtocolVersion;
        }

        return rpc;
    }

    public Task<McpRpcResponse> SendInitializedNotificationAsync(CancellationToken ct = default)
    {
        var payload = new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized",
            @params = new { },
        };
        return PostMcpPayloadAsync(payload, expectedId: null, includeSession: true, ct: ct);
    }

    public async Task<(HttpStatusCode StatusCode, string RawBody)> DeleteSessionAsync(
        string? customSessionId = null,
        CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, "mcp");
        var sid = customSessionId ?? SessionId;
        if (!string.IsNullOrWhiteSpace(sid))
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sid);
        }

        if (!string.IsNullOrWhiteSpace(_hmacKeyId) && !string.IsNullOrWhiteSpace(_hmacSecret))
        {
            var authHeader = BuildHmacAuthorizationHeader("DELETE", "/mcp", ReadOnlySpan<byte>.Empty, _hmacKeyId, _hmacSecret);
            req.Headers.TryAddWithoutValidation("Authorization", authHeader);
        }

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if ((int)resp.StatusCode is >= 200 and < 300 && customSessionId is null)
        {
            SessionId = null;
        }
        return (resp.StatusCode, body);
    }

    public Task<(McpRpcResponse Rpc, IReadOnlyList<McpToolDescriptor> Tools)> ListToolsAsync(
        CancellationToken ct = default) =>
        ListToolsAsync(extraHeaders: null, ct);

    public async Task<(McpRpcResponse Rpc, IReadOnlyList<McpToolDescriptor> Tools)> ListToolsAsync(
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var payload = new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/list",
            @params = new { },
        };

        var rpc = await PostMcpPayloadAsync(payload, expectedId: id, includeSession: true, extraHeaders: extraHeaders, ct: ct);
        var tools = new List<McpToolDescriptor>();
        if (rpc.Result is { ValueKind: JsonValueKind.Object } resultObj &&
            resultObj.TryGetProperty("tools", out var toolsEl) &&
            toolsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in toolsEl.EnumerateArray())
            {
                var name = tool.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var desc = tool.TryGetProperty("description", out var d) ? d.GetString() : null;
                JsonElement? inputSchema = tool.TryGetProperty("inputSchema", out var schema) ? schema.Clone() : null;

                string? xRisk = null;
                if (tool.TryGetProperty("x-risk", out var topRisk) && topRisk.ValueKind == JsonValueKind.String)
                {
                    xRisk = topRisk.GetString();
                }
                else if (inputSchema is { ValueKind: JsonValueKind.Object } s &&
                         s.TryGetProperty("x-risk", out var schemaRisk) &&
                         schemaRisk.ValueKind == JsonValueKind.String)
                {
                    xRisk = schemaRisk.GetString();
                }
                else if (tool.TryGetProperty("_meta", out var meta) &&
                         meta.ValueKind == JsonValueKind.Object &&
                         meta.TryGetProperty("x-risk", out var metaRisk) &&
                         metaRisk.ValueKind == JsonValueKind.String)
                {
                    xRisk = metaRisk.GetString();
                }

                tools.Add(new McpToolDescriptor(name, desc, xRisk, inputSchema, tool.Clone()));
            }
        }

        return (rpc, tools);
    }

    public Task<McpToolCallResult> CallToolAsync(
        string toolName,
        object? arguments = null,
        CancellationToken ct = default) =>
        CallToolAsync(toolName, arguments, extraHeaders: null, ct);

    public async Task<McpToolCallResult> CallToolAsync(
        string toolName,
        object? arguments,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        var id = Interlocked.Increment(ref _nextId);
        var payload = new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new
            {
                name = toolName,
                arguments = arguments ?? new { },
            },
        };

        var rpc = await PostMcpPayloadAsync(payload, expectedId: id, includeSession: true, extraHeaders: extraHeaders, ct: ct);
        var isError = false;
        var sb = new StringBuilder();

        if (rpc.Result is { ValueKind: JsonValueKind.Object } resultObj)
        {
            if (resultObj.TryGetProperty("isError", out var errEl) && errEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                isError = errEl.GetBoolean();
            }

            if (resultObj.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in contentEl.EnumerateArray())
                {
                    if (item.TryGetProperty("type", out var t) &&
                        string.Equals(t.GetString(), "text", StringComparison.OrdinalIgnoreCase) &&
                        item.TryGetProperty("text", out var txt) &&
                        txt.ValueKind == JsonValueKind.String)
                    {
                        if (sb.Length > 0)
                        {
                            sb.Append('\n');
                        }
                        sb.Append(txt.GetString());
                    }
                }
            }
        }

        var text = sb.ToString();
        JsonElement? envelopeJson = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                envelopeJson = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                envelopeJson = null;
            }
        }

        return new McpToolCallResult(rpc, isError, text, envelopeJson);
    }

    public Task<McpRpcResponse> SendRawRpcAsync(
        string rawJsonBody,
        int? expectedId = null,
        string? customAuthorizationHeader = null,
        string? customSessionId = null,
        bool includeSession = true,
        string? customShopCredentialHeader = null,
        CancellationToken ct = default) =>
        SendRawRpcAsync(
            rawJsonBody,
            expectedId,
            customAuthorizationHeader,
            customSessionId,
            includeSession,
            customShopCredentialHeader,
            extraHeaders: null,
            ct);

    public async Task<McpRpcResponse> SendRawRpcAsync(
        string rawJsonBody,
        int? expectedId,
        string? customAuthorizationHeader,
        string? customSessionId,
        bool includeSession,
        string? customShopCredentialHeader,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct = default)
    {
        var rawBytes = Encoding.UTF8.GetBytes(rawJsonBody);
        using var req = new HttpRequestMessage(HttpMethod.Post, "mcp");
        req.Content = new ByteArrayContent(rawBytes);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var hasCustomAccept = extraHeaders?.Keys.Any(k => k.Equals("Accept", StringComparison.OrdinalIgnoreCase)) == true;
        if (!hasCustomAccept)
        {
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        var sessionToSend = customSessionId ?? (includeSession ? SessionId : null);
        if (!string.IsNullOrWhiteSpace(sessionToSend))
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionToSend);
        }

        var hasCustomProto = extraHeaders?.Keys.Any(k => k.Equals("MCP-Protocol-Version", StringComparison.OrdinalIgnoreCase)) == true;
        if (includeSession && !hasCustomProto)
        {
            req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);
        }

        if (customAuthorizationHeader is not null)
        {
            if (customAuthorizationHeader.Length > 0)
            {
                req.Headers.TryAddWithoutValidation("Authorization", customAuthorizationHeader);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_hmacKeyId) && !string.IsNullOrWhiteSpace(_hmacSecret))
        {
            var authHeader = BuildHmacAuthorizationHeader("POST", "/mcp", rawBytes, _hmacKeyId, _hmacSecret);
            req.Headers.TryAddWithoutValidation("Authorization", authHeader);
        }

        if (customShopCredentialHeader is not null)
        {
            if (customShopCredentialHeader.Length > 0)
            {
                req.Headers.TryAddWithoutValidation("X-Shop-Credential", customShopCredentialHeader);
            }
        }
        else if (_shopCredential is not null)
        {
            req.Headers.TryAddWithoutValidation("X-Shop-Credential", EncodeShopCredential(_shopCredential));
        }

        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }

        using var resp = await _http.SendAsync(req, ct);
        var rawBody = await resp.Content.ReadAsStringAsync(ct);
        var contentType = resp.Content.Headers.ContentType?.MediaType;

        string? respSessionId = resp.Headers.TryGetValues("Mcp-Session-Id", out var sVals)
            ? sVals.FirstOrDefault()
            : null;
        string? respProto = resp.Headers.TryGetValues("MCP-Protocol-Version", out var pVals)
            ? pVals.FirstOrDefault()
            : null;

        var parsed = ParseRpcPayload(rawBody, contentType, expectedId);
        JsonElement? result = null;
        JsonElement? error = null;
        if (parsed is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("result", out var r))
            {
                result = r.Clone();
            }
            if (obj.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null)
            {
                error = e.Clone();
            }
        }

        return new McpRpcResponse(
            resp.StatusCode,
            contentType,
            respSessionId,
            respProto,
            parsed,
            result,
            error,
            rawBody);
    }

    private Task<McpRpcResponse> PostMcpPayloadAsync(
        object payload,
        int? expectedId,
        bool includeSession,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(payload, WireJsonOptions);
        return SendRawRpcAsync(
            json,
            expectedId: expectedId,
            customAuthorizationHeader: null,
            customSessionId: null,
            includeSession: includeSession,
            customShopCredentialHeader: null,
            extraHeaders: extraHeaders,
            ct: ct);
    }

    internal static JsonElement? ParseRpcPayload(string rawBody, string? contentType, int? expectedId)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(contentType) &&
            contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var dataBuffer = new StringBuilder();
            JsonElement? exactMatch = null;
            JsonElement? fallbackMatch = null;

            void ProcessFrame(string frameJson)
            {
                var (candidate, isExactIdMatch) = TryMatchJsonRpcFrame(frameJson, expectedId);
                if (candidate is null)
                {
                    return;
                }

                if (isExactIdMatch)
                {
                    exactMatch = candidate;
                }
                else if (exactMatch is null)
                {
                    fallbackMatch = candidate;
                }
            }

            var lines = rawBody.Split(['\r', '\n']);
            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd();
                if (line.Length == 0)
                {
                    if (dataBuffer.Length > 0)
                    {
                        ProcessFrame(dataBuffer.ToString());
                        dataBuffer.Clear();
                    }
                    continue;
                }

                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var piece = line[5..].TrimStart();
                    if (dataBuffer.Length > 0)
                    {
                        dataBuffer.Append('\n');
                    }
                    dataBuffer.Append(piece);
                }
            }

            if (dataBuffer.Length > 0)
            {
                ProcessFrame(dataBuffer.ToString());
            }

            return exactMatch ?? fallbackMatch;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (JsonElement? Frame, bool IsExactIdMatch) TryMatchJsonRpcFrame(string frameJson, int? expectedId)
    {
        if (string.IsNullOrWhiteSpace(frameJson))
        {
            return (null, false);
        }

        try
        {
            using var doc = JsonDocument.Parse(frameJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, false);
            }

            var hasId = root.TryGetProperty("id", out var idEl);
            if (!hasId && root.TryGetProperty("method", out _))
            {
                // JSON-RPC notification frame (lacks "id", has "method"): never treat as a response match.
                return (null, false);
            }

            if (expectedId is int targetId)
            {
                if (hasId)
                {
                    if (idEl.ValueKind == JsonValueKind.Number &&
                        idEl.TryGetInt32(out var actualId))
                    {
                        return actualId == targetId
                            ? (root.Clone(), true)
                            : (null, false);
                    }

                    if (idEl.ValueKind == JsonValueKind.Null && root.TryGetProperty("error", out _))
                    {
                        return (root.Clone(), false);
                    }

                    return (null, false);
                }

                // id-less non-notification frame: never overwrite an id-matched response.
                return (root.Clone(), false);
            }

            return (root.Clone(), hasId);
        }
        catch (JsonException)
        {
            return (null, false);
        }
    }

    public void Dispose() => _http.Dispose();
}
