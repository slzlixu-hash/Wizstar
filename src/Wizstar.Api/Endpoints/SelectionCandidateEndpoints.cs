using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using Wizstar.Api.Services;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 选品候选池端点（漏斗顶部）。
///
/// 分层红线：本表可堆几十万条淘汰数据；sku_project 只放正式立项/上架商品。
/// 因此抓取结果只写 selection_candidate，绝不写 sku_project。
///
/// 内部端点（/api/internal/*）只接受本机回环调用 + 固定头；Agent 复合工具通过
/// HttpClient（已挂 LoopbackBypassProxy）访问，避免环境代理把 127.0.0.1 转绝对地址。
/// </summary>
public static class SelectionCandidateEndpoints
{
    /// <summary>内部调用固定头（仅作为本机进程的约定，不替代登录态）。</summary>
    public const string InternalHeader = "X-Wizstar-Internal";

    public static void MapSelectionCandidateEndpoints(this IEndpointRouteBuilder app)
    {
        var biz = app.MapGroup("/api/business").WithTags("SelectionCandidate");
        biz.MapGet("/selection-candidates", ListAsync);
        biz.MapPost("/selection-candidates/{id:long}/reject", RejectAsync);
        biz.MapPost("/selection-candidates/batch-ai-review", BatchAiReviewAsync);

        var internalGroup = app.MapGroup("/api/internal").WithTags("Internal");
        internalGroup.MapPost("/candidates/check", CheckTitlesAsync);
        internalGroup.MapPost("/candidates/ingest", IngestAsync);

        var scout = app.MapGroup("/api/agents/scout/selection-candidates").WithTags("Scout");
        scout.MapPost("/fetch", FetchAsync);
    }

    /* ------------------------------------------------------------------ */
    /* 列表 / 淘汰                                                          */
    /* ------------------------------------------------------------------ */

