using System.Text;
using System.Text.Json;
using Wizstar.Contracts;

namespace Wizstar.Mcp;

/// <summary>JSON-RPC 层协议错误（服务端返回 error 对象）。</summary>
public class McpProtocolException(int code, string message) : Exception($"MCP 协议错误 {code}: {message}")
{
    public int Code { get; } = code;
}

internal sealed class McpStaleSessionException(int code, string message) : McpProtocolException(code, message);

/// <summary>单次 MCP tools/call 的调用方追踪上下文（仅走 HTTP 请求头，不写入 JSON-RPC 消息体）。</summary>
public sealed record McpCallContext(string? AgentKey, string? TraceId, string? ConversationId);

/// <summary>JSON-RPC 2.0 over Streamable HTTP 的 MCP 客户端（规范 §2）。
///
/// 生命周期：Connect = initialize（捕获 Mcp-Session-Id）→ notifications/initialized；
/// 之后 tools/list / tools/call 携带 MCP-Session-Id 与 MCP-Protocol-Version 头。
/// 支持 text/event-stream 响应兼容（Streamable HTTP 允许服务端以 SSE 返回）。
/// </summary>
public sealed class McpJsonRpcClient(
    string serverId,
    McpServiceConfig config,
    HttpClient httpClient,
    ILogger logger) : IDisposable
{
    public const string ProtocolVersion = "2025-06-18";

    private readonly object _lock = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _nextId = 1;
    private string? _sessionId;
    private bool _initialized;
    private int _disposed;
    private int _connectLockUsers;
    private bool _connectLockDisposed;

    public string ServerId { get; } = serverId;

    public void Dispose()
    {
        bool shouldDispose = false;
        lock (_lock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            if (_connectLockUsers == 0 && !_connectLockDisposed)
            {
                _connectLockDisposed = true;
                shouldDispose = true;
            }
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (shouldDispose)
        {
            _connectLock.Dispose();
            _disposeCts.Dispose();
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(McpJsonRpcClient));
        }
    }

    private bool TryAcquireConnectLockUsage()
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _connectLockDisposed)
            {
                return false;
            }
            _connectLockUsers++;
            return true;
        }
    }

    private void ReleaseConnectLockUsage()
    {
        bool shouldDispose = false;
        lock (_lock)
        {
            _connectLockUsers--;
            if (Volatile.Read(ref _disposed) != 0 && _connectLockUsers == 0 && !_connectLockDisposed)
            {
                _connectLockDisposed = true;
                shouldDispose = true;
            }
        }

        if (shouldDispose)
        {
            _connectLock.Dispose();
            _disposeCts.Dispose();
        }
    }

    /// <summary>最近一次 initialize 的原始 JSON 响应（在线调试终端展示用）。</summary>
    public string? LastInitializeJson { get; private set; }

    /// <summary>最近一次 tools/list 的原始 JSON 响应（在线调试终端展示用）。</summary>
    public string? LastToolsListJson { get; private set; }

    public bool IsInitialized
    {
        get { lock (_lock) { return _initialized; } }
    }

    // ---------------------------------------------------------------- 握手与元数据

    /// <summary>initialize + notifications/initialized。幂等且线程安全：并发调用共享同一次握手。</summary>
    public async Task<(string ServerName, string ServerVersion, string ProtocolVersion)> ConnectAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        if (IsInitialized)
        {
            return (_serverName, _serverVersion, _negotiatedVersion);
        }

        if (!TryAcquireConnectLockUsage())
        {
            throw new ObjectDisposedException(nameof(McpJsonRpcClient));
        }

        bool lockAcquired = false;
        try
        {
            CancellationToken waitToken = ct;
            CancellationTokenSource? linkedWaitCts = null;
            try
            {
                linkedWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                waitToken = linkedWaitCts.Token;
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(nameof(McpJsonRpcClient));
            }

            try
            {
                await _connectLock.WaitAsync(waitToken).ConfigureAwait(false);
                lockAcquired = true;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 && !ct.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(McpJsonRpcClient));
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(nameof(McpJsonRpcClient));
            }
            finally
            {
                linkedWaitCts?.Dispose();
            }

            ThrowIfDisposed();

            if (IsInitialized)
            {
                return (_serverName, _serverVersion, _negotiatedVersion);
            }

            EnsureHttpConfig();
            var response = await SendRequestAsync(
                "initialize",
                new
                {
                    protocolVersion = ProtocolVersion,
                    capabilities = new { tools = new { } },
                    clientInfo = new { name = "Wizstar", version = "0.1.0" }
                },
                ct).ConfigureAwait(false);

            LastInitializeJson = response.RootElement.GetRawText();
            var result = response.RootElement.TryGetProperty("result", out var resultNode)
                ? resultNode
                : response.RootElement;
            var serverInfo = result.TryGetProperty("serverInfo", out var info) ? info : default;
            _serverName = serverInfo.ValueKind == JsonValueKind.Object && serverInfo.TryGetProperty("name", out var n)
                ? n.GetString() ?? ServerId
                : ServerId;
            _serverVersion = serverInfo.ValueKind == JsonValueKind.Object && serverInfo.TryGetProperty("version", out var v)
                ? v.GetString() ?? "unknown"
                : "unknown";
            _negotiatedVersion = result.TryGetProperty("protocolVersion", out var pv)
                ? pv.GetString() ?? ProtocolVersion
                : ProtocolVersion;

            ThrowIfDisposed();

            lock (_lock)
            {
                _initialized = true;
            }

            // notifications/initialized：通知，无 id，服务端通常回 202
            try
            {
                await SendNotificationAsync("notifications/initialized", ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "initialized 通知发送失败（不影响握手）: server={ServerId}", ServerId);
            }

            logger.LogInformation("MCP 握手完成: server={ServerId} name={Name} version={Version} protocol={Protocol}",
                ServerId, _serverName, _serverVersion, _negotiatedVersion);
            return (_serverName, _serverVersion, _negotiatedVersion);
        }
        finally
        {
            if (lockAcquired)
            {
                try
                {
                    _connectLock.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            ReleaseConnectLockUsage();
        }
    }

    private string _serverName = string.Empty;
    private string _serverVersion = string.Empty;
    private string _negotiatedVersion = ProtocolVersion;

    /// <summary>tools/list：抓取工具清单（含 x-risk 声明）。未握手时自动先握手。</summary>
    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await ConnectAsync(ct).ConfigureAwait(false);

        IReadOnlyDictionary<string, string>? extraHeaders = null;
        if (config.ToolLoading?.IncludeGeneric == true
            && (config.Headers is null || !config.Headers.Keys.Any(k => k.Equals("X-Mcp-Include-Generic", StringComparison.OrdinalIgnoreCase))))
        {
            extraHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-Mcp-Include-Generic"] = "true"
            };
        }

        var response = await SendWithSessionRecoveryAsync(
            "tools/list",
            new { },
            ct,
            extraHeaders: extraHeaders).ConfigureAwait(false);
        LastToolsListJson = response.RootElement.GetRawText();
        var tools = new List<McpToolInfo>();

        var resultNode = response.RootElement.ValueKind == JsonValueKind.Object
            && response.RootElement.TryGetProperty("result", out var result)
            ? result
            : response.RootElement;

        if (resultNode.ValueKind == JsonValueKind.Object
            && resultNode.TryGetProperty("tools", out var array)
            && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var tool in array.EnumerateArray())
            {
                var name = tool.TryGetProperty("name", out var nameNode) ? nameNode.GetString() : null;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var description = tool.TryGetProperty("description", out var descNode) ? descNode.GetString() : string.Empty;
                var title = tool.TryGetProperty("title", out var titleNode) && titleNode.ValueKind == JsonValueKind.String
                    ? titleNode.GetString()
                    : null;

                string? schemaJson = null;
                if (tool.TryGetProperty("inputSchema", out var schema) && schema.ValueKind == JsonValueKind.Object)
                {
                    schemaJson = schema.GetRawText();
                }

                // x-risk：优先工具对象顶层，其次 inputSchema 内（规范 §3.2）
                var risk = ExtractRisk(tool) ?? (schema.ValueKind == JsonValueKind.Object ? ExtractRisk(schema) : null);

                string? tier = null;
                string? category = null;
                if (tool.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    if (meta.TryGetProperty("tier", out var tierNode) && tierNode.ValueKind == JsonValueKind.String)
                    {
                        tier = tierNode.GetString();
                    }
                    if (meta.TryGetProperty("category", out var catNode) && catNode.ValueKind == JsonValueKind.String)
                    {
                        category = catNode.GetString();
                    }
                    else if (meta.TryGetProperty("moduleCn", out var modCnNode) && modCnNode.ValueKind == JsonValueKind.String)
                    {
                        category = modCnNode.GetString();
                    }
                }

                tools.Add(new McpToolInfo(name, description ?? string.Empty, schemaJson!, risk, tier, category, title));
            }
        }

        logger.LogInformation("MCP 工具清单: server={ServerId} count={Count}", ServerId, tools.Count);
        return tools;
    }

    /// <summary>tools/call：执行工具，返回结果文本（服务端按规范返回统一信封 JSON）。</summary>
    public Task<string> CallToolAsync(string toolName, string argumentsJson, CancellationToken ct = default) =>
        CallToolAsync(toolName, argumentsJson, null, null, ct);

    /// <summary>tools/call（支持按调用覆盖 X-Shop-Credential 请求头，不写入 JSON-RPC 消息体或日志）。</summary>
    public Task<string> CallToolAsync(
        string toolName,
        string argumentsJson,
        string? shopCredential,
        CancellationToken ct = default) =>
        CallToolAsync(toolName, argumentsJson, shopCredential, null, ct);

    /// <summary>tools/call（支持按调用覆盖 X-Shop-Credential 与调用方追踪上下文请求头）。</summary>
    public async Task<string> CallToolAsync(
        string toolName,
        string argumentsJson,
        string? shopCredential,
        McpCallContext? callContext,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await ConnectAsync(ct).ConfigureAwait(false);

        var traceHeaders = BuildCallTraceHeaders(callContext);
        var arguments = ParseArguments(argumentsJson);
        var response = await SendWithSessionRecoveryAsync(
            "tools/call",
            new { name = toolName, arguments = arguments.ValueKind == JsonValueKind.Object ? (JsonElement?)arguments : null },
            ct,
            shopCredential,
            traceHeaders).ConfigureAwait(false);

        var result = response.RootElement.TryGetProperty("result", out var resultNode)
            ? resultNode
            : response.RootElement;
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("isError", out var isError)
            && isError.ValueKind == JsonValueKind.True)
        {
            var errorText = ExtractContentText(result);
            throw new McpProtocolException(ErrorCodes.InternalError,
                string.IsNullOrWhiteSpace(errorText) ? "工具返回 isError" : errorText);
        }

        var text = ExtractContentText(result);
        return string.IsNullOrWhiteSpace(text) ? "{}" : text;
    }

    /// <summary>GET /healthz 探活（规范 §2.1：2 秒超时，不带副作用）。</summary>
    public async Task<bool> HealthProbeAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        EnsureHttpConfig();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));

            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl("/healthz"));
            ApplyAuthHeaders(request, string.Empty, request.RequestUri?.AbsolutePath ?? "/healthz");
            using var response = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "健康探测失败: server={ServerId}", ServerId);
            return false;
        }
    }

    // ---------------------------------------------------------------- JSON-RPC 传输

    private string? CurrentSessionId
    {
        get { lock (_lock) { return _sessionId; } }
    }

    private void InvalidateSession(string? failedSessionId)
    {
        lock (_lock)
        {
            if (failedSessionId is null || string.Equals(_sessionId, failedSessionId, StringComparison.Ordinal))
            {
                _initialized = false;
                _sessionId = null;
            }
        }
    }

    private async Task<JsonDocument> SendWithSessionRecoveryAsync(
        string method,
        object? @params,
        CancellationToken ct,
        string? shopCredentialOverride = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var usedSessionId = CurrentSessionId;
        try
        {
            return await SendRequestAsync(method, @params, ct, shopCredentialOverride, extraHeaders).ConfigureAwait(false);
        }
        catch (McpProtocolException ex) when (ex is McpStaleSessionException || ex.Code == -32002)
        {
            InvalidateSession(usedSessionId);
            if (string.IsNullOrWhiteSpace(usedSessionId))
            {
                throw;
            }

            logger.LogWarning("MCP 会话已失效，尝试重新握手并重试一次: server={ServerId} method={Method}", ServerId, method);
            await ConnectAsync(ct).ConfigureAwait(false);
            var retriedSessionId = CurrentSessionId;
            try
            {
                return await SendRequestAsync(method, @params, ct, shopCredentialOverride, extraHeaders).ConfigureAwait(false);
            }
            catch (McpProtocolException retryEx) when (retryEx is McpStaleSessionException || retryEx.Code == -32002)
            {
                InvalidateSession(retriedSessionId);
                throw;
            }
        }
    }

    private async Task<JsonDocument> SendRequestAsync(
        string method,
        object? @params,
        CancellationToken ct,
        string? shopCredentialOverride = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        EnsureHttpConfig();

        long id;
        lock (_lock)
        {
            id = _nextId++;
        }

        var payload = new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params
        };
        var body = JsonSerializer.Serialize(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/mcp"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        var includeShopCredential = string.Equals(method, "tools/call", StringComparison.Ordinal);
        ApplyAuthHeaders(request, body, request.RequestUri?.AbsolutePath ?? "/mcp", shopCredentialOverride, includeShopCredential, extraHeaders);
        ApplySessionHeaders(request);

        using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);

        // Streamable HTTP：握手响应可能携带 Mcp-Session-Id，后续请求必须回传
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            var sessionId = sessionValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                lock (_lock)
                {
                    _sessionId = sessionId;
                }
            }
        }

        if (!response.IsSuccessStatusCode)
        {
            var bodyText = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound
                && !string.Equals(method, "initialize", StringComparison.Ordinal))
            {
                throw new McpStaleSessionException(-32002,
                    $"服务返回 404（会话可能已过期）：{Truncate(bodyText, 200)}");
            }
            throw new McpProtocolException(ErrorCodes.NetworkError,
                $"服务返回 {(int)response.StatusCode}：{Truncate(bodyText, 200)}");
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        return contentType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
            ? ParseSseResponse(raw, id)
            : ParseJsonResponse(raw, id);
    }

    private async Task SendNotificationAsync(string method, CancellationToken ct)
    {
        EnsureHttpConfig();
        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = new { } });

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl("/mcp"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        ApplyAuthHeaders(request, payload, request.RequestUri?.AbsolutePath ?? "/mcp");
        ApplySessionHeaders(request);

        using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        // 通知无响应体要求；非 2xx 也不致命（有些实现直接 202）
    }

    private void ApplySessionHeaders(HttpRequestMessage request)
    {
        string? sessionId;
        lock (_lock)
        {
            sessionId = _sessionId;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
            request.Headers.Add("MCP-Protocol-Version", _negotiatedVersion);
        }
    }

    /// <summary>
    /// 出站鉴权（四档可插拔）：none 本地直连裸奔 / bearer 标准 API Key /
    /// header 自定义请求头 / hmac 仅高危跨公网服务使用（自动签名）。
    /// </summary>
    private void ApplyAuthHeaders(
        HttpRequestMessage request,
        string body,
        string signPath,
        string? shopCredentialOverride = null,
        bool includeShopCredential = false,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        switch (config.EffectiveAuthType)
        {
            case McpAuthTypes.Bearer:
                if (!string.IsNullOrWhiteSpace(config.AuthSecret))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + config.AuthSecret);
                }
                break;

            case McpAuthTypes.Header:
                if (!string.IsNullOrWhiteSpace(config.AuthSecret))
                {
                    var headerName = string.IsNullOrWhiteSpace(config.AuthHeaderName)
                        ? "X-Api-Key"
                        : config.AuthHeaderName!.Trim();
                    request.Headers.TryAddWithoutValidation(headerName, config.AuthSecret);
                }
                break;

            case McpAuthTypes.Hmac:
                var authorization = McpHmacSigner.BuildAuthorizationHeader(config, request.Method, signPath, body);
                if (authorization is not null)
                {
                    request.Headers.TryAddWithoutValidation("Authorization", authorization);
                }
                break;

            // case McpAuthTypes.None：本地服务直连，不带任何 Authorization 头
        }

        // 自定义请求头：与鉴权模式解耦，供企业网关透传租户等标识。
        ApplyCustomHeaders(request, config.Headers);
        ApplyCustomHeaders(request, extraHeaders);

        // 店铺凭证：仅在 tools/call 时走 HTTP 头透传，严禁进 initialize / tools/list / healthz / JSON-RPC 消息体 / 日志（规范 §2.3 安全红线）
        if (includeShopCredential)
        {
            var effectiveShopCredential = !string.IsNullOrWhiteSpace(shopCredentialOverride)
                ? shopCredentialOverride
                : config.ShopCredential;
            if (!string.IsNullOrWhiteSpace(effectiveShopCredential))
            {
                request.Headers.TryAddWithoutValidation("X-Shop-Credential", effectiveShopCredential);
            }
        }
    }

    private static void ApplyCustomHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not { Count: > 0 })
        {
            return;
        }

        foreach (var pair in headers)
        {
            var name = (pair.Key ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Mcp-Session-Id", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MCP-Protocol-Version", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Accept", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            request.Headers.TryAddWithoutValidation(name, pair.Value ?? string.Empty);
        }
    }

    private static JsonDocument ParseJsonResponse(string raw, long expectedId)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            throw new McpProtocolException(ErrorCodes.InternalError, $"响应不是合法 JSON：{Truncate(raw, 200)}");
        }

        ValidateResponse(document, expectedId);
        return document;
    }

    private static JsonDocument ParseSseResponse(string raw, long expectedId)
    {
        foreach (var line in raw.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = trimmed["data:".Length..].Trim();
            if (payload.Length == 0)
            {
                continue;
            }

            try
            {
                var document = JsonDocument.Parse(payload);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var matchedId = TryMatchResponseId(root, expectedId, out var hasId, out _);
                    var hasNullErrorId = hasId
                        && root.TryGetProperty("id", out var idEl)
                        && idEl.ValueKind == JsonValueKind.Null
                        && root.TryGetProperty("error", out var errEl)
                        && errEl.ValueKind == JsonValueKind.Object;

                    if (matchedId || !hasId || hasNullErrorId)
                    {
                        ValidateResponse(document, expectedId);
                        return document;
                    }
                }

                document.Dispose();
            }
            catch (JsonException)
            {
                // 跳过无法解析的事件帧
            }
        }

        throw new McpProtocolException(ErrorCodes.InternalError, "SSE 响应中没有匹配的 JSON-RPC 结果");
    }

    private static void ValidateResponse(JsonDocument document, long expectedId)
    {
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new McpProtocolException(ErrorCodes.InternalError, "响应根不是对象");
        }

        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code", out var codeNode) && codeNode.TryGetInt32(out var c) ? c : 0;
            var message = error.TryGetProperty("message", out var messageNode) ? messageNode.GetString() : null;
            if (code == -32002)
            {
                throw new McpStaleSessionException(code, message ?? "会话不存在或已过期");
            }
            throw new McpProtocolException(code, message ?? "未知协议错误");
        }

        if (!root.TryGetProperty("result", out _))
        {
            throw new McpProtocolException(ErrorCodes.InternalError, "响应缺少 result");
        }

        if (!TryMatchResponseId(root, expectedId, out var hasId, out var actualIdText) && hasId)
        {
            throw new McpProtocolException(ErrorCodes.InternalError,
                $"响应 id 不匹配（期望 {expectedId}，实际 {actualIdText ?? "null"}）");
        }
    }

    private static bool TryMatchResponseId(JsonElement root, long expectedId, out bool hasId, out string? actualIdText)
    {
        if (!root.TryGetProperty("id", out var idNode))
        {
            hasId = false;
            actualIdText = null;
            return false;
        }

        hasId = true;
        switch (idNode.ValueKind)
        {
            case JsonValueKind.Number when idNode.TryGetInt64(out var numId):
                actualIdText = numId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return numId == expectedId;
            case JsonValueKind.String:
                actualIdText = idNode.GetString();
                return false;
            case JsonValueKind.Null:
                actualIdText = "null";
                return false;
            default:
                actualIdText = idNode.GetRawText();
                return false;
        }
    }

    private static string ExtractContentText(JsonElement root)
    {
        var parts = new List<string>();

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("type", out var type)
                    && type.GetString() == "text"
                    && item.TryGetProperty("text", out var textNode)
                    && textNode.ValueKind == JsonValueKind.String)
                {
                    parts.Add(textNode.GetString() ?? string.Empty);
                }
            }
        }

        return string.Join("\n", parts.Where(p => p.Length > 0));
    }

    private static string? ExtractRisk(JsonElement tool)
    {
        if (tool.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (tool.TryGetProperty("x-risk", out var risk) && risk.ValueKind == JsonValueKind.String)
        {
            return risk.GetString();
        }

        return null;
    }

    private static JsonElement ParseArguments(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return JsonSerializer.SerializeToElement(new { });
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : JsonSerializer.SerializeToElement(new { });
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { });
        }
    }

    private string BuildUrl(string path)
    {
        var baseUrl = (config.Url ?? throw ApiException.Internal($"服务 {ServerId} 未配置 URL")).TrimEnd('/');
        return baseUrl + path;
    }

    private void EnsureHttpConfig()
    {
        if (!string.Equals(config.Transport, "http", StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.Internal($"服务 {ServerId} 的 transport={config.Transport}，stdio 托管启动本期未实现，仅支持 http");
        }

        if (string.IsNullOrWhiteSpace(config.Url))
        {
            throw ApiException.Internal($"服务 {ServerId} 未配置 url");
        }
    }

    private static Dictionary<string, string>? BuildCallTraceHeaders(McpCallContext? callContext)
    {
        if (callContext is null)
        {
            return null;
        }

        Dictionary<string, string>? headers = null;
        void Add(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var clean = value.Trim();
            if (clean.Contains('\r') || clean.Contains('\n')) return;
            headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            headers[name] = clean;
        }

        Add("X-Trace-Id", callContext.TraceId);
        Add("X-Agent-Key", callContext.AgentKey);
        Add("X-Conversation-Id", callContext.ConversationId);
        return headers;
    }

    private static string Truncate(string value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max] + "…");
}
