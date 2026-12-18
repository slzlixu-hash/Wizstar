using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SqlSugar;
using Wizstar.Agents.Tools;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Services;

/// <summary>
/// 批量 1688 寻源与毛利核算服务（F5）：
///   1. 批量拉取目标候选商品及已有报价/市场比价（减少数据库往返）；
///   2. 对已有报价且未要求强制刷新的商品直接复用，避免重复抓取与反爬风控；
///   3. 使用 SemaphoreSlim(1..3) 限制 mcp-1688 并发（支持 auto: 以图搜款 -> 关键词兜底）；
///   4. 在无并发写入锁冲突的情况下统一按 (ProviderCode="1688", OfferId) 去重落库，绝不覆盖人工 IsSelected；
///   5. 统一通过 SourcingPricingHelper.Analyze 核算毛利率与是否达标，返回紧凑表格/JSON。
/// </summary>
public sealed partial class BatchSourcingService(
    ISqlSugarClient db,
    IToolProvider mcp,
    ILogger<BatchSourcingService> logger)
{
    public const string McpServerId = "mcp-1688";
    public const string SearchByImageTool = "search_by_image";
    public const string SearchProductsTool = "search_products";

    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;
    private const int DefaultMaxOffers = 5;
    private const int MaxOffersCap = 20;
    private const int DefaultConcurrency = 2;
    private const int MaxConcurrency = 3;
    private const int MaxDelayMs = 30000;
    private const int TitleMaxChars = 40;
    private const int RawJsonMaxChars = 4000;

    public async Task<ToolEnvelope> RunToolAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var request = ParseRequestFromJson(arguments);
        var validationError = ValidateRequest(request);
        if (validationError is not null)
        {
            sw.Stop();
            return FailEnvelope(ErrorCodes.ValidationError, validationError, context.TraceId, sw.ElapsedMilliseconds);
        }

        try
        {
            var result = await ExecuteCoreAsync(request, context.AgentKey, context.TraceId, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            var data = JsonSerializer.SerializeToElement(BuildPayloadObject(result), ToolEnvelope.WireOptions);
            return new ToolEnvelope(
                true,
                data,
                new ToolUsageInfo("call", Math.Max(1, result.McpCallCount)),
                null,
                new ToolServerInfo(SourcingToolProvider.ApiServerId, "1.0.0", "1.0", sw.ElapsedMilliseconds),
                context.TraceId,
                false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            logger.LogError(ex, "BatchSourcingService 工具执行异常: traceId={TraceId}", context.TraceId);
            return FailEnvelope(ErrorCodes.InternalError, $"批量寻源失败: {ex.Message}", context.TraceId, sw.ElapsedMilliseconds);
        }
    }

    public async Task<BatchSourcingResult> ExecuteAsync(
        BatchSourcingRequest request,
        string traceId,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateRequest(request);
        if (validationError is not null)
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        return await ExecuteCoreAsync(request, "sourcing", traceId, cancellationToken).ConfigureAwait(false);
    }

    public static string? ValidateRequest(BatchSourcingRequest? request)
    {
        if (request is null)
        {
            return "请求体不能为空";
        }

        if (request.CandidateIds is { Count: > 0 } && !request.CandidateIds.Any(id => id > 0))
        {
            return "candidateIds 必须包含有效的正整数候选商品 ID";
        }

        if (!string.IsNullOrWhiteSpace(request.Mode))
        {
            var mode = request.Mode.Trim().ToLowerInvariant();
            if (mode is not ("auto" or "image" or "keyword"))
            {
                return $"不支持的寻源模式 mode={request.Mode}（仅支持 auto|image|keyword）";
            }
        }

        if (!string.IsNullOrWhiteSpace(request.Format))
        {
            var fmt = request.Format.Trim().ToLowerInvariant();
            if (fmt is not ("markdown" or "tsv" or "json"))
            {
                return $"不支持的输出格式 format={request.Format}（仅支持 markdown|tsv|json）";
            }
        }

        return null;
    }

    public static object BuildPayloadObject(BatchSourcingResult result)
    {
        var summary = new
        {
            totalProcessed = result.TotalProcessed,
            sourcedFrom1688 = result.SourcedFrom1688,
            reusedExisting = result.ReusedExisting,
            failedCount = result.FailedCount,
            meetsTargetCount = result.MeetsTargetCount,
            errors = result.Errors,
        };

        if (string.Equals(result.Format, "json", StringComparison.Ordinal))
        {
            return new
            {
                format = "json",
                summary,
                items = result.Items,
            };
        }

        return new
        {
            format = result.Format,
            summary,
            table = result.Table,
        };
    }

    private async Task<BatchSourcingResult> ExecuteCoreAsync(
        BatchSourcingRequest request,
        string agentKey,
        string traceId,
        CancellationToken ct)
    {
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "auto" : request.Mode.Trim().ToLowerInvariant();
        var format = string.IsNullOrWhiteSpace(request.Format) ? "markdown" : request.Format.Trim().ToLowerInvariant();
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var maxOffers = Math.Clamp(request.MaxOffersPerCandidate ?? DefaultMaxOffers, 1, MaxOffersCap);
        var forceRefresh = request.ForceRefresh ?? request.RefreshExisting ?? false;
        var concurrency = Math.Clamp(request.Concurrency ?? DefaultConcurrency, 1, MaxConcurrency);
        var delayMs = Math.Clamp(request.DelayMs ?? 0, 0, MaxDelayMs);
        var onlyWithoutSupplier = request.OnlyWithoutSupplier ?? true;

        var defaultAssumptions = new PricingAssumptions();
        var assumptions = new PricingAssumptions(
            TargetRetailCents: request.TargetRetailCents ?? defaultAssumptions.TargetRetailCents,
            TargetMarginRate: request.TargetMarginRate ?? defaultAssumptions.TargetMarginRate,
            FulfillmentShippingCents: request.FulfillmentShippingCents ?? defaultAssumptions.FulfillmentShippingCents,
            PlatformCommissionRate: request.PlatformCommissionRate ?? defaultAssumptions.PlatformCommissionRate,
            ReturnLossRate: request.ReturnLossRate ?? defaultAssumptions.ReturnLossRate,
            AdRate: request.AdRate ?? defaultAssumptions.AdRate);

        var targets = await LoadTargetCandidatesAsync(request, onlyWithoutSupplier, limit, ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return new BatchSourcingResult(
                Format: format,
                TotalProcessed: 0,
                SourcedFrom1688: 0,
                ReusedExisting: 0,
                FailedCount: 0,
                MeetsTargetCount: 0,
                McpCallCount: 0,
                Errors: [],
                Items: [],
                Table: FormatTable([], string.Equals(format, "markdown", StringComparison.Ordinal)));
        }

        var targetIds = targets.Select(c => c.Id).ToList();
        var existingQuotesByCandidate = (await db.Queryable<CandidateSupplierQuote>()
            .Where(q => targetIds.Contains(q.CandidateId))
            .OrderByDescending(q => q.IsSelected)
            .OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents)
            .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(q => q.CandidateId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(q => q.IsSelected)
                    .ThenBy(q => q.UnitPriceCents + q.ShippingFeeCents)
                    .ThenByDescending(q => q.Id)
                    .ToList());

        var marketPricesByCandidate = (await db.Queryable<CandidateMarketPrice>()
            .Where(m => targetIds.Contains(m.CandidateId))
            .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(m => m.CandidateId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var mcpTools = mcp.ListTools();
        var imageTool = mcpTools.FirstOrDefault(t =>
            string.Equals(t.ServerId, McpServerId, StringComparison.Ordinal)
            && string.Equals(t.Name, SearchByImageTool, StringComparison.Ordinal));
        var keywordTool = mcpTools.FirstOrDefault(t =>
            string.Equals(t.ServerId, McpServerId, StringComparison.Ordinal)
            && string.Equals(t.Name, SearchProductsTool, StringComparison.Ordinal));
        var getOfferTool = mcpTools.FirstOrDefault(t =>
            string.Equals(t.ServerId, McpServerId, StringComparison.Ordinal)
            && string.Equals(t.Name, "get_offer", StringComparison.Ordinal));

        var outcomes = new CandidateSourcingOutcome[targets.Count];
        var toSourceIndices = new List<int>();

        for (var i = 0; i < targets.Count; i++)
        {
            var c = targets[i];
            var existing = existingQuotesByCandidate.GetValueOrDefault(c.Id) ?? [];
            if (!forceRefresh && existing.Count > 0)
            {
                outcomes[i] = new CandidateSourcingOutcome(c, "reused", [], null);
            }
            else
            {
                toSourceIndices.Add(i);
            }
        }

        var mcpCallCount = 0;
        if (toSourceIndices.Count > 0)
        {
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            var keywordCache = new ConcurrentDictionary<string, Lazy<Task<(bool Ok, List<ParsedOffer> Offers, string? Error, long OwnerCandidateId)>>>(StringComparer.OrdinalIgnoreCase);
            var tasks = toSourceIndices.Select(async idx =>
            {
                var candidate = targets[idx];
                var searchResult = await Search1688ForCandidateAsync(
                    candidate, mode, maxOffers, imageTool, keywordTool, agentKey, traceId, gate, delayMs, keywordCache, ct).ConfigureAwait(false);
                Interlocked.Add(ref mcpCallCount, searchResult.CallCount);
                outcomes[idx] = searchResult.Error is not null
                    ? new CandidateSourcingOutcome(candidate, "failed", [], searchResult.Error)
                    : searchResult.Offers.Count == 0
                        ? new CandidateSourcingOutcome(candidate, "failed", [], "未匹配到 1688 货源")
                        : new CandidateSourcingOutcome(candidate, "sourced", searchResult.Offers, null);
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        // 串行落库：避免并发 SQLite/MySQL 写入锁冲突或事务死锁
        var now = DateTime.Now;
        var items = new List<BatchSourcingItemResult>(targets.Count);
        var errors = new List<BatchSourcingError>();
        var sourcedFrom1688 = 0;
        var reusedExisting = 0;
        var failedCount = 0;
        var meetsTargetCount = 0;
        var dropshipCache = new Dictionary<string, DropshipOfferQuote?>(StringComparer.Ordinal);

        for (var i = 0; i < targets.Count; i++)
        {
            var outcome = outcomes[i];
            var candidate = outcome.Candidate;
            var existing = existingQuotesByCandidate.GetValueOrDefault(candidate.Id) ?? [];
            var mPrices = marketPricesByCandidate.GetValueOrDefault(candidate.Id) ?? [];

            List<CandidateSupplierQuote> effectiveQuotes;
            var newlySourced = false;
            if (string.Equals(outcome.SourceAction, "sourced", StringComparison.Ordinal))
            {
                effectiveQuotes = await PersistCandidateQuotesAsync(
                    candidate.Id, existing, outcome.ParsedOffers, forceRefresh, now, ct).ConfigureAwait(false);
                sourcedFrom1688++;
                newlySourced = true;
            }
            else if (string.Equals(outcome.SourceAction, "reused", StringComparison.Ordinal))
            {
                effectiveQuotes = existing;
                reusedExisting++;
            }
            else
            {
                effectiveQuotes = existing;
                failedCount++;
                errors.Add(new BatchSourcingError(candidate.Id, candidate.Title, outcome.Error ?? "寻源失败"));
            }

            var selectedQuote = effectiveQuotes.FirstOrDefault(q => q.IsSelected)
                ?? effectiveQuotes.OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents).FirstOrDefault();

            if (newlySourced && getOfferTool is not null && selectedQuote is not null
                && !string.IsNullOrWhiteSpace(selectedQuote.OfferId)
                && long.TryParse(selectedQuote.OfferId, out _)
                && selectedQuote.ShippingFeeCents <= 0)
            {
                if (!dropshipCache.TryGetValue(selectedQuote.OfferId, out var ds))
                {
                    ds = await TryFetch1688DropshipQuoteAsync(
                        selectedQuote.OfferId, mcp, logger, agentKey, traceId, ct).ConfigureAwait(false);
                    dropshipCache[selectedQuote.OfferId] = ds;
                    if (ds is not null) mcpCallCount++;
                }

                if (ds is not null && (ds.UnitPriceCents > 0 || ds.ShippingFeeCents.HasValue))
                {
                    if (ds.UnitPriceCents > 0) selectedQuote.UnitPriceCents = ds.UnitPriceCents.Value;
                    if (ds.ShippingFeeCents.HasValue) selectedQuote.ShippingFeeCents = Math.Max(0, ds.ShippingFeeCents.Value);
                    if (ds.Moq is > 0) selectedQuote.Moq = ds.Moq.Value;
                    if (!string.IsNullOrWhiteSpace(ds.DispatchAddress)) selectedQuote.DispatchAddress = ds.DispatchAddress;
                    selectedQuote.UpdatedAt = DateTime.Now;
                    await db.Updateable(selectedQuote)
                        .UpdateColumns(q => new { q.UnitPriceCents, q.ShippingFeeCents, q.Moq, q.DispatchAddress, q.UpdatedAt })
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);
                }
            }

            var analysis = SourcingPricingHelper.Analyze(candidate.PriceSuggestedCents, selectedQuote, mPrices, assumptions);
            if (analysis.MeetsTargetMargin)
            {
                meetsTargetCount++;
            }

            items.Add(new BatchSourcingItemResult(
                CandidateId: candidate.Id,
                TaskId: candidate.TaskId,
                Title: candidate.Title,
                SourceAction: outcome.SourceAction,
                BestOfferId: selectedQuote?.OfferId,
                SupplierName: selectedQuote?.SupplierName,
                SupplierUnitPriceCents: selectedQuote?.UnitPriceCents,
                SupplierShippingCents: selectedQuote?.ShippingFeeCents,
                CostCents: selectedQuote is not null ? analysis.TotalCostCents : null,
                RetailCents: analysis.AppliedRetailCents,
                GrossMarginRate: selectedQuote is not null ? analysis.GrossMarginRate : null,
                MeetsTarget: analysis.MeetsTargetMargin,
                Error: outcome.Error));
        }

        var table = FormatTable(items, string.Equals(format, "markdown", StringComparison.Ordinal));
        return new BatchSourcingResult(
            Format: format,
            TotalProcessed: items.Count,
            SourcedFrom1688: sourcedFrom1688,
            ReusedExisting: reusedExisting,
            FailedCount: failedCount,
            MeetsTargetCount: meetsTargetCount,
            McpCallCount: mcpCallCount,
            Errors: errors,
            Items: items,
            Table: table);
    }

    private async Task<List<SelectionCandidate>> LoadTargetCandidatesAsync(
        BatchSourcingRequest request,
        bool onlyWithoutSupplier,
        int limit,
        CancellationToken ct)
    {
        if (request.CandidateIds is { Count: > 0 })
        {
            var requestedIds = request.CandidateIds.Where(id => id > 0).Distinct().Take(MaxLimit).ToList();
            if (requestedIds.Count == 0)
            {
                return [];
            }

            var rows = await db.Queryable<SelectionCandidate>()
                .Where(c => requestedIds.Contains(c.Id))
                .ToListAsync(ct).ConfigureAwait(false);
            var byId = rows.ToDictionary(r => r.Id);
            return requestedIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }

        var query = db.Queryable<SelectionCandidate>();
        if (!string.IsNullOrWhiteSpace(request.TaskId) && !string.Equals(request.TaskId.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var tid = request.TaskId.Trim();
            query = query.Where(c => c.TaskId == tid);
        }
        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(request.Status.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var st = request.Status.Trim().ToLowerInvariant();
            query = query.Where(c => c.Status == st);
        }
        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var kw = request.Keyword.Trim();
            query = query.Where(c => c.Title.Contains(kw) || c.ProductId.Contains(kw) || c.TaskId.Contains(kw));
        }

        if (onlyWithoutSupplier)
        {
            var quotedIds = await db.Queryable<CandidateSupplierQuote>()
                .Select(q => q.CandidateId)
                .Distinct()
                .ToListAsync(ct).ConfigureAwait(false);
            if (quotedIds.Count > 0)
            {
                query = query.Where(c => !quotedIds.Contains(c.Id));
            }
        }

        return await query
            .OrderBy(c => c.BestRank)
            .OrderBy(c => c.Id)
            .Take(limit)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<CandidateSearchResult> Search1688ForCandidateAsync(
        SelectionCandidate candidate,
        string mode,
        int maxOffers,
        ToolDescriptor? imageTool,
        ToolDescriptor? keywordTool,
        string agentKey,
        string traceId,
        SemaphoreSlim gate,
        int delayMs,
        ConcurrentDictionary<string, Lazy<Task<(bool Ok, List<ParsedOffer> Offers, string? Error, long OwnerCandidateId)>>> keywordCache,
        CancellationToken ct)
    {
        var calls = 0;
        var hasHttpImage = IsHttpUrl(candidate.ImageUrl);
        string? lastError = null;

        async Task<(bool Ok, List<ParsedOffer> Offers, string? Error)> InvokeThrottledAsync(
            ToolDescriptor tool,
            JsonElement args,
            string usedMode,
            long candId)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }

                return await Invoke1688ToolAsync(tool, args, usedMode, maxOffers, agentKey, traceId, candId, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        if (mode is "auto" or "image")
        {
            if (hasHttpImage)
            {
                if (imageTool is null)
                {
                    lastError = "mcp-1688.search_by_image 未连接或未注册";
                    if (mode == "image")
                    {
                        return new CandidateSearchResult([], lastError, calls);
                    }
                }
                else
                {
                    calls++;
                    var imgArgs = JsonSerializer.SerializeToElement(new
                    {
                        image = candidate.ImageUrl!.Trim(),
                        max = maxOffers,
                    });
                    var (ok, offers, err) = await InvokeThrottledAsync(imageTool, imgArgs, "image", candidate.Id).ConfigureAwait(false);
                    if (ok && offers.Count > 0)
                    {
                        return new CandidateSearchResult(offers, null, calls);
                    }
                    lastError = err ?? "以图搜款未返回商品";
                    if (mode == "image")
                    {
                        return new CandidateSearchResult([], lastError, calls);
                    }
                }
            }
            else if (mode == "image")
            {
                return new CandidateSearchResult([], "候选商品缺少有效的 http(s) 图片 URL，无法以图搜款", calls);
            }
        }

        // auto 回退或 keyword 模式：使用清洗后的商品标题进行关键词寻源（同批次相同关键词去重复用，避免重复打 1688 风控）
        if (keywordTool is null)
        {
            return new CandidateSearchResult([], lastError ?? "mcp-1688.search_products 未连接或未注册", calls);
        }

        var searchKeyword = SanitizeSearchKeyword(candidate.Title);
        if (string.IsNullOrWhiteSpace(searchKeyword))
        {
            return new CandidateSearchResult([], lastError ?? "商品标题为空，无法执行关键词寻源", calls);
        }

        var shared = keywordCache.GetOrAdd(
            searchKeyword,
            kw => new Lazy<Task<(bool Ok, List<ParsedOffer> Offers, string? Error, long OwnerCandidateId)>>(
                async () =>
                {
                    var kwArgs = JsonSerializer.SerializeToElement(new
                    {
                        query = kw,
                        max = maxOffers,
                        sort = "relevance",
                    });
                    var res = await InvokeThrottledAsync(keywordTool, kwArgs, "keyword", candidate.Id).ConfigureAwait(false);
                    return (res.Ok, res.Offers, res.Error, candidate.Id);
                },
                LazyThreadSafetyMode.ExecutionAndPublication));

        var kwRes = await shared.Value.ConfigureAwait(false);
        if (kwRes.OwnerCandidateId == candidate.Id)
        {
            calls++;
        }

        if (kwRes.Ok && kwRes.Offers.Count > 0)
        {
            return new CandidateSearchResult(kwRes.Offers, null, calls);
        }

        if (kwRes.Ok)
        {
            // 关键词正常返回 0 条（若此前以图搜款报错，仍保留信息或返回 0 条结果）
            return new CandidateSearchResult([], lastError is not null && mode == "auto" ? $"{lastError}; 关键词兜底也未匹配到货源" : null, calls);
        }

        var combinedErr = lastError is not null && mode == "auto"
            ? $"以图搜款失败({lastError}); 关键词兜底失败({kwRes.Error})"
            : kwRes.Error;
        return new CandidateSearchResult([], combinedErr, calls);
    }

    private async Task<(bool Ok, List<ParsedOffer> Offers, string? Error)> Invoke1688ToolAsync(
        ToolDescriptor tool,
        JsonElement args,
        string usedMode,
        int maxOffers,
        string agentKey,
        string traceId,
        long candidateId,
        CancellationToken ct)
    {
        try
        {
            var env = await mcp.InvokeAsync(
                tool,
                args,
                new ToolContext(agentKey, traceId, $"batch-source-{candidateId}", DryRun: false),
                ct).ConfigureAwait(false);

            var (ok, payload, errMsg) = ExtractMcpPayload(env);
            if (!ok || payload is not { } p)
            {
                return (false, [], errMsg ?? "1688 搜索失败");
            }

            var offers = ParseOffers(p, maxOffers, usedMode);
            return (true, offers, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "调用 mcp-1688 异常: tool={Tool} candidateId={CandidateId}", tool.Name, candidateId);
            return (false, [], ex.Message);
        }
    }

    private async Task<List<CandidateSupplierQuote>> PersistCandidateQuotesAsync(
        long candidateId,
        List<CandidateSupplierQuote> existingQuotes,
        List<ParsedOffer> offers,
        bool forceRefresh,
        DateTime now,
        CancellationToken ct)
    {
        var hasExistingSelected = existingQuotes.Any(q => q.IsSelected);
        var existingByOfferId = existingQuotes
            .Where(q => string.Equals(q.ProviderCode, "1688", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(q.OfferId))
            .GroupBy(q => q.OfferId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var seenOfferIds = new HashSet<string>(StringComparer.Ordinal);
        var toInsert = new List<CandidateSupplierQuote>();
        var toUpdate = new List<CandidateSupplierQuote>();

        foreach (var offer in offers)
        {
            if (!string.IsNullOrWhiteSpace(offer.OfferId))
            {
                if (!seenOfferIds.Add(offer.OfferId))
                {
                    continue;
                }

                if (existingByOfferId.TryGetValue(offer.OfferId, out var existing))
                {
                    if (forceRefresh)
                    {
                        existing.SupplierName = offer.SupplierName;
                        existing.SupplierUrl = offer.SupplierUrl;
                        existing.OfferUrl = offer.OfferUrl;
                        existing.ImageUrl = offer.ImageUrl;
                        existing.Title = offer.Title;
                        existing.UnitPriceCents = offer.UnitPriceCents;
                        existing.ShippingFeeCents = offer.ShippingFeeCents;
                        existing.Moq = offer.Moq;
                        existing.FactoryScore = offer.FactoryScore;
                        existing.DispatchAddress = offer.DispatchAddress;
                        existing.MatchType = offer.MatchType;
                        existing.RawJson = offer.RawJson;
                        existing.UpdatedAt = now;
                        toUpdate.Add(existing);
                    }
                    continue;
                }
            }

            toInsert.Add(new CandidateSupplierQuote
            {
                CandidateId = candidateId,
                ProviderCode = "1688",
                SupplierName = offer.SupplierName,
                SupplierUrl = offer.SupplierUrl,
                OfferId = NullIfEmpty(offer.OfferId),
                OfferUrl = offer.OfferUrl,
                ImageUrl = offer.ImageUrl,
                Title = offer.Title,
                UnitPriceCents = offer.UnitPriceCents,
                ShippingFeeCents = offer.ShippingFeeCents,
                Moq = offer.Moq,
                FactoryScore = offer.FactoryScore,
                DispatchAddress = offer.DispatchAddress,
                MatchType = offer.MatchType,
                IsSelected = false,
                Notes = "批量1688寻源自动写入",
                RawJson = offer.RawJson,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        var combined = new List<CandidateSupplierQuote>(existingQuotes.Count + toInsert.Count);
        combined.AddRange(existingQuotes);
        combined.AddRange(toInsert);

        // 绝不覆盖已有人工主选；仅在没有任何主选报价时自动选最便宜有效报价（UnitPriceCents > 0 优先，全 0 时取第一条）
        if (!hasExistingSelected && combined.Count > 0)
        {
            var chosen = combined
                .Where(q => q.UnitPriceCents > 0)
                .OrderBy(q => q.UnitPriceCents + q.ShippingFeeCents)
                .FirstOrDefault() ?? combined[0];

            chosen.IsSelected = true;
            chosen.UpdatedAt = now;
            if (chosen.Id > 0 && !toUpdate.Contains(chosen))
            {
                toUpdate.Add(chosen);
            }
        }

        foreach (var upd in toUpdate)
        {
            await db.Updateable(upd).ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        if (toInsert.Count > 0)
        {
            await db.Insertable(toInsert).ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        return combined;
    }

    internal static (bool Ok, JsonElement? Payload, string? ErrorMessage) ExtractMcpPayload(ToolEnvelope env)
    {
        if (!env.Success)
        {
            return (false, null, env.Error?.Message ?? "1688 工具返回失败");
        }

        if (env.Data is not { } raw)
        {
            return (false, null, "1688 工具未返回数据");
        }

        // McpToolProvider.ParseData 会把非成功或纯文本响应包成 { "text": "..." }
        if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("text", out var textNode))
        {
            var text = textNode.GetString() ?? "1688 返回非结构化文本";
            var extracted = TryExtractErrorMessageFromTextJson(text) ?? text;
            return (false, null, CandidatePoolToolProvider.TruncateSafe(extracted, 300));
        }

        var payload = raw.ValueKind == JsonValueKind.Object
            && raw.TryGetProperty("data", out var inner)
            && inner.ValueKind == JsonValueKind.Object
            ? inner
            : raw;

        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("success", out var okProp)
            && okProp.ValueKind == JsonValueKind.False)
        {
            var errMsg = TryExtractErrorMessage(payload) ?? "1688 返回失败信封";
            return (false, null, CandidatePoolToolProvider.TruncateSafe(errMsg, 300));
        }

        return (true, payload, null);
    }

    private static string? TryExtractErrorMessageFromTextJson(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            return TryExtractErrorMessage(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryExtractErrorMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (root.TryGetProperty("error", out var errNode))
        {
            if (errNode.ValueKind == JsonValueKind.String)
            {
                return errNode.GetString();
            }
            if (errNode.ValueKind == JsonValueKind.Object && errNode.TryGetProperty("message", out var msgNode) && msgNode.ValueKind == JsonValueKind.String)
            {
                return msgNode.GetString();
            }
        }
        if (root.TryGetProperty("message", out var topMsg) && topMsg.ValueKind == JsonValueKind.String)
        {
            return topMsg.GetString();
        }
        return null;
    }

    internal static List<ParsedOffer> ParseOffers(JsonElement payload, int maxOffers, string usedMode)
    {
        var list = new List<ParsedOffer>();
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("offers", out var offersEl)
            || offersEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var o in offersEl.EnumerateArray())
        {
            if (list.Count >= maxOffers)
            {
                break;
            }
            if (o.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var offerUrl = TruncateField(GetJsonString(o, "url") ?? GetJsonString(o, "offerUrl"), 1024);
            var offerId = TruncateField(GetJsonString(o, "offerId") ?? GetJsonString(o, "id"), 128);
            if (string.IsNullOrWhiteSpace(offerId) && !string.IsNullOrWhiteSpace(offerUrl))
            {
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(offerUrl));
                offerId = "offer-" + Convert.ToHexString(hash[..6]).ToLowerInvariant();
            }

            var title = TruncateField(GetJsonString(o, "title"), 512);
            var imageUrl = TruncateField(GetJsonString(o, "image") ?? GetJsonString(o, "imageUrl"), 1024);
            var moq = Math.Max(1, GetJsonInt(o, "moq"));
            var shippingFeeCents = Math.Max(0, GetJsonInt(o, "shippingFeeCents"));

            var unitPriceCents = 0;
            if (o.TryGetProperty("price", out var priceEl))
            {
                if (priceEl.ValueKind == JsonValueKind.Object)
                {
                    var lo = GetJsonDouble(priceEl, "min");
                    var hi = GetJsonDouble(priceEl, "max");
                    if (lo > 0) unitPriceCents = (int)Math.Round(lo * 100);
                    else if (hi > 0) unitPriceCents = (int)Math.Round(hi * 100);
                }
                else if (priceEl.ValueKind == JsonValueKind.Number && priceEl.TryGetDouble(out var pv) && pv > 0)
                {
                    unitPriceCents = (int)Math.Round(pv * 100);
                }
                else if (priceEl.ValueKind == JsonValueKind.String
                    && double.TryParse(priceEl.GetString()?.Replace("¥", "", StringComparison.Ordinal).Trim(),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var sv) && sv > 0)
                {
                    unitPriceCents = (int)Math.Round(sv * 100);
                }
            }
            if (unitPriceCents <= 0)
            {
                var directCents = GetJsonInt(o, "unitPriceCents");
                if (directCents > 0) unitPriceCents = directCents;
            }

            string? supplierName = null;
            string? supplierUrl = null;
            if (o.TryGetProperty("supplier", out var supEl) && supEl.ValueKind == JsonValueKind.Object)
            {
                supplierName = GetJsonString(supEl, "name");
                supplierUrl = GetJsonString(supEl, "shopUrl");
            }
            if (string.IsNullOrWhiteSpace(supplierName))
            {
                supplierName = GetJsonString(o, "supplierName");
            }
            supplierName = TruncateField(string.IsNullOrWhiteSpace(supplierName) ? "1688 供应商" : supplierName, 256) ?? "1688 供应商";
            supplierUrl = TruncateField(supplierUrl, 1024);

            string? dispatchAddress = null;
            if (o.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                var prov = GetJsonString(locEl, "province") ?? string.Empty;
                var city = GetJsonString(locEl, "city") ?? string.Empty;
                var joined = string.Join(" ", new[] { prov, city }.Where(x => !string.IsNullOrWhiteSpace(x)));
                dispatchAddress = TruncateField(joined, 128);
            }

            decimal? factoryScore = null;
            if (o.TryGetProperty("supplierMetrics", out var metricsEl) && metricsEl.ValueKind == JsonValueKind.Object)
            {
                var sc = GetJsonDouble(metricsEl, "experienceScore");
                if (sc > 0) factoryScore = (decimal)sc;
            }

            var rawJson = CandidatePoolToolProvider.TruncateSafe(o.GetRawText(), RawJsonMaxChars);
            var matchType = string.Equals(usedMode, "image", StringComparison.Ordinal) ? "exact" : "similar";

            list.Add(new ParsedOffer(
                OfferId: offerId ?? string.Empty,
                Title: title,
                OfferUrl: offerUrl,
                ImageUrl: imageUrl,
                SupplierName: supplierName,
                SupplierUrl: supplierUrl,
                UnitPriceCents: unitPriceCents,
                ShippingFeeCents: shippingFeeCents,
                Moq: moq,
                FactoryScore: factoryScore,
                DispatchAddress: dispatchAddress,
                MatchType: matchType,
                RawJson: rawJson));
        }

        return list;
    }

    internal static string SanitizeSearchKeyword(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var cleaned = title;
        for (var pass = 0; pass < 16; pass++)
        {
            var next = PromoBracketRegex().Replace(cleaned, " ");
            if (string.Equals(next, cleaned, StringComparison.Ordinal))
            {
                break;
            }
            cleaned = next;
        }
        cleaned = SyntheticTokenSuffixRegex().Replace(cleaned, " ");
        cleaned = NoisePunctuationRegex().Replace(cleaned, " ");
        cleaned = MultiWhitespaceRegex().Replace(cleaned, " ").Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = MultiWhitespaceRegex().Replace(title, " ").Trim();
        }

        return cleaned.Length <= 60 ? cleaned : TruncateWithoutEllipsis(cleaned, 60);
    }

    private static string TruncateWithoutEllipsis(string text, int maxLen)
    {
        if (text.Length <= maxLen) return text;
        var cut = maxLen;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].Trim();
    }

    private static string FormatTable(List<BatchSourcingItemResult> items, bool markdown)
    {
        string[] headers =
        [
            "CandidateId", "Title", "BestOfferId", "CostCents",
            "RetailCents", "GrossMarginRate", "MeetsTarget"
        ];

        var sb = new StringBuilder();
        if (markdown)
        {
            sb.Append("| ").Append(string.Join(" | ", headers)).AppendLine(" |");
            sb.Append("| ").Append(string.Join(" | ", headers.Select(_ => "---"))).AppendLine(" |");
            foreach (var item in items)
            {
                var cells = new[]
                {
                    item.CandidateId.ToString(CultureInfo.InvariantCulture),
                    CandidatePoolToolProvider.SanitizeCell(item.Title, markdown: true, maxLen: TitleMaxChars),
                    CandidatePoolToolProvider.SanitizeCell(item.BestOfferId ?? "-", markdown: true, maxLen: 32),
                    item.CostCents?.ToString(CultureInfo.InvariantCulture) ?? "-",
                    item.RetailCents.ToString(CultureInfo.InvariantCulture),
                    item.GrossMarginRate?.ToString("0.####", CultureInfo.InvariantCulture) ?? "-",
                    item.MeetsTarget ? "true" : "false",
                };
                sb.Append("| ").Append(string.Join(" | ", cells)).AppendLine(" |");
            }
        }
        else
        {
            sb.AppendLine(string.Join('\t', headers));
            foreach (var item in items)
            {
                var cells = new[]
                {
                    item.CandidateId.ToString(CultureInfo.InvariantCulture),
                    CandidatePoolToolProvider.SanitizeCell(item.Title, markdown: false, maxLen: TitleMaxChars),
                    CandidatePoolToolProvider.SanitizeCell(item.BestOfferId ?? "-", markdown: false, maxLen: 32),
                    item.CostCents?.ToString(CultureInfo.InvariantCulture) ?? "-",
                    item.RetailCents.ToString(CultureInfo.InvariantCulture),
                    item.GrossMarginRate?.ToString("0.####", CultureInfo.InvariantCulture) ?? "-",
                    item.MeetsTarget ? "true" : "false",
                };
                sb.AppendLine(string.Join('\t', cells));
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static BatchSourcingRequest ParseRequestFromJson(JsonElement args)
    {
        List<long>? candidateIds = null;
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("candidateIds", out var idsNode)
            && idsNode.ValueKind == JsonValueKind.Array)
        {
            candidateIds = [];
            foreach (var item in idsNode.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var id))
                {
                    candidateIds.Add(id);
                }
                else if (item.ValueKind == JsonValueKind.String
                    && long.TryParse(item.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid))
                {
                    candidateIds.Add(sid);
                }
            }
        }

        return new BatchSourcingRequest
        {
            CandidateIds = candidateIds,
            TaskId = GetJsonString(args, "taskId"),
            Status = GetJsonString(args, "status"),
            Keyword = GetJsonString(args, "keyword"),
            OnlyWithoutSupplier = GetNullableBool(args, "onlyWithoutSupplier"),
            Limit = GetNullableInt(args, "limit"),
            Mode = GetJsonString(args, "mode"),
            MaxOffersPerCandidate = GetNullableInt(args, "maxOffersPerCandidate"),
            ForceRefresh = GetNullableBool(args, "forceRefresh"),
            RefreshExisting = GetNullableBool(args, "refreshExisting"),
            Concurrency = GetNullableInt(args, "concurrency"),
            DelayMs = GetNullableInt(args, "delayMs"),
            TargetMarginRate = GetNullableDouble(args, "targetMarginRate"),
            FulfillmentShippingCents = GetNullableInt(args, "fulfillmentShippingCents"),
            PlatformCommissionRate = GetNullableDouble(args, "platformCommissionRate"),
            ReturnLossRate = GetNullableDouble(args, "returnLossRate"),
            AdRate = GetNullableDouble(args, "adRate"),
            TargetRetailCents = GetNullableInt(args, "targetRetailCents"),
            Format = GetJsonString(args, "format"),
        };
    }

    private static bool IsHttpUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string? TruncateField(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : TruncateWithoutEllipsis(trimmed, maxLen);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? GetJsonString(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    private static int GetJsonInt(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var iv)) return iv;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)) return sv;
        return 0;
    }

    private static double GetJsonDouble(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop)) return 0;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var dv)) return dv;
        if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sv)) return sv;
        return 0;
    }

    private static int? GetNullableInt(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var iv)) return iv;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv)) return sv;
        return null;
    }

    private static double? GetNullableDouble(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var dv)) return dv;
        if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sv)) return sv;
        return null;
    }

    private static bool? GetNullableBool(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var bv) => bv,
            _ => null,
        };
    }

    private static ToolEnvelope FailEnvelope(int code, string message, string traceId, long elapsedMs) => new(
        false,
        null,
        new ToolUsageInfo("call", 1),
        new ToolErrorInfo(code, message, code == ErrorCodes.NetworkError),
        new ToolServerInfo(SourcingToolProvider.ApiServerId, "1.0.0", "1.0", elapsedMs),
        traceId,
        false);

    [GeneratedRegex(@"[\[【\(（][^\]\[\]【】\(\)（）]{0,24}[\]】\)）]")]
    private static partial Regex PromoBracketRegex();

    [GeneratedRegex(@"(?:[_\s]+0*\d{1,4})?[_\s]+(?=[0-9a-f]*[a-f])[0-9a-f]{6,}$", RegexOptions.IgnoreCase)]
    private static partial Regex SyntheticTokenSuffixRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}\s]+")]
    private static partial Regex NoisePunctuationRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    internal static async Task<DropshipOfferQuote?> TryFetch1688DropshipQuoteAsync(
        string offerId,
        IToolProvider mcp,
        ILogger logger,
        string agentKey,
        string traceId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(offerId) || !long.TryParse(offerId.Trim(), out _))
        {
            return null;
        }

        var getOfferTool = mcp.ListTools().FirstOrDefault(t =>
            string.Equals(t.ServerId, McpServerId, StringComparison.Ordinal)
            && string.Equals(t.Name, "get_offer", StringComparison.Ordinal));
        if (getOfferTool is null)
        {
            return null;
        }

        try
        {
            var args = JsonSerializer.SerializeToElement(new { offerId = offerId.Trim() });
            var env = await mcp.InvokeAsync(
                getOfferTool,
                args,
                new ToolContext(agentKey, traceId, $"dropship-quote-{offerId.Trim()}", DryRun: false),
                ct).ConfigureAwait(false);
            var (ok, payload, err) = ExtractMcpPayload(env);
            if (!ok || payload is not { ValueKind: JsonValueKind.Object } data)
            {
                logger.LogWarning("1688 get_offer 核价未成功: offerId={OfferId} err={Err}", offerId, err);
                return null;
            }

            int? unitCents = null;
            int? shipCents = null;
            string? summary = null;

            if (data.TryGetProperty("dropshipPrice", out var dsEl) && dsEl.ValueKind == JsonValueKind.Object)
            {
                var u = GetJsonInt(dsEl, "unitPriceCents");
                if (u > 0) unitCents = u;
                if (dsEl.TryGetProperty("shippingFeeCents", out var dsShipEl)
                    && dsShipEl.ValueKind == JsonValueKind.Number
                    && dsShipEl.TryGetInt32(out var dsShipVal) && dsShipVal >= 0)
                {
                    shipCents = dsShipVal;
                }
                summary = TruncateField(GetJsonString(dsEl, "summaryText"), 240);
            }

            if (!unitCents.HasValue && data.TryGetProperty("price", out var priceEl) && priceEl.ValueKind == JsonValueKind.Object)
            {
                var lo = GetJsonDouble(priceEl, "min");
                if (lo > 0) unitCents = (int)Math.Round(lo * 100);
            }

            if (!shipCents.HasValue)
            {
                if (data.TryGetProperty("shippingFeeCents", out var shipEl)
                    && shipEl.ValueKind == JsonValueKind.Number
                    && shipEl.TryGetInt32(out var shipVal) && shipVal >= 0)
                {
                    shipCents = shipVal;
                }
                else if (data.TryGetProperty("freight", out var frEl)
                    && frEl.ValueKind == JsonValueKind.Object
                    && frEl.TryGetProperty("shippingFeeCents", out var frShipEl)
                    && frShipEl.ValueKind == JsonValueKind.Number
                    && frShipEl.TryGetInt32(out var frShipVal) && frShipVal >= 0)
                {
                    shipCents = frShipVal;
                }
            }

            var moqRaw = GetJsonInt(data, "moq");
            int? moq = moqRaw > 0 ? moqRaw : null;

            string? supplierName = null;
            if (data.TryGetProperty("supplier", out var supEl) && supEl.ValueKind == JsonValueKind.Object)
            {
                supplierName = TruncateField(GetJsonString(supEl, "name"), 256);
            }

            string? dispatchAddress = null;
            if (data.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
            {
                var prov = GetJsonString(locEl, "province") ?? string.Empty;
                var city = GetJsonString(locEl, "city") ?? string.Empty;
                var joined = string.Join(" ", new[] { prov, city }.Where(x => !string.IsNullOrWhiteSpace(x)));
                dispatchAddress = TruncateField(joined, 128);
            }

            return new DropshipOfferQuote(unitCents, shipCents, moq, supplierName, dispatchAddress, summary);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "1688 get_offer 核价异常: offerId={OfferId}", offerId);
            return null;
        }
    }

    internal sealed record DropshipOfferQuote(
        int? UnitPriceCents,
        int? ShippingFeeCents,
        int? Moq,
        string? SupplierName,
        string? DispatchAddress,
        string? DropshipSummary);

    internal sealed record ParsedOffer(
        string OfferId,
        string? Title,
        string? OfferUrl,
        string? ImageUrl,
        string SupplierName,
        string? SupplierUrl,
        int UnitPriceCents,
        int ShippingFeeCents,
        int Moq,
        decimal? FactoryScore,
        string? DispatchAddress,
        string MatchType,
        string RawJson);

    private sealed record CandidateSearchResult(
        List<ParsedOffer> Offers,
        string? Error,
        int CallCount);

    private sealed record CandidateSourcingOutcome(
        SelectionCandidate Candidate,
        string SourceAction,
        List<ParsedOffer> ParsedOffers,
        string? Error);
}