    internal static async Task<IResult> ListAsync(
        ISqlSugarClient db,
        HttpContext http,
        [FromQuery] string? taskId = null,
        [FromQuery] string? status = null,
        [FromQuery] string? keyword = null,
        [FromQuery] string? source = null,
        [FromQuery] string? rank = null,
        [FromQuery] string? q = null,
        [FromQuery] int? priceMin = null,
        [FromQuery] int? priceMax = null,
        [FromQuery] int? rankMin = null,
        [FromQuery] int? rankMax = null,
        [FromQuery] int? hitMin = null,
        [FromQuery] int? hitMax = null,
        [FromQuery] long? salesMin = null,
        [FromQuery] long? salesMax = null,
        [FromQuery] long? clicksMin = null,
        [FromQuery] long? clicksMax = null,
        [FromQuery] long? ordersMin = null,
        [FromQuery] long? ordersMax = null,
        [FromQuery] double? rateMin = null,
        [FromQuery] double? rateMax = null,
        [FromQuery] string? hasSupplier = null,
        [FromQuery] string? hasMarketPrice = null,
        [FromQuery] string? timeRange = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] int limit = 200,
        [FromQuery] string? aiReviewStatus = null)
    {
        // 全局统计（与筛选栏无关，供顶部 KPI 卡片展示真实漏斗状态）
        var allStatusCounts = await db.Queryable<SelectionCandidate>()
            .GroupBy(x => x.Status)
            .Select(x => new { status = x.Status, cnt = SqlFunc.AggregateCount(x.Id) })
            .ToListAsync().ConfigureAwait(false);
        var quoteCandidateIds = (await db.Queryable<CandidateSupplierQuote>()
            .Select(q => q.CandidateId).Distinct().ToListAsync().ConfigureAwait(false)).ToHashSet();
        var priceCandidateIds = (await db.Queryable<CandidateMarketPrice>()
            .Select(m => m.CandidateId).Distinct().ToListAsync().ConfigureAwait(false)).ToHashSet();

        int StatusCnt(string s) => allStatusCounts
            .FirstOrDefault(x => string.Equals(x.status, s, StringComparison.OrdinalIgnoreCase))?.cnt ?? 0;
        var summary = new
        {
            totalAll = allStatusCounts.Sum(x => x.cnt),
            pendingCount = StatusCnt("pending"),
            shortlistedCount = StatusCnt("shortlisted"),
            rejectedCount = StatusCnt("rejected"),
            promotedCount = StatusCnt("promoted"),
            sourcedCount = quoteCandidateIds.Count,
            pricedCount = priceCandidateIds.Count,
        };

        if (string.Equals(hasSupplier, "yes", StringComparison.OrdinalIgnoreCase) && quoteCandidateIds.Count == 0)
            return Results.Ok(ApiEnvelope<object>.Ok(new { rows = Array.Empty<object>(), total = 0, summary, rankFacets = Array.Empty<object>() }, http.TraceIdentifier));
        if (string.Equals(hasMarketPrice, "yes", StringComparison.OrdinalIgnoreCase) && priceCandidateIds.Count == 0)
            return Results.Ok(ApiEnvelope<object>.Ok(new { rows = Array.Empty<object>(), total = 0, summary, rankFacets = Array.Empty<object>() }, http.TraceIdentifier));

        ISugarQueryable<SelectionCandidate> BuildFilteredQuery(bool includeRank)
        {
            var qBuilder = db.Queryable<SelectionCandidate>();
            if (!string.IsNullOrWhiteSpace(taskId) && taskId != "all")
                qBuilder = qBuilder.Where(x => x.TaskId == taskId.Trim());
            if (!string.IsNullOrWhiteSpace(status) && status != "all")
                qBuilder = qBuilder.Where(x => x.Status == status.Trim());
            if (!string.IsNullOrWhiteSpace(aiReviewStatus) && !string.Equals(aiReviewStatus.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                var aiStatus = aiReviewStatus.Trim().ToLowerInvariant();
                qBuilder = aiStatus == "pending"
                    ? qBuilder.Where(x => x.AiReviewStatus == null || x.AiReviewStatus == "" || x.AiReviewStatus == "pending")
                    : qBuilder.Where(x => x.AiReviewStatus == aiStatus);
            }
            if (!string.IsNullOrWhiteSpace(source) && source != "all")
                qBuilder = qBuilder.Where(x => x.SourceServer == source.Trim());
            if (includeRank && !string.IsNullOrWhiteSpace(rank) && rank != "all")
            {
                var rk = rank.Trim();
                qBuilder = qBuilder.Where(x => x.RankTypes != null && (
                    x.RankTypes == rk
                    || x.RankTypes.StartsWith(rk + ",")
                    || x.RankTypes.EndsWith("," + rk)
                    || x.RankTypes.Contains("," + rk + ",")));
            }
            if (string.Equals(hasSupplier, "yes", StringComparison.OrdinalIgnoreCase))
            {
                var ids = quoteCandidateIds.ToList();
                qBuilder = qBuilder.Where(x => ids.Contains(x.Id));
            }
            else if (string.Equals(hasSupplier, "no", StringComparison.OrdinalIgnoreCase) && quoteCandidateIds.Count > 0)
            {
                var ids = quoteCandidateIds.ToList();
                qBuilder = qBuilder.Where(x => !ids.Contains(x.Id));
            }
            if (string.Equals(hasMarketPrice, "yes", StringComparison.OrdinalIgnoreCase))
            {
                var ids = priceCandidateIds.ToList();
                qBuilder = qBuilder.Where(x => ids.Contains(x.Id));
            }
            else if (string.Equals(hasMarketPrice, "no", StringComparison.OrdinalIgnoreCase) && priceCandidateIds.Count > 0)
            {
                var ids = priceCandidateIds.ToList();
                qBuilder = qBuilder.Where(x => !ids.Contains(x.Id));
            }
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var kw = keyword.Trim();
                qBuilder = qBuilder.Where(x => x.Title.Contains(kw) || x.ProductId.Contains(kw));
            }
            // q = 商品常规多字段搜索（标题 / 商品ID / 任务编号 / 来源服务 / 淘汰原因）
            if (!string.IsNullOrWhiteSpace(q))
            {
                var kw = q.Trim();
                qBuilder = qBuilder.Where(x => x.Title.Contains(kw) || x.ProductId.Contains(kw)
                    || x.TaskId.Contains(kw) || x.SourceServer.Contains(kw)
                    || (x.RejectReason != null && x.RejectReason.Contains(kw)));
            }
            // 价格、销售额入口均按「元」，此处换算成分（库内单位）。
            if (priceMin.HasValue) qBuilder = qBuilder.Where(x => x.PriceSuggestedCents >= priceMin.Value * 100);
            if (priceMax.HasValue) qBuilder = qBuilder.Where(x => x.PriceSuggestedCents <= priceMax.Value * 100);
            if (rankMin.HasValue) qBuilder = qBuilder.Where(x => x.BestRank >= rankMin.Value);
            if (rankMax.HasValue) qBuilder = qBuilder.Where(x => x.BestRank <= rankMax.Value);
            if (hitMin.HasValue) qBuilder = qBuilder.Where(x => x.HitCount >= hitMin.Value);
            if (hitMax.HasValue) qBuilder = qBuilder.Where(x => x.HitCount <= hitMax.Value);
            // 商品常规指标：金额单位为元，入口换算成分（销售额）；转化率入口为百分比，换算成 0~1。
            if (salesMin.HasValue) qBuilder = qBuilder.Where(x => x.PayAmountCents >= salesMin.Value * 100);
            if (salesMax.HasValue) qBuilder = qBuilder.Where(x => x.PayAmountCents <= salesMax.Value * 100);
            if (clicksMin.HasValue) qBuilder = qBuilder.Where(x => x.Clicks >= clicksMin.Value);
            if (clicksMax.HasValue) qBuilder = qBuilder.Where(x => x.Clicks <= clicksMax.Value);
            if (ordersMin.HasValue) qBuilder = qBuilder.Where(x => x.Orders >= ordersMin.Value);
            if (ordersMax.HasValue) qBuilder = qBuilder.Where(x => x.Orders <= ordersMax.Value);
            if (rateMin.HasValue) qBuilder = qBuilder.Where(x => x.PayRate >= rateMin.Value / 100);
            if (rateMax.HasValue) qBuilder = qBuilder.Where(x => x.PayRate <= rateMax.Value / 100);
            if (!string.IsNullOrWhiteSpace(timeRange) && timeRange != "all")
            {
                var days = timeRange switch { "today" => 1, "7d" => 7, "30d" => 30, _ => 0 };
                if (days > 0)
                {
                    var from = timeRange == "today" ? DateTime.Today : DateTime.Now.AddDays(-days);
                    qBuilder = qBuilder.Where(x => x.CreatedAt >= from);
                }
            }
            return qBuilder;
        }

        // 在应用 rank 过滤之前聚合分面统计，确保切换子标签后同行选项与计数依然可见。
        var rankTypeRows = await BuildFilteredQuery(includeRank: false)
            .Where(x => x.RankTypes != null && x.RankTypes != "")
            .Select(x => x.RankTypes)
            .ToListAsync().ConfigureAwait(false);
        var rankFacets = rankTypeRows
            .Where(rt => !string.IsNullOrWhiteSpace(rt))
            .SelectMany(rt => rt.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal))
            .GroupBy(code => code, StringComparer.Ordinal)
            .Select(g => new { code = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count)
            .ThenBy(x => x.code, StringComparer.Ordinal)
            .ToList();

        var query = BuildFilteredQuery(includeRank: true);

        // 排序白名单：只接受固定字段，避免拼接注入；默认最好名次优先。
        var orderBy = (sortBy ?? "").Trim().ToLowerInvariant() switch
        {
            "hit" => "hit",
            "price" => "price",
            "created" => "created",
            "title" => "title",
            "sales" => "sales",
            "clicks" => "clicks",
            "orders" => "orders",
            "rate" => "rate",
            _ => "rank",
        };
        var desc = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(sortDir) && orderBy == "created");
        query = orderBy switch
        {
            "hit" => desc ? query.OrderBy(x => x.HitCount, OrderByType.Desc) : query.OrderBy(x => x.HitCount),
            "price" => desc ? query.OrderBy(x => x.PriceSuggestedCents, OrderByType.Desc) : query.OrderBy(x => x.PriceSuggestedCents),
            "created" => desc ? query.OrderBy(x => x.CreatedAt, OrderByType.Desc) : query.OrderBy(x => x.CreatedAt),
            "title" => desc ? query.OrderBy(x => x.Title, OrderByType.Desc) : query.OrderBy(x => x.Title),
            "sales" => desc ? query.OrderBy(x => x.PayAmountCents, OrderByType.Desc) : query.OrderBy(x => x.PayAmountCents),
            "clicks" => desc ? query.OrderBy(x => x.Clicks, OrderByType.Desc) : query.OrderBy(x => x.Clicks),
            "orders" => desc ? query.OrderBy(x => x.Orders, OrderByType.Desc) : query.OrderBy(x => x.Orders),
            "rate" => desc ? query.OrderBy(x => x.PayRate, OrderByType.Desc) : query.OrderBy(x => x.PayRate),
            _ => query.OrderBy(x => x.BestRank),
        };
        query = query.OrderBy(x => x.Id, OrderByType.Desc);

        var rows = await query.Take(Math.Clamp(limit, 1, 2000)).ToListAsync().ConfigureAwait(false);
        var rowIds = rows.Select(x => x.Id).ToList();

        var quotesByCandidate = rowIds.Count == 0
            ? new Dictionary<long, List<CandidateSupplierQuote>>()
            : (await db.Queryable<CandidateSupplierQuote>()
                .Where(q => rowIds.Contains(q.CandidateId))
                .OrderByDescending(q => q.IsSelected)
                .OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents)
                .ToListAsync().ConfigureAwait(false))
                .GroupBy(q => q.CandidateId)
                .ToDictionary(g => g.Key, g => g.ToList());

        var pricesByCandidate = rowIds.Count == 0
            ? new Dictionary<long, List<CandidateMarketPrice>>()
            : (await db.Queryable<CandidateMarketPrice>()
                .Where(m => rowIds.Contains(m.CandidateId))
                .ToListAsync().ConfigureAwait(false))
                .GroupBy(m => m.CandidateId)
                .ToDictionary(g => g.Key, g => g.ToList());

        var data = rows.Select(x =>
        {
            var quotes = quotesByCandidate.GetValueOrDefault(x.Id) ?? [];
            var selectedQuote = quotes.FirstOrDefault(q => q.IsSelected) ?? quotes.FirstOrDefault();
            var mPrices = pricesByCandidate.GetValueOrDefault(x.Id) ?? [];
            var pricing = SourcingPricingHelper.Analyze(x.PriceSuggestedCents, selectedQuote, mPrices);

            return new
            {
                id = x.Id,
                taskId = x.TaskId,
                sourceServer = x.SourceServer,
                productId = x.ProductId,
                title = x.Title,
                imageUrl = x.ImageUrl,
                priceMinCents = x.PriceMinCents,
                priceSuggestedCents = x.PriceSuggestedCents,
                priceMaxCents = x.PriceMaxCents,
                rankTypes = string.IsNullOrEmpty(x.RankTypes)
                    ? Array.Empty<string>()
                    : x.RankTypes.Split(',', StringSplitOptions.RemoveEmptyEntries),
                bestRank = x.BestRank,
                hitCount = x.HitCount,
                status = x.Status,
                rejectReason = x.RejectReason,
                aiReviewStatus = string.IsNullOrWhiteSpace(x.AiReviewStatus) ? "pending" : x.AiReviewStatus,
                infringeRiskLevel = x.InfringeRiskLevel,
                infringeReason = x.InfringeReason,
                sellingPointsJson = x.SellingPointsJson,
                sellingPoints = ParseSellingPoints(x.SellingPointsJson),
                aiSummary = x.AiSummary,
                aiReviewedAt = x.AiReviewedAt,
                createdAt = x.CreatedAt,
                metrics = ParseMetrics(x),
                supplierCount = quotes.Count,
                selectedSupplier = selectedQuote is null ? null : new
                {
                    id = selectedQuote.Id,
                    providerCode = selectedQuote.ProviderCode,
                    supplierName = selectedQuote.SupplierName,
                    offerId = selectedQuote.OfferId,
                    offerUrl = selectedQuote.OfferUrl,
                    supplierUrl = selectedQuote.SupplierUrl,
                    unitPriceCents = selectedQuote.UnitPriceCents,
                    shippingFeeCents = selectedQuote.ShippingFeeCents,
                    moq = selectedQuote.Moq,
                    factoryScore = selectedQuote.FactoryScore,
                    dispatchAddress = selectedQuote.DispatchAddress,
                    matchType = selectedQuote.MatchType,
                },
                marketPriceCount = mPrices.Count,
                marketPriceSummary = new
                {
                    sampleCount = pricing.SampleCount,
                    minCents = pricing.MarketMinCents,
                    medianCents = pricing.MarketMedianCents,
                    maxCents = pricing.MarketMaxCents,
                    platforms = mPrices.Select(p => p.PlatformCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                },
                pricingEstimate = new
                {
                    recommendedRetailCents = pricing.RecommendedRetailCents,
                    totalCostCents = pricing.TotalCostCents,
                    grossProfitCents = pricing.GrossProfitCents,
                    grossMarginRate = pricing.GrossMarginRate,
                    maxAcceptablePurchaseCents = pricing.MaxAcceptablePurchaseCents,
                    hasSupplier = selectedQuote is not null,
                },
            };
        }).ToList();

        return Results.Ok(ApiEnvelope<object>.Ok(new { rows = data, total = data.Count, summary, rankFacets }, http.TraceIdentifier));
    }

    /// <summary>
    /// 指标展示值：优先用结构化列（筛选/排序走同一口径）；历史数据列为 0 时回退解析 metrics_json。
    /// 金额单位为分，比率为 0~1。
    /// </summary>
    private static object ParseMetrics(SelectionCandidate row)
    {
        static double Mid(JsonElement root, string baseName, double fallback = 0)
        {
            root.TryGetProperty(baseName + "_min", out var lo);
            root.TryGetProperty(baseName + "_max", out var hi);
            root.TryGetProperty(baseName, out var exact);
            double L = lo.ValueKind == JsonValueKind.Number && lo.TryGetDouble(out var lv) ? lv : double.NaN;
            double H = hi.ValueKind == JsonValueKind.Number && hi.TryGetDouble(out var hv) ? hv : double.NaN;
            double E = exact.ValueKind == JsonValueKind.Number && exact.TryGetDouble(out var ev) ? ev : double.NaN;
            if (!double.IsNaN(E)) return E;
            if (!double.IsNaN(L) && !double.IsNaN(H)) return (L + H) / 2;
            if (!double.IsNaN(H)) return H;
            if (!double.IsNaN(L)) return L;
            return fallback;
        }

        var json = row.MetricsJson;
        if (string.IsNullOrWhiteSpace(json))
            return new { payAmountCents = (double)row.PayAmountCents, clicks = (double)row.Clicks, orders = (double)row.Orders, payRate = row.PayRate };
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // 结构化列有值优先用列；否则回退 JSON（兼容迁移前数据）。
            double pay = row.PayAmountCents > 0 ? row.PayAmountCents : Mid(root, "new_pay_amt");
            double clicks = row.Clicks > 0 ? row.Clicks : Mid(root, "product_click_cnt");
            double orders = row.Orders > 0 ? row.Orders : Mid(root, "pay_combo_cnt");
            double rate = row.PayRate > 0 ? row.PayRate : Mid(root, "product_click_pay_cnt_ratio");
            return new { payAmountCents = pay, clicks, orders, payRate = rate };
        }
        catch (JsonException)
        {
            return new { payAmountCents = (double)row.PayAmountCents, clicks = (double)row.Clicks, orders = (double)row.Orders, payRate = row.PayRate };
        }
    }

    private static async Task<IResult> RejectAsync(
        long id,
        RejectCandidateRequest? request,
        ISqlSugarClient db,
        HttpContext http)
    {
        var reason = string.IsNullOrWhiteSpace(request?.Reason) ? "人工淘汰" : request.Reason.Trim();
        var count = await db.Updateable<SelectionCandidate>()
            .SetColumns(x => new SelectionCandidate
            {
                Status = "rejected",
                RejectReason = reason,
                UpdatedAt = DateTime.Now,
            })
            .Where(x => x.Id == id).ExecuteCommandAsync().ConfigureAwait(false);
        if (count == 0)
        {
            return Results.NotFound(ApiEnvelope<object>.Fail(
                ErrorCodes.ValidationError, $"候选商品不存在: {id}", http.TraceIdentifier));
        }
        return Results.Ok(ApiEnvelope<object>.Ok(new { id, status = "rejected", reason }, http.TraceIdentifier));
    }

    internal static async Task<IResult> BatchAiReviewAsync(
        BatchAiReviewRequest? request,
        BatchAiReviewService batchAiReviewService,
        HttpContext http,
        CancellationToken ct)
    {
        var validationError = BatchAiReviewService.ValidateRequest(request);
        if (validationError is not null)
        {
            return Fail(ErrorCodes.ValidationError, validationError, StatusCodes.Status400BadRequest, http);
        }

        var result = await batchAiReviewService.ExecuteAsync(
            request!, http.TraceIdentifier, ct).ConfigureAwait(false);
        if (result.Offline)
        {
            return Fail(
                ErrorCodes.BusinessRejected,
                result.OfflineReason ?? "LLM 处于离线模式，无法执行批量 AI 初审",
                StatusCodes.Status503ServiceUnavailable,
                http);
        }

        return Results.Ok(ApiEnvelope<object>.Ok(
            BatchAiReviewService.BuildPayloadObject(result),
            http.TraceIdentifier));
    }

    internal static string[] ParseSellingPoints(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var val = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        list.Add(val);
                    }
                }
            }
            return [.. list];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /* ------------------------------------------------------------------ */
    /* 内部 API：两表标题查重 + 幂等入库                                     */
    /* ------------------------------------------------------------------ */

    /// <summary>只查不写：给 Agent / 调试用，返回归一化标题 → 是否已存在。</summary>
    private static async Task<IResult> CheckTitlesAsync(
        TitleCheckRequest? request,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        if (!IsInternal(http))
        {
            return Fail(ErrorCodes.PermissionDenied, "仅本机内部调用", StatusCodes.Status403Forbidden, http);
        }
        var titles = request?.Titles?.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList() ?? [];
        var norms = titles.Select(TitleNormalizer.Normalize).Where(n => n.Length > 0).Distinct().ToList();
        if (norms.Count == 0)
        {
            return Results.Ok(ApiEnvelope<object>.Ok(new { exists = new Dictionary<string, bool>() }, http.TraceIdentifier));
        }

        var rows = await db.Queryable<SelectionCandidate>()
            .Where(x => norms.Contains(x.TitleNorm))
            .Select(x => new { x.TitleNorm, x.ImageUrl, x.PriceSuggestedCents, x.PayAmountCents })
            .ToListAsync(ct).ConfigureAwait(false);
        var inCandidate = new HashSet<string>(rows.Select(x => x.TitleNorm), StringComparer.Ordinal);
        // 若历史记录缺少主图、价格或销售额指标，允许重抓时回填空缺字段（不产生重复行）
        var needsBackfill = rows
            .Where(x => string.IsNullOrWhiteSpace(x.ImageUrl) || x.PriceSuggestedCents <= 0 || x.PayAmountCents <= 0)
            .Select(x => x.TitleNorm)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var skuTitles = await db.Queryable<SkuProject>().Select(x => x.Title).ToListAsync(ct).ConfigureAwait(false);
        var inSku = skuTitles.Select(TitleNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);

        var exists = norms.ToDictionary(n => n, n => inCandidate.Contains(n) || inSku.Contains(n), StringComparer.Ordinal);
        return Results.Ok(ApiEnvelope<object>.Ok(new { exists, needsBackfill }, http.TraceIdentifier));
    }

    /// <summary>
    /// 查重 + 入库：同批按 productId 去同，再按 title_norm 查 selection_candidate 与 sku_project，
    /// 命中即跳过（不入库、不展示）；未命中写入候选池 status=pending。
    /// </summary>
    private static async Task<IResult> IngestAsync(
        CandidateIngestRequest? request,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct)
    {
        if (!IsInternal(http))
        {
            return Fail(ErrorCodes.PermissionDenied, "仅本机内部调用", StatusCodes.Status403Forbidden, http);
        }
        if (request is null || string.IsNullOrWhiteSpace(request.TaskId))
        {
            return Fail(ErrorCodes.ValidationError, "taskId 不能为空", StatusCodes.Status400BadRequest, http);
        }
        var items = request.Items ?? [];
        if (items.Count == 0)
        {
            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                received = 0, inserted = 0, duplicateProduct = 0, duplicateCandidate = 0,
                duplicateSku = 0, existingTaskProduct = 0,
            }, http.TraceIdentifier));
        }

        // 同批 productId 去重（保留首次出现的商品与最完整字段）
        var batch = new List<CandidateInput>();
        var seenProduct = new HashSet<string>(StringComparer.Ordinal);
        int duplicateProduct = 0;
        foreach (var item in items)
        {
            var pid = string.IsNullOrWhiteSpace(item.ProductId) ? TitleNormalizer.Normalize(item.Title) : item.ProductId.Trim();
            if (pid.Length == 0 || !seenProduct.Add(pid))
            {
                duplicateProduct++;
                continue;
            }
            batch.Add(item with { ProductId = pid, Title = item.Title ?? string.Empty });
        }
        if (batch.Count == 0)
        {
            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                received = items.Count, inserted = 0, duplicateProduct, duplicateCandidate = 0,
                duplicateSku = 0, existingTaskProduct = 0,
            }, http.TraceIdentifier));
        }

        var taskId = request.TaskId.Trim();
        var norms = batch.Select(x => TitleNormalizer.Normalize(x.Title)).ToList();
        for (var i = 0; i < batch.Count; i++) batch[i] = batch[i] with { TitleNorm = norms[i] };

        // 两表查重（批量 IN，避免全表扫描；sku_project 只取 title 在内存归一化）
        var normList = norms.Where(n => n.Length > 0).Distinct().ToList();
        var existingByNorm = normList.Count == 0
            ? new Dictionary<string, SelectionCandidate>(StringComparer.Ordinal)
            : (await db.Queryable<SelectionCandidate>()
                .Where(x => normList.Contains(x.TitleNorm))
                .ToListAsync(ct).ConfigureAwait(false))
                .GroupBy(x => x.TitleNorm, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var inCandidate = new HashSet<string>(existingByNorm.Keys, StringComparer.Ordinal);

        var skuTitles = await db.Queryable<SkuProject>().Select(x => x.Title).ToListAsync(ct).ConfigureAwait(false);
        var inSku = skuTitles.Select(TitleNormalizer.Normalize).ToHashSet(StringComparer.Ordinal);

        // 同任务重复抓取幂等：已入库的 productId 不再写第二遍
        var productIds = batch.Select(x => x.ProductId!).Distinct().ToList();
        var existingTaskRows = await db.Queryable<SelectionCandidate>()
            .Where(x => x.TaskId == taskId && productIds.Contains(x.ProductId))
            .ToListAsync(ct).ConfigureAwait(false);
        var inTaskByPid = existingTaskRows
            .GroupBy(x => x.ProductId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var now = DateTime.Now;
        var toInsert = new List<SelectionCandidate>();
        var toBackfill = new List<SelectionCandidate>();
        int duplicateCandidate = 0, duplicateSku = 0, existingTaskProduct = 0, invalidTitle = 0, backfilled = 0;

        bool TryBackfill(SelectionCandidate target, CandidateInput src)
        {
            bool changed = false;
            if (string.IsNullOrWhiteSpace(target.ImageUrl) && !string.IsNullOrWhiteSpace(src.ImageUrl))
            {
                target.ImageUrl = src.ImageUrl;
                changed = true;
            }
            var srcSuggested = src.PriceSuggestedCents ?? 0;
            var srcMin = src.PriceMinCents ?? 0;
            var srcMax = src.PriceMaxCents ?? 0;
            if (target.PriceSuggestedCents <= 0 && srcSuggested > 0)
            {
                target.PriceMinCents = srcMin > 0 ? srcMin : srcSuggested;
                target.PriceSuggestedCents = srcSuggested;
                target.PriceMaxCents = srcMax > 0 ? srcMax : srcSuggested;
                changed = true;
            }
            var srcPay = src.PayAmountCents ?? 0;
            if (target.PayAmountCents <= 0 && srcPay > 0)
            {
                target.PayAmountCents = srcPay;
                target.Clicks = Math.Max(target.Clicks, src.Clicks ?? 0);
                target.Orders = Math.Max(target.Orders, src.Orders ?? 0);
                target.PayRate = Math.Max(target.PayRate, src.PayRate ?? 0);
                if (!string.IsNullOrWhiteSpace(src.MetricsJson) && (string.IsNullOrWhiteSpace(target.MetricsJson) || target.MetricsJson == "{}"))
                {
                    target.MetricsJson = src.MetricsJson;
                }
                changed = true;
            }
            if (changed) target.UpdatedAt = now;
            return changed;
        }

        for (var i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.TitleNorm))
            {
                invalidTitle++;
                continue;
            }
            if (inTaskByPid.TryGetValue(item.ProductId!, out var taskRow))
            {
                if (TryBackfill(taskRow, item)) { toBackfill.Add(taskRow); backfilled++; }
                else existingTaskProduct++;
                continue;
            }
            if (existingByNorm.TryGetValue(item.TitleNorm, out var normRow))
            {
                if (TryBackfill(normRow, item)) { toBackfill.Add(normRow); backfilled++; }
                else duplicateCandidate++;
                continue;
            }
            if (inCandidate.Contains(item.TitleNorm)) { duplicateCandidate++; continue; }
            if (inSku.Contains(item.TitleNorm)) { duplicateSku++; continue; }

            toInsert.Add(new SelectionCandidate
            {
                TaskId = taskId,
                SourceServer = string.IsNullOrWhiteSpace(request.SourceServer) ? "mcp-douyin-compass" : request.SourceServer.Trim(),
                ProductId = item.ProductId!,
                Title = item.Title!,
                TitleNorm = item.TitleNorm,
                ImageUrl = item.ImageUrl,
                PriceMinCents = item.PriceMinCents ?? 0,
                PriceSuggestedCents = item.PriceSuggestedCents ?? 0,
                PriceMaxCents = item.PriceMaxCents ?? 0,
                RankTypes = item.RankTypes,
                BestRank = item.BestRank ?? 0,
                HitCount = item.HitCount ?? 0,
                MetricsJson = item.MetricsJson,
                PayAmountCents = item.PayAmountCents ?? 0,
                Clicks = item.Clicks ?? 0,
                Orders = item.Orders ?? 0,
                PayRate = item.PayRate ?? 0,
                Status = "pending",
                RejectReason = null,
                CreatedAt = now,
                UpdatedAt = now,
            });
            inCandidate.Add(item.TitleNorm);
        }

        if (toInsert.Count > 0)
        {
            await db.Insertable(toInsert).ExecuteCommandAsync(ct).ConfigureAwait(false);
        }
        if (toBackfill.Count > 0)
        {
            var distinctUpdate = toBackfill.GroupBy(x => x.Id).Select(g => g.First()).ToList();
            await db.Updateable(distinctUpdate)
                .UpdateColumns(x => new { x.ImageUrl, x.PriceMinCents, x.PriceSuggestedCents, x.PriceMaxCents, x.PayAmountCents, x.Clicks, x.Orders, x.PayRate, x.MetricsJson, x.UpdatedAt })
                .ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        return Results.Ok(ApiEnvelope<object>.Ok(new
        {
            received = items.Count,
            inserted = toInsert.Count,
            backfilled,
            duplicateProduct,
            duplicateCandidate,
            duplicateSku,
            existingTaskProduct,
            invalidTitle,
        }, http.TraceIdentifier));
    }

    /* ------------------------------------------------------------------ */
    /* 一键抓取（与对话共用同一个复合工具实现）                              */
    /* ------------------------------------------------------------------ */

    internal static async Task<IResult> FetchAsync(
        ScoutFetchRequest? request,
        CompassNineRankTool tool,
        HttpContext http,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.TaskId))
        {
            return Fail(ErrorCodes.ValidationError, "taskId 不能为空", StatusCodes.Status400BadRequest, http);
        }
        if (string.IsNullOrWhiteSpace(request.CategoryId))
        {
            return Fail(ErrorCodes.ValidationError, "categoryId 不能为空", StatusCodes.Status400BadRequest, http);
        }

        var args = JsonSerializer.SerializeToElement(new
        {
            taskId = request.TaskId.Trim(),
            categoryId = request.CategoryId.Trim(),
            categoryName = request.CategoryName,
            dateRange = string.IsNullOrWhiteSpace(request.DateRange) ? "7" : request.DateRange.Trim(),
            pages = Math.Clamp(request.Pages > 0 ? request.Pages : 1, 1, 20),
        });

        var envelope = await tool.RunAsync(args, ct).ConfigureAwait(false);
        if (!envelope.Success)
        {
            var code = envelope.Error?.Code ?? ErrorCodes.NetworkError;
            var message = string.IsNullOrWhiteSpace(envelope.Error?.Message)
                ? "罗盘九榜抓取失败"
                : envelope.Error.Message;
            return Fail(code, message, StatusCodes.Status502BadGateway, http);
        }

        var payload = envelope.Data ?? JsonSerializer.Deserialize<object>("{}")!;
        return Results.Json(ApiEnvelope<object>.Ok(payload, http.TraceIdentifier), statusCode: StatusCodes.Status200OK);
    }

    /* ------------------------------------------------------------------ */

    /// <summary>内部调用判定：回环 IP + 固定头，二者缺一不可。</summary>
    private static bool IsInternal(HttpContext http)
    {
        if (!string.Equals(http.Request.Headers[InternalHeader], "1", StringComparison.Ordinal)) return false;
        var ip = http.Connection.RemoteIpAddress;
        return ip is not null && (System.Net.IPAddress.IsLoopback(ip));
    }

    private static IResult Fail(int code, string message, int status, HttpContext http) =>
        Results.Json(ApiEnvelope<object>.Fail(code, message, http.TraceIdentifier), statusCode: status);
}

public sealed record TitleCheckRequest(IReadOnlyList<string?>? Titles);

public sealed record CandidateIngestRequest(
    string TaskId,
    string? SourceServer,
    IReadOnlyList<CandidateInput>? Items);

/// <summary>TitleNorm 由内部 API 计算，调用方无需传；这里用 record 的 with 语法回填。</summary>
public sealed record CandidateInput(
    string? ProductId,
    string? Title,
    string? ImageUrl,
    int? PriceMinCents = 0,
    int? PriceSuggestedCents = 0,
    int? PriceMaxCents = 0,
    string? RankTypes = null,
    int? BestRank = 0,
    int? HitCount = 0,
    string? MetricsJson = null,
    long? PayAmountCents = 0,
    long? Clicks = 0,
    long? Orders = 0,
    double? PayRate = 0,
    string? TitleNorm = null);

public sealed record RejectCandidateRequest(string? Reason);

public sealed record ScoutFetchRequest(
    string TaskId,
    string CategoryId,
    string? CategoryName,
    string? DateRange,
    int Pages);
