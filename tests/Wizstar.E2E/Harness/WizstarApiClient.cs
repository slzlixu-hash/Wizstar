using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wizstar.E2E.Harness;

public sealed class FlexibleStringJsonConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? string.Empty,
            JsonTokenType.Number => reader.TryGetInt64(out var l)
                ? l.ToString(CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Null => string.Empty,
            _ => throw new JsonException($"Unexpected token {reader.TokenType} when reading string."),
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}

public sealed record ApiError(int Code, string Message, string TraceId);

public sealed record ApiEnvelope<T>(bool Success, T? Data, ApiError? Error, string TraceId);

public sealed record LoginUserInfo(
    [property: JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    string Username,
    string DisplayName,
    string Role,
    string? Avatar);

public sealed record LoginResultData(string Token, string? ExpiresAt, LoginUserInfo? User);

public sealed record ApiCallResult<T>(
    HttpStatusCode StatusCode,
    bool IsSuccessStatusCode,
    ApiEnvelope<T>? Envelope,
    string RawBody)
{
    public bool IsOkEnvelope => IsSuccessStatusCode && Envelope is { Success: true };
}

public sealed record SseEventFrame(
    string EventName,
    string RawData,
    JsonElement? DataJson);

public sealed record AgentSseStreamResult(
    HttpStatusCode StatusCode,
    string? ContentType,
    IReadOnlyList<SseEventFrame> Events,
    string RawBody);

public sealed class WizstarApiClient : IDisposable
{
    public static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private string _bearerToken;

    public WizstarApiClient(string baseUrl, string? bearerToken = null, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        BaseUrl = baseUrl.TrimEnd('/');
        _bearerToken = bearerToken ?? string.Empty;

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
        _ownsHttp = true;
    }

    public string BaseUrl { get; }
    public bool HasBearerToken => !string.IsNullOrWhiteSpace(_bearerToken);

    public void SetBearerToken(string? token) => _bearerToken = token ?? string.Empty;
    public void ClearBearerToken() => _bearerToken = string.Empty;

    public Task<ApiCallResult<JsonElement>> CheckHealthAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/health", ct);

    public async Task<ApiCallResult<LoginResultData>> LoginAsync(
        string username,
        string password,
        CancellationToken ct = default)
    {
        var result = await PostAsync<LoginResultData>(
            "/api/auth/login",
            new { username, password },
            ct);

        if (result.IsOkEnvelope && !string.IsNullOrWhiteSpace(result.Envelope?.Data?.Token))
        {
            _bearerToken = result.Envelope.Data.Token;
        }

        return result;
    }

    // Agents
    public Task<ApiCallResult<JsonElement>> GetAgentsAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/agents", ct);

    public Task<ApiCallResult<JsonElement>> GetAgentAsync(string key, CancellationToken ct = default) =>
        GetAsync<JsonElement>($"/api/agents/{Uri.EscapeDataString(key)}", ct);

    public Task<ApiCallResult<JsonElement>> GetAgentMcpSlicesAsync(string agentKey, CancellationToken ct = default) =>
        GetAsync<JsonElement>($"/api/agents/{Uri.EscapeDataString(agentKey)}/mcp-slices", ct);

    public Task<ApiCallResult<JsonElement>> PutAgentMcpSliceAsync(
        string agentKey,
        string serverId,
        IReadOnlyList<string> tools,
        CancellationToken ct = default) =>
        PutAsync<JsonElement>(
            $"/api/agents/{Uri.EscapeDataString(agentKey)}/mcp-slices/{Uri.EscapeDataString(serverId)}",
            new { tools },
            ct);

    public Task<ApiCallResult<JsonElement>> DeleteAgentMcpSliceAsync(
        string agentKey,
        string serverId,
        CancellationToken ct = default) =>
        DeleteAsync<JsonElement>(
            $"/api/agents/{Uri.EscapeDataString(agentKey)}/mcp-slices/{Uri.EscapeDataString(serverId)}",
            ct);

    public Task<ApiCallResult<JsonElement>> ChatAgentAsync(string key, object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/agents/{Uri.EscapeDataString(key)}/chat", payload, ct);

    public async Task<AgentSseStreamResult> StreamChatAgentAsync(
        string key,
        object payload,
        CancellationToken ct = default)
    {
        var relative = $"api/agents/{Uri.EscapeDataString(key)}/chat";
        using var req = new HttpRequestMessage(HttpMethod.Post, relative);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(_bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        }

        var json = JsonSerializer.Serialize(payload, WireJsonOptions);
        req.Content = new StringContent(json, new UTF8Encoding(false), "application/json");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var contentType = resp.Content.Headers.ContentType?.MediaType;
        var rawBuilder = new StringBuilder();
        var events = new List<SseEventFrame>();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var currentEvent = "message";
        var dataLines = new StringBuilder();

        void FlushEvent()
        {
            if (dataLines.Length == 0)
            {
                currentEvent = "message";
                return;
            }

            var dataText = dataLines.ToString();
            JsonElement? parsed = null;
            try
            {
                using var doc = JsonDocument.Parse(dataText);
                parsed = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                parsed = null;
            }

            events.Add(new SseEventFrame(currentEvent, dataText, parsed));
            currentEvent = "message";
            dataLines.Clear();
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            rawBuilder.AppendLine(line);
            if (line.Length == 0)
            {
                FlushEvent();
                continue;
            }

            if (line.StartsWith(':'))
            {
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var piece = line[5..].TrimStart();
                if (dataLines.Length > 0)
                {
                    dataLines.Append('\n');
                }
                dataLines.Append(piece);
            }
        }

        FlushEvent();
        return new AgentSseStreamResult(resp.StatusCode, contentType, events, rawBuilder.ToString());
    }

    // Audit Logs
    public Task<ApiCallResult<JsonElement>> GetAuditLogsAsync(string? queryString = null, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(queryString)
            ? "/api/audit/logs"
            : $"/api/audit/logs?{queryString.TrimStart('?')}";
        return GetAsync<JsonElement>(path, ct);
    }

    // LLM Runtime Settings
    public Task<ApiCallResult<JsonElement>> GetLlmSettingsAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/llm/settings", ct);

    public Task<ApiCallResult<JsonElement>> CreateLlmProviderAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/llm/providers", payload, ct);

    public Task<ApiCallResult<JsonElement>> UpdateLlmProviderAsync(string code, object payload, CancellationToken ct = default) =>
        PutAsync<JsonElement>($"/api/llm/providers/{Uri.EscapeDataString(code)}", payload, ct);

    public Task<ApiCallResult<JsonElement>> DeleteLlmProviderAsync(string code, CancellationToken ct = default) =>
        DeleteAsync<JsonElement>($"/api/llm/providers/{Uri.EscapeDataString(code)}", ct);

    public Task<ApiCallResult<JsonElement>> SetDefaultLlmModelAsync(object payload, CancellationToken ct = default) =>
        PutAsync<JsonElement>("/api/llm/default-model", payload, ct);

    public Task<ApiCallResult<JsonElement>> UpdateLlmBindingsAsync(object payload, CancellationToken ct = default) =>
        PutAsync<JsonElement>("/api/llm/bindings", payload, ct);

    // Business Shops
    public Task<ApiCallResult<JsonElement>> ListShopsAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/business/shops", ct);

    public Task<ApiCallResult<JsonElement>> ListShopsAsync(string? keyword, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(keyword)
            ? "/api/business/shops"
            : $"/api/business/shops?keyword={Uri.EscapeDataString(keyword.Trim())}";
        return GetAsync<JsonElement>(path, ct);
    }

    public Task<ApiCallResult<JsonElement>> CreateShopAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/shops", payload, ct);

    public Task<ApiCallResult<JsonElement>> UpdateShopAsync(string shopId, object payload, CancellationToken ct = default) =>
        PutAsync<JsonElement>($"/api/business/shops/{Uri.EscapeDataString(shopId)}", payload, ct);

    public Task<ApiCallResult<JsonElement>> DeleteShopAsync(string shopId, CancellationToken ct = default) =>
        DeleteAsync<JsonElement>($"/api/business/shops/{Uri.EscapeDataString(shopId)}", ct);

    public Task<ApiCallResult<JsonElement>> VerifyShopAsync(string shopId, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/shops/{Uri.EscapeDataString(shopId)}/verify", new { }, ct);

    // Selection Candidates & Sourcing
    public Task<ApiCallResult<JsonElement>> ListSelectionCandidatesAsync(string? queryString = null, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(queryString)
            ? "/api/business/selection-candidates"
            : $"/api/business/selection-candidates?{queryString.TrimStart('?')}";
        return GetAsync<JsonElement>(path, ct);
    }

    public Task<ApiCallResult<JsonElement>> PromoteSelectionCandidateAsync(long candidateId, object? payload = null, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/promote", payload ?? new { }, ct);

    public Task<ApiCallResult<JsonElement>> BatchAiReviewAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/selection-candidates/batch-ai-review", payload, ct);

    public Task<ApiCallResult<JsonElement>> BatchSourceAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/sourcing/batch-source", payload, ct);

    public Task<ApiCallResult<JsonElement>> GetSelectionCandidateDetailAsync(long candidateId, CancellationToken ct = default) =>
        GetAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/detail", ct);

    public Task<ApiCallResult<JsonElement>> ImportCandidateUrlsAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/selection-candidates/import-urls", payload, ct);

    public Task<ApiCallResult<JsonElement>> UpdateCandidateStatusAsync(long candidateId, object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/status", payload, ct);

    public Task<ApiCallResult<JsonElement>> BatchUpdateCandidateStatusAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/selection-candidates/batch-status", payload, ct);

    public Task<ApiCallResult<JsonElement>> RejectCandidateAsync(long candidateId, object? payload = null, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/reject", payload ?? new { }, ct);

    public Task<ApiCallResult<JsonElement>> AddCandidateSupplierAsync(long candidateId, object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/suppliers", payload, ct);

    public Task<ApiCallResult<JsonElement>> SelectCandidateSupplierAsync(long candidateId, long quoteId, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/suppliers/{quoteId}/select", new { }, ct);

    public Task<ApiCallResult<JsonElement>> DeleteCandidateSupplierAsync(long candidateId, long quoteId, CancellationToken ct = default) =>
        DeleteAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/suppliers/{quoteId}", ct);

    public Task<ApiCallResult<JsonElement>> AddCandidateMarketPriceAsync(long candidateId, object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/market-prices", payload, ct);

    public Task<ApiCallResult<JsonElement>> DeleteCandidateMarketPriceAsync(long candidateId, long priceId, CancellationToken ct = default) =>
        DeleteAsync<JsonElement>($"/api/business/selection-candidates/{candidateId}/market-prices/{priceId}", ct);

    public Task<ApiCallResult<JsonElement>> GetSourcingProvidersAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/business/sourcing/providers", ct);

    public Task<ApiCallResult<JsonElement>> SearchSuppliersAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/sourcing/search-suppliers", payload, ct);

    public Task<ApiCallResult<JsonElement>> CreateProductTaskAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/products", payload, ct);

    public Task<ApiCallResult<JsonElement>> CreateProductAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/products", payload, ct);

    public Task<ApiCallResult<JsonElement>> ListProductsAsync(string? queryString = null, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(queryString)
            ? "/api/business/products"
            : $"/api/business/products?{queryString.TrimStart('?')}";
        return GetAsync<JsonElement>(path, ct);
    }

    public Task<ApiCallResult<JsonElement>> InternalCheckCandidateTitlesAsync(
        object payload,
        string? internalHeaderValue = "1",
        CancellationToken ct = default)
    {
        var headers = internalHeaderValue is null
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Wizstar-Internal"] = internalHeaderValue };
        return SendAsync<JsonElement>(HttpMethod.Post, "/api/internal/candidates/check", payload, headers, ct);
    }

    public Task<ApiCallResult<JsonElement>> InternalIngestCandidatesAsync(
        object payload,
        string? internalHeaderValue = "1",
        CancellationToken ct = default)
    {
        var headers = internalHeaderValue is null
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Wizstar-Internal"] = internalHeaderValue };
        return SendAsync<JsonElement>(HttpMethod.Post, "/api/internal/candidates/ingest", payload, headers, ct);
    }

    // Studio
    public Task<ApiCallResult<JsonElement>> ListStudioProjectsAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/business/studio/projects", ct);

    public Task<ApiCallResult<JsonElement>> GetStudioProjectMediaAsync(long projectId, CancellationToken ct = default) =>
        GetAsync<JsonElement>($"/api/business/studio/projects/{projectId}/media", ct);

    public Task<ApiCallResult<JsonElement>> Collect1688ForProjectAsync(long projectId, object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/studio/projects/{projectId}/collect-1688", payload, ct);

    public async Task<(HttpStatusCode StatusCode, string? ContentType, byte[] Body)> DownloadStudioMediaFileAsync(
        long mediaId,
        CancellationToken ct = default)
    {
        using var req = BuildRequest(HttpMethod.Get, $"/api/business/studio/media/{mediaId}/file", null);
        using var resp = await _http.SendAsync(req, ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return (resp.StatusCode, resp.Content.Headers.ContentType?.MediaType, bytes);
    }

    public Task<ApiCallResult<JsonElement>> UpdateStudioMediaAsync(long mediaId, object payload, CancellationToken ct = default) =>
        PutAsync<JsonElement>($"/api/business/studio/media/{mediaId}", payload, ct);

    public Task<ApiCallResult<JsonElement>> DeleteStudioMediaAsync(long mediaId, CancellationToken ct = default) =>
        DeleteAsync<JsonElement>($"/api/business/studio/media/{mediaId}", ct);

    // Listings
    public Task<ApiCallResult<JsonElement>> ListListingsAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/business/listings", ct);

    public Task<ApiCallResult<JsonElement>> ListListingsAsync(string? queryString, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(queryString)
            ? "/api/business/listings"
            : $"/api/business/listings?{queryString.TrimStart('?')}";
        return GetAsync<JsonElement>(path, ct);
    }

    public Task<ApiCallResult<JsonElement>> CreateDraftListingAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/business/listings/draft", payload, ct);

    public Task<ApiCallResult<JsonElement>> SyncListingAsync(long listingId, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/business/listings/{listingId}/sync", new { }, ct);

    // MCP
    public Task<ApiCallResult<JsonElement>> ListMcpServersAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/mcp/servers", ct);

    public Task<ApiCallResult<JsonElement>> ProbeMcpServerAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/mcp/probe", payload, ct);

    public Task<ApiCallResult<JsonElement>> ProbeMcpServerAsync(
        string serverId,
        string url,
        string? authType = null,
        string? authKeyId = null,
        string? authSecret = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        return PostAsync<JsonElement>("/api/mcp/probe", new { id = serverId, url, authType, authKeyId, authSecret }, ct);
    }

    public Task<ApiCallResult<JsonElement>> HandshakeMcpServerAsync(string serverId, CancellationToken ct = default) =>
        PostAsync<JsonElement>($"/api/mcp/servers/{Uri.EscapeDataString(serverId)}/handshake", new { }, ct);

    public Task<ApiCallResult<JsonElement>> ReconnectMcpServerAsync(string serverId, CancellationToken ct = default) =>
        HandshakeMcpServerAsync(serverId, ct);

    public Task<ApiCallResult<JsonElement>> ListMcpToolsAsync(CancellationToken ct = default) =>
        GetAsync<JsonElement>("/api/mcp/tools", ct);

    public Task<ApiCallResult<JsonElement>> CallMcpToolAsync(object payload, CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/mcp/tools/call", payload, ct);

    public Task<ApiCallResult<JsonElement>> ReconcileMcpAsync(CancellationToken ct = default) =>
        PostAsync<JsonElement>("/api/mcp/reconcile", new { }, ct);

    // Generic verbs
    public Task<ApiCallResult<T>> GetAsync<T>(string path, CancellationToken ct = default) =>
        SendAsync<T>(HttpMethod.Get, path, null, null, ct);

    public Task<ApiCallResult<T>> PostAsync<T>(string path, object? payload = null, CancellationToken ct = default) =>
        SendAsync<T>(HttpMethod.Post, path, payload, null, ct);

    public Task<ApiCallResult<T>> PutAsync<T>(string path, object? payload = null, CancellationToken ct = default) =>
        SendAsync<T>(HttpMethod.Put, path, payload, null, ct);

    public Task<ApiCallResult<T>> DeleteAsync<T>(string path, CancellationToken ct = default) =>
        SendAsync<T>(HttpMethod.Delete, path, null, null, ct);

    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string path,
        object? payload,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var relative = path.StartsWith('/') ? path[1..] : path;
        var req = new HttpRequestMessage(method, relative);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(_bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        }

        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }

        if (payload is not null && method != HttpMethod.Get && method != HttpMethod.Delete)
        {
            var json = JsonSerializer.Serialize(payload, WireJsonOptions);
            req.Content = new StringContent(json, new UTF8Encoding(false), "application/json");
        }

        return req;
    }

    private async Task<ApiCallResult<T>> SendAsync<T>(
        HttpMethod method,
        string path,
        object? payload,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        using var req = BuildRequest(method, path, payload, extraHeaders);
        using var resp = await _http.SendAsync(req, ct);
        var rawBody = await resp.Content.ReadAsStringAsync(ct);

        ApiEnvelope<T>? envelope = null;
        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                envelope = JsonSerializer.Deserialize<ApiEnvelope<T>>(rawBody, WireJsonOptions);
            }
            catch (JsonException)
            {
                envelope = null;
            }
        }

        return new ApiCallResult<T>(resp.StatusCode, resp.IsSuccessStatusCode, envelope, rawBody);
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
