using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using Wizstar.Agents.Tools;
using Wizstar.Api.Pipelines;
using Wizstar.Api.Services;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;
using Wizstar.Mcp;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 选品 & 1688 找货可扩展工作台端点：
///   - 选品/寻源通道能力注册表（实时读取 MCP 状态，便于后续插拔聚水潭、URL、其他批发/采购通道）
///   - 单/多 URL 选品导入 + 罗盘搜索词/词下商品直采
///   - 候选商品状态流转（待评估 / 已入选 / 已淘汰 / 恢复）、批量流转
///   - 多供应商比价（1688 以图/关键词搜同款 + 收藏对比 + 主选切换 + 手工工厂）
///   - 全网销售价分析（多平台畅销在售价对比 + 利润与倒推最高可接受采购成本）
/// </summary>
public static class SourcingWorkbenchEndpoints
{
    private static readonly ConcurrentDictionary<long, SemaphoreSlim> PromoteCandidateLocks = new();
    private static readonly SemaphoreSlim ProjectNoAllocationLock = new(1, 1);

    private static readonly HashSet<string> AllowedStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending", "shortlisted", "rejected", "promoted"
    };

    public static void MapSourcingWorkbenchEndpoints(this IEndpointRouteBuilder app)
    {
        var sourcing = app.MapGroup("/api/business/sourcing").WithTags("SourcingWorkbench");
        sourcing.MapGet("/providers", GetProvidersAsync);
        sourcing.MapPost("/compass/search-words", SearchCompassWordsAsync);
        sourcing.MapPost("/compass/word-products", FetchCompassWordProductsAsync);
        sourcing.MapPost("/search-suppliers", SearchSuppliersAsync);
        sourcing.MapPost("/batch-source", BatchSourceAsync);

        var candidates = app.MapGroup("/api/business/selection-candidates").WithTags("SourcingWorkbench");
        candidates.MapPost("/import-urls", ImportUrlsAsync);
        candidates.MapPost("/batch-status", BatchStatusAsync);
        candidates.MapPost("/{id:long}/status", UpdateStatusAsync);
        candidates.MapPost("/{id:long}/promote", PromoteCandidateHttpAsync);
        candidates.MapGet("/{id:long}/detail", GetCandidateDetailAsync);
        candidates.MapPost("/{id:long}/suppliers", AddSupplierAsync);
        candidates.MapPost("/{id:long}/suppliers/{quoteId:long}/select", SelectSupplierAsync);
        candidates.MapPost("/{id:long}/suppliers/{quoteId:long}/refresh-dropship-price", RefreshSupplierDropshipPriceAsync);
        candidates.MapDelete("/{id:long}/suppliers/{quoteId:long}", DeleteSupplierAsync);
        candidates.MapPost("/{id:long}/market-prices", AddMarketPriceAsync);
        candidates.MapDelete("/{id:long}/market-prices/{priceId:long}", DeleteMarketPriceAsync);
    }

    /* ------------------------------------------------------------------ */
    /* 1. 可扩展通道注册表（MCP 在线状态实时感知）                          */
    /* ------------------------------------------------------------------ */

    private static IResult GetProvidersAsync(McpCatalog catalog, HttpContext http)
    {
        var snapshots = catalog.ListSnapshots().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        McpServiceSnapshot? Snap(string id) => snapshots.GetValueOrDefault(id);

        var compassSnap = Snap("mcp-douyin-compass");
        var ali1688Snap = Snap("mcp-1688");
        var jstSnap = Snap("mcp-jushuitan");

        bool IsUp(McpServiceSnapshot? s) =>
            s is not null && string.Equals(s.State, McpServiceState.Connected, StringComparison.OrdinalIgnoreCase);

        var selectionChannels = new object[]
        {
            new
            {
                code = "douyin_compass_rank",
                sourceServer = "mcp-douyin-compass",
                name = "抖音罗盘 · 商品榜单",
                category = "compass",
                status = IsUp(compassSnap) ? "ready" : "offline",
                statusText = IsUp(compassSnap) ? $"在线（{compassSnap!.ToolCount} 工具）" : (compassSnap?.LastError ?? "探针未连接"),
                pipelineId = "douyin_compass_flow",
                description = "按实时行业类目抓取总榜/搜索榜等 9 榜并自动去重入候选池",
                modes = new[] { "nine_rank", "workflow_queue" },
            },
            new
            {
                code = "douyin_compass_search",
                sourceServer = "mcp-douyin-compass:search",
                name = "抖音罗盘 · 搜索词分析",
                category = "compass",
                status = IsUp(compassSnap) ? "ready" : "offline",
                statusText = IsUp(compassSnap) ? "在线（支持搜词 + 词下商品）" : (compassSnap?.LastError ?? "探针未连接"),
                pipelineId = "douyin_compass_flow",
                description = "拉取热门行业搜索词，挑选高潜词后采集词下热销商品入池",
                modes = new[] { "search_words", "word_products" },
            },
            new
            {
                code = "url_import",
                sourceServer = "url_import",
                name = "单/多 URL 地址导入",
                category = "url",
                status = "ready",
                statusText = "立即可用",
                pipelineId = "ai_auto_flow",
                description = "粘贴 1~50 条抖音/淘宝/天猫/拼多多/京东/1688/小红书商品链接批量建档寻源",
                modes = new[] { "single_url", "batch_urls" },
            },
            new
            {
                code = "jushuitan_erp",
                sourceServer = "jushuitan",
                name = "聚水潭 ERP 货盘",
                category = "erp",
                status = IsUp(jstSnap) ? "ready" : "planned",
                statusText = IsUp(jstSnap) ? "在线" : "可通过工作流配方接入（待挂 MCP）",
                pipelineId = "jushuitan_erp_flow",
                description = "同步聚水潭现成货盘与成本库存，直走草稿箱先行流程",
                modes = new[] { "workflow_queue" },
            },
        };

        var supplierProviders = new object[]
        {
            new
            {
                code = "1688",
                name = "1688 批发寻源",
                serverId = "mcp-1688",
                status = IsUp(ali1688Snap) ? "ready" : "offline",
                statusText = IsUp(ali1688Snap) ? $"在线（{ali1688Snap!.ToolCount} 工具）" : (ali1688Snap?.LastError ?? "1688 MCP 离线"),
                supportsImageSearch = true,
                supportsKeywordSearch = true,
                supportsManualEntry = true,
            },
            new
            {
                code = "manual_factory",
                name = "自有 / 线下工厂报价",
                serverId = (string?)null,
                status = "ready",
                statusText = "随时手工录入比价",
                supportsImageSearch = false,
                supportsKeywordSearch = false,
                supportsManualEntry = true,
            },
            new
            {
                code = "pinduoduo_wholesale",
                name = "拼多多批发 / 货源站",
                serverId = "mcp-pdd-sourcing",
                status = Snap("mcp-pdd-sourcing") is { } pdd && IsUp(pdd) ? "ready" : "planned",
                statusText = "扩展插槽（可挂接新 MCP 或手工记录链接）",
                supportsImageSearch = false,
                supportsKeywordSearch = false,
                supportsManualEntry = true,
            },
            new
            {
                code = "jushuitan_erp",
                name = "聚水潭 ERP 供应商",
                serverId = "mcp-jushuitan",
                status = IsUp(jstSnap) ? "ready" : "planned",
                statusText = IsUp(jstSnap) ? "在线" : "扩展插槽（待接入聚水潭 ERP）",
                supportsImageSearch = false,
                supportsKeywordSearch = false,
                supportsManualEntry = true,
            },
        };

        var marketPlatforms = new object[]
        {
            new { code = "douyin", name = "抖音电商" },
            new { code = "taobao", name = "淘宝" },
            new { code = "tmall", name = "天猫" },
            new { code = "pinduoduo", name = "拼多多" },
            new { code = "jd", name = "京东" },
            new { code = "xiaohongshu", name = "小红书" },
            new { code = "weixin_shop", name = "微信小店" },
            new { code = "amazon", name = "Amazon" },
            new { code = "other", name = "其他平台" },
        };

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            selectionChannels,
            supplierProviders,
            marketPlatforms,
        }, http.TraceIdentifier));
    }

    /* ------------------------------------------------------------------ */
    /* 2. 候选池状态流转（入选 / 恢复 / 淘汰 / 批量）                         */
    /* ------------------------------------------------------------------ */

    private static async Task<IResult> UpdateStatusAsync(
        long id,
        CandidateStatusRequest? request,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var next = (request?.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (!AllowedStatuses.Contains(next))
        {
            return Bad(ErrorCodes.ValidationError, $"不支持的状态：{request?.Status}（仅支持 pending|shortlisted|rejected|promoted）", http);
        }

        var candidate = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (candidate is null)
        {
            return NotFound(id, http);
        }

        var reason = next == "rejected"
            ? (string.IsNullOrWhiteSpace(request?.Reason) ? "人工淘汰" : request.Reason.Trim())
            : (next is "pending" or "shortlisted" ? null : request?.Reason?.Trim());

        await db.Updateable<SelectionCandidate>()
            .SetColumns(x => new SelectionCandidate
            {
                Status = next,
                RejectReason = reason,
                UpdatedAt = DateTime.Now,
            })
            .Where(x => x.Id == id)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);

        return Results.Ok(ApiEnvelope<object>.Ok(new { id, status = next, rejectReason = reason }, http.TraceIdentifier));
    }

    private static async Task<IResult> BatchStatusAsync(
        BatchCandidateStatusRequest? request,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var ids = request?.Ids?.Where(x => x > 0).Distinct().ToList() ?? [];
        if (ids.Count == 0)
        {
            return Bad(ErrorCodes.ValidationError, "请先选择至少 1 条候选商品", http);
        }
        var next = (request?.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (!AllowedStatuses.Contains(next))
        {
            return Bad(ErrorCodes.ValidationError, $"不支持的状态：{request?.Status}", http);
        }

        var reason = next == "rejected"
            ? (string.IsNullOrWhiteSpace(request?.Reason) ? "批量淘汰" : request.Reason.Trim())
            : (next is "pending" or "shortlisted" ? null : request?.Reason?.Trim());

        var updated = await db.Updateable<SelectionCandidate>()
            .SetColumns(x => new SelectionCandidate
            {
                Status = next,
                RejectReason = reason,
                UpdatedAt = DateTime.Now,
            })
            .Where(x => ids.Contains(x.Id))
            .ExecuteCommandAsync(ct).ConfigureAwait(false);

        return Results.Ok(ApiEnvelope<object>.Ok(new { updated, status = next, ids }, http.TraceIdentifier));
    }

    /* ------------------------------------------------------------------ */
    /* 3. 单/多 URL 选品导入 + 罗盘搜索词直采                                */
    /* ------------------------------------------------------------------ */

    private static async Task<IResult> ImportUrlsAsync(
        ImportUrlCandidatesRequest? request,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var parsed = UrlCandidateParser.ParseBatch(request?.RawUrls);
        if (parsed.Count == 0)
        {
            return Bad(ErrorCodes.ValidationError, "未识别到有效的 http/https 商品地址（支持每行一条，或用「URL | 标题 | 售价」格式）", http);
        }

        var taskId = string.IsNullOrWhiteSpace(request?.TaskId)
            ? "URL-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            : request.TaskId.Trim();

        var now = DateTime.Now;
        var existingNorms = new HashSet<string>(
            await db.Queryable<SelectionCandidate>().Select(x => x.TitleNorm).ToListAsync(ct).ConfigureAwait(false),
            StringComparer.Ordinal);
        var skuNorms = (await db.Queryable<SkuProject>().Select(x => x.Title).ToListAsync(ct).ConfigureAwait(false))
            .Select(TitleNormalizer.Normalize)
            .ToHashSet(StringComparer.Ordinal);

        var insertedRows = new List<SelectionCandidate>();
        var skipped = 0;

        foreach (var item in parsed)
        {
            var title = item.Title;
            var norm = TitleNormalizer.Normalize(title);
            if (string.IsNullOrWhiteSpace(norm))
            {
                skipped++;
                continue;
            }
            if (!existingNorms.Add(norm) || skuNorms.Contains(norm))
            {
                skipped++;
                continue;
            }

            var metricsJson = JsonSerializer.Serialize(new
            {
                sourceUrl = item.Url,
                platformCode = item.PlatformCode,
                note = request?.Note?.Trim() ?? string.Empty,
            });

            var entity = new SelectionCandidate
            {
                TaskId = taskId,
                SourceServer = "url_import",
                ProductId = item.ProductId,
                Title = title,
                TitleNorm = norm,
                ImageUrl = null,
                PriceMinCents = item.PriceCents,
                PriceSuggestedCents = item.PriceCents,
                PriceMaxCents = item.PriceCents,
                RankTypes = item.PlatformCode,
                BestRank = 0,
                HitCount = 1,
                MetricsJson = metricsJson,
                PayAmountCents = 0,
                Clicks = 0,
                Orders = 0,
                PayRate = 0,
                Status = request?.ShortlistDirectly == true ? "shortlisted" : "pending",
                RejectReason = null,
                CreatedAt = now,
                UpdatedAt = now,
            };
            insertedRows.Add(entity);
        }

        if (insertedRows.Count > 0)
        {
            await db.Insertable(insertedRows).ExecuteCommandAsync(ct).ConfigureAwait(false);
            var insertedPids = insertedRows.Select(r => r.ProductId).Distinct().ToList();
            var dbIds = await db.Queryable<SelectionCandidate>()
                .Where(x => x.TaskId == taskId && insertedPids.Contains(x.ProductId))
                .Select(x => new { x.Id, x.ProductId })
                .ToListAsync(ct).ConfigureAwait(false);
            var pidMap = dbIds.GroupBy(x => x.ProductId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
            foreach (var r in insertedRows)
            {
                if (pidMap.TryGetValue(r.ProductId, out var dbId)) r.Id = dbId;
            }
        }

        // 若导入时带了参考售价，同步留一条市场参考价记录，方便后续销售价分析
        var marketPrices = new List<CandidateMarketPrice>();
        for (var i = 0; i < insertedRows.Count; i++)
        {
            var row = insertedRows[i];
            if (row.Id <= 0 || row.PriceSuggestedCents <= 0) continue;
            var match = parsed.FirstOrDefault(p => p.ProductId == row.ProductId);
            if (match is null) continue;
            marketPrices.Add(new CandidateMarketPrice
            {
                CandidateId = row.Id,
                PlatformCode = match.PlatformCode,
                ProductTitle = row.Title,
                ProductUrl = match.Url,
                SalePriceCents = row.PriceSuggestedCents,
                OriginalPriceCents = row.PriceSuggestedCents,
                SourceType = "manual",
                Notes = "URL 导入时附带参考售价",
                CapturedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        if (marketPrices.Count > 0)
        {
            await db.Insertable(marketPrices).ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            taskId,
            parsed = parsed.Count,
            inserted = insertedRows.Count,
            skipped,
            items = insertedRows.Select(x => new { id = x.Id, productId = x.ProductId, title = x.Title }),
        }, http.TraceIdentifier));
    }

    internal static async Task<IResult> SearchCompassWordsAsync(
        CompassSearchWordsRequest? request,
        McpToolProvider mcp,
        HttpContext http,
        CancellationToken ct)
    {
        var tool = mcp.ListTools().FirstOrDefault(t =>
            string.Equals(t.ServerId, "mcp-douyin-compass", StringComparison.Ordinal)
            && string.Equals(t.Name, "get_compass_search_words", StringComparison.Ordinal));
        if (tool is null)
        {
            return Bad(ErrorCodes.NetworkError, "抖店罗盘 MCP（mcp-douyin-compass）未连接或未注册 get_compass_search_words", http, StatusCodes.Status502BadGateway);
        }

        var args = new Dictionary<string, object?>
        {
            ["pages"] = Math.Clamp(request?.Pages is > 0 ? request.Pages : 1, 1, 20),
            ["dateRange"] = string.IsNullOrWhiteSpace(request?.DateRange) ? "7" : request.DateRange.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(request?.CategoryId))
            args["categoryId"] = request.CategoryId.Trim();

        var env = await mcp.InvokeAsync(
            tool,
            JsonSerializer.SerializeToElement(args),
            new ToolContext("scout", http.TraceIdentifier, "workbench-search-words", DryRun: false),
            ct).ConfigureAwait(false);

        if (!env.Success)
        {
            return Bad(env.Error?.Code ?? ErrorCodes.NetworkError, env.Error?.Message ?? "拉取罗盘搜索词失败", http, StatusCodes.Status502BadGateway);
        }
        return Results.Ok(ApiEnvelope<object>.Ok(env.Data ?? JsonSerializer.SerializeToElement(new { }), http.TraceIdentifier));
    }

    private static async Task<IResult> FetchCompassWordProductsAsync(
        CompassWordProductsRequest? request,
        McpToolProvider mcp,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var words = request?.Words?.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()).Distinct().Take(10).ToList() ?? [];
        if (words.Count == 0)
        {
            return Bad(ErrorCodes.ValidationError, "请提供至少 1 个搜索词（words）", http);
        }

        var tool = mcp.ListTools().FirstOrDefault(t =>
            string.Equals(t.ServerId, "mcp-douyin-compass", StringComparison.Ordinal)
            && string.Equals(t.Name, "get_compass_word_products", StringComparison.Ordinal));
        if (tool is null)
        {
            return Bad(ErrorCodes.NetworkError, "抖店罗盘 MCP（mcp-douyin-compass）未连接或未注册 get_compass_word_products", http, StatusCodes.Status502BadGateway);
        }

        var args = new Dictionary<string, object?>
        {
            ["words"] = words,
            ["pages"] = request?.Pages is > 0 and <= 5 ? request.Pages : 1,
        };
        if (!string.IsNullOrWhiteSpace(request?.CategoryId))
            args["categoryId"] = request.CategoryId.Trim();

        var env = await mcp.InvokeAsync(
            tool,
            JsonSerializer.SerializeToElement(args),
            new ToolContext("scout", http.TraceIdentifier, "workbench-word-products", DryRun: false),
            ct).ConfigureAwait(false);

        if (!env.Success || env.Data is not { } data)
        {
            return Bad(env.Error?.Code ?? ErrorCodes.NetworkError, env.Error?.Message ?? "拉取词下商品失败", http, StatusCodes.Status502BadGateway);
        }

        var payload = UnwrapMcpData(data);
        var ingested = 0;
        var skipped = 0;
        var taskId = string.IsNullOrWhiteSpace(request?.TaskId)
            ? "SW-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)
            : request.TaskId.Trim();

        if (request?.IngestToPool != false && payload.TryGetProperty("top", out var topEl) && topEl.ValueKind == JsonValueKind.Array)
        {
            var existingNorms = new HashSet<string>(
                await db.Queryable<SelectionCandidate>().Select(x => x.TitleNorm).ToListAsync(ct).ConfigureAwait(false),
                StringComparer.Ordinal);
            var skuNorms = (await db.Queryable<SkuProject>().Select(x => x.Title).ToListAsync(ct).ConfigureAwait(false))
                .Select(TitleNormalizer.Normalize)
                .ToHashSet(StringComparer.Ordinal);

            var toInsert = new List<SelectionCandidate>();
            var now = DateTime.Now;
            var seenBatchPid = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in topEl.EnumerateArray())
            {
                var title = GetJsonString(item, "title") ?? string.Empty;
                var pid = GetJsonString(item, "productId") ?? string.Empty;
                var norm = TitleNormalizer.Normalize(title);
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(norm)) { skipped++; continue; }
                if (string.IsNullOrWhiteSpace(pid)) pid = norm;
                if (!seenBatchPid.Add(pid) || existingNorms.Contains(norm) || skuNorms.Contains(norm)) { skipped++; continue; }

                var pMin = GetJsonInt(item, "priceMinCents");
                var pSug = GetJsonInt(item, "priceSuggestedCents");
                var pMax = GetJsonInt(item, "priceMaxCents");
                if (pSug <= 0 && item.TryGetProperty("priceYuan", out var yuanEl) && yuanEl.ValueKind == JsonValueKind.Number && yuanEl.TryGetDouble(out var yv) && yv > 0)
                {
                    pSug = (int)Math.Round(yv * 100);
                    if (pMin <= 0) pMin = pSug;
                    if (pMax <= 0) pMax = pSug;
                }
                var word = GetJsonString(item, "word") ?? string.Join(",", words);

                toInsert.Add(new SelectionCandidate
                {
                    TaskId = taskId,
                    SourceServer = "mcp-douyin-compass:search",
                    ProductId = pid,
                    Title = title,
                    TitleNorm = norm,
                    ImageUrl = GetJsonString(item, "imageUrl"),
                    PriceMinCents = pMin,
                    PriceSuggestedCents = pSug > 0 ? pSug : pMin,
                    PriceMaxCents = pMax > 0 ? pMax : Math.Max(pSug, pMin),
                    RankTypes = $"search_word:{word}",
                    BestRank = GetJsonInt(item, "rank"),
                    HitCount = 1,
                    MetricsJson = item.GetRawText(),
                    PayAmountCents = 0,
                    Clicks = 0,
                    Orders = 0,
                    PayRate = 0,
                    Status = "pending",
                    RejectReason = null,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
                existingNorms.Add(norm);
            }

            if (toInsert.Count > 0)
            {
                await db.Insertable(toInsert).ExecuteCommandAsync(ct).ConfigureAwait(false);
                ingested = toInsert.Count;
            }
        }

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            taskId,
            ingested,
            skipped,
            result = payload,
        }, http.TraceIdentifier));
    }

    /* ------------------------------------------------------------------ */
    /* 4. 详情、供应商比价（1688/手工/多通道）、全网销售价与定价分析         */
    /* ------------------------------------------------------------------ */

    internal static async Task<IResult> GetCandidateDetailAsync(
        long id,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var candidate = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (candidate is null) return NotFound(id, http);

        var suppliers = await db.Queryable<CandidateSupplierQuote>()
            .Where(q => q.CandidateId == id)
            .OrderByDescending(q => q.IsSelected)
            .OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents)
            .OrderByDescending(q => q.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var marketPrices = await db.Queryable<CandidateMarketPrice>()
            .Where(m => m.CandidateId == id)
            .OrderBy(m => m.SalePriceCents)
            .OrderByDescending(m => m.CapturedAt)
            .ToListAsync(ct).ConfigureAwait(false);

        var selectedSupplier = suppliers.FirstOrDefault(s => s.IsSelected) ?? suppliers.FirstOrDefault();
        var analysis = SourcingPricingHelper.Analyze(candidate.PriceSuggestedCents, selectedSupplier, marketPrices);

        object? rawMetrics = null;
        if (!string.IsNullOrWhiteSpace(candidate.MetricsJson))
        {
            try { rawMetrics = JsonSerializer.Deserialize<JsonElement>(candidate.MetricsJson); } catch (JsonException) { }
        }

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            candidate = new
            {
                id = candidate.Id,
                taskId = candidate.TaskId,
                sourceServer = candidate.SourceServer,
                productId = candidate.ProductId,
                title = candidate.Title,
                imageUrl = candidate.ImageUrl,
                priceMinCents = candidate.PriceMinCents,
                priceSuggestedCents = candidate.PriceSuggestedCents,
                priceMaxCents = candidate.PriceMaxCents,
                rankTypes = string.IsNullOrEmpty(candidate.RankTypes)
                    ? Array.Empty<string>()
                    : candidate.RankTypes.Split(',', StringSplitOptions.RemoveEmptyEntries),
                bestRank = candidate.BestRank,
                hitCount = candidate.HitCount,
                payAmountCents = candidate.PayAmountCents,
                clicks = candidate.Clicks,
                orders = candidate.Orders,
                payRate = candidate.PayRate,
                status = candidate.Status,
                rejectReason = candidate.RejectReason,
                aiReviewStatus = string.IsNullOrWhiteSpace(candidate.AiReviewStatus) ? "pending" : candidate.AiReviewStatus,
                infringeRiskLevel = candidate.InfringeRiskLevel,
                infringeReason = candidate.InfringeReason,
                sellingPointsJson = candidate.SellingPointsJson,
                sellingPoints = SelectionCandidateEndpoints.ParseSellingPoints(candidate.SellingPointsJson),
                aiSummary = candidate.AiSummary,
                aiReviewedAt = candidate.AiReviewedAt,
                createdAt = candidate.CreatedAt,
                updatedAt = candidate.UpdatedAt,
                rawMetrics,
            },
            suppliers = suppliers.Select(q => new
            {
                id = q.Id,
                candidateId = q.CandidateId,
                providerCode = q.ProviderCode,
                supplierName = q.SupplierName,
                supplierUrl = q.SupplierUrl,
                offerId = q.OfferId,
                offerUrl = q.OfferUrl,
                imageUrl = q.ImageUrl,
                title = q.Title,
                unitPriceCents = q.UnitPriceCents,
                shippingFeeCents = q.ShippingFeeCents,
                moq = q.Moq,
                factoryScore = q.FactoryScore,
                dispatchAddress = q.DispatchAddress,
                matchType = q.MatchType,
                isSelected = q.IsSelected,
                notes = q.Notes,
                createdAt = q.CreatedAt,
            }),
            marketPrices = marketPrices.Select(m => new
            {
                id = m.Id,
                candidateId = m.CandidateId,
                platformCode = m.PlatformCode,
                shopName = m.ShopName,
                productTitle = m.ProductTitle,
                productUrl = m.ProductUrl,
                salePriceCents = m.SalePriceCents,
                originalPriceCents = m.OriginalPriceCents,
                monthlySalesText = m.MonthlySalesText,
                salesRankNote = m.SalesRankNote,
                sourceType = m.SourceType,
                notes = m.Notes,
                capturedAt = m.CapturedAt,
            }),
            pricingAnalysis = analysis,
        }, http.TraceIdentifier));
    }

    private static async Task<IResult> AddSupplierAsync(
        long id,
        AddSupplierQuoteRequest? request,
        ISqlSugarClient db,
        McpToolProvider mcp,
        ILoggerFactory loggerFactory,
        HttpContext http,
        CancellationToken ct)
    {
        var candidate = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (candidate is null) return NotFound(id, http);
        if (request is null || string.IsNullOrWhiteSpace(request.SupplierName))
        {
            return Bad(ErrorCodes.ValidationError, "供应商名称不能为空", http);
        }
        if (request.UnitPriceCents <= 0)
        {
            return Bad(ErrorCodes.ValidationError, "采购单价必须大于 0", http);
        }

        var providerCode = string.IsNullOrWhiteSpace(request.ProviderCode) ? "1688" : request.ProviderCode.Trim();
        var effectiveUnitCents = request.UnitPriceCents;
        var effectiveShippingCents = Math.Max(0, request.ShippingFeeCents);
        var effectiveMoq = Math.Max(1, request.Moq);
        var effectiveDispatch = NullIfEmpty(request.DispatchAddress);
        var effectiveSupplierName = request.SupplierName.Trim();

        if (request.EnrichDropshipPrice
            && string.Equals(providerCode, "1688", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(request.OfferId))
        {
            var ds = await BatchSourcingService.TryFetch1688DropshipQuoteAsync(
                request.OfferId,
                mcp,
                loggerFactory.CreateLogger("SourcingWorkbenchEndpoints"),
                "sourcing",
                http.TraceIdentifier,
                ct).ConfigureAwait(false);
            if (ds is not null)
            {
                if (ds.UnitPriceCents is > 0) effectiveUnitCents = ds.UnitPriceCents.Value;
                if (ds.ShippingFeeCents.HasValue) effectiveShippingCents = Math.Max(0, ds.ShippingFeeCents.Value);
                if (ds.Moq is > 0) effectiveMoq = ds.Moq.Value;
                if (!string.IsNullOrWhiteSpace(ds.DispatchAddress)) effectiveDispatch = ds.DispatchAddress;
                if (!string.IsNullOrWhiteSpace(ds.SupplierName)) effectiveSupplierName = ds.SupplierName;
            }
        }

        var existingCount = await db.Queryable<CandidateSupplierQuote>()
            .Where(q => q.CandidateId == id).CountAsync(ct).ConfigureAwait(false);
        var selectNew = request.IsSelected || existingCount == 0;
        var now = DateTime.Now;

        if (selectNew && existingCount > 0)
        {
            await db.Updateable<CandidateSupplierQuote>()
                .SetColumns(q => q.IsSelected == false)
                .Where(q => q.CandidateId == id)
                .ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        var quote = new CandidateSupplierQuote
        {
            CandidateId = id,
            ProviderCode = providerCode,
            SupplierName = effectiveSupplierName,
            SupplierUrl = NullIfEmpty(request.SupplierUrl),
            OfferId = NullIfEmpty(request.OfferId),
            OfferUrl = NullIfEmpty(request.OfferUrl),
            ImageUrl = NullIfEmpty(request.ImageUrl),
            Title = NullIfEmpty(request.Title),
            UnitPriceCents = effectiveUnitCents,
            ShippingFeeCents = effectiveShippingCents,
            Moq = effectiveMoq,
            FactoryScore = request.FactoryScore,
            DispatchAddress = effectiveDispatch,
            MatchType = string.Equals(request.MatchType, "similar", StringComparison.OrdinalIgnoreCase) ? "similar" : "exact",
            IsSelected = selectNew,
            Notes = NullIfEmpty(request.Notes),
            RawJson = NullIfEmpty(request.RawJson),
            CreatedAt = now,
            UpdatedAt = now,
        };

        quote.Id = await db.Insertable(quote).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);

        // 若候选尚处于 pending，保存货源后顺带可保持或提示入选，不强制改变状态（尊重人工流转）
        return Results.Ok(ApiEnvelope<object>.Ok(quote, http.TraceIdentifier));
    }

    private static async Task<IResult> RefreshSupplierDropshipPriceAsync(
        long id,
        long quoteId,
        ISqlSugarClient db,
        McpToolProvider mcp,
        ILoggerFactory loggerFactory,
        HttpContext http,
        CancellationToken ct)
    {
        var quote = await db.Queryable<CandidateSupplierQuote>()
            .FirstAsync(q => q.CandidateId == id && q.Id == quoteId, ct).ConfigureAwait(false);
        if (quote is null) return NotFound(quoteId, http, "供应商报价不存在");
        if (string.IsNullOrWhiteSpace(quote.OfferId))
        {
            return Bad(ErrorCodes.ValidationError, "该报价缺少 1688 OfferId，无法从详情页核实代发价", http);
        }

        var ds = await BatchSourcingService.TryFetch1688DropshipQuoteAsync(
            quote.OfferId,
            mcp,
            loggerFactory.CreateLogger("SourcingWorkbenchEndpoints"),
            "sourcing",
            http.TraceIdentifier,
            ct).ConfigureAwait(false);
        if (ds is null || (!ds.UnitPriceCents.HasValue && !ds.ShippingFeeCents.HasValue))
        {
            return Bad(ErrorCodes.NetworkError, "1688 详情页代发价/运费核实失败，请确认 ego 1688 扩展在线且未触发滑块", http, 502);
        }

        if (ds.UnitPriceCents is > 0) quote.UnitPriceCents = ds.UnitPriceCents.Value;
        if (ds.ShippingFeeCents.HasValue) quote.ShippingFeeCents = Math.Max(0, ds.ShippingFeeCents.Value);
        if (ds.Moq is > 0) quote.Moq = ds.Moq.Value;
        if (!string.IsNullOrWhiteSpace(ds.DispatchAddress)) quote.DispatchAddress = ds.DispatchAddress;
        if (!string.IsNullOrWhiteSpace(ds.SupplierName)) quote.SupplierName = ds.SupplierName;
        quote.UpdatedAt = DateTime.Now;

        await db.Updateable(quote)
            .UpdateColumns(q => new { q.UnitPriceCents, q.ShippingFeeCents, q.Moq, q.DispatchAddress, q.SupplierName, q.UpdatedAt })
            .ExecuteCommandAsync(ct).ConfigureAwait(false);

        return Results.Ok(ApiEnvelope<object>.Ok(quote, http.TraceIdentifier));
    }

    private static async Task<IResult> SelectSupplierAsync(
        long id,
        long quoteId,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var quote = await db.Queryable<CandidateSupplierQuote>()
            .FirstAsync(q => q.CandidateId == id && q.Id == quoteId, ct).ConfigureAwait(false);
        if (quote is null) return NotFound(quoteId, http, "供应商报价不存在");

        await db.Updateable<CandidateSupplierQuote>()
            .SetColumns(q => q.IsSelected == false)
            .Where(q => q.CandidateId == id)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);

        await db.Updateable<CandidateSupplierQuote>()
            .SetColumns(q => new CandidateSupplierQuote { IsSelected = true, UpdatedAt = DateTime.Now })
            .Where(q => q.Id == quoteId)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);

        return Results.Ok(ApiEnvelope<object>.Ok(new { candidateId = id, selectedQuoteId = quoteId }, http.TraceIdentifier));
    }

    private static async Task<IResult> DeleteSupplierAsync(
        long id,
        long quoteId,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var deleted = await db.Deleteable<CandidateSupplierQuote>()
            .Where(q => q.CandidateId == id && q.Id == quoteId)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);
        if (deleted == 0) return NotFound(quoteId, http, "供应商报价不存在");

        // 若删掉了主选且还剩其它报价，自动把价格最低者升为主选
        var remaining = await db.Queryable<CandidateSupplierQuote>()
            .Where(q => q.CandidateId == id)
            .OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents)
            .ToListAsync(ct).ConfigureAwait(false);
        if (remaining.Count > 0 && !remaining.Any(r => r.IsSelected))
        {
            await db.Updateable<CandidateSupplierQuote>()
                .SetColumns(q => q.IsSelected == true)
                .Where(q => q.Id == remaining[0].Id)
                .ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        return Results.Ok(ApiEnvelope<object>.Ok(new { deleted = true, id = quoteId }, http.TraceIdentifier));
    }

    private static async Task<IResult> AddMarketPriceAsync(
        long id,
        AddMarketPriceRequest? request,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var candidate = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (candidate is null) return NotFound(id, http);
        if (request is null || request.SalePriceCents <= 0)
        {
            return Bad(ErrorCodes.ValidationError, "在售价必须大于 0", http);
        }

        var now = DateTime.Now;
        var entity = new CandidateMarketPrice
        {
            CandidateId = id,
            PlatformCode = string.IsNullOrWhiteSpace(request.PlatformCode) ? "douyin" : request.PlatformCode.Trim().ToLowerInvariant(),
            ShopName = NullIfEmpty(request.ShopName),
            ProductTitle = NullIfEmpty(request.ProductTitle),
            ProductUrl = NullIfEmpty(request.ProductUrl),
            SalePriceCents = request.SalePriceCents,
            OriginalPriceCents = request.OriginalPriceCents > 0 ? request.OriginalPriceCents : request.SalePriceCents,
            MonthlySalesText = NullIfEmpty(request.MonthlySalesText),
            SalesRankNote = NullIfEmpty(request.SalesRankNote),
            SourceType = string.IsNullOrWhiteSpace(request.SourceType) ? "manual" : request.SourceType.Trim(),
            Notes = NullIfEmpty(request.Notes),
            CapturedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        entity.Id = await db.Insertable(entity).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
        return Results.Ok(ApiEnvelope<object>.Ok(entity, http.TraceIdentifier));
    }

    private static async Task<IResult> DeleteMarketPriceAsync(
        long id,
        long priceId,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        var deleted = await db.Deleteable<CandidateMarketPrice>()
            .Where(m => m.CandidateId == id && m.Id == priceId)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);
        if (deleted == 0) return NotFound(priceId, http, "市场比价记录不存在");
        return Results.Ok(ApiEnvelope<object>.Ok(new { deleted = true, id = priceId }, http.TraceIdentifier));
    }

    /* ------------------------------------------------------------------ */
    /* 5. 寻源通道检索（当前对接 mcp-1688；预留 providerCode 扩展接口）        */
    /* ------------------------------------------------------------------ */

    private static async Task<IResult> SearchSuppliersAsync(
        SearchSuppliersRequest? request,
        McpToolProvider mcp,
        HttpContext http,
        CancellationToken ct)
    {
        if (request is null) return Bad(ErrorCodes.ValidationError, "请求体不能为空", http);
        var provider = string.IsNullOrWhiteSpace(request.ProviderCode) ? "1688" : request.ProviderCode.Trim().ToLowerInvariant();
        if (provider != "1688")
        {
            return Bad(ErrorCodes.ValidationError, $"寻源通道「{provider}」暂未接入在线抓取，请切回 1688 或先使用「手工录入工厂报价」", http);
        }

        var mode = string.Equals(request.Mode, "image", StringComparison.OrdinalIgnoreCase) ? "image" : "keyword";
        var toolName = mode == "image" ? "search_by_image" : "search_products";
        var tool = mcp.ListTools().FirstOrDefault(t =>
            string.Equals(t.ServerId, "mcp-1688", StringComparison.Ordinal)
            && string.Equals(t.Name, toolName, StringComparison.Ordinal));
        if (tool is null)
        {
            return Bad(ErrorCodes.NetworkError, "1688 采购 MCP（mcp-1688）当前未连接，请先在「系统设置 → MCP」确认服务在线", http, StatusCodes.Status502BadGateway);
        }

        object toolArgs;
        if (mode == "image")
        {
            if (string.IsNullOrWhiteSpace(request.ImageUrl))
                return Bad(ErrorCodes.ValidationError, "以图搜款需要商品图片地址（imageUrl）", http);
            toolArgs = new { image = request.ImageUrl.Trim(), max = Math.Clamp(request.Max > 0 ? request.Max : 15, 1, 60) };
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Query))
                return Bad(ErrorCodes.ValidationError, "关键词找货需要输入搜索词（query）", http);
            var sort = request.Sort is "best-selling" or "price-asc" or "price-desc" ? request.Sort : "relevance";
            toolArgs = new { query = request.Query.Trim(), max = Math.Clamp(request.Max > 0 ? request.Max : 15, 1, 60), sort };
        }

        var env = await mcp.InvokeAsync(
            tool,
            JsonSerializer.SerializeToElement(toolArgs),
            new ToolContext("sourcing", http.TraceIdentifier, "workbench-search-1688", DryRun: false),
            ct).ConfigureAwait(false);

        if (!env.Success || env.Data is not { } data)
        {
            return Bad(env.Error?.Code ?? ErrorCodes.NetworkError, env.Error?.Message ?? "1688 搜索失败", http, StatusCodes.Status502BadGateway);
        }

        var payload = UnwrapMcpData(data);
        var offers = NormalizeOffers(payload, provider);
        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            providerCode = provider,
            mode,
            total = offers.Count,
            offers,
        }, http.TraceIdentifier));
    }

    internal static async Task<IResult> BatchSourceAsync(
        BatchSourcingRequest? request,
        BatchSourcingService batchSourcingService,
        HttpContext http,
        CancellationToken ct)
    {
        var validationError = BatchSourcingService.ValidateRequest(request);
        if (validationError is not null)
        {
            return Bad(ErrorCodes.ValidationError, validationError, http);
        }

        var result = await batchSourcingService.ExecuteAsync(request!, http.TraceIdentifier, ct).ConfigureAwait(false);
        return Results.Ok(ApiEnvelope<object>.Ok(BatchSourcingService.BuildPayloadObject(result), http.TraceIdentifier));
    }

    private static List<object> NormalizeOffers(JsonElement payload, string providerCode)
    {
        var list = new List<object>();
        if (!payload.TryGetProperty("offers", out var offersEl) || offersEl.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var o in offersEl.EnumerateArray())
        {
            var offerId = GetJsonString(o, "offerId") ?? GetJsonString(o, "id") ?? string.Empty;
            var title = GetJsonString(o, "title") ?? string.Empty;
            var url = GetJsonString(o, "url") ?? GetJsonString(o, "offerUrl") ?? string.Empty;
            var imageUrl = GetJsonString(o, "image") ?? GetJsonString(o, "imageUrl") ?? string.Empty;
            var moq = Math.Max(1, GetJsonInt(o, "moq"));

            var priceMinCents = 0;
            var priceMaxCents = 0;
            var priceText = string.Empty;
            if (o.TryGetProperty("price", out var priceEl))
            {
                if (priceEl.ValueKind == JsonValueKind.Object)
                {
                    priceText = GetJsonString(priceEl, "text") ?? string.Empty;
                    var lo = GetJsonDouble(priceEl, "min");
                    var hi = GetJsonDouble(priceEl, "max");
                    if (lo > 0) priceMinCents = (int)Math.Round(lo * 100);
                    if (hi > 0) priceMaxCents = (int)Math.Round(hi * 100);
                }
                else if (priceEl.ValueKind == JsonValueKind.Number && priceEl.TryGetDouble(out var pv) && pv > 0)
                {
                    priceMinCents = (int)Math.Round(pv * 100);
                    priceMaxCents = priceMinCents;
                }
            }
            if (priceMinCents <= 0 && priceMaxCents > 0) priceMinCents = priceMaxCents;
            if (priceMaxCents <= 0 && priceMinCents > 0) priceMaxCents = priceMinCents;

            var supplierName = string.Empty;
            var supplierUrl = string.Empty;
            int? supplierYears = null;
            if (o.TryGetProperty("supplier", out var supEl) && supEl.ValueKind == JsonValueKind.Object)
            {
                supplierName = GetJsonString(supEl, "name") ?? string.Empty;
                supplierUrl = GetJsonString(supEl, "shopUrl") ?? string.Empty;
                var y = GetJsonInt(supEl, "years");
                if (y > 0) supplierYears = y;
            }
            if (string.IsNullOrWhiteSpace(supplierName))
                supplierName = GetJsonString(o, "supplierName") ?? "1688 供应商";

            var dispatch = string.Empty;
            if (o.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                var prov = GetJsonString(locEl, "province") ?? string.Empty;
                var city = GetJsonString(locEl, "city") ?? string.Empty;
                dispatch = string.Join(" ", new[] { prov, city }.Where(x => !string.IsNullOrWhiteSpace(x)));
            }

            decimal? score = null;
            if (o.TryGetProperty("supplierMetrics", out var metricsEl) && metricsEl.ValueKind == JsonValueKind.Object)
            {
                var sc = GetJsonDouble(metricsEl, "experienceScore");
                if (sc > 0) score = (decimal)sc;
            }

            var demandText = string.Empty;
            var repurchaseText = string.Empty;
            if (o.TryGetProperty("demand", out var demEl) && demEl.ValueKind == JsonValueKind.Object)
            {
                demandText = GetJsonString(demEl, "orderCountText") ?? string.Empty;
                repurchaseText = GetJsonString(demEl, "repurchaseRateText") ?? string.Empty;
            }

            list.Add(new
            {
                providerCode,
                offerId,
                offerUrl = url,
                imageUrl,
                title,
                unitPriceCents = priceMinCents,
                priceMaxCents,
                priceText,
                moq,
                supplierName,
                supplierUrl,
                supplierYears,
                dispatchAddress = dispatch,
                factoryScore = score,
                demandText,
                repurchaseText,
            });
        }
        return list;
    }

    private static JsonElement UnwrapMcpData(JsonElement raw)
    {
        if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object)
            return inner;
        return raw;
    }

    private static string? GetJsonString(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetJsonInt(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var iv) ? iv : 0;

    private static double GetJsonDouble(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dv) ? dv : 0;

    /* ------------------------------------------------------------------ */
    /* 6. 候选商品立项转正（Promote -> SkuProject + Sourcing + Variant + Media） */
    /* ------------------------------------------------------------------ */

    private static async Task<IResult> PromoteCandidateHttpAsync(
        long id,
        ISqlSugarClient db,
        PipelineCatalog pipelines,
        HttpContext http,
        CancellationToken ct)
    {
        PromoteCandidateRequest? request = null;
        if (http.Request.ContentLength is > 0 || http.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            try
            {
                request = await http.Request.ReadFromJsonAsync<PromoteCandidateRequest>(
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                    ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Bad(ErrorCodes.ValidationError, "请求体 JSON 格式不正确", http);
            }
        }

        return await PromoteCandidateAsync(id, request, db, pipelines, http, ct).ConfigureAwait(false);
    }

    internal static async Task<IResult> PromoteCandidateAsync(
        long id,
        PromoteCandidateRequest? request,
        ISqlSugarClient db,
        PipelineCatalog? pipelines,
        HttpContext http,
        CancellationToken ct = default)
    {
        var candidateLock = PromoteCandidateLocks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await candidateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidate = await db.Queryable<SelectionCandidate>()
                .FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (candidate is null)
            {
                return NotFound(id, http);
            }

            var normalizedTitle = BusinessDataGuard.TruncateRequired(
                string.IsNullOrWhiteSpace(request?.Title) ? candidate.Title : request.Title,
                255,
                $"候选商品 #{id}");

            // 幂等保护：若已转正，查找关联的 SkuProject 并直接返回已有立项摘要
            if (string.Equals(candidate.Status, "promoted", StringComparison.OrdinalIgnoreCase))
            {
                var existingResult = await BuildAlreadyPromotedResultAsync(db, id, normalizedTitle, http, ct)
                    .ConfigureAwait(false);
                if (existingResult is not null)
                {
                    return existingResult;
                }
            }

            var quotes = await db.Queryable<CandidateSupplierQuote>()
                .Where(q => q.CandidateId == id)
                .OrderByDescending(q => q.IsSelected)
                .OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents)
                .OrderByDescending(q => q.Id)
                .ToListAsync(ct).ConfigureAwait(false);
            var selectedQuote = quotes.FirstOrDefault();

            var marketPrices = await db.Queryable<CandidateMarketPrice>()
                .Where(m => m.CandidateId == id)
                .OrderBy(m => m.SalePriceCents)
                .OrderByDescending(m => m.CapturedAt)
                .ToListAsync(ct).ConfigureAwait(false);

            PricingAssumptions? assumptions = request?.RetailPriceCents is > 0
                ? new PricingAssumptions(TargetRetailCents: request.RetailPriceCents.Value)
                : null;
            var analysis = SourcingPricingHelper.Analyze(
                candidate.PriceSuggestedCents,
                selectedQuote,
                marketPrices,
                assumptions);

            var selectionSource = ResolveSelectionSource(candidate.SourceServer);
            var resolvedPipelineId = !string.IsNullOrWhiteSpace(request?.PipelineId)
                ? BusinessDataGuard.TruncateRequired(request.PipelineId, 64, "douyin_compass_flow")
                : BusinessDataGuard.TruncateRequired(
                    pipelines?.ResolveBySource(selectionSource)?.PipelineId,
                    64,
                    "douyin_compass_flow");

            string? selectedStagesJson = null;
            if (request?.SelectedStages is { Count: > 0 })
            {
                var stageCodes = request.SelectedStages
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (stageCodes.Count > 0)
                {
                    var serializedStages = JsonSerializer.Serialize(stageCodes);
                    if (serializedStages.Length <= 1024)
                    {
                        selectedStagesJson = serializedStages;
                    }
                }
            }

            var rawImageUrl = !string.IsNullOrWhiteSpace(selectedQuote?.ImageUrl)
                ? selectedQuote.ImageUrl.Trim()
                : (string.IsNullOrWhiteSpace(candidate.ImageUrl) ? null : candidate.ImageUrl.Trim());

            var coverImageUrl = rawImageUrl is { Length: <= 255 } ? rawImageUrl : string.Empty;
            var costYuan = selectedQuote is not null
                ? Math.Round(Math.Max(0, selectedQuote.UnitPriceCents) / 100m, 2, MidpointRounding.AwayFromZero)
                : 0m;
            var shippingYuan = selectedQuote is not null
                ? Math.Round(Math.Max(0, selectedQuote.ShippingFeeCents) / 100m, 2, MidpointRounding.AwayFromZero)
                : 0m;
            var minCostYuan = Math.Round(costYuan + shippingYuan, 2, MidpointRounding.AwayFromZero);
            var suggestedPriceYuan = Math.Round(Math.Max(0, analysis.AppliedRetailCents) / 100m, 2, MidpointRounding.AwayFromZero);
            var clampedMarginRate = BusinessDataGuard.ClampMarginRate((decimal)analysis.GrossMarginRate * 100m);

            var taskParamsJson = BuildPromoteTaskParamsJson(id, candidate.ProductId, request?.ShopId, selectedQuote?.OfferId);
            var nowUtc = DateTime.UtcNow;

            SkuProject? project = null;
            SkuSourcing? sourcing = null;
            SkuVariant? variant = null;
            SkuMedia? media = null;
            var alreadyPromotedDuringRace = false;

            await ProjectNoAllocationLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                db.Ado.BeginTran();
                try
                {
                    var affected = await db.Updateable<SelectionCandidate>()
                        .SetColumns(x => new SelectionCandidate
                        {
                            Status = "promoted",
                            RejectReason = null,
                            UpdatedAt = nowUtc,
                        })
                        .Where(x => x.Id == id && x.Status != "promoted")
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);

                    if (affected == 0)
                    {
                        db.Ado.RollbackTran();
                        alreadyPromotedDuringRace = true;
                    }
                    else
                    {
                        var projectNo = await NextPromotedProjectNoAsync(db, ct).ConfigureAwait(false);
                        project = new SkuProject
                        {
                            ProjectNo = projectNo,
                            BatchId = BusinessDataGuard.Truncate(request?.BatchId, 64)
                                      ?? BusinessDataGuard.Truncate(candidate.TaskId, 64)
                                      ?? string.Empty,
                            Title = normalizedTitle,
                            CategoryName = BusinessDataGuard.Truncate(request?.CategoryName, 255) ?? string.Empty,
                            SelectionSource = selectionSource,
                            PipelineId = resolvedPipelineId,
                            CurrentStage = "creative_media",
                            StageStatus = PipelineStageStatus.Pending,
                            StageNote = "已从选品候选池立项转正，待内容制作工坊采集与生成素材",
                            Status = selectedQuote is not null ? "sourced" : "scouted",
                            TaskOrigin = "assigned",
                            SelectedStagesJson = selectedStagesJson,
                            TaskParamsJson = taskParamsJson,
                            CoverImageUrl = coverImageUrl,
                            MinCost = minCostYuan,
                            SuggestedPrice = suggestedPriceYuan,
                            AvgMarginRate = clampedMarginRate,
                            CreatedAt = nowUtc,
                            UpdatedAt = nowUtc,
                        };

                        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);

                        if (selectedQuote is not null)
                        {
                            sourcing = new SkuSourcing
                            {
                                ProjectId = project.Id,
                                SupplierPlatform = BusinessDataGuard.TruncateRequired(selectedQuote.ProviderCode, 32, "1688"),
                                SupplierShopName = BusinessDataGuard.TruncateRequired(selectedQuote.SupplierName, 128, "1688 供应商"),
                                SupplierShopUrl = BusinessDataGuard.Truncate(selectedQuote.SupplierUrl, 512),
                                SupplierOfferId = BusinessDataGuard.TruncateRequired(selectedQuote.OfferId, 64, "manual"),
                                SupplierOfferUrl = BusinessDataGuard.Truncate(selectedQuote.OfferUrl, 512),
                                FactoryScore = BusinessDataGuard.ClampFactoryScore(selectedQuote.FactoryScore),
                                MinOrderQuantity = Math.Max(1, selectedQuote.Moq),
                                ShippingFee = shippingYuan,
                                DispatchAddress = BusinessDataGuard.Truncate(selectedQuote.DispatchAddress, 128),
                                IsPrimary = true,
                                RawPayloadJson = BusinessDataGuard.NormalizeValidJsonOrNull(selectedQuote.RawJson),
                                CreatedAt = nowUtc,
                            };
                            sourcing.Id = await db.Insertable(sourcing).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
                        }

                        variant = new SkuVariant
                        {
                            ProjectId = project.Id,
                            SpecName = "默认规格",
                            SkuCode = BusinessDataGuard.Truncate($"{projectNo}-01", 64),
                            SourceSkuId = null,
                            CostPrice = costYuan,
                            SellingPrice = suggestedPriceYuan,
                            MarginRate = clampedMarginRate,
                            StockQuantity = 999,
                            SpecImageUrl = rawImageUrl is { Length: <= 512 } ? rawImageUrl : null,
                            CreatedAt = nowUtc,
                        };
                        variant.Id = await db.Insertable(variant).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);

                        if (!string.IsNullOrWhiteSpace(rawImageUrl) && rawImageUrl.Length <= 512)
                        {
                            media = new SkuMedia
                            {
                                ProjectId = project.Id,
                                MediaType = "image_main",
                                SourceType = selectedQuote is not null ? "raw_1688" : "manual",
                                Url = rawImageUrl,
                                ThumbnailUrl = rawImageUrl,
                                SortOrder = 0,
                                IsCover = true,
                                CreatedAt = nowUtc,
                            };
                            media.Id = await db.Insertable(media).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
                        }

                        await db.Insertable(new SkuPipelineAudit
                        {
                            ProjectId = project.Id,
                            AgentKey = "human",
                            StepCode = "candidate_promote",
                            Status = "success",
                            Notes = BusinessDataGuard.Truncate($"候选 #{id} 立项转正（{projectNo}）", 512),
                            CreatedAt = nowUtc,
                        }).ExecuteCommandAsync(ct).ConfigureAwait(false);

                        db.Ado.CommitTran();
                    }
                }
                catch
                {
                    db.Ado.RollbackTran();
                    throw;
                }
            }
            finally
            {
                ProjectNoAllocationLock.Release();
            }

            if (alreadyPromotedDuringRace)
            {
                var raceResult = await BuildAlreadyPromotedResultAsync(db, id, normalizedTitle, http, ct)
                    .ConfigureAwait(false);
                if (raceResult is not null)
                {
                    return raceResult;
                }

                return Bad(ErrorCodes.BusinessRejected, $"候选商品 #{id} 已转正，但未找到关联立项", http, StatusCodes.Status409Conflict);
            }

            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                alreadyPromoted = false,
                candidateId = id,
                project = BuildProjectSummary(project!),
                sourcing = sourcing is null ? null : BuildSourcingSummary(sourcing),
                variant = new
                {
                    id = variant!.Id,
                    specName = variant.SpecName,
                    skuCode = variant.SkuCode,
                    costPrice = variant.CostPrice,
                    sellingPrice = variant.SellingPrice,
                    marginRate = variant.MarginRate,
                    stockQuantity = variant.StockQuantity,
                },
                media = media is null
                    ? null
                    : new
                    {
                        id = media.Id,
                        mediaType = media.MediaType,
                        sourceType = media.SourceType,
                        url = media.Url,
                        isCover = media.IsCover,
                    },
                pricingAnalysis = analysis,
            }, http.TraceIdentifier));
        }
        finally
        {
            candidateLock.Release();
        }
    }

    private static async Task<IResult?> BuildAlreadyPromotedResultAsync(
        ISqlSugarClient db,
        long candidateId,
        string normalizedTitle,
        HttpContext http,
        CancellationToken ct)
    {
        var existingProject = await FindExistingPromotedProjectAsync(db, candidateId, normalizedTitle, ct)
            .ConfigureAwait(false);
        if (existingProject is null)
        {
            return null;
        }

        var existingSourcing = await db.Queryable<SkuSourcing>()
            .Where(s => s.ProjectId == existingProject.Id)
            .OrderByDescending(s => s.IsPrimary)
            .OrderBy(s => s.Id)
            .FirstAsync(ct).ConfigureAwait(false);
        var existingVariantCount = await db.Queryable<SkuVariant>()
            .Where(v => v.ProjectId == existingProject.Id)
            .CountAsync(ct).ConfigureAwait(false);
        var existingMediaCount = await db.Queryable<SkuMedia>()
            .Where(m => m.ProjectId == existingProject.Id)
            .CountAsync(ct).ConfigureAwait(false);

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            alreadyPromoted = true,
            candidateId,
            project = BuildProjectSummary(existingProject),
            sourcing = existingSourcing is null ? null : BuildSourcingSummary(existingSourcing),
            variantCount = existingVariantCount,
            mediaCount = existingMediaCount,
        }, http.TraceIdentifier));
    }

    private static async Task<SkuProject?> FindExistingPromotedProjectAsync(
        ISqlSugarClient db,
        long candidateId,
        string normalizedTitle,
        CancellationToken ct)
    {
        var withParams = await db.Queryable<SkuProject>()
            .Where(p => p.TaskParamsJson != null && p.TaskParamsJson.Contains($"\"candidateId\":{candidateId}"))
            .OrderByDescending(p => p.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var p in withParams)
        {
            try
            {
                using var doc = JsonDocument.Parse(p.TaskParamsJson!);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("candidateId", out var cidNode)
                    && cidNode.TryGetInt64(out var cid)
                    && cid == candidateId)
                {
                    return p;
                }
            }
            catch (JsonException)
            {
                // ignore malformed legacy task params
            }
        }

        return await db.Queryable<SkuProject>()
            .Where(p => p.Title == normalizedTitle)
            .OrderByDescending(p => p.Id)
            .FirstAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string> NextPromotedProjectNoAsync(ISqlSugarClient db, CancellationToken ct)
    {
        var prefix = "SP" + DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
        var existing = await db.Queryable<SkuProject>()
            .Where(p => p.ProjectNo.StartsWith(prefix))
            .Select(p => p.ProjectNo)
            .ToListAsync(ct).ConfigureAwait(false);

        var next = existing
            .Select(no => no.Length > prefix.Length && int.TryParse(no[prefix.Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;

        var candidate = prefix + next.ToString("0000", CultureInfo.InvariantCulture);
        return BusinessDataGuard.TruncateRequired(candidate, 64, prefix + "0001");
    }

    private static string ResolveSelectionSource(string? sourceServer)
    {
        var raw = (sourceServer ?? string.Empty).Trim();
        if (raw.Contains("compass", StringComparison.OrdinalIgnoreCase))
        {
            return "douyin_compass";
        }
        if (raw.Contains("jushuitan", StringComparison.OrdinalIgnoreCase))
        {
            return "jushuitan";
        }
        return BusinessDataGuard.TruncateRequired(raw, 64, "manual");
    }

    private static string BuildPromoteTaskParamsJson(long candidateId, string? sourceProductId, string? shopId, string? offerId)
    {
        var full = JsonSerializer.Serialize(new
        {
            candidateId,
            sourceProductId = BusinessDataGuard.Truncate(sourceProductId, 128),
            shopId = BusinessDataGuard.Truncate(shopId, 64),
            offerId = BusinessDataGuard.Truncate(offerId, 64),
        });
        if (full.Length <= 2000)
        {
            return full;
        }
        return JsonSerializer.Serialize(new { candidateId });
    }

    private static object BuildProjectSummary(SkuProject p) => new
    {
        id = p.Id,
        projectNo = p.ProjectNo,
        title = p.Title,
        categoryName = p.CategoryName,
        selectionSource = p.SelectionSource,
        pipelineId = p.PipelineId,
        currentStage = p.CurrentStage,
        stageStatus = p.StageStatus,
        status = p.Status,
        minCost = p.MinCost,
        suggestedPrice = p.SuggestedPrice,
        avgMarginRate = p.AvgMarginRate,
        coverImageUrl = p.CoverImageUrl,
        createdAt = p.CreatedAt,
        updatedAt = p.UpdatedAt,
    };

    private static object BuildSourcingSummary(SkuSourcing s) => new
    {
        id = s.Id,
        supplierPlatform = s.SupplierPlatform,
        supplierShopName = s.SupplierShopName,
        supplierOfferId = s.SupplierOfferId,
        supplierOfferUrl = s.SupplierOfferUrl,
        supplierShopUrl = s.SupplierShopUrl,
        factoryScore = s.FactoryScore,
        minOrderQuantity = s.MinOrderQuantity,
        shippingFee = s.ShippingFee,
        dispatchAddress = s.DispatchAddress,
        isPrimary = s.IsPrimary,
    };

    private static string? NullIfEmpty(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static IResult NotFound(long id, HttpContext http, string? msg = null) =>
        Results.NotFound(ApiEnvelope<object>.Fail(ErrorCodes.ValidationError, msg ?? $"候选商品不存在: {id}", http.TraceIdentifier));

    private static IResult Bad(int code, string msg, HttpContext http, int statusCode = StatusCodes.Status400BadRequest) =>
        Results.Json(ApiEnvelope<object>.Fail(code, msg, http.TraceIdentifier), statusCode: statusCode);
}

public sealed record PromoteCandidateRequest(
    string? Title = null,
    string? CategoryName = null,
    int? RetailPriceCents = null,
    string? ShopId = null,
    string? PipelineId = null,
    string? BatchId = null,
    IReadOnlyList<string>? SelectedStages = null);

public sealed record CandidateStatusRequest(string Status, string? Reason);
public sealed record BatchCandidateStatusRequest(IReadOnlyList<long>? Ids, string Status, string? Reason);
public sealed record ImportUrlCandidatesRequest(string? RawUrls, string? TaskId, string? Note, bool ShortlistDirectly = false);
public sealed record CompassSearchWordsRequest(string? CategoryId, string? DateRange, int Pages = 1);
public sealed record CompassWordProductsRequest(IReadOnlyList<string>? Words, string? CategoryId, int Pages = 1, string? TaskId = null, bool IngestToPool = true);
public sealed record AddSupplierQuoteRequest(
    string? ProviderCode,
    string SupplierName,
    string? SupplierUrl,
    string? OfferId,
    string? OfferUrl,
    string? ImageUrl,
    string? Title,
    int UnitPriceCents,
    int ShippingFeeCents = 0,
    int Moq = 1,
    decimal? FactoryScore = null,
    string? DispatchAddress = null,
    string? MatchType = "exact",
    bool IsSelected = false,
    string? Notes = null,
    string? RawJson = null,
    bool EnrichDropshipPrice = false);

public sealed record AddMarketPriceRequest(
    string? PlatformCode,
    string? ShopName,
    string? ProductTitle,
    string? ProductUrl,
    int SalePriceCents,
    int OriginalPriceCents = 0,
    string? MonthlySalesText = null,
    string? SalesRankNote = null,
    string? SourceType = "manual",
    string? Notes = null);

public sealed record SearchSuppliersRequest(
    string? ProviderCode,
    string? Mode,
    string? Query,
    string? ImageUrl,
    string? Sort = "relevance",
    int Max = 15);