public sealed record BatchSourcingRequest
{
    public IReadOnlyList<long>? CandidateIds { get; init; }
    public string? TaskId { get; init; }
    public string? Status { get; init; }
    public string? Keyword { get; init; }
    public bool? OnlyWithoutSupplier { get; init; }
    public int? Limit { get; init; }
    public string? Mode { get; init; }
    public int? MaxOffersPerCandidate { get; init; }
    public bool? ForceRefresh { get; init; }
    public bool? RefreshExisting { get; init; }
    public int? Concurrency { get; init; }
    public int? DelayMs { get; init; }
    public double? TargetMarginRate { get; init; }
    public int? FulfillmentShippingCents { get; init; }
    public double? PlatformCommissionRate { get; init; }
    public double? ReturnLossRate { get; init; }
    public double? AdRate { get; init; }
    public int? TargetRetailCents { get; init; }
    public string? Format { get; init; }
}

public sealed record BatchSourcingError(long CandidateId, string Title, string Message);

public sealed record BatchSourcingItemResult(
    long CandidateId,
    string TaskId,
    string Title,
    string SourceAction,
    string? BestOfferId,
    string? SupplierName,
    int? SupplierUnitPriceCents,
    int? SupplierShippingCents,
    int? CostCents,
    int RetailCents,
    double? GrossMarginRate,
    bool MeetsTarget,
    string? Error);

public sealed record BatchSourcingResult(
    string Format,
    int TotalProcessed,
    int SourcedFrom1688,
    int ReusedExisting,
    int FailedCount,
    int MeetsTargetCount,
    int McpCallCount,
    IReadOnlyList<BatchSourcingError> Errors,
    IReadOnlyList<BatchSourcingItemResult> Items,
    string Table);
