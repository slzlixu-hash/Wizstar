using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Wizstar.E2E.Harness;

public sealed record MockWizstarApiOptions
{
    public int MaxResultChars { get; init; } = 16000;
    public string? McpCompassBaseUrl { get; init; }
    public string? Mcp1688BaseUrl { get; init; }
    public string? McpWxShopBaseUrl { get; init; }
    public string? WxShopHmacKeyId { get; init; }
    public string? WxShopHmacSecret { get; init; }
    public string? SeedApiKeyFilePath { get; init; }
    public int KeepLastToolTurns { get; init; } = 2;
}

public sealed record RecordedLlmCompletionRequest(
    int TurnIndex,
    JsonArray Messages,
    DateTimeOffset TimestampUtc);

public sealed partial class MockWizstarApiContractServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] PriorityArrayKeys =
    [
        "items", "rows", "top", "offers", "products", "results", "list",
        "records", "entries", "matches", "specialists", "rankResults", "data"
    ];

    private static readonly string[] ValidAgents = ["commander", "scout", "sourcing", "creative", "publisher", "analyst", "fulfillment", "service", "listing"];
    private static readonly string[] ListedAgents = ["commander", "scout", "sourcing", "creative", "publisher", "analyst", "fulfillment", "service"];
    private static readonly string[] AllowedToolsList = ["builtin.query_result", "Api-CandidatePool.query_candidates", "Api-Sourcing.batch_source_and_margin", "Api-Review.batch_ai_review"];
    private static readonly string[] AndSeparator = ["&&"];
    private static readonly string[] CredentialErrorMarkers =
    [
        "43011", "40013", "40125", "40164", "40001", "41001", "42001", "45035", "61004", "61005",
        "UPSTREAM_CREDENTIAL", "AppID", "AppSecret"
    ];

    private readonly WebApplication _app;
    private readonly MockWizstarApiOptions _options;
    private readonly ConcurrentDictionary<string, SpillEntry> _spills = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, CandidateRecord> _candidates = new();
    private readonly ConcurrentDictionary<long, List<SupplierQuoteRecord>> _quotes = new();
    private readonly ConcurrentDictionary<long, List<int>> _marketPrices = new();
    private readonly ConcurrentDictionary<string, List<JsonObject>> _conversations = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<JsonObject> _auditLogs = new();
    private readonly ConcurrentQueue<RecordedLlmCompletionRequest> _llmRequests = new();
    private readonly ConcurrentDictionary<string, StoreRecord> _stores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, StudioProjectRecord> _projects = new();
    private readonly ConcurrentDictionary<long, StudioMediaRecord> _media = new();
    private readonly ConcurrentDictionary<long, ListingRecord> _listings = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, List<string>>> _agentMcpSlices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpServerRecord> _mcpServers = new(StringComparer.Ordinal);
    private long _candidateSeq = 100;
    private long _quoteSeq = 500;
    private long _projectSeq = 10;
    private long _mediaSeq = 100;
    private long _listingSeq = 200;
    private long _auditSeq = 1;
    private int _spillSeq;
    private int _llmTurnSeq;

    public int? FailAiReviewBatchIndex { get; set; }
    public int ConfiguredMaxResultChars { get; set; }
    public string? McpCompassBaseUrl { get; set; }
    public string? Mcp1688BaseUrl { get; set; }
    public string? McpWxShopBaseUrl { get; set; }
    public string? WxShopHmacKeyId { get; set; }
    public string? WxShopHmacSecret { get; set; }

    private MockWizstarApiContractServer(WebApplication app, MockWizstarApiOptions options)
    {
        _app = app;
        _options = options;
        ConfiguredMaxResultChars = options.MaxResultChars;
        McpCompassBaseUrl = options.McpCompassBaseUrl;
        Mcp1688BaseUrl = options.Mcp1688BaseUrl;
        McpWxShopBaseUrl = options.McpWxShopBaseUrl;
        WxShopHmacKeyId = options.WxShopHmacKeyId;
        WxShopHmacSecret = options.WxShopHmacSecret;
        SeedInitialPlatformState();
    }

    public void SetMcpServerState(string serverId, string status)
    {
        if (_mcpServers.TryGetValue(serverId, out var rec))
        {
            rec.Status = status;
        }
    }

    public string BaseUrl { get; private set; } = string.Empty;
    public IReadOnlyList<RecordedLlmCompletionRequest> LlmRequests => _llmRequests.ToArray();

    public void ClearLlmRequests()
    {
        while (_llmRequests.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _llmTurnSeq, 0);
    }

    public static async Task<MockWizstarApiContractServer> StartAsync(
        MockWizstarApiOptions? options = null,
        CancellationToken ct = default)
    {
        var opts = options ?? new MockWizstarApiOptions();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        var instance = new MockWizstarApiContractServer(app, opts);

        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? string.Empty;
            if (path.StartsWith("/api/", StringComparison.Ordinal) &&
                path is not ("/api/health" or "/api/auth/login") &&
                !path.StartsWith("/api/internal/", StringComparison.Ordinal))
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                if (auth != "Bearer wz1.harness.token")
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.Headers.WWWAuthenticate = "Bearer";
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        success = false,
                        data = (object?)null,
                        error = new { code = 41001, message = "Unauthorized", traceId = ctx.TraceIdentifier },
                        traceId = ctx.TraceIdentifier,
                    });
                    return;
                }
            }
            await next();
        });

        app.MapGet("/api/health", (HttpContext ctx) => Results.Ok(new
        {
            success = true,
            data = new { status = "ok", version = "harness-1.0", chatMode = "live", agents = 6 },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        }));

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var user = doc.RootElement.TryGetProperty("username", out var u) ? u.GetString() : null;
            var pass = doc.RootElement.TryGetProperty("password", out var p) ? p.GetString() : null;
            if (user != "admin" || pass != "admin123")
            {
                return Results.Json(new
                {
                    success = false,
                    data = (object?)null,
                    error = new { code = 41001, message = "Invalid credentials", traceId = ctx.TraceIdentifier },
                    traceId = ctx.TraceIdentifier,
                }, statusCode: 401);
            }

            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    token = "wz1.harness.token",
                    expiresAt = DateTimeOffset.UtcNow.AddHours(8).ToString("O"),
                    user = new { id = "u1", username = "admin", displayName = "管理员", role = "admin", avatar = (string?)null },
                },
                error = (object?)null,
                traceId = ctx.TraceIdentifier,
            });
        });

        app.MapGet("/api/llm/settings", (HttpContext ctx) => Results.Ok(new
        {
            success = true,
            data = new
            {
                chatMode = "live",
                maxResultChars = ContractValidators.NormalizeMaxResultChars(instance.ConfiguredMaxResultChars),
                providers = new[] { new { code = "deepseek", name = "DeepSeek", enabled = true } },
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        }));

        app.MapGet("/api/agents", (HttpContext ctx) =>
        {
            var items = ListedAgents.Select(k => new
            {
                key = k,
                displayName = k,
                enabled = true,
                allowedTools = GetAgentAllowedTools(k),
            });
            return Results.Ok(new { success = true, data = items, error = (object?)null, traceId = ctx.TraceIdentifier });
        });

        app.MapGet("/api/agents/{key}", (string key, HttpContext ctx) =>
        {
            if (!ValidAgents.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                return ValidationError(ctx, $"Unknown agent '{key}'.");
            }
            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    key,
                    displayName = key,
                    enabled = true,
                    allowedTools = GetAgentAllowedTools(key),
                },
                error = (object?)null,
                traceId = ctx.TraceIdentifier,
            });
        });

        app.MapGet("/api/agents/{key}/mcp-slices", (string key, HttpContext ctx) => instance.HandleGetAgentMcpSlices(key, ctx));
        app.MapPut("/api/agents/{key}/mcp-slices/{serverId}", async ctx =>
        {
            var key = ctx.Request.RouteValues["key"]?.ToString() ?? string.Empty;
            var serverId = ctx.Request.RouteValues["serverId"]?.ToString() ?? string.Empty;
            await (await instance.HandlePutAgentMcpSliceAsync(key, serverId, ctx)).ExecuteAsync(ctx);
        });
        app.MapDelete("/api/agents/{key}/mcp-slices/{serverId}", (string key, string serverId, HttpContext ctx) =>
            instance.HandleDeleteAgentMcpSlice(key, serverId, ctx));

        app.MapGet("/api/mcp/servers", (HttpContext ctx) => instance.HandleListMcpServers(ctx));
        app.MapGet("/api/mcp/tools", (HttpContext ctx) => instance.HandleListMcpTools(ctx));
        app.MapPost("/api/mcp/servers/{id}/handshake", async ctx =>
        {
            var id = ctx.Request.RouteValues["id"]?.ToString() ?? string.Empty;
            await (await instance.HandleHandshakeMcpServerAsync(id, ctx)).ExecuteAsync(ctx);
        });
        app.MapPost("/api/mcp/probe", async ctx => await (await HandleProbeMcpServerAsync(ctx)).ExecuteAsync(ctx));

        app.MapGet("/api/audit/logs", (HttpContext ctx) =>
        {
            var agent = ctx.Request.Query["agent"].FirstOrDefault();
            var limit = int.TryParse(ctx.Request.Query["limit"].FirstOrDefault(), out var l) ? Math.Clamp(l, 1, 500) : 100;
            var rows = instance._auditLogs
                .Reverse()
                .Where(r => string.IsNullOrWhiteSpace(agent) || string.Equals(r["agentKey"]?.GetValue<string>(), agent, StringComparison.OrdinalIgnoreCase))
                .Take(limit)
                .ToList();
            return Results.Ok(new { success = true, data = rows, error = (object?)null, traceId = ctx.TraceIdentifier });
        });

        // Opaque-box Spill & query_result contract endpoints
        app.MapPost("/api/harness/spill-tool", async ctx => await (await instance.HandleSpillToolAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/harness/query-result", async ctx => await (await instance.HandleQueryResultAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/harness/candidate-pool/query", async ctx => await (await instance.HandleCandidatePoolQueryAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/harness/agents/{key}/multi-turn-fold-run", async ctx =>
        {
            var key = ctx.Request.RouteValues["key"]?.ToString() ?? string.Empty;
            await (await instance.HandleMultiTurnFoldRunAsync(key, ctx)).ExecuteAsync(ctx);
        });
        app.MapPost("/v1/chat/completions", async ctx => await (await instance.HandleMockLlmCompletionAsync(ctx)).ExecuteAsync(ctx));

        // Internal ingest
        app.MapPost("/api/internal/candidates/check", async ctx => await (await instance.HandleInternalCheckAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/internal/candidates/ingest", async ctx => await (await instance.HandleInternalIngestAsync(ctx)).ExecuteAsync(ctx));

        // Business candidate & sourcing & AI review endpoints
        app.MapGet("/api/business/selection-candidates", async ctx => await (await instance.HandleListCandidatesAsync(ctx)).ExecuteAsync(ctx));
        app.MapGet("/api/business/selection-candidates/{id:long}/detail", async ctx =>
        {
            var id = long.Parse(ctx.Request.RouteValues["id"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleCandidateDetailAsync(id, ctx)).ExecuteAsync(ctx);
        });
        app.MapPost("/api/business/selection-candidates/import-urls", async ctx => await (await instance.HandleImportUrlsAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/business/selection-candidates/{id:long}/suppliers", async ctx =>
        {
            var id = long.Parse(ctx.Request.RouteValues["id"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleAddSupplierAsync(id, ctx)).ExecuteAsync(ctx);
        });
        app.MapPost("/api/business/selection-candidates/{id:long}/suppliers/{quoteId:long}/select", async ctx =>
        {
            var id = long.Parse(ctx.Request.RouteValues["id"]!.ToString()!, CultureInfo.InvariantCulture);
            var quoteId = long.Parse(ctx.Request.RouteValues["quoteId"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleSelectSupplierAsync(id, quoteId, ctx)).ExecuteAsync(ctx);
        });
        app.MapPost("/api/business/selection-candidates/{id:long}/market-prices", async ctx =>
        {
            var id = long.Parse(ctx.Request.RouteValues["id"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleAddMarketPriceAsync(id, ctx)).ExecuteAsync(ctx);
        });
        app.MapPost("/api/business/sourcing/batch-source", async ctx => await (await instance.HandleBatchSourceAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/business/selection-candidates/batch-ai-review", async ctx => await (await instance.HandleBatchAiReviewAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/business/selection-candidates/{id:long}/promote", async ctx =>
        {
            var id = long.Parse(ctx.Request.RouteValues["id"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandlePromoteCandidateAsync(id, ctx)).ExecuteAsync(ctx);
        });

        // Business stores (F12)
        app.MapGet("/api/business/shops", (HttpContext ctx) => instance.HandleListShops(ctx));
        app.MapPost("/api/business/shops", async ctx => await (await instance.HandleCreateShopAsync(ctx)).ExecuteAsync(ctx));
        app.MapPut("/api/business/shops/{shopId}", async ctx =>
        {
            var shopId = ctx.Request.RouteValues["shopId"]?.ToString() ?? string.Empty;
            await (await instance.HandleUpdateShopAsync(shopId, ctx)).ExecuteAsync(ctx);
        });
        app.MapDelete("/api/business/shops/{shopId}", (string shopId, HttpContext ctx) => instance.HandleDeleteShop(shopId, ctx));
        app.MapPost("/api/business/shops/{shopId}/verify", async ctx =>
        {
            var shopId = ctx.Request.RouteValues["shopId"]?.ToString() ?? string.Empty;
            await (await instance.HandleVerifyShopAsync(shopId, ctx)).ExecuteAsync(ctx);
        });

        // Business products & Studio & Listings (F13)
        app.MapGet("/api/business/products", (HttpContext ctx) => instance.HandleListProducts(ctx));
        app.MapPost("/api/business/products", async ctx => await (await instance.HandleCreateProductAsync(ctx)).ExecuteAsync(ctx));

        app.MapGet("/api/business/studio/projects", (HttpContext ctx) => instance.HandleListStudioProjects(ctx));
        app.MapGet("/api/business/studio/projects/{projectId:long}/media", (long projectId, HttpContext ctx) =>
            instance.HandleGetStudioProjectMedia(projectId, ctx));
        app.MapPost("/api/business/studio/projects/{projectId:long}/collect-1688", async ctx =>
        {
            var projectId = long.Parse(ctx.Request.RouteValues["projectId"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleStudioCollect1688Async(projectId, ctx)).ExecuteAsync(ctx);
        });
        app.MapGet("/api/business/studio/media/{mediaId:long}/file", (long mediaId, HttpContext ctx) =>
            instance.HandleDownloadStudioMediaFile(mediaId, ctx));
        app.MapPut("/api/business/studio/media/{mediaId:long}", async ctx =>
        {
            var mediaId = long.Parse(ctx.Request.RouteValues["mediaId"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleUpdateStudioMediaAsync(mediaId, ctx)).ExecuteAsync(ctx);
        });
        app.MapDelete("/api/business/studio/media/{mediaId:long}", (long mediaId, HttpContext ctx) =>
            instance.HandleDeleteStudioMedia(mediaId, ctx));

        app.MapGet("/api/business/listings", (HttpContext ctx) => instance.HandleListListings(ctx));
        app.MapPost("/api/business/listings/draft", async ctx => await (await instance.HandleCreateDraftListingAsync(ctx)).ExecuteAsync(ctx));
        app.MapPost("/api/business/listings/{listingId:long}/sync", async ctx =>
        {
            var listingId = long.Parse(ctx.Request.RouteValues["listingId"]!.ToString()!, CultureInfo.InvariantCulture);
            await (await instance.HandleSyncListingAsync(listingId, ctx)).ExecuteAsync(ctx);
        });

        // Agent chat JSON & SSE
        app.MapPost("/api/agents/{key}/chat", async ctx =>
        {
            var key = ctx.Request.RouteValues["key"]?.ToString() ?? string.Empty;
            await (await instance.HandleAgentChatAsync(key, ctx)).ExecuteAsync(ctx);
        });

        await app.StartAsync(ct);
        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();
        instance.BaseUrl = (addresses?.Addresses.FirstOrDefault() ?? throw new InvalidOperationException("Failed to bind port.")).TrimEnd('/');
        return instance;
    }

    private async Task<IResult> HandleSpillToolAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx);
        var toolName = body?["toolName"]?.GetValue<string>() ?? "mock_tool";
        var rawPayload = body?["rawPayload"]?.GetValue<string>() ?? string.Empty;
        var ttlSeconds = body?["ttlSeconds"]?.GetValue<int>() ?? 1800;
        var overrideBudget = body?["maxResultChars"]?.GetValue<int?>();
        var budget = ContractValidators.NormalizeMaxResultChars(overrideBudget ?? ConfiguredMaxResultChars);

        var (spilled, resultRef, outputText) = MaybeSpill(toolName, rawPayload, budget, ttlSeconds);
        RecordAudit("scout", toolName, rawPayload, status: "executed", riskLevel: "read");

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                spilled,
                resultRef,
                budget,
                outputText,
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleQueryResultAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var refId = (body["ref"] ?? body["resultRef"])?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(refId))
        {
            return Results.Ok(new { success = true, data = WrapToolEnvelope(false, null, 40001, "Missing required 'ref' parameter.", retryable: false), error = (object?)null, traceId = ctx.TraceIdentifier });
        }

        if (!_spills.TryGetValue(refId, out var entry) || entry.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            if (entry is not null)
            {
                _spills.TryRemove(refId, out _);
            }
            return Results.Ok(new { success = true, data = WrapToolEnvelope(false, null, 40001, $"Result reference '{refId}' not found or expired.", retryable: false), error = (object?)null, traceId = ctx.TraceIdentifier });
        }

        var keyword = body["keyword"]?.GetValue<string>();
        var sortBy = body["sortBy"]?.GetValue<string>();
        var sortDir = body["sortDir"]?.GetValue<string>() ?? "asc";
        var offset = Math.Max(0, body["offset"]?.GetValue<int?>() ?? 0);
        var rawLimit = body["limit"]?.GetValue<int?>() ?? 20;
        var limit = rawLimit <= 0 ? 20 : Math.Clamp(rawLimit, 1, 200);
        var formatRaw = (body["format"]?.GetValue<string>() ?? "json").Trim().ToLowerInvariant();
        var format = formatRaw == "md" ? "markdown" : formatRaw;
        var budget = ContractValidators.NormalizeMaxResultChars(body["maxResultChars"]?.GetValue<int?>() ?? ConfiguredMaxResultChars);

        IEnumerable<JsonNode> filtered = entry.Items;
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            filtered = filtered.Where(item => MatchesKeyword(item, kw));
        }

        if (body.TryGetPropertyValue("filter", out var filterNode) && filterNode is not null)
        {
            filtered = ApplyFilter(filtered, filterNode);
        }

        var matchedList = filtered.ToList();
        if (!string.IsNullOrWhiteSpace(sortBy))
        {
            var desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
            matchedList = SortItems(matchedList, sortBy.Trim(), desc);
        }

        var totalMatched = matchedList.Count;
        var pageItems = matchedList.Skip(offset).Take(limit).Select(x => x.DeepClone()).ToList();
        var hasMore = offset + pageItems.Count < totalMatched;

        JsonObject dataObj;
        if (format == "json")
        {
            dataObj = BuildQueryJsonData(refId, entry.Items.Count, totalMatched, offset, limit, hasMore, pageItems, truncatedAtBoundary: false);
            var env = WrapToolEnvelope(true, dataObj);
            if (env.ToJsonString(JsonOpts).Length > budget)
            {
                while (pageItems.Count > 0)
                {
                    pageItems.RemoveAt(pageItems.Count - 1);
                    dataObj = BuildQueryJsonData(refId, entry.Items.Count, totalMatched, offset, limit, hasMore: true, pageItems, truncatedAtBoundary: true);
                    env = WrapToolEnvelope(true, dataObj);
                    if (env.ToJsonString(JsonOpts).Length <= budget)
                    {
                        break;
                    }
                }
            }
            return Results.Ok(new { success = true, data = env, error = (object?)null, traceId = ctx.TraceIdentifier });
        }

        var columns = ExtractColumns(pageItems);
        var table = format == "markdown"
            ? BuildMarkdown(columns, pageItems)
            : BuildTsv(columns, pageItems);
        dataObj = new JsonObject
        {
            ["resultRef"] = refId,
            ["totalItems"] = entry.Items.Count,
            ["totalMatched"] = totalMatched,
            ["offset"] = offset,
            ["limit"] = limit,
            ["hasMore"] = hasMore,
            ["format"] = format,
            ["columns"] = new JsonArray(columns.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["table"] = table,
        };
        return Results.Ok(new { success = true, data = WrapToolEnvelope(true, dataObj), error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleCandidatePoolQueryAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var taskId = body["taskId"]?.GetValue<string>();
        var status = body["status"]?.GetValue<string>();
        var keyword = body["keyword"]?.GetValue<string>();
        var priceMinCents = body["priceMinCents"]?.GetValue<int?>();
        var priceMaxCents = body["priceMaxCents"]?.GetValue<int?>();
        var minMarginRate = body["minMarginRate"]?.GetValue<double?>();
        var hasSupplier = body["hasSupplier"]?.GetValue<bool?>();
        var sortBy = body["sortBy"]?.GetValue<string>() ?? "rank";
        var sortDir = body["sortDir"]?.GetValue<string>() ?? "asc";
        var offset = Math.Max(0, body["offset"]?.GetValue<int?>() ?? 0);
        var limit = Math.Clamp(body["limit"]?.GetValue<int?>() ?? 20, 1, 200);
        var formatRaw = (body["format"]?.GetValue<string>() ?? "markdown").Trim().ToLowerInvariant();
        var format = formatRaw == "md" ? "markdown" : formatRaw;

        if (priceMinCents.HasValue && priceMaxCents.HasValue && priceMinCents > priceMaxCents)
        {
            return Results.Ok(new { success = true, data = WrapToolEnvelope(false, null, 40001, "priceMinCents cannot exceed priceMaxCents.", retryable: false), error = (object?)null, traceId = ctx.TraceIdentifier });
        }

        var all = _candidates.Values.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(taskId))
            all = all.Where(c => string.Equals(c.TaskId, taskId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(status) && !status.Equals("all", StringComparison.OrdinalIgnoreCase))
            all = all.Where(c => string.Equals(c.Status, status.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(keyword))
            all = all.Where(c => c.Title.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase));
        if (priceMinCents.HasValue)
            all = all.Where(c => c.PriceSuggestedCents >= priceMinCents.Value);
        if (priceMaxCents.HasValue)
            all = all.Where(c => c.PriceSuggestedCents <= priceMaxCents.Value);

        var projected = all.Select(c =>
        {
            var quotes = _quotes.GetValueOrDefault(c.Id) ?? [];
            var selected = quotes.FirstOrDefault(q => q.IsSelected) ?? quotes.OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents).FirstOrDefault();
            var mPrices = _marketPrices.GetValueOrDefault(c.Id) ?? [];
            var margin = selected is not null
                ? ContractValidators.ComputeExpectedMargin(mPrices, c.PriceSuggestedCents, new SupplierQuoteSpec(selected.UnitPriceCents, selected.ShippingFeeCents))
                : ContractValidators.ComputeExpectedMargin(mPrices, c.PriceSuggestedCents, null);
            return (Candidate: c, SelectedQuote: selected, Margin: margin, HasSupplier: quotes.Count > 0);
        }).ToList();

        if (hasSupplier.HasValue)
            projected = projected.Where(p => p.HasSupplier == hasSupplier.Value).ToList();
        if (minMarginRate.HasValue)
            projected = projected.Where(p => p.Margin.GrossMarginRate >= minMarginRate.Value).ToList();

        var desc = sortDir.Equals("desc", StringComparison.OrdinalIgnoreCase);
        projected = sortBy.ToLowerInvariant() switch
        {
            "margin" => (desc ? projected.OrderByDescending(p => p.Margin.GrossMarginRate) : projected.OrderBy(p => p.Margin.GrossMarginRate)).ToList(),
            "orders" => (desc ? projected.OrderByDescending(p => p.Candidate.Orders) : projected.OrderBy(p => p.Candidate.Orders)).ToList(),
            "price" => (desc ? projected.OrderByDescending(p => p.Candidate.PriceSuggestedCents) : projected.OrderBy(p => p.Candidate.PriceSuggestedCents)).ToList(),
            _ => (desc ? projected.OrderByDescending(p => p.Candidate.BestRank) : projected.OrderBy(p => p.Candidate.BestRank)).ToList(),
        };

        var totalMatched = projected.Count;
        var page = projected.Skip(offset).Take(limit).ToList();
        var hasMore = offset + page.Count < totalMatched;

        var statusCounts = new JsonObject();
        foreach (var g in projected.GroupBy(p => p.Candidate.Status))
        {
            statusCounts[g.Key] = g.Count();
        }

        var summary = new JsonObject
        {
            ["totalMatched"] = totalMatched,
            ["withSupplierCount"] = projected.Count(p => p.HasSupplier),
            ["meetsMarginCount"] = projected.Count(p => p.Margin.MeetsTargetMargin),
            ["avgMarginRate"] = projected.Count > 0 ? Math.Round(projected.Average(p => p.Margin.GrossMarginRate), 4) : 0d,
            ["statusCounts"] = statusCounts,
            ["aiReviewStatusSupported"] = true,
        };

        var data = new JsonObject
        {
            ["totalMatched"] = totalMatched,
            ["offset"] = offset,
            ["limit"] = limit,
            ["hasMore"] = hasMore,
            ["format"] = format,
            ["summary"] = summary,
        };

        if (format == "json")
        {
            var itemsArr = new JsonArray();
            foreach (var p in page)
            {
                itemsArr.Add(new JsonObject
                {
                    ["id"] = p.Candidate.Id,
                    ["taskId"] = p.Candidate.TaskId,
                    ["title"] = p.Candidate.Title,
                    ["status"] = p.Candidate.Status,
                    ["bestRank"] = p.Candidate.BestRank,
                    ["appliedRetailCents"] = p.Margin.AppliedRetailCents,
                    ["totalCostCents"] = p.Margin.TotalCostCents,
                    ["grossProfitCents"] = p.Margin.GrossProfitCents,
                    ["grossMarginRate"] = p.Margin.GrossMarginRate,
                    ["maxAcceptablePurchaseCents"] = p.Margin.MaxAcceptablePurchaseCents,
                    ["meetsTargetMargin"] = p.Margin.MeetsTargetMargin,
                });
            }
            data["items"] = itemsArr;
        }
        else if (format == "markdown")
        {
            var sb = new StringBuilder();
            sb.AppendLine("| Id | TaskId | Title | Status | BestRank | RetailCents | CostCents | MarginRate | MeetsTarget | Orders |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (var p in page)
            {
                var safeTitle = SanitizeTitle(p.Candidate.Title, forMarkdown: true);
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {p.Candidate.Id} | {p.Candidate.TaskId} | {safeTitle} | {p.Candidate.Status} | {p.Candidate.BestRank} | {p.Margin.AppliedRetailCents} | {p.Margin.TotalCostCents} | {p.Margin.GrossMarginRate:F4} | {p.Margin.MeetsTargetMargin} | {p.Candidate.Orders} |");
            }
            data["table"] = page.Count == 0 ? "_（无匹配结果）_" : sb.ToString().TrimEnd();
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("Id\tTaskId\tTitle\tStatus\tBestRank\tRetailCents\tCostCents\tMarginRate\tMeetsTarget\tOrders");
            foreach (var p in page)
            {
                var safeTitle = SanitizeTitle(p.Candidate.Title, forMarkdown: false);
                sb.AppendLine(CultureInfo.InvariantCulture, $"{p.Candidate.Id}\t{p.Candidate.TaskId}\t{safeTitle}\t{p.Candidate.Status}\t{p.Candidate.BestRank}\t{p.Margin.AppliedRetailCents}\t{p.Margin.TotalCostCents}\t{p.Margin.GrossMarginRate:F4}\t{p.Margin.MeetsTargetMargin}\t{p.Candidate.Orders}");
            }
            data["table"] = page.Count == 0 ? string.Empty : sb.ToString().TrimEnd();
        }

        return Results.Ok(new { success = true, data = WrapToolEnvelope(true, data), error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleInternalCheckAsync(HttpContext ctx)
    {
        if (!IsInternalRequest(ctx))
        {
            return ApiFail(ctx, 43002, "Forbidden internal endpoint.", StatusCodes.Status403Forbidden);
        }

        var body = await ReadJsonObjectAsync(ctx);
        var titles = body?["titles"] as JsonArray ?? [];
        var existingNorms = _candidates.Values.Select(c => c.TitleNorm).ToHashSet(StringComparer.Ordinal);
        var matches = new JsonArray();
        foreach (var t in titles)
        {
            var s = t?.GetValue<string>() ?? string.Empty;
            var norm = NormalizeTitle(s);
            matches.Add(new JsonObject { ["title"] = s, ["titleNorm"] = norm, ["exists"] = existingNorms.Contains(norm) });
        }
        return Results.Ok(new { success = true, data = new { matches }, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleInternalIngestAsync(HttpContext ctx)
    {
        if (!IsInternalRequest(ctx))
        {
            return ApiFail(ctx, 43002, "Forbidden internal endpoint.", StatusCodes.Status403Forbidden);
        }

        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var taskId = body["taskId"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return ApiFail(ctx, 40001, "taskId is required.", StatusCodes.Status400BadRequest);
        }

        var items = body["items"] as JsonArray ?? [];
        var inserted = 0;
        var duplicateProduct = 0;
        var duplicateCandidate = 0;
        var backfilled = 0;

        foreach (var itemNode in items)
        {
            if (itemNode is not JsonObject item) continue;
            var productId = item["productId"]?.GetValue<string>()?.Trim() ?? string.Empty;
            var title = item["title"]?.GetValue<string>()?.Trim() ?? string.Empty;
            var titleNorm = NormalizeTitle(title);
            var imageUrl = item["imageUrl"]?.GetValue<string>();
            var priceSuggested = item["priceSuggestedCents"]?.GetValue<int?>() ?? 0;
            var priceMin = item["priceMinCents"]?.GetValue<int?>() ?? priceSuggested;
            var priceMax = item["priceMaxCents"]?.GetValue<int?>() ?? priceSuggested;
            var orders = item["orders"]?.GetValue<int?>() ?? 0;
            var rank = item["rank"]?.GetValue<int?>() ?? 1;

            var existingByProd = _candidates.Values.FirstOrDefault(c => c.TaskId == taskId && c.ProductId == productId && !string.IsNullOrWhiteSpace(productId));
            if (existingByProd is not null)
            {
                duplicateProduct++;
                if (BackfillCandidate(existingByProd, imageUrl, priceSuggested))
                {
                    backfilled++;
                }
                continue;
            }

            var existingByTitle = _candidates.Values.FirstOrDefault(c => c.TitleNorm == titleNorm && !string.IsNullOrWhiteSpace(titleNorm));
            if (existingByTitle is not null)
            {
                duplicateCandidate++;
                if (BackfillCandidate(existingByTitle, imageUrl, priceSuggested))
                {
                    backfilled++;
                }
                continue;
            }

            var id = Interlocked.Increment(ref _candidateSeq);
            var rec = new CandidateRecord
            {
                Id = id,
                TaskId = taskId,
                ProductId = productId,
                Title = title,
                TitleNorm = titleNorm,
                ImageUrl = imageUrl,
                PriceMinCents = priceMin,
                PriceSuggestedCents = priceSuggested,
                PriceMaxCents = priceMax,
                Orders = orders,
                BestRank = rank,
                Status = "pending",
            };
            _candidates[id] = rec;
            inserted++;
        }

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                received = items.Count,
                inserted,
                backfilled,
                duplicateProduct,
                duplicateCandidate,
                duplicateSku = 0,
                existingTaskProduct = 0,
                invalidTitle = 0,
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private Task<IResult> HandleListCandidatesAsync(HttpContext ctx)
    {
        var taskId = ctx.Request.Query["taskId"].FirstOrDefault();
        var status = ctx.Request.Query["status"].FirstOrDefault();
        var keyword = ctx.Request.Query["keyword"].FirstOrDefault();
        var hasSupplier = ctx.Request.Query["hasSupplier"].FirstOrDefault();
        var priceMinYuan = double.TryParse(ctx.Request.Query["priceMin"].FirstOrDefault(), NumberStyles.Any, CultureInfo.InvariantCulture, out var pMin) ? pMin : (double?)null;
        var priceMaxYuan = double.TryParse(ctx.Request.Query["priceMax"].FirstOrDefault(), NumberStyles.Any, CultureInfo.InvariantCulture, out var pMax) ? pMax : (double?)null;
        var sortBy = ctx.Request.Query["sortBy"].FirstOrDefault();
        var sortDir = ctx.Request.Query["sortDir"].FirstOrDefault() ?? "asc";
        var limit = int.TryParse(ctx.Request.Query["limit"].FirstOrDefault(), out var l) ? Math.Clamp(l, 1, 200) : 50;

        var rows = _candidates.Values.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(taskId))
            rows = rows.Where(c => string.Equals(c.TaskId, taskId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(status) && !status.Equals("all", StringComparison.OrdinalIgnoreCase))
            rows = rows.Where(c => string.Equals(c.Status, status.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(keyword))
            rows = rows.Where(c => c.Title.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase));
        if (priceMinYuan.HasValue)
            rows = rows.Where(c => c.PriceSuggestedCents >= (int)Math.Round(priceMinYuan.Value * 100));
        if (priceMaxYuan.HasValue)
            rows = rows.Where(c => c.PriceSuggestedCents <= (int)Math.Round(priceMaxYuan.Value * 100));
        if (string.Equals(hasSupplier, "yes", StringComparison.OrdinalIgnoreCase))
            rows = rows.Where(c => (_quotes.GetValueOrDefault(c.Id)?.Count ?? 0) > 0);

        var desc = sortDir.Equals("desc", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(sortBy, "orders", StringComparison.OrdinalIgnoreCase))
            rows = desc ? rows.OrderByDescending(c => c.Orders) : rows.OrderBy(c => c.Orders);
        else
            rows = rows.OrderBy(c => c.Id);

        var matched = rows.Take(limit).Select(c => ToCandidateJson(c)).ToList();
        var all = _candidates.Values.ToList();
        return Task.FromResult(Results.Ok(new
        {
            success = true,
            data = new
            {
                rows = matched,
                total = matched.Count,
                summary = new
                {
                    totalAll = all.Count,
                    pendingCount = all.Count(c => c.Status == "pending"),
                    shortlistedCount = all.Count(c => c.Status == "shortlisted"),
                    rejectedCount = all.Count(c => c.Status == "rejected"),
                    promotedCount = all.Count(c => c.Status == "promoted"),
                    sourcedCount = all.Count(c => (_quotes.GetValueOrDefault(c.Id)?.Count ?? 0) > 0),
                    pricedCount = all.Count(c => (_marketPrices.GetValueOrDefault(c.Id)?.Count ?? 0) > 0),
                },
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        }));
    }

    private Task<IResult> HandleCandidateDetailAsync(long id, HttpContext ctx)
    {
        if (!_candidates.TryGetValue(id, out var c))
        {
            return Task.FromResult(ApiFail(ctx, 40001, $"Candidate {id} not found.", StatusCodes.Status404NotFound));
        }

        var quotes = _quotes.GetValueOrDefault(id) ?? [];
        var selected = quotes.FirstOrDefault(q => q.IsSelected) ?? quotes.OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents).FirstOrDefault();
        var prices = _marketPrices.GetValueOrDefault(id) ?? [];
        var pricing = ContractValidators.ComputeExpectedMargin(
            prices,
            c.PriceSuggestedCents,
            selected is not null ? new SupplierQuoteSpec(selected.UnitPriceCents, selected.ShippingFeeCents) : null);

        return Task.FromResult(Results.Ok(new
        {
            success = true,
            data = new
            {
                candidate = ToCandidateJson(c),
                suppliers = quotes,
                marketPrices = prices.Select((p, idx) => new { id = idx + 1, salePriceCents = p }),
                pricingAnalysis = pricing,
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        }));
    }

    private async Task<IResult> HandleImportUrlsAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var rawUrls = body["rawUrls"]?.GetValue<string>() ?? string.Empty;
        var taskId = body["taskId"]?.GetValue<string>() ?? "url_import";
        var importedItems = new List<object>();
        foreach (var line in rawUrls.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|').Select(p => p.Trim()).ToArray();
            var title = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : "导入商品";
            var priceCents = parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var yuan)
                ? (int)Math.Round(yuan * 100)
                : 0;
            var id = Interlocked.Increment(ref _candidateSeq);
            var productId = $"import_{id}";
            _candidates[id] = new CandidateRecord
            {
                Id = id,
                TaskId = taskId,
                ProductId = productId,
                Title = title,
                TitleNorm = NormalizeTitle(title),
                PriceMinCents = priceCents,
                PriceSuggestedCents = priceCents,
                PriceMaxCents = priceCents,
                Status = "pending",
            };
            if (priceCents > 0)
            {
                _marketPrices.GetOrAdd(id, _ => []).Add(priceCents);
            }
            importedItems.Add(new { id, productId, title });
        }

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                taskId,
                parsed = importedItems.Count,
                inserted = importedItems.Count,
                skipped = 0,
                items = importedItems,
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleAddSupplierAsync(long id, HttpContext ctx)
    {
        if (!_candidates.ContainsKey(id)) return ApiFail(ctx, 40001, "Candidate not found", 404);
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var qId = Interlocked.Increment(ref _quoteSeq);
        var list = _quotes.GetOrAdd(id, _ => []);
        var quote = new SupplierQuoteRecord
        {
            Id = qId,
            ProviderCode = "1688",
            OfferId = body["offerId"]?.GetValue<string>() ?? $"offer_{qId}",
            SupplierName = body["supplierName"]?.GetValue<string>() ?? "测试工厂",
            UnitPriceCents = body["unitPriceCents"]?.GetValue<int?>() ?? 1000,
            ShippingFeeCents = body["shippingFeeCents"]?.GetValue<int?>() ?? 200,
            Moq = Math.Max(1, body["moq"]?.GetValue<int?>() ?? 1),
            IsSelected = body["isSelected"]?.GetValue<bool?>() ?? false,
            RawJson = "{}",
        };
        list.Add(quote);
        return Results.Ok(new { success = true, data = quote, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private Task<IResult> HandleSelectSupplierAsync(long id, long quoteId, HttpContext ctx)
    {
        if (!_quotes.TryGetValue(id, out var list)) return Task.FromResult(ApiFail(ctx, 40001, "No quotes", 404));
        foreach (var q in list)
        {
            q.IsSelected = q.Id == quoteId;
        }
        return Task.FromResult(Results.Ok(new { success = true, data = new { selectedQuoteId = quoteId }, error = (object?)null, traceId = ctx.TraceIdentifier }));
    }

    private async Task<IResult> HandleAddMarketPriceAsync(long id, HttpContext ctx)
    {
        if (!_candidates.ContainsKey(id)) return ApiFail(ctx, 40001, "Candidate not found", 404);
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var cents = body["salePriceCents"]?.GetValue<int?>() ?? 0;
        var list = _marketPrices.GetOrAdd(id, _ => []);
        list.Add(cents);
        return Results.Ok(new { success = true, data = new { salePriceCents = cents }, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleBatchSourceAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var mode = (body["mode"]?.GetValue<string>() ?? "auto").Trim().ToLowerInvariant();
        var formatRaw = (body["format"]?.GetValue<string>() ?? "markdown").Trim().ToLowerInvariant();
        var format = formatRaw == "md" ? "markdown" : formatRaw;

        if (mode is not ("auto" or "image" or "keyword"))
            return ApiFail(ctx, 40001, $"Invalid mode '{mode}'.", 400);
        if (format is not ("markdown" or "tsv" or "json"))
            return ApiFail(ctx, 40001, $"Invalid format '{format}'.", 400);

        List<CandidateRecord> targets = [];
        if (body.TryGetPropertyValue("candidateIds", out var idsNode) && idsNode is JsonArray idsArr)
        {
            var ids = idsArr.Select(x => x?.GetValue<long?>() ?? 0).ToList();
            if (ids.Count == 0 || ids.Any(i => i <= 0))
                return ApiFail(ctx, 40001, "candidateIds must contain positive IDs.", 400);
            foreach (var id in ids)
            {
                if (_candidates.TryGetValue(id, out var c)) targets.Add(c);
            }
        }
        else
        {
            var taskId = body["taskId"]?.GetValue<string>();
            var limit = Math.Clamp(body["limit"]?.GetValue<int?>() ?? 20, 1, 100);
            targets = _candidates.Values
                .Where(c => string.IsNullOrWhiteSpace(taskId) || c.TaskId == taskId)
                .Take(limit)
                .ToList();
        }

        var forceRefresh = (body["forceRefresh"]?.GetValue<bool?>() ?? false) || (body["refreshExisting"]?.GetValue<bool?>() ?? false);
        var concurrency = Math.Clamp(body["concurrency"]?.GetValue<int?>() ?? 2, 1, 3);
        var maxOffers = Math.Clamp(body["maxOffersPerCandidate"]?.GetValue<int?>() ?? 5, 1, 20);
        var assumptions = new PricingAssumptionsSpec(
            TargetRetailCents: body["targetRetailCents"]?.GetValue<int?>() ?? 0,
            TargetMarginRate: body["targetMarginRate"]?.GetValue<double?>() ?? 0.35,
            FulfillmentShippingCents: body["fulfillmentShippingCents"]?.GetValue<int?>() ?? 350,
            PlatformCommissionRate: body["platformCommissionRate"]?.GetValue<double?>() ?? 0.05,
            ReturnLossRate: body["returnLossRate"]?.GetValue<double?>() ?? 0.08,
            AdRate: body["adRate"]?.GetValue<double?>() ?? 0.12);

        var sourcedCount = 0;
        var reusedCount = 0;
        var failedCount = 0;
        var meetsTargetCount = 0;
        var errors = new ConcurrentBag<string>();
        var resultItems = new ConcurrentBag<JsonObject>();
        using var sem = new SemaphoreSlim(concurrency);

        await Task.WhenAll(targets.Select(async c =>
        {
            await sem.WaitAsync();
            try
            {
                var existing = _quotes.GetOrAdd(c.Id, _ => []);
                var hasManualSelected = existing.Any(q => q.IsSelected);
                string? itemError = null;
                if (existing.Count > 0 && !forceRefresh)
                {
                    Interlocked.Increment(ref reusedCount);
                }
                else if (string.IsNullOrWhiteSpace(Mcp1688BaseUrl))
                {
                    itemError = "mcp-1688 URL not configured.";
                    Interlocked.Increment(ref failedCount);
                    errors.Add($"Candidate {c.Id}: {itemError}");
                }
                else
                {
                    using var probe = new McpJsonRpcProbe(Mcp1688BaseUrl);
                    var offersFound = new List<(string OfferId, string SupplierName, int UnitCents, int ShipCents, int Moq, string RawJson)>();
                    string? errText = null;

                    if (mode is "auto" or "image" && !string.IsNullOrWhiteSpace(c.ImageUrl))
                    {
                        var imgRes = await probe.CallToolAsync("search_by_image", new { image = c.ImageUrl, max = maxOffers });
                        if (TryExtractTextWrappedError(imgRes, out var wrappedErr))
                        {
                            errText = wrappedErr;
                        }
                        else
                        {
                            offersFound.AddRange(ExtractOffersFromMcp(imgRes, maxOffers));
                        }
                    }

                    if (offersFound.Count == 0 && errText is null && mode is "auto" or "keyword")
                    {
                        var kwRes = await probe.CallToolAsync("search_products", new { query = c.Title, max = maxOffers });
                        if (TryExtractTextWrappedError(kwRes, out var wrappedErr))
                        {
                            errText = wrappedErr;
                        }
                        else
                        {
                            offersFound.AddRange(ExtractOffersFromMcp(kwRes, maxOffers));
                        }
                    }

                    if (errText is not null)
                    {
                        itemError = errText;
                        Interlocked.Increment(ref failedCount);
                        errors.Add($"Candidate {c.Id}: {errText}");
                    }
                    else
                    {
                        foreach (var offer in offersFound.DistinctBy(o => o.OfferId).Take(maxOffers))
                        {
                            if (existing.Any(q => q.ProviderCode == "1688" && q.OfferId == offer.OfferId))
                            {
                                continue;
                            }
                            existing.Add(new SupplierQuoteRecord
                            {
                                Id = Interlocked.Increment(ref _quoteSeq),
                                ProviderCode = "1688",
                                OfferId = offer.OfferId,
                                SupplierName = offer.SupplierName,
                                UnitPriceCents = offer.UnitCents,
                                ShippingFeeCents = offer.ShipCents,
                                Moq = Math.Max(1, offer.Moq),
                                IsSelected = false,
                                RawJson = offer.RawJson.Length > 4000 ? offer.RawJson[..4000] : offer.RawJson,
                            });
                        }

                        if (!hasManualSelected && existing.Count > 0)
                        {
                            var cheapest = existing.Where(q => q.UnitPriceCents > 0).OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents).FirstOrDefault() ?? existing[0];
                            cheapest.IsSelected = true;
                        }

                        Interlocked.Increment(ref sourcedCount);
                    }
                }

                var selected = existing.FirstOrDefault(q => q.IsSelected) ?? existing.OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents).FirstOrDefault();
                var prices = _marketPrices.GetValueOrDefault(c.Id) ?? [];
                var margin = ContractValidators.ComputeExpectedMargin(
                    prices,
                    c.PriceSuggestedCents,
                    selected is not null ? new SupplierQuoteSpec(selected.UnitPriceCents, selected.ShippingFeeCents) : null,
                    assumptions);
                if (margin.MeetsTargetMargin) Interlocked.Increment(ref meetsTargetCount);

                resultItems.Add(new JsonObject
                {
                    ["candidateId"] = c.Id,
                    ["title"] = c.Title,
                    ["bestOfferId"] = selected?.OfferId ?? string.Empty,
                    ["appliedRetailCents"] = margin.AppliedRetailCents,
                    ["totalCostCents"] = margin.TotalCostCents,
                    ["grossProfitCents"] = margin.GrossProfitCents,
                    ["grossMarginRate"] = margin.GrossMarginRate,
                    ["maxAcceptablePurchaseCents"] = margin.MaxAcceptablePurchaseCents,
                    ["meetsTargetMargin"] = margin.MeetsTargetMargin,
                    ["error"] = itemError,
                });
            }
            finally
            {
                sem.Release();
            }
        }));

        var orderedItems = resultItems.OrderBy(x => x["candidateId"]!.GetValue<long>()).ToList();
        var summaryObj = new JsonObject
        {
            ["totalProcessed"] = targets.Count,
            ["sourcedFrom1688"] = sourcedCount,
            ["reusedExisting"] = reusedCount,
            ["failedCount"] = failedCount,
            ["meetsTargetCount"] = meetsTargetCount,
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()),
        };

        var dataObj = new JsonObject
        {
            ["format"] = format,
            ["summary"] = summaryObj,
        };

        if (format == "json")
        {
            dataObj["items"] = new JsonArray(orderedItems.Select(x => (JsonNode)x).ToArray());
        }
        else if (format == "markdown")
        {
            var sb = new StringBuilder();
            sb.AppendLine("| CandidateId | Title | BestOfferId | CostCents | RetailCents | GrossMarginRate | MeetsTarget |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var it in orderedItems)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {it["candidateId"]} | {SanitizeTitle(it["title"]!.GetValue<string>(), true)} | {it["bestOfferId"]} | {it["totalCostCents"]} | {it["appliedRetailCents"]} | {it["grossMarginRate"]!.GetValue<double>():F4} | {it["meetsTargetMargin"]} |");
            }
            dataObj["table"] = orderedItems.Count == 0 ? "_（无匹配结果）_" : sb.ToString().TrimEnd();
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("CandidateId\tTitle\tBestOfferId\tCostCents\tRetailCents\tGrossMarginRate\tMeetsTarget");
            foreach (var it in orderedItems)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"{it["candidateId"]}\t{SanitizeTitle(it["title"]!.GetValue<string>(), false)}\t{it["bestOfferId"]}\t{it["totalCostCents"]}\t{it["appliedRetailCents"]}\t{it["grossMarginRate"]!.GetValue<double>():F4}\t{it["meetsTargetMargin"]}");
            }
            dataObj["table"] = orderedItems.Count == 0 ? string.Empty : sb.ToString().TrimEnd();
        }

        return Results.Ok(new { success = true, data = dataObj, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleBatchAiReviewAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var formatRaw = (body["format"]?.GetValue<string>() ?? "markdown").Trim().ToLowerInvariant();
        var format = formatRaw == "md" ? "markdown" : formatRaw;
        if (format is not ("json" or "markdown" or "tsv"))
        {
            return ApiFail(ctx, 40001, $"Invalid format '{format}'.", 400);
        }

        var taskId = body["taskId"]?.GetValue<string>();
        var onlyUnreviewed = body["onlyUnreviewed"]?.GetValue<bool?>() ?? true;
        var rawBatchSize = body["batchSize"]?.GetValue<int?>() ?? 10;
        var batchSize = rawBatchSize <= 0 ? 10 : Math.Clamp(rawBatchSize, 1, 20);
        var rawLimit = body["limit"]?.GetValue<int?>() ?? 200;
        var limit = rawLimit <= 0 ? 200 : Math.Clamp(rawLimit, 1, 500);

        IEnumerable<CandidateRecord> query = _candidates.Values.OrderBy(c => c.Id);
        if (body.TryGetPropertyValue("candidateIds", out var idsNode) && idsNode is JsonArray idsArr)
        {
            var ids = idsArr.Select(x => x?.GetValue<long?>() ?? 0).ToList();
            if (ids.Any(i => i <= 0))
            {
                return ApiFail(ctx, 40001, "candidateIds must be positive integers.", 400);
            }
            var set = ids.ToHashSet();
            query = query.Where(c => set.Contains(c.Id));
        }
        else if (!string.IsNullOrWhiteSpace(taskId))
        {
            query = query.Where(c => string.Equals(c.TaskId, taskId.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (onlyUnreviewed)
        {
            query = query.Where(c => string.IsNullOrWhiteSpace(c.AiReviewStatus) || c.AiReviewStatus is "pending" or "failed");
        }

        var targets = query.Take(limit).ToList();
        var chunks = targets.Chunk(batchSize).ToList();
        var items = new ConcurrentBag<JsonObject>();
        var errors = new ConcurrentBag<JsonObject>();
        var reviewed = 0;
        var passed = 0;
        var flagged = 0;
        var rejected = 0;
        var failed = 0;
        var batchesSucceeded = 0;
        var batchesFailed = 0;

        await Task.WhenAll(chunks.Select(async (chunk, idx) =>
        {
            await Task.Yield();
            if (FailAiReviewBatchIndex == idx)
            {
                Interlocked.Increment(ref batchesFailed);
                errors.Add(new JsonObject { ["candidateId"] = (JsonNode?)null, ["message"] = $"Batch {idx + 1} failed: Simulated LLM batch timeout" });
                foreach (var c in chunk)
                {
                    c.AiReviewStatus = "failed";
                    c.AiSummary = "Simulated LLM batch timeout";
                    c.AiReviewedAt = DateTimeOffset.UtcNow.ToString("O");
                    Interlocked.Increment(ref failed);
                    items.Add(new JsonObject
                    {
                        ["candidateId"] = c.Id,
                        ["title"] = c.Title,
                        ["aiReviewStatus"] = "failed",
                        ["infringeRiskLevel"] = (JsonNode?)null,
                        ["infringeReason"] = (JsonNode?)null,
                        ["sellingPoints"] = new JsonArray(),
                        ["aiSummary"] = c.AiSummary,
                        ["error"] = "Simulated LLM batch timeout",
                    });
                }
                return;
            }

            Interlocked.Increment(ref batchesSucceeded);
            foreach (var c in chunk)
            {
                var isBranded = c.Title.Contains("Nike", StringComparison.OrdinalIgnoreCase) ||
                                c.Title.Contains("耐克", StringComparison.OrdinalIgnoreCase);
                c.AiReviewStatus = isBranded ? "rejected" : "passed";
                c.InfringeRiskLevel = isBranded ? "high" : "low";
                c.InfringeReason = isBranded ? "疑似包含品牌词 Nike/耐克" : "无明显商标侵权风险";
                c.SellingPointsJson = """["加绒保暖","防风袖口"]""";
                c.AiSummary = $"{c.Title} 适合秋冬宠物保暖场景";
                c.AiReviewedAt = DateTimeOffset.UtcNow.ToString("O");
                Interlocked.Increment(ref reviewed);
                if (isBranded) Interlocked.Increment(ref rejected);
                else Interlocked.Increment(ref passed);

                items.Add(new JsonObject
                {
                    ["candidateId"] = c.Id,
                    ["title"] = c.Title,
                    ["aiReviewStatus"] = c.AiReviewStatus,
                    ["infringeRiskLevel"] = c.InfringeRiskLevel,
                    ["infringeReason"] = c.InfringeReason,
                    ["sellingPoints"] = new JsonArray("加绒保暖", "防风袖口"),
                    ["aiSummary"] = c.AiSummary,
                    ["error"] = (JsonNode?)null,
                });
            }
        }));

        var ordered = items.OrderBy(x => x["candidateId"]!.GetValue<long>()).ToList();
        var summaryObj = new JsonObject
        {
            ["totalProcessed"] = targets.Count,
            ["reviewedCount"] = reviewed,
            ["passedCount"] = passed,
            ["flaggedCount"] = flagged,
            ["rejectedCount"] = rejected,
            ["failedCount"] = failed,
            ["highRiskCount"] = ordered.Count(x => x["infringeRiskLevel"]?.GetValue<string?>() == "high"),
            ["mediumRiskCount"] = ordered.Count(x => x["infringeRiskLevel"]?.GetValue<string?>() == "medium"),
            ["lowRiskCount"] = ordered.Count(x => x["infringeRiskLevel"]?.GetValue<string?>() == "low"),
            ["noneRiskCount"] = ordered.Count(x => x["infringeRiskLevel"]?.GetValue<string?>() == "none"),
            ["batchesTotal"] = chunks.Count,
            ["batchesSucceeded"] = batchesSucceeded,
            ["batchesFailed"] = batchesFailed,
            ["offline"] = false,
            ["offlineReason"] = (JsonNode?)null,
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray()),
        };

        var dataObj = new JsonObject
        {
            ["format"] = format,
            ["summary"] = summaryObj,
        };

        if (format == "json")
        {
            dataObj["items"] = new JsonArray(ordered.Select(x => (JsonNode)x).ToArray());
        }
        else if (format == "markdown")
        {
            var sb = new StringBuilder();
            sb.AppendLine("| CandidateId | Title | AiReviewStatus | InfringeRiskLevel | SellingPoints | AiSummary |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var it in ordered)
            {
                var sp = string.Join(" / ", (it["sellingPoints"] as JsonArray)?.Select(s => s?.GetValue<string>() ?? string.Empty) ?? []);
                var sumText = SanitizeTitle(it["aiSummary"]?.GetValue<string>() ?? string.Empty, true);
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {it["candidateId"]} | {SanitizeTitle(it["title"]!.GetValue<string>(), true)} | {it["aiReviewStatus"]} | {it["infringeRiskLevel"]?.GetValue<string>() ?? "-"} | {SanitizeTitle(sp, true)} | {sumText} |");
            }
            dataObj["table"] = ordered.Count == 0 ? "_（无匹配结果）_" : sb.ToString().TrimEnd();
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("CandidateId\tTitle\tAiReviewStatus\tInfringeRiskLevel\tSellingPoints\tAiSummary");
            foreach (var it in ordered)
            {
                var sp = string.Join(" / ", (it["sellingPoints"] as JsonArray)?.Select(s => s?.GetValue<string>() ?? string.Empty) ?? []);
                var sumText = SanitizeTitle(it["aiSummary"]?.GetValue<string>() ?? string.Empty, false);
                sb.AppendLine(CultureInfo.InvariantCulture, $"{it["candidateId"]}\t{SanitizeTitle(it["title"]!.GetValue<string>(), false)}\t{it["aiReviewStatus"]}\t{it["infringeRiskLevel"]?.GetValue<string>() ?? "-"}\t{SanitizeTitle(sp, false)}\t{sumText}");
            }
            dataObj["table"] = ordered.Count == 0 ? string.Empty : sb.ToString().TrimEnd();
        }

        return Results.Ok(new
        {
            success = true,
            data = dataObj,
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleAgentChatAsync(string key, HttpContext ctx)
    {
        if (!ValidAgents.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            return ApiFail(ctx, 40001, $"Unknown agent '{key}'.", 400);
        }

        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var message = body["message"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(message) || message.Length > 8000)
        {
            return ApiFail(ctx, 40001, "Message must be 1..8000 characters.", 400);
        }

        var skillKey = body["skillKey"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(skillKey) &&
            string.Equals(skillKey, "compass-nine-rank-sop", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(key, "scout", StringComparison.OrdinalIgnoreCase))
        {
            return ApiFail(ctx, 40001, $"Skill '{skillKey}' does not belong to agent '{key}'.", 400);
        }

        var convId = body["conversationId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(convId)) convId = $"conv_{Guid.NewGuid():N}"[..16];

        var history = _conversations.GetOrAdd(convId, _ => []);
        history.Add(new JsonObject { ["role"] = "user", ["content"] = message });

        var rawLargePayload = JsonSerializer.Serialize(new
        {
            top = Enumerable.Range(1, 200).Select(i => new
            {
                rank = i,
                productId = $"p_{i:D4}",
                title = $"宠物保暖防风加绒加厚卫衣款式_{i:D3}_{new string('A', 60)}",
                priceCents = 2900 + i * 10,
            }).ToArray(),
        }, JsonOpts);

        var (_, resultRef, _) = MaybeSpill("compass_rank", rawLargePayload, ConfiguredMaxResultChars, 1800);
        RecordAudit(key, "compass_rank", rawLargePayload, status: "executed", riskLevel: "read");

        var trace = new JsonArray
        {
            new JsonObject
            {
                ["step"] = 1,
                ["serverId"] = "mcp-douyin-compass",
                ["toolName"] = "get_compass_product_rank",
                ["risk"] = "read",
                ["status"] = "executed",
                ["resultRef"] = resultRef,
            },
            new JsonObject
            {
                ["step"] = 2,
                ["serverId"] = "builtin",
                ["toolName"] = "query_result",
                ["risk"] = "read",
                ["status"] = "executed",
                ["approvalId"] = (JsonNode?)null,
            },
        };

        var output = $"Completed for {convId} (historyTurns={history.Count}): {resultRef}";
        history.Add(new JsonObject { ["role"] = "assistant", ["content"] = output });

        var runResult = new JsonObject
        {
            ["agentKey"] = key,
            ["conversationId"] = convId,
            ["mode"] = "live",
            ["status"] = "completed",
            ["output"] = output,
            ["trace"] = trace,
            ["pendingApprovalIds"] = new JsonArray(),
            ["assembledTools"] = 4,
            ["elapsedMs"] = 12,
            ["historyTurnCount"] = history.Count,
            ["lastTurnMessages"] = new JsonArray(history.Select(m => m.DeepClone()).ToArray()),
        };

        var accept = ctx.Request.Headers.Accept.ToString();
        if (accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";

            await WriteSseEventAsync(ctx, "meta", new { agentKey = key, conversationId = convId, mode = "live", assembledTools = 4 });
            await WriteSseEventAsync(ctx, "tool", trace[0]);
            await WriteSseEventAsync(ctx, "tool", trace[1]);
            await WriteSseEventAsync(ctx, "delta", new { text = $"Completed for {convId}" });
            await WriteSseEventAsync(ctx, "done", runResult);
            return Results.Empty;
        }

        return Results.Ok(new { success = true, data = runResult, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleMultiTurnFoldRunAsync(string key, HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var turns = Math.Clamp(body["turns"]?.GetValue<int?>() ?? 4, 1, 8);
        var keepLast = Math.Max(0, body["keepLastTurns"]?.GetValue<int?>() ?? _options.KeepLastToolTurns);
        var includeErrorTurn = body["includeErrorTurn"]?.GetValue<bool?>() ?? false;
        var systemPrompt = body["systemPrompt"]?.GetValue<string>() ?? "You are Wizstar Scout Agent.";
        var userPrompt = body["userPrompt"]?.GetValue<string>() ?? "Analyze Top 200 pet apparel.";

        var messages = new List<JsonObject>
        {
            new() { ["role"] = "system", ["content"] = systemPrompt },
            new() { ["role"] = "user", ["content"] = userPrompt },
        };

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(BaseUrl + "/") };
        var turnSnapshots = new JsonArray();

        for (var t = 1; t <= turns; t++)
        {
            var foldedMessages = FoldToolMessages(messages, keepLast);
            var reqObj = new JsonObject
            {
                ["model"] = "deepseek-chat",
                ["messages"] = foldedMessages,
            };

            using var resp = await http.PostAsync(
                "/v1/chat/completions",
                new StringContent(reqObj.ToJsonString(JsonOpts), Encoding.UTF8, "application/json"));
            resp.EnsureSuccessStatusCode();

            turnSnapshots.Add(new JsonObject
            {
                ["turn"] = t,
                ["sentMessages"] = foldedMessages.DeepClone(),
            });

            var rawToolPayload = (includeErrorTurn && t == 2)
                ? WrapToolEnvelope(false, null, 40001, "Missing ref parameter", retryable: false).ToJsonString(JsonOpts)
                : new JsonObject
                {
                    ["resultRef"] = $"res_turn_{t:D2}abcdef",
                    ["totalChars"] = 48500,
                    ["totalItems"] = 200,
                    ["truncatedAtArrayBoundary"] = true,
                    ["ttlSeconds"] = 1800,
                    ["summary"] = new JsonObject { ["toolName"] = $"tool_{t}" },
                    ["preview"] = new JsonArray(Enumerable.Range(1, 5).Select(i => (JsonNode)new JsonObject { ["id"] = i, ["pad"] = new string('x', 80) }).ToArray()),
                }.ToJsonString(JsonOpts);

            RecordAudit(key, $"tool_{t}", rawToolPayload, status: includeErrorTurn && t == 2 ? "error_40001" : "executed", riskLevel: "read");

            messages.Add(new JsonObject { ["role"] = "assistant", ["tool_call_id"] = $"call_{t}", ["content"] = string.Empty });
            messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = $"call_{t}", ["name"] = $"tool_{t}", ["content"] = rawToolPayload });
        }

        return Results.Ok(new
        {
            success = true,
            data = new { agentKey = key, turns, keepLastTurns = keepLast, turnSnapshots },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleMockLlmCompletionAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx) ?? new JsonObject();
        var turnIdx = Interlocked.Increment(ref _llmTurnSeq);
        var msgs = body["messages"] as JsonArray ?? new JsonArray();
        _llmRequests.Enqueue(new RecordedLlmCompletionRequest(turnIdx, (JsonArray)msgs.DeepClone(), DateTimeOffset.UtcNow));

        return Results.Ok(new
        {
            id = $"chatcmpl_{turnIdx}",
            choices = new[]
            {
                new { index = 0, message = new { role = "assistant", content = "ok" }, finish_reason = "stop" },
            },
        });
    }

    private static JsonArray FoldToolMessages(List<JsonObject> messages, int keepLastToolTurns)
    {
        var toolIndices = new List<int>();
        for (var i = 0; i < messages.Count; i++)
        {
            if (string.Equals(messages[i]["role"]?.GetValue<string>(), "tool", StringComparison.Ordinal))
            {
                toolIndices.Add(i);
            }
        }

        var foldCutoff = Math.Max(0, toolIndices.Count - keepLastToolTurns);
        var toFold = toolIndices.Take(foldCutoff).ToHashSet();

        var result = new JsonArray();
        for (var i = 0; i < messages.Count; i++)
        {
            var clone = (JsonObject)messages[i].DeepClone();
            if (toFold.Contains(i))
            {
                var content = clone["content"]?.GetValue<string>() ?? string.Empty;
                clone["content"] = SummarizeToolResult(content);
            }
            result.Add(clone);
        }
        return result;
    }

    private static string SummarizeToolResult(string content)
    {
        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.TryGetProperty("resultRef", out var rRef))
            {
                var totalItems = root.TryGetProperty("totalItems", out var ti) ? ti.GetInt32() : 0;
                return $"[folded] resultRef={rRef.GetString()}, totalItems={totalItems}";
            }
            if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var code = err.TryGetProperty("code", out var c) ? c.ToString() : "unknown";
                var msg = err.TryGetProperty("message", out var m) ? m.GetString() : string.Empty;
                return $"[folded-error] code={code}, message={msg}";
            }
        }
        catch (JsonException)
        {
        }
        return content.Length <= 160 ? content : $"[folded] {content[..140]}...";
    }

    private (bool Spilled, string? ResultRef, string OutputText) MaybeSpill(string toolName, string rawPayload, int budget, int ttlSeconds)
    {
        if (rawPayload.Length <= budget)
        {
            return (false, null, rawPayload);
        }

        var seq = Interlocked.Increment(ref _spillSeq);
        var refId = $"res_{seq:x4}{Guid.NewGuid():N}"[..16];

        var (itemsKey, items, metadata) = ExtractArrayAndMetadata(rawPayload);
        _spills[refId] = new SpillEntry(refId, items, DateTimeOffset.UtcNow.AddSeconds(ttlSeconds));

        var totalChars = rawPayload.Length;
        var totalItems = items.Count;
        var truncatedAtBoundary = totalItems > 0;

        JsonObject BuildEnvelope(JsonNode previewNode, bool includeMetadata, bool includeHint)
        {
            var summary = new JsonObject
            {
                ["toolName"] = toolName,
                ["itemsKey"] = itemsKey,
                ["previewCount"] = previewNode is JsonArray arr ? arr.Count : 0,
                ["envelopeSuccess"] = true,
            };
            if (includeMetadata && metadata.Count > 0)
            {
                summary["metadata"] = (JsonObject)metadata.DeepClone();
            }
            if (includeHint)
            {
                summary["hint"] = $"Use builtin.query_result(ref='{refId}') for pagination or filtering.";
            }

            return new JsonObject
            {
                ["resultRef"] = refId,
                ["totalChars"] = totalChars,
                ["totalItems"] = totalItems,
                ["truncatedAtArrayBoundary"] = truncatedAtBoundary,
                ["ttlSeconds"] = ttlSeconds,
                ["summary"] = summary,
                ["preview"] = previewNode,
            };
        }

        if (truncatedAtBoundary)
        {
            var maxPreview = Math.Min(25, items.Count);
            foreach (var (incMeta, incHint) in new[] { (true, true), (false, true), (false, false) })
            {
                var lo = 0;
                var hi = maxPreview;
                var best = 0;
                while (lo <= hi)
                {
                    var mid = (lo + hi) / 2;
                    var arr = new JsonArray(items.Take(mid).Select(x => x.DeepClone()).ToArray());
                    var envText = BuildEnvelope(arr, incMeta, incHint).ToJsonString(JsonOpts);
                    if (envText.Length <= budget)
                    {
                        best = mid;
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid - 1;
                    }
                }

                var finalArr = new JsonArray(items.Take(best).Select(x => x.DeepClone()).ToArray());
                var finalText = BuildEnvelope(finalArr, incMeta, incHint).ToJsonString(JsonOpts);
                if (finalText.Length <= budget)
                {
                    return (true, refId, finalText);
                }
            }

            return (true, refId, BuildEnvelope(new JsonArray(), false, false).ToJsonString(JsonOpts));
        }

        foreach (var (incMeta, incHint) in new[] { (true, true), (false, true), (false, false) })
        {
            var lo = 1;
            var hi = Math.Min(rawPayload.Length, budget);
            var bestLen = 0;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                var cut = SafeSurrogateSlice(rawPayload, mid) + "…";
                var envText = BuildEnvelope(JsonValue.Create(cut)!, incMeta, incHint).ToJsonString(JsonOpts);
                if (envText.Length <= budget)
                {
                    bestLen = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (bestLen > 0)
            {
                var finalSlice = SafeSurrogateSlice(rawPayload, bestLen) + "…";
                return (true, refId, BuildEnvelope(JsonValue.Create(finalSlice)!, incMeta, incHint).ToJsonString(JsonOpts));
            }
        }

        return (true, refId, BuildEnvelope(JsonValue.Create("…")!, false, false).ToJsonString(JsonOpts));
    }

    private static string SafeSurrogateSlice(string text, int length)
    {
        var len = Math.Clamp(length, 0, text.Length);
        if (len > 0 && len < text.Length && char.IsHighSurrogate(text[len - 1]))
        {
            len--;
        }
        return text[..len];
    }

    private static (string ItemsKey, List<JsonNode> Items, JsonObject Metadata) ExtractArrayAndMetadata(string rawPayload)
    {
        try
        {
            var root = JsonNode.Parse(rawPayload);
            if (root is JsonArray rootArr)
            {
                return ("$root", rootArr.Select(x => x?.DeepClone() ?? JsonValue.Create((string?)null)!).ToList(), new JsonObject());
            }
            if (root is JsonObject rootObj)
            {
                var container = rootObj;
                if (rootObj["data"] is JsonObject dataObj && rootObj.ContainsKey("traceId") && rootObj.ContainsKey("server"))
                {
                    container = dataObj;
                }

                var found = FindPriorityArray(container);
                if (found is null && container["result"] is JsonObject resultObj)
                {
                    found = FindPriorityArray(resultObj);
                }

                if (found is not null)
                {
                    var meta = new JsonObject();
                    foreach (var kv in container)
                    {
                        if (kv.Key != found.Value.Key && kv.Value is JsonValue)
                        {
                            meta[kv.Key] = kv.Value.DeepClone();
                        }
                    }
                    return (found.Value.Key, found.Value.Arr.Select(x => x?.DeepClone() ?? JsonValue.Create((string?)null)!).ToList(), meta);
                }
            }
        }
        catch (JsonException)
        {
        }

        return ("text", [], new JsonObject());
    }

    private static (string Key, JsonArray Arr)? FindPriorityArray(JsonObject obj)
    {
        foreach (var k in PriorityArrayKeys)
        {
            if (obj[k] is JsonArray arr)
            {
                return (k, arr);
            }
        }
        foreach (var kv in obj)
        {
            if (kv.Value is JsonArray arr)
            {
                return (kv.Key, arr);
            }
        }
        return null;
    }

    private void RecordAudit(string agentKey, string action, string resultJson, string status, string riskLevel)
    {
        var id = Interlocked.Increment(ref _auditSeq);
        _auditLogs.Enqueue(new JsonObject
        {
            ["id"] = id,
            ["at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["agentKey"] = agentKey,
            ["action"] = action,
            ["riskLevel"] = riskLevel,
            ["resultJson"] = resultJson,
            ["status"] = status,
            ["approvalId"] = (JsonNode?)null,
        });
    }

    private static bool MatchesKeyword(JsonNode item, string kw) =>
        item.ToJsonString(JsonOpts).Contains(kw, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<JsonNode> ApplyFilter(IEnumerable<JsonNode> items, JsonNode filterNode)
    {
        if (filterNode is JsonObject objFilter)
        {
            return items.Where(item => MatchesObjectFilter(item, objFilter));
        }
        if (filterNode is JsonValue val && val.GetValueKind() == JsonValueKind.String)
        {
            var expr = val.GetValue<string>();
            var clauses = expr.Split(AndSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return items.Where(item => clauses.All(c => MatchesClause(item, c)));
        }
        return items;
    }

    private static bool MatchesObjectFilter(JsonNode item, JsonObject filterObj)
    {
        foreach (var kv in filterObj)
        {
            if (kv.Value is JsonObject opObj)
            {
                if (opObj.Any(k => k.Key is "eq" or "neq" or "gt" or "gte" or "lt" or "lte" or "contains"))
                {
                    var actual = ResolveDotPath(item, kv.Key);
                    foreach (var op in opObj)
                    {
                        if (!EvaluateOp(actual, op.Key, op.Value)) return false;
                    }
                }
                else
                {
                    var nested = (item as JsonObject)?[kv.Key];
                    if (nested is null || !MatchesObjectFilter(nested, opObj)) return false;
                }
            }
            else
            {
                var actual = ResolveDotPath(item, kv.Key);
                if (!EvaluateOp(actual, "eq", kv.Value)) return false;
            }
        }
        return true;
    }

    private static bool MatchesClause(JsonNode item, string clause)
    {
        foreach (var op in new[] { ">=", "<=", "!=", "=", ">", "<", "~" })
        {
            var idx = clause.IndexOf(op, StringComparison.Ordinal);
            if (idx > 0)
            {
                var path = clause[..idx].Trim();
                var rhs = clause[(idx + op.Length)..].Trim().Trim('\'', '"');
                var actual = ResolveDotPath(item, path);
                var opName = op switch
                {
                    ">=" => "gte",
                    "<=" => "lte",
                    "!=" => "neq",
                    "=" => "eq",
                    ">" => "gt",
                    "<" => "lt",
                    "~" => "contains",
                    _ => "eq",
                };
                return EvaluateOp(actual, opName, JsonValue.Create(rhs));
            }
        }
        return true;
    }

    private static JsonNode? ResolveDotPath(JsonNode? node, string path)
    {
        var cur = node;
        foreach (var seg in path.Split('.'))
        {
            if (cur is JsonObject obj && obj.TryGetPropertyValue(seg, out var next))
            {
                cur = next;
            }
            else
            {
                return null;
            }
        }
        return cur;
    }

    private static bool EvaluateOp(JsonNode? actual, string op, JsonNode? expected)
    {
        if (actual is null) return false;
        var aStr = actual is JsonValue av ? av.ToString() : actual.ToJsonString(JsonOpts);
        var eStr = expected is JsonValue ev ? ev.ToString() : expected?.ToJsonString(JsonOpts) ?? string.Empty;

        if (op == "contains")
            return aStr.Contains(eStr, StringComparison.OrdinalIgnoreCase);

        if (double.TryParse(aStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var aNum) &&
            double.TryParse(eStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var eNum))
        {
            return op switch
            {
                "eq" => Math.Abs(aNum - eNum) < 1e-9,
                "neq" => Math.Abs(aNum - eNum) >= 1e-9,
                "gt" => aNum > eNum,
                "gte" => aNum >= eNum,
                "lt" => aNum < eNum,
                "lte" => aNum <= eNum,
                _ => false,
            };
        }

        return op switch
        {
            "eq" => string.Equals(aStr, eStr, StringComparison.OrdinalIgnoreCase),
            "neq" => !string.Equals(aStr, eStr, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static List<JsonNode> SortItems(List<JsonNode> items, string sortBy, bool desc)
    {
        var ordered = items
            .Select((item, idx) => (Item: item, Index: idx, Key: ResolveDotPath(item, sortBy)))
            .OrderBy(x => x.Key is null ? 1 : 0);

        ordered = desc
            ? ordered.ThenByDescending(x => x.Key is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : double.MinValue)
                     .ThenByDescending(x => x.Key?.ToString() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            : ordered.ThenBy(x => x.Key is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : double.MaxValue)
                     .ThenBy(x => x.Key?.ToString() ?? string.Empty, StringComparer.OrdinalIgnoreCase);

        return ordered.ThenBy(x => x.Index).Select(x => x.Item).ToList();
    }

    private static JsonObject BuildQueryJsonData(
        string refId,
        int totalItems,
        int totalMatched,
        int offset,
        int limit,
        bool hasMore,
        List<JsonNode> pageItems,
        bool truncatedAtBoundary) =>
        new()
        {
            ["resultRef"] = refId,
            ["totalItems"] = totalItems,
            ["totalMatched"] = totalMatched,
            ["offset"] = offset,
            ["limit"] = limit,
            ["hasMore"] = hasMore,
            ["truncatedAtArrayBoundary"] = truncatedAtBoundary,
            ["format"] = "json",
            ["items"] = new JsonArray(pageItems.Select(x => x.DeepClone()).ToArray()),
        };

    private static List<string> ExtractColumns(List<JsonNode> items)
    {
        var cols = new List<string>();
        foreach (var item in items)
        {
            if (item is JsonObject obj)
            {
                foreach (var k in obj.Select(kv => kv.Key))
                {
                    if (!cols.Contains(k, StringComparer.Ordinal) && cols.Count < 12)
                    {
                        cols.Add(k);
                    }
                }
            }
        }
        return cols;
    }

    private static string BuildMarkdown(List<string> cols, List<JsonNode> items)
    {
        if (items.Count == 0 || cols.Count == 0) return "_（无匹配结果）_";
        var sb = new StringBuilder();
        sb.Append("| ").Append(string.Join(" | ", cols)).AppendLine(" |");
        sb.Append("| ").Append(string.Join(" | ", cols.Select(_ => "---"))).AppendLine(" |");
        foreach (var item in items)
        {
            var obj = item as JsonObject;
            var vals = cols.Select(c =>
            {
                var raw = obj?[c]?.ToString() ?? string.Empty;
                var clean = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Replace("\\", "\\\\").Replace("|", "\\|");
                return clean.Length > 80 ? clean[..80] : clean;
            });
            sb.Append("| ").Append(string.Join(" | ", vals)).AppendLine(" |");
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildTsv(List<string> cols, List<JsonNode> items)
    {
        if (items.Count == 0 || cols.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join('\t', cols));
        foreach (var item in items)
        {
            var obj = item as JsonObject;
            var vals = cols.Select(c =>
            {
                var raw = obj?[c]?.ToString() ?? string.Empty;
                var clean = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
                return clean.Length > 80 ? clean[..80] : clean;
            });
            sb.AppendLine(string.Join('\t', vals));
        }
        return sb.ToString().TrimEnd();
    }

    private static JsonObject WrapToolEnvelope(bool success, JsonObject? data, int errorCode = 0, string errorMessage = "", bool retryable = false) =>
        new()
        {
            ["success"] = success,
            ["data"] = data,
            ["usage"] = new JsonObject { ["unit"] = "call", ["quantity"] = 1, ["costCents"] = 0 },
            ["error"] = success ? null : new JsonObject { ["code"] = errorCode, ["message"] = errorMessage, ["retryable"] = retryable },
            ["server"] = new JsonObject { ["name"] = "wizstar-harness", ["version"] = "1.0.0", ["toolVersion"] = "1.0.0", ["elapsedMs"] = 1 },
            ["traceId"] = $"tr_{Guid.NewGuid():N}"[..16],
            ["replayed"] = false,
        };

    private static bool TryExtractTextWrappedError(McpToolCallResult res, out string? errorMsg)
    {
        errorMsg = null;
        if (res.ToolEnvelopeJson is { } env)
        {
            JsonElement textEl = default;
            var hasWrappedText =
                (env.TryGetProperty("text", out textEl) && textEl.ValueKind == JsonValueKind.String) ||
                (env.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object &&
                 dataEl.TryGetProperty("text", out textEl) && textEl.ValueKind == JsonValueKind.String);

            if (hasWrappedText)
            {
                try
                {
                    using var doc = JsonDocument.Parse(textEl.GetString()!);
                    if (doc.RootElement.TryGetProperty("success", out var s) && !s.GetBoolean())
                    {
                        errorMsg = doc.RootElement.TryGetProperty("error", out var e)
                            ? e.ToString()
                            : "Wrapped MCP error";
                        return true;
                    }
                }
                catch (JsonException)
                {
                }
            }
            if (env.TryGetProperty("success", out var okEl) && !okEl.GetBoolean())
            {
                errorMsg = env.TryGetProperty("error", out var errEl) ? errEl.ToString() : "MCP error";
                return true;
            }
        }
        if (res.IsError)
        {
            errorMsg = res.Text;
            return true;
        }
        return false;
    }

    private static IEnumerable<(string OfferId, string SupplierName, int UnitCents, int ShipCents, int Moq, string RawJson)> ExtractOffersFromMcp(
        McpToolCallResult res,
        int maxOffers)
    {
        if (res.ToolEnvelopeJson is not { } env ||
            !env.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("offers", out var offersEl) ||
            offersEl.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var o in offersEl.EnumerateArray())
        {
            var offerId = o.TryGetProperty("offerId", out var oid) ? oid.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(offerId)) continue;
            var supplierName = o.TryGetProperty("supplierName", out var sn)
                ? sn.GetString() ?? "1688供应商"
                : (o.TryGetProperty("supplier", out var supObj) && supObj.TryGetProperty("name", out var supN) ? supN.GetString() ?? "1688供应商" : "1688供应商");
            var unitCents = o.TryGetProperty("unitPriceCents", out var up) ? up.GetInt32() : 1000;
            var shipCents = Math.Max(0, o.TryGetProperty("shippingFeeCents", out var sf) ? sf.GetInt32() : 0);
            var moq = Math.Max(1, o.TryGetProperty("moq", out var m) ? m.GetInt32() : 1);
            yield return (offerId, supplierName, unitCents, shipCents, moq, o.GetRawText());
        }
    }

    private static bool IsInternalRequest(HttpContext ctx)
    {
        if (!string.Equals(ctx.Request.Headers["X-Wizstar-Internal"].FirstOrDefault(), "1", StringComparison.Ordinal))
        {
            return false;
        }
        var ip = ctx.Connection.RemoteIpAddress;
        return ip is not null && IPAddress.IsLoopback(ip);
    }

    private static string NormalizeTitle(string title)
    {
        var nfkc = title.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        return NonWordRegex().Replace(nfkc, string.Empty);
    }

    [GeneratedRegex(@"[\p{P}\p{S}\s]+")]
    private static partial Regex NonWordRegex();

    private static bool BackfillCandidate(CandidateRecord c, string? imageUrl, int priceSuggested)
    {
        var changed = false;
        if (string.IsNullOrWhiteSpace(c.ImageUrl) && !string.IsNullOrWhiteSpace(imageUrl))
        {
            c.ImageUrl = imageUrl;
            changed = true;
        }
        if (c.PriceSuggestedCents <= 0 && priceSuggested > 0)
        {
            c.PriceSuggestedCents = priceSuggested;
            changed = true;
        }
        return changed;
    }

    private static string SanitizeTitle(string title, bool forMarkdown)
    {
        var s = title.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        if (forMarkdown) s = s.Replace("\\", "\\\\").Replace("|", "\\|");
        if (s.Length > 40)
        {
            s = SafeSurrogateSlice(s, 40);
        }
        return s;
    }

    private static JsonObject ToCandidateJson(CandidateRecord c) =>
        new()
        {
            ["id"] = c.Id,
            ["taskId"] = c.TaskId,
            ["productId"] = c.ProductId,
            ["title"] = c.Title,
            ["titleNorm"] = c.TitleNorm,
            ["imageUrl"] = c.ImageUrl,
            ["priceMinCents"] = c.PriceMinCents,
            ["priceSuggestedCents"] = c.PriceSuggestedCents,
            ["priceMaxCents"] = c.PriceMaxCents,
            ["orders"] = c.Orders,
            ["metrics"] = new JsonObject
            {
                ["payAmountCents"] = 0,
                ["clicks"] = 0,
                ["orders"] = c.Orders,
                ["payRate"] = 0.0,
            },
            ["bestRank"] = c.BestRank,
            ["status"] = c.Status,
            ["aiReviewStatus"] = c.AiReviewStatus,
            ["infringeRiskLevel"] = c.InfringeRiskLevel,
            ["infringeReason"] = c.InfringeReason,
            ["sellingPointsJson"] = c.SellingPointsJson,
            ["aiSummary"] = c.AiSummary,
            ["aiReviewedAt"] = c.AiReviewedAt,
        };

    private static IResult ApiFail(HttpContext ctx, int code, string msg, int status) =>
        Results.Json(new
        {
            success = false,
            data = (object?)null,
            error = new { code, message = msg, traceId = ctx.TraceIdentifier },
            traceId = ctx.TraceIdentifier,
        }, statusCode: status);

    private static IResult ValidationError(HttpContext ctx, string msg) =>
        ApiFail(ctx, 40001, msg, StatusCodes.Status400BadRequest);

    private static async Task WriteSseEventAsync(HttpContext ctx, string eventName, object? payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        await ctx.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", Encoding.UTF8);
        await ctx.Response.Body.FlushAsync();
    }

    private static async Task<JsonObject?> ReadJsonObjectAsync(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return JsonNode.Parse(raw) as JsonObject;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private void SeedInitialPlatformState()
    {
        _mcpServers["mcp-douyin-compass"] = new McpServerRecord
        {
            Id = "mcp-douyin-compass",
            Name = "抖店罗盘选品（本地）",
            Transport = "http",
            Url = McpCompassBaseUrl ?? "http://127.0.0.1:5206",
            AuthType = "none",
            AutoStart = true,
            Builtin = true,
            Status = "Connected",
            Tools =
            [
                "get_compass_categories",
                "get_compass_product_rank",
                "get_compass_search_words",
                "get_compass_word_products",
                "meta.describe",
                "meta.health",
                "meta.list_operations",
            ],
        };

        _mcpServers["mcp-1688"] = new McpServerRecord
        {
            Id = "mcp-1688",
            Name = "1688 采购（本地）",
            Transport = "http",
            Url = Mcp1688BaseUrl ?? "http://127.0.0.1:5207",
            AuthType = "none",
            AutoStart = true,
            Builtin = true,
            Status = "Connected",
            Tools =
            [
                "search_by_image",
                "search_products",
                "get_offer",
                "meta.describe",
                "meta.health",
                "meta.list_operations",
            ],
        };

        _mcpServers["mcp-weixin-shop"] = new McpServerRecord
        {
            Id = "mcp-weixin-shop",
            Name = "微信小店（本地）",
            Transport = "http",
            Url = McpWxShopBaseUrl ?? "http://127.0.0.1:5204",
            AuthType = "hmac",
            AuthKeyId = WxShopHmacKeyId ?? "shop-1",
            AutoStart = true,
            Builtin = true,
            Status = "Connected",
            Tools =
            [
                "get_product_detail",
                "get_publish_status",
                "list_drafts",
                "meta.describe",
                "meta.health",
                "meta.list_operations",
                "publish_product",
                "save_product_draft",
                "search_products",
                "unpublish_product",
                "update_price_stock",
                "upload_media",
                "shop.get_info",
            ],
        };

        var scoutSlices = new ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal);
        scoutSlices["mcp-douyin-compass"] =
        [
            "get_compass_categories",
            "get_compass_product_rank",
            "get_compass_search_words",
            "get_compass_word_products",
            "meta.describe",
            "meta.health",
            "meta.list_operations",
        ];
        _agentMcpSlices["scout"] = scoutSlices;

        var commanderSlices = new ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal);
        commanderSlices["mcp-douyin-compass"] = [];
        commanderSlices["mcp-1688"] = [];
        commanderSlices["mcp-weixin-shop"] = [];
        _agentMcpSlices["commander"] = commanderSlices;

        var publisherSlices = new ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal);
        publisherSlices["mcp-weixin-shop"] =
        [
            "get_product_detail",
            "get_publish_status",
            "list_drafts",
            "meta.describe",
            "meta.health",
            "meta.list_operations",
            "publish_product",
            "save_product_draft",
            "search_products",
            "shop.*",
            "unpublish_product",
            "update_price_stock",
            "upload_media",
        ];
        _agentMcpSlices["publisher"] = publisherSlices;

        if (!string.IsNullOrWhiteSpace(_options.SeedApiKeyFilePath) && File.Exists(_options.SeedApiKeyFilePath))
        {
            var content = File.ReadAllText(_options.SeedApiKeyFilePath, Encoding.UTF8);
            var creds = E2ETestConfig.ParseApiKeyContent(content);
            var now = DateTimeOffset.UtcNow;
            _stores["wx_jjlp"] = new StoreRecord
            {
                ShopId = "wx_jjlp",
                ShopName = creds.ShopName,
                Platform = "weixin_shop",
                AuthStatus = "valid",
                AppId = creds.AppId,
                AppSecret = creds.AppSecret,
                DailyListingLimit = 30,
                DsrScore = 4.80m,
                CreatedAt = now,
                UpdatedAt = now,
            };
        }
    }

    private static string[] GetAgentAllowedTools(string agentKey) =>
        agentKey.ToLowerInvariant() switch
        {
            "creative" =>
            [
                "builtin.get_workspace_status",
                "builtin.query_result",
                "builtin.save_scratch_note",
                "mcp-1688.get_offer",
            ],
            "publisher" =>
            [
                "mcp-1688.*",
                "mcp-weixin-shop.*",
                "builtin.get_workspace_status",
                "builtin.query_result",
            ],
            _ => AllowedToolsList,
        };

    private IResult HandleListMcpServers(HttpContext ctx)
    {
        var list = _mcpServers.Values
            .OrderBy(s => s.Id, StringComparer.Ordinal)
            .Select(s => new
            {
                id = s.Id,
                name = s.Name,
                transport = s.Transport,
                url = ResolveMcpServerUrl(s),
                authType = s.AuthType,
                authKeyId = s.AuthKeyId,
                autoStart = s.AutoStart,
                builtin = s.Builtin,
                state = s.Status.ToLowerInvariant(),
            })
            .ToList();

        return Results.Ok(new { success = true, data = list, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private IResult HandleListMcpTools(HttpContext ctx)
    {
        var tools = new List<object>();
        foreach (var server in _mcpServers.Values.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            if (!string.Equals(server.Status, "Connected", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            foreach (var toolName in server.Tools)
            {
                tools.Add(new
                {
                    serverId = server.Id,
                    name = toolName,
                    qualifiedName = $"{server.Id}.{toolName}",
                    xRisk = toolName.StartsWith("save_", StringComparison.Ordinal) || toolName.StartsWith("publish_", StringComparison.Ordinal)
                        ? "write"
                        : "read",
                });
            }
        }

        return Results.Ok(new { success = true, data = tools, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleHandshakeMcpServerAsync(string id, HttpContext ctx)
    {
        if (!_mcpServers.TryGetValue(id, out var server))
        {
            return ApiFail(ctx, 40401, $"MCP server '{id}' not found.", StatusCodes.Status404NotFound);
        }

        var url = ResolveMcpServerUrl(server);
        if (!string.IsNullOrWhiteSpace(url))
        {
            try
            {
                using var probe = new McpJsonRpcProbe(
                    url,
                    server.AuthType == "hmac" ? (WxShopHmacKeyId ?? server.AuthKeyId) : null,
                    server.AuthType == "hmac" ? WxShopHmacSecret : null);
                var init = await probe.InitializeAsync(ct: ctx.RequestAborted);
                if (init.IsRpcSuccess)
                {
                    server.Status = "Connected";
                }
            }
            catch
            {
                server.Status = "Error";
            }
        }

        return Results.Ok(new
        {
            success = true,
            data = new { id = server.Id, state = server.Status.ToLowerInvariant(), toolCount = server.Tools.Count },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private static async Task<IResult> HandleProbeMcpServerAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx);
        var url = body?["url"]?.GetValue<string>()?.Trim();
        var serverId = body?["id"]?.GetValue<string>()?.Trim() ?? "probe";
        if (string.IsNullOrWhiteSpace(url))
        {
            return ValidationError(ctx, "url is required.");
        }

        var authType = body?["authType"]?.GetValue<string>();
        var keyId = body?["authKeyId"]?.GetValue<string>();
        var secret = body?["authSecret"]?.GetValue<string>();

        using var probe = new McpJsonRpcProbe(url, authType == "hmac" ? keyId : null, authType == "hmac" ? secret : null);
        var init = await probe.InitializeAsync(ct: ctx.RequestAborted);
        return Results.Ok(new
        {
            success = true,
            data = new { id = serverId, ok = init.IsRpcSuccess, statusCode = (int)init.StatusCode },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private string ResolveMcpServerUrl(McpServerRecord s) => s.Id switch
    {
        "mcp-douyin-compass" => McpCompassBaseUrl ?? s.Url,
        "mcp-1688" => Mcp1688BaseUrl ?? s.Url,
        "mcp-weixin-shop" => McpWxShopBaseUrl ?? s.Url,
        _ => s.Url,
    };

    private IResult HandleGetAgentMcpSlices(string key, HttpContext ctx)
    {
        if (!ValidAgents.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            return ApiFail(ctx, 40401, $"Unknown agent '{key}'.", StatusCodes.Status404NotFound);
        }

        var normalizedKey = key.ToLowerInvariant();
        var slicesMap = _agentMcpSlices.GetOrAdd(normalizedKey, _ => new ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal));
        var slicesOut = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var kv in slicesMap)
        {
            slicesOut[kv.Key] = kv.Value.ToArray();
        }

        return Results.Ok(new
        {
            success = true,
            data = new { agentKey = normalizedKey, slices = slicesOut },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandlePutAgentMcpSliceAsync(string key, string serverId, HttpContext ctx)
    {
        if (!ValidAgents.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            return ApiFail(ctx, 40401, $"Unknown agent '{key}'.", StatusCodes.Status404NotFound);
        }
        if (!_mcpServers.ContainsKey(serverId))
        {
            return ApiFail(ctx, 40401, $"Unknown MCP server '{serverId}'.", StatusCodes.Status404NotFound);
        }

        var body = await ReadJsonObjectAsync(ctx);
        if (body?["tools"] is not JsonArray toolsArr)
        {
            return ValidationError(ctx, "'tools' array is required.");
        }
        if (toolsArr.Count > 2000)
        {
            return ValidationError(ctx, "Tool slice count cannot exceed 2000.");
        }

        var tools = new List<string>();
        foreach (var item in toolsArr)
        {
            if (item is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                var s = v.GetValue<string>().Trim();
                if (!string.IsNullOrEmpty(s)) tools.Add(s);
            }
        }

        var normalizedKey = key.ToLowerInvariant();
        var slicesMap = _agentMcpSlices.GetOrAdd(normalizedKey, _ => new ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal));
        slicesMap[serverId] = tools;

        return Results.Ok(new
        {
            success = true,
            data = new { agentKey = normalizedKey, serverId, tools },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private IResult HandleDeleteAgentMcpSlice(string key, string serverId, HttpContext ctx)
    {
        if (!ValidAgents.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            return ApiFail(ctx, 40401, $"Unknown agent '{key}'.", StatusCodes.Status404NotFound);
        }
        var normalizedKey = key.ToLowerInvariant();
        var cleared = false;
        if (_agentMcpSlices.TryGetValue(normalizedKey, out var slicesMap))
        {
            cleared = slicesMap.TryRemove(serverId, out _);
        }

        return Results.Ok(new
        {
            success = true,
            data = new { agentKey = normalizedKey, serverId, cleared },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private IResult HandleListShops(HttpContext ctx)
    {
        var keyword = ctx.Request.Query["keyword"].FirstOrDefault()?.Trim();
        var allStores = _stores.Values.OrderBy(s => s.ShopId, StringComparer.Ordinal).ToList();

        var filtered = string.IsNullOrWhiteSpace(keyword)
            ? allStores
            : allStores.Where(s =>
                    s.ShopName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    s.ShopId.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    GetPlatformLabel(s.Platform).Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    s.Platform.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var rows = filtered.Select(ToStoreViewObject).ToList();
        var stats = new object[]
        {
            new { label = "已绑定店铺", value = allStores.Count.ToString(CultureInfo.InvariantCulture), unit = "家" },
            new { label = "授权正常", value = allStores.Count(s => string.Equals(s.AuthStatus, "valid", StringComparison.OrdinalIgnoreCase)).ToString(CultureInfo.InvariantCulture), unit = "家" },
            new { label = "今日 GMV", value = "¥0.00", unit = "" },
            new { label = "临期授权", value = allStores.Count(s => string.Equals(s.AuthStatus, "expired", StringComparison.OrdinalIgnoreCase)).ToString(CultureInfo.InvariantCulture), unit = "家" },
        };

        return Results.Ok(new
        {
            success = true,
            data = new { stats, rows, total = rows.Count },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleCreateShopAsync(HttpContext ctx)
    {
        JsonObject? body;
        try
        {
            body = await ReadJsonObjectAsync(ctx);
        }
        catch (JsonException)
        {
            return ValidationError(ctx, "请求体 JSON 格式非法");
        }

        if (body is null)
        {
            return ValidationError(ctx, "请求体不能为空");
        }

        var shopName = body["shopName"]?.GetValue<string>()?.Trim() ?? string.Empty;
        if (shopName.Length == 0 || shopName.Length > 64)
        {
            return ValidationError(ctx, "shopName 长度需在 1..64 之间");
        }

        var appId = body["appId"]?.GetValue<string>()?.Trim() ?? string.Empty;
        if (appId.Length == 0 || appId.Length > 128)
        {
            return ValidationError(ctx, "appId 长度需在 1..128 之间");
        }

        var appSecret = body["appSecret"]?.GetValue<string>()?.Trim() ?? string.Empty;
        if (appSecret.Length == 0)
        {
            return ValidationError(ctx, "appSecret 不能为空");
        }

        var platform = (body["platform"]?.GetValue<string>()?.Trim() ?? "weixin_shop").ToLowerInvariant();
        if (platform.Length == 0) platform = "weixin_shop";
        if (platform.Length > 32)
        {
            return ValidationError(ctx, "platform 长度不能超过 32");
        }

        var shopId = body["shopId"]?.GetValue<string>()?.Trim();
        if (!string.IsNullOrEmpty(shopId))
        {
            if (shopId.Length > 64)
            {
                return ValidationError(ctx, "shopId 长度不能超过 64");
            }
            if (_stores.ContainsKey(shopId))
            {
                return ApiFail(ctx, 40001, $"shopId '{shopId}' 已存在", StatusCodes.Status409Conflict);
            }
        }
        else
        {
            var prefix = platform switch
            {
                "weixin_shop" => "wx",
                "douyin" => "dy",
                "pinduoduo" => "pdd",
                _ => "shop",
            };
            shopId = $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 9)];
        }

        if (!TryParseSettingsNode(body, out var settingsJson, out var settingsErr))
        {
            return ValidationError(ctx, settingsErr!);
        }

        var dailyLimit = Math.Clamp(ReadIntNode(body["dailyListingLimit"]) ?? 30, 1, 500);
        var dsrScore = Math.Clamp(ReadDecimalNode(body["dsrScore"]) ?? 4.80m, 0m, 5.00m);
        var authStatus = NormalizeAuthStatus(body["authStatus"]?.GetValue<string>());
        var now = DateTimeOffset.UtcNow;

        var record = new StoreRecord
        {
            ShopId = shopId,
            ShopName = shopName,
            Platform = platform,
            AuthStatus = authStatus,
            AppId = appId,
            AppSecret = appSecret,
            DailyListingLimit = dailyLimit,
            DsrScore = dsrScore,
            BrowserEnvId = body["browserEnvId"]?.GetValue<string>(),
            SettingsJson = settingsJson,
            CreatedAt = now,
            UpdatedAt = now,
        };

        if (!_stores.TryAdd(shopId, record))
        {
            return ApiFail(ctx, 40001, $"shopId '{shopId}' 已存在", StatusCodes.Status409Conflict);
        }

        return Results.Ok(new { success = true, data = ToStoreViewObject(record), error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleUpdateShopAsync(string shopId, HttpContext ctx)
    {
        if (!_stores.TryGetValue(shopId, out var store))
        {
            return ApiFail(ctx, 40401, $"店铺 '{shopId}' 不存在", StatusCodes.Status404NotFound);
        }

        JsonObject? body;
        try
        {
            body = await ReadJsonObjectAsync(ctx);
        }
        catch (JsonException)
        {
            return ValidationError(ctx, "请求体 JSON 格式非法");
        }

        if (body is null)
        {
            return ValidationError(ctx, "请求体不能为空");
        }

        if (body.TryGetPropertyValue("shopName", out var nameNode) && nameNode is not null)
        {
            var shopName = nameNode.GetValue<string>().Trim();
            if (shopName.Length == 0 || shopName.Length > 64)
            {
                return ValidationError(ctx, "shopName 长度需在 1..64 之间");
            }
            store.ShopName = shopName;
        }

        if (body.TryGetPropertyValue("platform", out var platNode) && platNode is not null)
        {
            var platform = platNode.GetValue<string>().Trim().ToLowerInvariant();
            if (platform.Length == 0 || platform.Length > 32)
            {
                return ValidationError(ctx, "platform 长度需在 1..32 之间");
            }
            store.Platform = platform;
        }

        if (body.TryGetPropertyValue("appId", out var appIdNode) && appIdNode is not null)
        {
            var appId = appIdNode.GetValue<string>().Trim();
            if (appId.Length == 0 || appId.Length > 128)
            {
                return ValidationError(ctx, "appId 长度需在 1..128 之间");
            }
            store.AppId = appId;
        }

        if (body.TryGetPropertyValue("appSecret", out var secretNode) && secretNode is not null)
        {
            var secret = secretNode.GetValue<string>().Trim();
            if (!string.IsNullOrEmpty(secret))
            {
                store.AppSecret = secret;
            }
        }

        if (body.ContainsKey("settings") || body.ContainsKey("settingsJson"))
        {
            if (!TryParseSettingsNode(body, out var settingsJson, out var settingsErr))
            {
                return ValidationError(ctx, settingsErr!);
            }
            store.SettingsJson = settingsJson;
        }

        if (body.TryGetPropertyValue("dailyListingLimit", out var limitNode) && limitNode is not null)
        {
            store.DailyListingLimit = Math.Clamp(ReadIntNode(limitNode) ?? store.DailyListingLimit, 1, 500);
        }

        if (body.TryGetPropertyValue("dsrScore", out var dsrNode) && dsrNode is not null)
        {
            store.DsrScore = Math.Clamp(ReadDecimalNode(dsrNode) ?? store.DsrScore, 0m, 5.00m);
        }

        if (body.TryGetPropertyValue("authStatus", out var authNode) && authNode is not null)
        {
            store.AuthStatus = NormalizeAuthStatus(authNode.GetValue<string>());
        }

        store.UpdatedAt = DateTimeOffset.UtcNow;
        return Results.Ok(new { success = true, data = ToStoreViewObject(store), error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private IResult HandleDeleteShop(string shopId, HttpContext ctx)
    {
        if (!_stores.TryRemove(shopId, out _))
        {
            return ApiFail(ctx, 40401, $"店铺 '{shopId}' 不存在", StatusCodes.Status404NotFound);
        }

        return Results.Ok(new
        {
            success = true,
            data = new { deleted = true, shopId },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleVerifyShopAsync(string shopId, HttpContext ctx)
    {
        if (!_stores.TryGetValue(shopId, out var store))
        {
            return ApiFail(ctx, 40401, $"店铺 '{shopId}' 不存在", StatusCodes.Status404NotFound);
        }

        if (string.IsNullOrWhiteSpace(store.AppId) || string.IsNullOrWhiteSpace(store.AppSecret))
        {
            return ValidationError(ctx, "店铺缺少 AppID 或 AppSecret");
        }

        int totalOnline = 0;
        if (!string.IsNullOrWhiteSpace(McpWxShopBaseUrl))
        {
            try
            {
                using var probe = new McpJsonRpcProbe(
                    McpWxShopBaseUrl,
                    WxShopHmacKeyId,
                    WxShopHmacSecret);

                var init = await probe.InitializeAsync(ct: ctx.RequestAborted);
                if (!init.IsRpcSuccess)
                {
                    return ApiFail(ctx, 50001, "mcp-weixin-shop 握手失败", StatusCodes.Status502BadGateway);
                }

                await probe.SendInitializedNotificationAsync(ctx.RequestAborted);
                probe.SetShopCredential(new ShopCredentialInfo(store.AppId, store.AppSecret, store.ShopId));
                var callRes = await probe.CallToolAsync("search_products", new
                {
                    page = 1,
                    pageSize = 1,
                    maxScan = 1,
                    status = 5,
                }, ctx.RequestAborted);

                if (TryExtractTextWrappedError(callRes, out var errMsg))
                {
                    var text = $"{errMsg} {callRes.Text}";
                    if (CredentialErrorMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase)))
                    {
                        store.AuthStatus = "expired";
                        store.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                    return ApiFail(ctx, 43010, errMsg ?? "微信小店凭证校验失败", StatusCodes.Status502BadGateway);
                }

                if (callRes.ToolEnvelopeJson is { } env &&
                    env.TryGetProperty("data", out var dataEl) &&
                    ((dataEl.TryGetProperty("total", out var totEl) && totEl.TryGetInt32(out var tot)) ||
                     (dataEl.TryGetProperty("totalNum", out totEl) && totEl.TryGetInt32(out tot))))
                {
                    totalOnline = Math.Max(0, tot);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return ApiFail(ctx, 50001, $"无法连接 mcp-weixin-shop: {ex.Message}", StatusCodes.Status502BadGateway);
            }
        }
        else if (store.AppSecret.Contains("invalid", StringComparison.OrdinalIgnoreCase) ||
                 store.AppSecret.Contains("bad", StringComparison.OrdinalIgnoreCase) ||
                 store.AppSecret.Contains("expired", StringComparison.OrdinalIgnoreCase))
        {
            store.AuthStatus = "expired";
            store.UpdatedAt = DateTimeOffset.UtcNow;
            return ApiFail(ctx, 43010, "UPSTREAM_CREDENTIAL 40125: invalid appsecret", StatusCodes.Status502BadGateway);
        }

        var now = DateTimeOffset.UtcNow;
        store.AuthStatus = "valid";
        store.LastSyncAt = now;
        store.UpdatedAt = now;

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                shopId = store.ShopId,
                verified = true,
                authStatus = store.AuthStatus,
                lastSyncAt = now.ToString("O"),
                totalOnlineProducts = totalOnline,
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private IResult HandleListProducts(HttpContext ctx)
    {
        var rows = _projects.Values
            .OrderByDescending(p => p.Id)
            .Select(ToStudioProjectObject)
            .ToList();
        var today = DateTimeOffset.UtcNow.Date;
        var stats = new object[]
        {
            new { label = "在售商品", value = _projects.Values.Count(p => p.Status == "published").ToString("N0", CultureInfo.InvariantCulture), unit = "个" },
            new { label = "待上架", value = _projects.Values.Count(p => p.Status is "pending_review" or "creative_ready").ToString("N0", CultureInfo.InvariantCulture), unit = "个" },
            new { label = "今日新增", value = _projects.Values.Count(p => p.CreatedAt.Date == today).ToString("N0", CultureInfo.InvariantCulture), unit = "个" },
            new { label = "缺货预警", value = "0", unit = "个" },
        };
        return Results.Ok(new { success = true, data = new { stats, rows, total = rows.Count }, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleCreateProductAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx);
        var title = body?["title"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            return ValidationError(ctx, "title is required.");
        }

        var id = Interlocked.Increment(ref _projectSeq);
        var proj = new StudioProjectRecord
        {
            Id = id,
            ProjectNo = $"SKU-{id:D5}",
            Title = title,
            Status = "scouted",
            ShopId = body?["shopId"]?.GetValue<string>(),
            OfferId = body?["offerId"]?.GetValue<string>(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _projects[id] = proj;
        return Results.Ok(new { success = true, data = ToStudioProjectObject(proj), error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandlePromoteCandidateAsync(long candidateId, HttpContext ctx)
    {
        if (!_candidates.TryGetValue(candidateId, out var candidate))
        {
            return ApiFail(ctx, 40401, $"Candidate {candidateId} not found.", StatusCodes.Status404NotFound);
        }

        var body = await ReadJsonObjectAsync(ctx);
        var existing = _projects.Values.FirstOrDefault(p => p.CandidateId == candidateId);
        if (existing is not null)
        {
            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    alreadyPromoted = true,
                    candidateId,
                    project = ToStudioProjectObject(existing),
                },
                error = (object?)null,
                traceId = ctx.TraceIdentifier,
            });
        }

        var selectedQuote = _quotes.TryGetValue(candidateId, out var qList)
            ? qList.FirstOrDefault(q => q.IsSelected) ?? qList.FirstOrDefault()
            : null;

        var id = Interlocked.Increment(ref _projectSeq);
        var status = selectedQuote is not null ? "sourced" : "scouted";
        var proj = new StudioProjectRecord
        {
            Id = id,
            ProjectNo = $"SKU-{id:D5}",
            Title = candidate.Title,
            Status = status,
            CandidateId = candidateId,
            ShopId = body?["shopId"]?.GetValue<string>() ?? "wx_jjlp",
            OfferId = selectedQuote?.OfferId ?? "674199987929",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _projects[id] = proj;
        candidate.Status = "promoted";

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                alreadyPromoted = false,
                candidateId,
                project = ToStudioProjectObject(proj),
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private IResult HandleListStudioProjects(HttpContext ctx)
    {
        var projects = _projects.Values.OrderByDescending(p => p.Id).ToList();
        var rows = projects.Select(ToStudioProjectObject).ToList();
        var allMedia = _media.Values.ToList();
        var summary = new
        {
            totalProjects = projects.Count,
            totalMedia = allMedia.Count,
            aiGeneratedMedia = allMedia.Count(m => string.Equals(m.SourceType, "ai_generated", StringComparison.OrdinalIgnoreCase)),
            creativeReadyCount = projects.Count(p => string.Equals(p.Status, "creative_ready", StringComparison.OrdinalIgnoreCase)),
        };
        return Results.Ok(new { success = true, data = new { summary, rows, total = rows.Count }, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private IResult HandleGetStudioProjectMedia(long projectId, HttpContext ctx)
    {
        if (!_projects.TryGetValue(projectId, out var proj))
        {
            return ApiFail(ctx, 40401, $"Project {projectId} not found.", StatusCodes.Status404NotFound);
        }

        var mediaRecords = _media.Values
            .Where(m => m.ProjectId == projectId)
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.Id)
            .ToList();
        var items = mediaRecords.Select(ToStudioMediaObject).ToList();
        var counts = BuildMediaCountsObject(mediaRecords);
        return Results.Ok(new
        {
            success = true,
            data = new
            {
                project = ToStudioProjectObject(proj),
                media = items,
                counts,
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleStudioCollect1688Async(long projectId, HttpContext ctx)
    {
        if (!_projects.TryGetValue(projectId, out var proj))
        {
            return ApiFail(ctx, 40401, $"Project {projectId} not found.", StatusCodes.Status404NotFound);
        }

        var body = await ReadJsonObjectAsync(ctx);
        var offerId = body?["offerId"]?.GetValue<string>()?.Trim() ?? proj.OfferId ?? "674199987929";

        var mainImages = new List<string>();
        var detailImages = new List<string>();
        string? videoUrl = null;

        if (!string.IsNullOrWhiteSpace(Mcp1688BaseUrl))
        {
            using var probe = new McpJsonRpcProbe(Mcp1688BaseUrl);
            var init = await probe.InitializeAsync(ct: ctx.RequestAborted);
            if (init.IsRpcSuccess)
            {
                await probe.SendInitializedNotificationAsync(ctx.RequestAborted);
                var res = await probe.CallToolAsync("get_offer", new { offerId }, ctx.RequestAborted);
                if (res.ToolEnvelopeJson is { } env && env.TryGetProperty("data", out var data))
                {
                    if (data.TryGetProperty("mainImages", out var mi) && mi.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var img in mi.EnumerateArray())
                        {
                            if (img.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(img.GetString()))
                                mainImages.Add(img.GetString()!);
                        }
                    }
                    if (data.TryGetProperty("detailImages", out var di) && di.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var img in di.EnumerateArray())
                        {
                            if (img.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(img.GetString()))
                                detailImages.Add(img.GetString()!);
                        }
                    }
                    if (data.TryGetProperty("videoUrl", out var vu) && vu.ValueKind == JsonValueKind.String)
                    {
                        videoUrl = vu.GetString();
                    }
                }
            }
        }

        if (mainImages.Count == 0)
        {
            mainImages.Add($"https://cbu01.alicdn.com/img/ibank/{offerId}_main1.jpg");
        }
        if (detailImages.Count == 0)
        {
            detailImages.Add($"https://cbu01.alicdn.com/img/ibank/{offerId}_detail1.jpg");
        }

        var hasCover = _media.Values.Any(m => m.ProjectId == projectId && m.IsCover);
        var created = new List<StudioMediaRecord>();
        var order = _media.Values.Count(m => m.ProjectId == projectId);

        foreach (var url in mainImages)
        {
            var rec = new StudioMediaRecord
            {
                Id = Interlocked.Increment(ref _mediaSeq),
                ProjectId = projectId,
                MediaType = "image_main",
                SourceType = "raw_1688",
                Url = url,
                SortOrder = order++,
                IsCover = !hasCover,
                ContentType = "image/png",
                Content = E2ETestHelpers.CreateTinyPngBytes(),
            };
            hasCover = true;
            _media[rec.Id] = rec;
            created.Add(rec);
        }

        foreach (var url in detailImages)
        {
            var rec = new StudioMediaRecord
            {
                Id = Interlocked.Increment(ref _mediaSeq),
                ProjectId = projectId,
                MediaType = "image_detail",
                SourceType = "raw_1688",
                Url = url,
                SortOrder = order++,
                IsCover = false,
                ContentType = "image/png",
                Content = E2ETestHelpers.CreateTinyPngBytes(),
            };
            _media[rec.Id] = rec;
            created.Add(rec);
        }

        if (!string.IsNullOrWhiteSpace(videoUrl))
        {
            var rec = new StudioMediaRecord
            {
                Id = Interlocked.Increment(ref _mediaSeq),
                ProjectId = projectId,
                MediaType = "video_source",
                SourceType = "raw_1688",
                Url = videoUrl,
                SortOrder = order++,
                IsCover = false,
                ContentType = "video/mp4",
                Content = E2ETestHelpers.CreateTinyMp4StubBytes(),
            };
            _media[rec.Id] = rec;
            created.Add(rec);
        }

        proj.OfferId = offerId;
        proj.Status = "sourced";

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                projectId,
                offerId,
                collectedCount = created.Count,
                media = created.Select(ToStudioMediaObject).ToList(),
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private IResult HandleDownloadStudioMediaFile(long mediaId, HttpContext ctx)
    {
        if (!_media.TryGetValue(mediaId, out var rec))
        {
            return ApiFail(ctx, 40401, $"Media {mediaId} not found.", StatusCodes.Status404NotFound);
        }
        return Results.File(rec.Content, rec.ContentType);
    }

    private async Task<IResult> HandleUpdateStudioMediaAsync(long mediaId, HttpContext ctx)
    {
        if (!_media.TryGetValue(mediaId, out var rec))
        {
            return ApiFail(ctx, 40401, $"Media {mediaId} not found.", StatusCodes.Status404NotFound);
        }

        var body = await ReadJsonObjectAsync(ctx);
        if (body is not null)
        {
            if (body.TryGetPropertyValue("sortOrder", out var soNode) && soNode is not null)
            {
                rec.SortOrder = Math.Max(0, ReadIntNode(soNode) ?? rec.SortOrder);
            }
            if (body.TryGetPropertyValue("isCover", out var covNode) && covNode is JsonValue cv && cv.TryGetValue<bool>(out var isCover))
            {
                if (isCover)
                {
                    foreach (var sibling in _media.Values.Where(m => m.ProjectId == rec.ProjectId))
                    {
                        sibling.IsCover = false;
                    }
                }
                rec.IsCover = isCover;
            }
        }

        return Results.Ok(new { success = true, data = ToStudioMediaObject(rec), error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private IResult HandleDeleteStudioMedia(long mediaId, HttpContext ctx)
    {
        if (!_media.TryRemove(mediaId, out var removed))
        {
            return ApiFail(ctx, 40401, $"Media {mediaId} not found.", StatusCodes.Status404NotFound);
        }
        return Results.Ok(new
        {
            success = true,
            data = new { deleted = true, mediaId = removed.Id },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private IResult HandleListListings(HttpContext ctx)
    {
        var shopId = ctx.Request.Query["shopId"].FirstOrDefault()?.Trim();
        var filtered = _listings.Values
            .Where(l => string.IsNullOrWhiteSpace(shopId) || string.Equals(l.ShopId, shopId, StringComparison.Ordinal))
            .OrderByDescending(l => l.Id)
            .ToList();
        var rows = filtered.Select(ToListingObject).ToList();
        var summary = new
        {
            total = filtered.Count,
            draftCount = filtered.Count(l => string.Equals(l.ChannelStatus, "draft", StringComparison.OrdinalIgnoreCase)),
            pendingCount = filtered.Count(l => string.Equals(l.ChannelStatus, "pending", StringComparison.OrdinalIgnoreCase)),
            auditingCount = filtered.Count(l => string.Equals(l.ChannelStatus, "auditing", StringComparison.OrdinalIgnoreCase)),
            onlineCount = filtered.Count(l => string.Equals(l.ChannelStatus, "online", StringComparison.OrdinalIgnoreCase)),
            rejectedCount = filtered.Count(l => string.Equals(l.ChannelStatus, "rejected", StringComparison.OrdinalIgnoreCase)),
        };
        return Results.Ok(new { success = true, data = new { summary, rows, total = rows.Count }, error = (object?)null, traceId = ctx.TraceIdentifier });
    }

    private async Task<IResult> HandleCreateDraftListingAsync(HttpContext ctx)
    {
        var body = await ReadJsonObjectAsync(ctx);
        var projectId = ReadLongNode(body?["projectId"]) ?? 0;
        if (projectId <= 0 || !_projects.TryGetValue(projectId, out var proj))
        {
            return ApiFail(ctx, 40401, $"Project {projectId} not found.", StatusCodes.Status404NotFound);
        }

        var shopId = body?["shopId"]?.GetValue<string>()?.Trim();
        StoreRecord? store;
        if (!string.IsNullOrWhiteSpace(shopId))
        {
            if (!_stores.TryGetValue(shopId, out store))
            {
                return ApiFail(ctx, 40401, $"Shop '{shopId}' not found.", StatusCodes.Status404NotFound);
            }
        }
        else
        {
            store = _stores.TryGetValue("wx_jjlp", out var jjlp)
                ? jjlp
                : _stores.Values.FirstOrDefault(s => string.Equals(s.Platform, "weixin_shop", StringComparison.OrdinalIgnoreCase));
            if (store is null)
            {
                return ApiFail(ctx, 40401, "No configured WeChat Shop store found.", StatusCodes.Status404NotFound);
            }
        }

        var projectMedia = _media.Values.Where(m => m.ProjectId == projectId).OrderBy(m => m.SortOrder).ToList();
        if (projectMedia.Count == 0)
        {
            return ValidationError(ctx, "Project has no media assets for draft listing.");
        }

        var title = body?["title"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = proj.Title;

        string onlineProductId = $"wx_draft_{Guid.NewGuid():N}"[..16];
        var cdnUrls = new List<string>();
        if (!string.IsNullOrWhiteSpace(McpWxShopBaseUrl))
        {
            try
            {
                using var probe = new McpJsonRpcProbe(
                    McpWxShopBaseUrl,
                    WxShopHmacKeyId,
                    WxShopHmacSecret);

                var init = await probe.InitializeAsync(ct: ctx.RequestAborted);
                if (!init.IsRpcSuccess)
                {
                    return ApiFail(ctx, 50001, "mcp-weixin-shop 握手失败", StatusCodes.Status502BadGateway);
                }
                await probe.SendInitializedNotificationAsync(ctx.RequestAborted);
                probe.SetShopCredential(new ShopCredentialInfo(store.AppId, store.AppSecret, store.ShopId));

                foreach (var m in projectMedia.Where(x => x.MediaType is "image_main" or "image_detail").Take(3))
                {
                    var up = await probe.CallToolAsync("upload_media", new
                    {
                        mediaType = "image",
                        fileName = $"media_{m.Id}.png",
                        base64 = Convert.ToBase64String(m.Content),
                        url = m.Url,
                    }, ctx.RequestAborted);
                    if (up.ToolEnvelopeJson is { } uEnv &&
                        uEnv.TryGetProperty("data", out var uData) &&
                        uData.TryGetProperty("imgUrl", out var imgUrlEl))
                    {
                        cdnUrls.Add(imgUrlEl.GetString() ?? m.Url);
                    }
                    else
                    {
                        cdnUrls.Add(m.Url);
                    }
                }

                var saveRes = await probe.CallToolAsync("save_product_draft", new
                {
                    title,
                    listing = 0,
                    autoList = false,
                    autoMatch = true,
                    headImgs = cdnUrls,
                }, ctx.RequestAborted);

                if (TryExtractTextWrappedError(saveRes, out var errMsg))
                {
                    return ApiFail(ctx, 43010, errMsg ?? "微信小店草稿创建失败", StatusCodes.Status502BadGateway);
                }

                if (saveRes.ToolEnvelopeJson is { } sEnv &&
                    sEnv.TryGetProperty("data", out var sData) &&
                    sData.TryGetProperty("productId", out var pidEl) &&
                    !string.IsNullOrWhiteSpace(pidEl.GetString()))
                {
                    onlineProductId = pidEl.GetString()!;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return ApiFail(ctx, 50001, $"mcp-weixin-shop 调用异常: {ex.Message}", StatusCodes.Status502BadGateway);
            }
        }
        else
        {
            cdnUrls.AddRange(projectMedia.Where(x => x.MediaType is "image_main" or "image_detail").Take(3).Select(m => m.Url));
        }

        var listingId = Interlocked.Increment(ref _listingSeq);
        var rec = new ListingRecord
        {
            Id = listingId,
            ProjectId = projectId,
            ShopId = store.ShopId,
            ShopName = store.ShopName,
            Platform = store.Platform,
            OnlineProductId = onlineProductId,
            ChannelTitle = title,
            ChannelStatus = "draft",
            Listed = false,
            LastSyncAt = DateTimeOffset.UtcNow,
        };
        _listings[listingId] = rec;

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                listing = ToListingObject(rec),
                store = new
                {
                    shopId = store.ShopId,
                    shopName = store.ShopName,
                    platform = store.Platform,
                    appIdMasked = ContractValidators.ComputeAppIdHint(store.AppId),
                },
                uploadedMedia = new
                {
                    headImgs = cdnUrls,
                    detailImgs = Array.Empty<string>(),
                    headVideo = (string?)null,
                    uploadedCount = Math.Max(1, cdnUrls.Count),
                },
                mcpResult = new
                {
                    productId = onlineProductId,
                    listed = false,
                    draft = true,
                },
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private async Task<IResult> HandleSyncListingAsync(long listingId, HttpContext ctx)
    {
        if (!_listings.TryGetValue(listingId, out var rec))
        {
            return ApiFail(ctx, 40401, $"Listing {listingId} not found.", StatusCodes.Status404NotFound);
        }

        if (!_stores.TryGetValue(rec.ShopId, out var store))
        {
            return ApiFail(ctx, 40401, $"Store '{rec.ShopId}' not found.", StatusCodes.Status404NotFound);
        }

        var online = rec.Listed;
        var hasDraft = true;
        if (!string.IsNullOrWhiteSpace(McpWxShopBaseUrl))
        {
            try
            {
                using var probe = new McpJsonRpcProbe(
                    McpWxShopBaseUrl,
                    WxShopHmacKeyId,
                    WxShopHmacSecret);

                var init = await probe.InitializeAsync(ct: ctx.RequestAborted);
                if (!init.IsRpcSuccess)
                {
                    return ApiFail(ctx, 50001, "mcp-weixin-shop 握手失败", StatusCodes.Status502BadGateway);
                }
                await probe.SendInitializedNotificationAsync(ctx.RequestAborted);
                probe.SetShopCredential(new ShopCredentialInfo(store.AppId, store.AppSecret, store.ShopId));

                var detailRes = await probe.CallToolAsync("get_product_detail", new
                {
                    productId = rec.OnlineProductId,
                    dataType = 2,
                }, ctx.RequestAborted);

                if (TryExtractTextWrappedError(detailRes, out var errMsg))
                {
                    return ApiFail(ctx, 43010, errMsg ?? "微信小店同步失败", StatusCodes.Status502BadGateway);
                }

                if (detailRes.ToolEnvelopeJson is { } dEnv && dEnv.TryGetProperty("data", out var dData))
                {
                    if (dData.TryGetProperty("online", out var onEl) && onEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        online = onEl.GetBoolean();
                    if (dData.TryGetProperty("hasDraft", out var hdEl) && hdEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        hasDraft = hdEl.GetBoolean();
                    if (dData.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tEl.GetString()))
                        rec.ChannelTitle = tEl.GetString()!;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return ApiFail(ctx, 50001, $"mcp-weixin-shop 同步异常: {ex.Message}", StatusCodes.Status502BadGateway);
            }
        }

        rec.Listed = online;
        rec.ChannelStatus = online ? "online" : "draft";
        rec.LastSyncAt = DateTimeOffset.UtcNow;

        return Results.Ok(new
        {
            success = true,
            data = new
            {
                listing = ToListingObject(rec),
                detail = new
                {
                    productId = rec.OnlineProductId,
                    title = rec.ChannelTitle,
                    online,
                    hasDraft,
                },
                publishStatus = new
                {
                    productId = rec.OnlineProductId,
                    status = online ? 5 : 0,
                    auditState = online ? "online" : "draft",
                },
            },
            error = (object?)null,
            traceId = ctx.TraceIdentifier,
        });
    }

    private static string GetPlatformLabel(string platform) => platform.ToLowerInvariant() switch
    {
        "weixin_shop" => "微信小店",
        "douyin" => "抖音小店",
        "pinduoduo" => "拼多多",
        "taobao" => "淘宝",
        "jd" => "京东",
        "manual" => "手工录入",
        _ => platform,
    };

    private static string NormalizeAuthStatus(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "valid" => "valid",
        "expiring" => "expiring",
        "expired" => "expired",
        _ => "valid",
    };

    private static bool TryParseSettingsNode(JsonObject body, out string? settingsJson, out string? error)
    {
        settingsJson = null;
        error = null;
        if (body.TryGetPropertyValue("settings", out var sNode) && sNode is not null)
        {
            if (sNode is JsonObject or JsonArray)
            {
                settingsJson = sNode.ToJsonString(JsonOpts);
                return true;
            }
            if (sNode is JsonValue sVal && sVal.GetValueKind() == JsonValueKind.String)
            {
                var rawStr = sVal.GetValue<string>();
                try
                {
                    var parsed = JsonNode.Parse(rawStr);
                    if (parsed is JsonObject or JsonArray)
                    {
                        settingsJson = parsed.ToJsonString(JsonOpts);
                        return true;
                    }
                }
                catch (JsonException)
                {
                }
            }
            error = "settings 必须是 JSON 对象或数组";
            return false;
        }

        if (body.TryGetPropertyValue("settingsJson", out var sjNode) && sjNode is not null)
        {
            if (sjNode is JsonValue sjVal && sjVal.GetValueKind() == JsonValueKind.String)
            {
                var rawStr = sjVal.GetValue<string>();
                if (string.IsNullOrWhiteSpace(rawStr))
                {
                    settingsJson = null;
                    return true;
                }
                try
                {
                    var parsed = JsonNode.Parse(rawStr);
                    if (parsed is JsonObject or JsonArray)
                    {
                        settingsJson = parsed.ToJsonString(JsonOpts);
                        return true;
                    }
                }
                catch (JsonException)
                {
                }
            }
            error = "settingsJson 必须是有效的 JSON 对象或数组字符串";
            return false;
        }

        return true;
    }

    private static int? ReadIntNode(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (v.TryGetValue<decimal>(out var d)) return (int)d;
        return int.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    private static long? ReadLongNode(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        return long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    private static decimal? ReadDecimalNode(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<decimal>(out var d)) return d;
        if (v.TryGetValue<double>(out var dbl)) return (decimal)dbl;
        return decimal.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    private static object ToStoreViewObject(StoreRecord s)
    {
        var (authLabel, tone) = s.AuthStatus.ToLowerInvariant() switch
        {
            "valid" => ("授权正常", "green"),
            "expiring" => ("即将到期", "amber"),
            "expired" => ("已过期", "rose"),
            _ => ("未授权", "slate"),
        };

        JsonElement? settingsEl = null;
        if (!string.IsNullOrWhiteSpace(s.SettingsJson))
        {
            using var doc = JsonDocument.Parse(s.SettingsJson);
            settingsEl = doc.RootElement.Clone();
        }

        return new
        {
            id = s.ShopId,
            name = s.ShopName,
            platform = GetPlatformLabel(s.Platform),
            auth = authLabel,
            tone,
            rawAuth = s.AuthStatus,
            expire = s.LastSyncAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—",
            gmv = "¥0.00",
            listingLimit = s.DailyListingLimit,
            dsr = s.DsrScore,
            shopId = s.ShopId,
            shopName = s.ShopName,
            rawPlatform = s.Platform,
            authStatus = s.AuthStatus,
            appIdMasked = ContractValidators.ComputeAppIdHint(s.AppId),
            hasAppSecret = !string.IsNullOrEmpty(s.AppSecret),
            dailyListingLimit = s.DailyListingLimit,
            dsrScore = s.DsrScore,
            browserEnvId = s.BrowserEnvId,
            settings = settingsEl,
            lastSyncAt = s.LastSyncAt?.ToString("O"),
            todayGmv = 0m,
            createdAt = s.CreatedAt.ToString("O"),
            updatedAt = s.UpdatedAt.ToString("O"),
        };
    }

    private static object BuildMediaCountsObject(List<StudioMediaRecord> mediaList) => new
    {
        raw1688Count = mediaList.Count(m => string.Equals(m.SourceType, "raw_1688", StringComparison.OrdinalIgnoreCase)),
        aiGeneratedCount = mediaList.Count(m => string.Equals(m.SourceType, "ai_generated", StringComparison.OrdinalIgnoreCase)),
        manualCount = mediaList.Count(m => string.Equals(m.SourceType, "manual", StringComparison.OrdinalIgnoreCase)),
        mainImageCount = mediaList.Count(m => string.Equals(m.MediaType, "image_main", StringComparison.OrdinalIgnoreCase)),
        detailImageCount = mediaList.Count(m => string.Equals(m.MediaType, "image_detail", StringComparison.OrdinalIgnoreCase)),
        videoCount = mediaList.Count(m => m.MediaType is "video_source" or "video_generated"),
        totalMediaCount = mediaList.Count,
    };

    private object ToStudioProjectObject(StudioProjectRecord p)
    {
        var mediaList = _media.Values.Where(m => m.ProjectId == p.Id).ToList();
        return new
        {
            id = p.Id,
            projectNo = p.ProjectNo,
            title = p.Title,
            status = p.Status,
            candidateId = p.CandidateId,
            shopId = p.ShopId,
            offerId = p.OfferId,
            createdAt = p.CreatedAt.ToString("O"),
            mediaCounts = BuildMediaCountsObject(mediaList),
        };
    }

    private static object ToStudioMediaObject(StudioMediaRecord m) => new
    {
        id = m.Id,
        projectId = m.ProjectId,
        mediaType = m.MediaType,
        sourceType = m.SourceType,
        url = m.Url,
        sortOrder = m.SortOrder,
        isCover = m.IsCover,
        contentType = m.ContentType,
    };

    private static object ToListingObject(ListingRecord l) => new
    {
        id = l.Id,
        projectId = l.ProjectId,
        shopId = l.ShopId,
        shopName = l.ShopName,
        platform = l.Platform,
        onlineProductId = l.OnlineProductId,
        channelTitle = l.ChannelTitle,
        channelStatus = l.ChannelStatus,
        listed = l.Listed,
        lastSyncAt = l.LastSyncAt?.ToString("O"),
    };

    private sealed class StoreRecord
    {
        public required string ShopId { get; init; }
        public required string ShopName { get; set; }
        public required string Platform { get; set; }
        public required string AuthStatus { get; set; }
        public required string AppId { get; set; }
        public required string AppSecret { get; set; }
        public int DailyListingLimit { get; set; }
        public decimal DsrScore { get; set; }
        public string? BrowserEnvId { get; set; }
        public string? SettingsJson { get; set; }
        public DateTimeOffset? LastSyncAt { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
    }

    private sealed class StudioProjectRecord
    {
        public long Id { get; init; }
        public required string ProjectNo { get; init; }
        public required string Title { get; set; }
        public required string Status { get; set; }
        public long? CandidateId { get; init; }
        public string? ShopId { get; set; }
        public string? OfferId { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
    }

    private sealed class StudioMediaRecord
    {
        public long Id { get; init; }
        public long ProjectId { get; init; }
        public required string MediaType { get; init; }
        public required string SourceType { get; init; }
        public required string Url { get; init; }
        public int SortOrder { get; set; }
        public bool IsCover { get; set; }
        public required string ContentType { get; init; }
        public required byte[] Content { get; init; }
    }

    private sealed class ListingRecord
    {
        public long Id { get; init; }
        public long ProjectId { get; init; }
        public required string ShopId { get; init; }
        public required string ShopName { get; init; }
        public required string Platform { get; init; }
        public required string OnlineProductId { get; init; }
        public required string ChannelTitle { get; set; }
        public required string ChannelStatus { get; set; }
        public bool Listed { get; set; }
        public DateTimeOffset? LastSyncAt { get; set; }
    }

    private sealed class McpServerRecord
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Transport { get; init; }
        public required string Url { get; init; }
        public required string AuthType { get; init; }
        public string? AuthKeyId { get; init; }
        public bool AutoStart { get; init; }
        public bool Builtin { get; init; }
        public required string Status { get; set; }
        public required List<string> Tools { get; init; }
    }

    private sealed record SpillEntry(string RefId, List<JsonNode> Items, DateTimeOffset ExpiresAtUtc);

    private sealed class CandidateRecord
    {
        public long Id { get; init; }
        public required string TaskId { get; init; }
        public required string ProductId { get; init; }
        public required string Title { get; init; }
        public required string TitleNorm { get; init; }
        public string? ImageUrl { get; set; }
        public int PriceMinCents { get; set; }
        public int PriceSuggestedCents { get; set; }
        public int PriceMaxCents { get; set; }
        public int Orders { get; set; }
        public int BestRank { get; set; }
        public string Status { get; set; } = "pending";
        public string? AiReviewStatus { get; set; }
        public string? InfringeRiskLevel { get; set; }
        public string? InfringeReason { get; set; }
        public string? SellingPointsJson { get; set; }
        public string? AiSummary { get; set; }
        public string? AiReviewedAt { get; set; }
    }

    private sealed class SupplierQuoteRecord
    {
        public long Id { get; init; }
        public required string ProviderCode { get; init; }
        public required string OfferId { get; init; }
        public required string SupplierName { get; init; }
        public int UnitPriceCents { get; init; }
        public int ShippingFeeCents { get; init; }
        public int Moq { get; init; }
        public bool IsSelected { get; set; }
        public required string RawJson { get; init; }
    }
}
