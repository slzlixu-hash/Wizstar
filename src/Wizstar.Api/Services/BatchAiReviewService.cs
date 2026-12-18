using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SqlSugar;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Tools;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Services;

/// <summary>
/// Map-Reduce 批量 AI 初审服务（F6）：
///   Map：将目标候选按 batchSize（默认 10，范围 1..20）分片，受 SemaphoreSlim(1..5，默认 3) 有界并发调用 LLM
///        同步评估侵权风险与核心卖点，严格校验 JSON 数组返回并显式识别离线模式；
///   Reduce：汇总批/条级统计与错误，串行落库写回 SelectionCandidate（6 个 AI 初审列），输出紧凑表格或 JSON。
/// </summary>
public sealed class BatchAiReviewService(
    ISqlSugarClient db,
    ChatClientProvider chatProvider,
    ILogger<BatchAiReviewService> logger,
    IChatClient? chatClientOverride = null)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int DefaultBatchSize = 10;
    public const int MaxBatchSize = 20;
    public const int DefaultConcurrency = 3;
    public const int MaxConcurrency = 5;

    private const string SystemPrompt = """
        你是电商选品团队的商品合规与卖点初审专家。
        请对输入的候选商品数组逐条执行「知识产权侵权风险初筛」和「核心卖点提炼」，并严格只返回 JSON 数组（禁止输出任何 Markdown 解释文字或多余前后缀）。

        每条元素必须包含以下字段：
        - "id": 数字，必须与输入商品 id 完全一致
        - "aiReviewStatus": 字符串，仅限 "passed"（低/无风险可进入下轮）、"flagged"（存在疑似品牌词/外观/资质风险需人工复核）、"rejected"（明显侵权或禁限售建议淘汰）
        - "infringeRiskLevel": 字符串，仅限 "none" | "low" | "medium" | "high"
        - "infringeReason": 字符串，简明说明判定依据（无风险可写 "未发现明显品牌/专利词风险"）
        - "sellingPoints": 字符串数组，提炼 1~3 个简短可验证的核心卖点
        - "aiSummary": 字符串，40~100 字以内的一句话初审结论
        """;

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
            var effectiveRequest = string.IsNullOrWhiteSpace(request.AgentKey) && !string.IsNullOrWhiteSpace(context.AgentKey)
                ? request with { AgentKey = context.AgentKey }
                : request;
            var result = await ExecuteCoreAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            if (result.Offline)
            {
                return FailEnvelope(
                    ErrorCodes.BusinessRejected,
                    result.OfflineReason ?? "LLM 处于离线模式，无法执行批量 AI 初审",
                    context.TraceId,
                    sw.ElapsedMilliseconds);
            }

            var data = JsonSerializer.SerializeToElement(BuildPayloadObject(result), ToolEnvelope.WireOptions);
            return new ToolEnvelope(
                true,
                data,
                new ToolUsageInfo("call", Math.Max(1, result.BatchesTotal)),
                null,
                new ToolServerInfo(ReviewToolProvider.ApiServerId, "1.0.0", "1.0", sw.ElapsedMilliseconds),
                context.TraceId,
                false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            logger.LogError(ex, "BatchAiReviewService 工具执行异常: traceId={TraceId}", context.TraceId);
            return FailEnvelope(ErrorCodes.InternalError, $"批量 AI 初审失败: {ex.Message}", context.TraceId, sw.ElapsedMilliseconds);
        }
    }

    public async Task<BatchAiReviewResult> ExecuteAsync(
        BatchAiReviewRequest request,
        string traceId,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateRequest(request);
        if (validationError is not null)
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        _ = traceId;
        return await ExecuteCoreAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public static string? ValidateRequest(BatchAiReviewRequest? request)
    {
        if (request is null)
        {
            return "请求体不能为空";
        }

        if (!string.IsNullOrWhiteSpace(request.InvalidCandidateIdsError))
        {
            return request.InvalidCandidateIdsError;
        }

        if (request.CandidateIds is { Count: > 0 } && request.CandidateIds.Any(id => id <= 0))
        {
            return "candidateIds 必须全部为有效的正整数候选商品 ID";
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

    public static object BuildPayloadObject(BatchAiReviewResult result)
    {
        var summary = new
        {
            totalProcessed = result.TotalProcessed,
            reviewedCount = result.ReviewedCount,
            passedCount = result.PassedCount,
            flaggedCount = result.FlaggedCount,
            rejectedCount = result.RejectedCount,
            failedCount = result.FailedCount,
            highRiskCount = result.HighRiskCount,
            mediumRiskCount = result.MediumRiskCount,
            lowRiskCount = result.LowRiskCount,
            noneRiskCount = result.NoneRiskCount,
            batchesTotal = result.BatchesTotal,
            batchesSucceeded = result.BatchesSucceeded,
            batchesFailed = result.BatchesFailed,
            offline = result.Offline,
            offlineReason = result.OfflineReason,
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

    private async Task<BatchAiReviewResult> ExecuteCoreAsync(
        BatchAiReviewRequest request,
        CancellationToken ct)
    {
        var format = NormalizeFormat(request.Format);
        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var batchSize = Math.Clamp(request.BatchSize ?? DefaultBatchSize, 1, MaxBatchSize);
        var concurrency = Math.Clamp(request.Concurrency ?? DefaultConcurrency, 1, MaxConcurrency);
        var onlyUnreviewed = request.ForceRefresh == true ? false : (request.OnlyUnreviewed ?? true);
        var agentKey = string.IsNullOrWhiteSpace(request.AgentKey) ? "scout" : request.AgentKey.Trim();

        var targets = await LoadTargetCandidatesAsync(request, onlyUnreviewed, limit, ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return new BatchAiReviewResult(
                Format: format,
                TotalProcessed: 0,
                ReviewedCount: 0,
                PassedCount: 0,
                FlaggedCount: 0,
                RejectedCount: 0,
                FailedCount: 0,
                HighRiskCount: 0,
                MediumRiskCount: 0,
                LowRiskCount: 0,
                NoneRiskCount: 0,
                BatchesTotal: 0,
                BatchesSucceeded: 0,
                BatchesFailed: 0,
                Offline: false,
                OfflineReason: null,
                Errors: [],
                Items: [],
                Table: FormatTable([], format));
        }

        var handle = chatClientOverride is not null
            ? new ChatClientHandle(chatClientOverride, "live", null, "override")
            : chatProvider.Get(agentKey);

        var chunks = targets.Chunk(batchSize).ToList();

        // 显式拦截离线模式：不把 OfflineChatClient 的提示语当作 JSON 解析，也不伪造 passed 结果
        if (string.Equals(handle.Mode, "offline", StringComparison.OrdinalIgnoreCase))
        {
            var reason = string.IsNullOrWhiteSpace(handle.Reason)
                ? "LLM 处于离线模式，未配置模型或 Base URL"
                : handle.Reason;
            var offlineItems = targets.Select(c => new BatchAiReviewItemResult(
                CandidateId: c.Id,
                Title: c.Title,
                AiReviewStatus: "failed",
                InfringeRiskLevel: null,
                InfringeReason: null,
                SellingPoints: [],
                AiSummary: null,
                Error: reason)).ToList();

            return new BatchAiReviewResult(
                Format: format,
                TotalProcessed: targets.Count,
                ReviewedCount: 0,
                PassedCount: 0,
                FlaggedCount: 0,
                RejectedCount: 0,
                FailedCount: targets.Count,
                HighRiskCount: 0,
                MediumRiskCount: 0,
                LowRiskCount: 0,
                NoneRiskCount: 0,
                BatchesTotal: chunks.Count,
                BatchesSucceeded: 0,
                BatchesFailed: chunks.Count,
                Offline: true,
                OfflineReason: reason,
                Errors: [new BatchAiReviewError(null, $"LLM 处于离线模式，无法执行 AI 初审：{reason}")],
                Items: offlineItems,
                Table: FormatTable(offlineItems, format));
        }

        // Map：有界并发调用 LLM 评估每个分片
        var batchOutcomes = new BatchMapOutcome[chunks.Count];
        using (var gate = new SemaphoreSlim(concurrency, concurrency))
        {
            var tasks = chunks.Select(async (chunk, batchIndex) =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    batchOutcomes[batchIndex] = await ExecuteBatchAsync(
                        handle.Client, chunk, batchIndex, ct).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        // Reduce：串行持久化 SelectionCandidate 更新并聚合成统一统计
        var now = DateTime.Now;
        var items = new List<BatchAiReviewItemResult>(targets.Count);
        var errors = new List<BatchAiReviewError>();

        var reviewedCount = 0;
        var passedCount = 0;
        var flaggedCount = 0;
        var rejectedCount = 0;
        var failedCount = 0;
        var highRiskCount = 0;
        var mediumRiskCount = 0;
        var lowRiskCount = 0;
        var noneRiskCount = 0;
        var batchesSucceeded = 0;
        var batchesFailed = 0;

        foreach (var outcome in batchOutcomes)
        {
            if (outcome.BatchSucceeded)
            {
                batchesSucceeded++;
            }
            else
            {
                batchesFailed++;
                if (!string.IsNullOrWhiteSpace(outcome.BatchError))
                {
                    errors.Add(new BatchAiReviewError(null, $"第 {outcome.BatchIndex + 1} 批初审失败: {outcome.BatchError}"));
                }
            }

            foreach (var itemOutcome in outcome.Items)
            {
                var candidate = itemOutcome.Candidate;
                if (itemOutcome.Success && itemOutcome.Review is { } review)
                {
                    var spJson = SerializeSellingPointsBounded(review.SellingPoints, 2000);
                    var reasonTrunc = TabularProjection.TruncateSafe(review.InfringeReason, 512);
                    var summaryTrunc = TabularProjection.TruncateSafe(review.AiSummary, 1000);

                    candidate.AiReviewStatus = review.AiReviewStatus;
                    candidate.InfringeRiskLevel = review.InfringeRiskLevel;
                    candidate.InfringeReason = reasonTrunc;
                    candidate.SellingPointsJson = spJson;
                    candidate.AiSummary = summaryTrunc;
                    candidate.AiReviewedAt = now;
                    candidate.UpdatedAt = now;

                    await db.Updateable(candidate)
                        .UpdateColumns(x => new
                        {
                            x.AiReviewStatus,
                            x.InfringeRiskLevel,
                            x.InfringeReason,
                            x.SellingPointsJson,
                            x.AiSummary,
                            x.AiReviewedAt,
                            x.UpdatedAt
                        })
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);

                    reviewedCount++;
                    switch (review.AiReviewStatus)
                    {
                        case "passed": passedCount++; break;
                        case "flagged": flaggedCount++; break;
                        case "rejected": rejectedCount++; break;
                    }
                    switch (review.InfringeRiskLevel)
                    {
                        case "high": highRiskCount++; break;
                        case "medium": mediumRiskCount++; break;
                        case "low": lowRiskCount++; break;
                        case "none": noneRiskCount++; break;
                    }

                    items.Add(new BatchAiReviewItemResult(
                        CandidateId: candidate.Id,
                        Title: candidate.Title,
                        AiReviewStatus: review.AiReviewStatus,
                        InfringeRiskLevel: review.InfringeRiskLevel,
                        InfringeReason: reasonTrunc,
                        SellingPoints: review.SellingPoints,
                        AiSummary: summaryTrunc,
                        Error: null));
                }
                else
                {
                    var errText = string.IsNullOrWhiteSpace(itemOutcome.Error) ? "AI 初审未返回有效结果" : itemOutcome.Error;
                    candidate.AiReviewStatus = "failed";
                    if (string.IsNullOrWhiteSpace(candidate.InfringeRiskLevel))
                    {
                        candidate.InfringeRiskLevel = "medium";
                    }
                    if (string.IsNullOrWhiteSpace(candidate.InfringeReason))
                    {
                        candidate.InfringeReason = TabularProjection.TruncateSafe(errText, 512);
                    }
                    if (string.IsNullOrWhiteSpace(candidate.SellingPointsJson))
                    {
                        candidate.SellingPointsJson = "[]";
                    }
                    candidate.AiSummary = TabularProjection.TruncateSafe(errText, 1000);
                    candidate.AiReviewedAt = now;
                    candidate.UpdatedAt = now;

                    await db.Updateable(candidate)
                        .UpdateColumns(x => new
                        {
                            x.AiReviewStatus,
                            x.InfringeRiskLevel,
                            x.InfringeReason,
                            x.SellingPointsJson,
                            x.AiSummary,
                            x.AiReviewedAt,
                            x.UpdatedAt
                        })
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);

                    failedCount++;
                    errors.Add(new BatchAiReviewError(candidate.Id, errText));
                    items.Add(new BatchAiReviewItemResult(
                        CandidateId: candidate.Id,
                        Title: candidate.Title,
                        AiReviewStatus: "failed",
                        InfringeRiskLevel: candidate.InfringeRiskLevel,
                        InfringeReason: candidate.InfringeReason,
                        SellingPoints: [],
                        AiSummary: candidate.AiSummary,
                        Error: errText));
                }
            }
        }

        return new BatchAiReviewResult(
            Format: format,
            TotalProcessed: items.Count,
            ReviewedCount: reviewedCount,
            PassedCount: passedCount,
            FlaggedCount: flaggedCount,
            RejectedCount: rejectedCount,
            FailedCount: failedCount,
            HighRiskCount: highRiskCount,
            MediumRiskCount: mediumRiskCount,
            LowRiskCount: lowRiskCount,
            NoneRiskCount: noneRiskCount,
            BatchesTotal: chunks.Count,
            BatchesSucceeded: batchesSucceeded,
            BatchesFailed: batchesFailed,
            Offline: false,
            OfflineReason: null,
            Errors: errors,
            Items: items,
            Table: FormatTable(items, format));
    }

    private async Task<BatchMapOutcome> ExecuteBatchAsync(
        IChatClient client,
        SelectionCandidate[] chunk,
        int batchIndex,
        CancellationToken ct)
    {
        try
        {
            var (parsedOk, parsedById, parseError) = await CallBatchLlmOnceAsync(client, chunk, ct).ConfigureAwait(false);
            if (!parsedOk)
            {
                (parsedOk, parsedById, parseError) = await CallBatchLlmOnceAsync(client, chunk, ct).ConfigureAwait(false);
            }
            if (!parsedOk)
            {
                var failItems = chunk.Select(c => new ItemMapOutcome(c, false, null, parseError)).ToList();
                return new BatchMapOutcome(batchIndex, false, parseError, failItems);
            }

            var missing = chunk.Where(c => !parsedById.ContainsKey(c.Id)).ToArray();
            if (missing.Length > 0)
            {
                var (retryOk, retryParsed, _) = await CallBatchLlmOnceAsync(client, missing, ct).ConfigureAwait(false);
                if (retryOk)
                {
                    foreach (var kv in retryParsed)
                    {
                        parsedById.TryAdd(kv.Key, kv.Value);
                    }
                }
            }

            var outcomes = new List<ItemMapOutcome>(chunk.Length);
            var matchedCount = 0;
            foreach (var candidate in chunk)
            {
                if (parsedById.TryGetValue(candidate.Id, out var review))
                {
                    matchedCount++;
                    outcomes.Add(new ItemMapOutcome(candidate, true, review, null));
                }
                else
                {
                    outcomes.Add(new ItemMapOutcome(candidate, false, null, "AI 未返回该商品的审核结果"));
                }
            }

            var succeeded = matchedCount > 0;
            var batchErr = succeeded ? null : "AI 返回结果未匹配任何候选商品 ID";
            return new BatchMapOutcome(batchIndex, succeeded, batchErr, outcomes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BatchAiReviewService 分片执行异常: batchIndex={BatchIndex}", batchIndex);
            var failItems = chunk.Select(c => new ItemMapOutcome(c, false, null, ex.Message)).ToList();
            return new BatchMapOutcome(batchIndex, false, ex.Message, failItems);
        }
    }

    private static async Task<(bool Ok, Dictionary<long, ParsedAiReview> ParsedById, string? Error)> CallBatchLlmOnceAsync(
        IChatClient client,
        SelectionCandidate[] items,
        CancellationToken ct)
    {
        var payloadInput = items.Select(c => new
        {
            id = c.Id,
            title = c.Title,
            priceSuggestedCents = c.PriceSuggestedCents,
            orders = c.Orders,
            rankTypes = c.RankTypes,
            status = c.Status,
        });
        var userJson = JsonSerializer.Serialize(payloadInput, ToolEnvelope.WireOptions);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, $"请审核以下 {items.Length} 个候选商品并返回 JSON 数组：\n{userJson}")
        };

        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = 4096,
            Temperature = 0.1f,
        };

        var response = await client.GetResponseAsync(messages, chatOptions, ct).ConfigureAwait(false);
        var rawText = ExtractResponseText(response);
        var ok = TryParseBatchResponse(rawText, out var parsedById, out var parseError);
        return (ok, parsedById, parseError);
    }

    private async Task<List<SelectionCandidate>> LoadTargetCandidatesAsync(
        BatchAiReviewRequest request,
        bool onlyUnreviewed,
        int limit,
        CancellationToken ct)
    {
        if (request.CandidateIds is { Count: > 0 })
        {
            var ids = request.CandidateIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0)
            {
                return [];
            }

            var loaded = await db.Queryable<SelectionCandidate>()
                .Where(x => ids.Contains(x.Id))
                .ToListAsync(ct).ConfigureAwait(false);

            var byId = loaded.ToDictionary(x => x.Id);
            var ordered = new List<SelectionCandidate>(ids.Count);
            foreach (var id in ids)
            {
                if (byId.TryGetValue(id, out var found))
                {
                    ordered.Add(found);
                }
            }
            return ordered;
        }

        var query = db.Queryable<SelectionCandidate>();
        if (!string.IsNullOrWhiteSpace(request.TaskId) && !string.Equals(request.TaskId.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var tid = request.TaskId.Trim();
            query = query.Where(x => x.TaskId == tid);
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !string.Equals(request.Status.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var st = request.Status.Trim().ToLowerInvariant();
            query = query.Where(x => x.Status == st);
        }

        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var kw = request.Keyword.Trim();
            query = query.Where(x => x.Title.Contains(kw) || x.ProductId.Contains(kw) || x.TaskId.Contains(kw));
        }

        if (onlyUnreviewed)
        {
            query = query.Where(x =>
                x.AiReviewStatus == null
                || x.AiReviewStatus == ""
                || x.AiReviewStatus == "pending"
                || x.AiReviewStatus == "failed");
        }

        return await query
            .OrderBy(x => x.BestRank)
            .OrderBy(x => x.Id, OrderByType.Desc)
            .Take(limit)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    internal static bool TryParseBatchResponse(
        string? rawText,
        out Dictionary<long, ParsedAiReview> reviewsById,
        out string? error)
    {
        reviewsById = new Dictionary<long, ParsedAiReview>();
        error = null;

        if (string.IsNullOrWhiteSpace(rawText))
        {
            error = "LLM 返回为空";
            return false;
        }

        if (!TryLocateJsonPayload(rawText, out var payload))
        {
            error = "LLM 返回内容未包含合法 JSON 数组或对象";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            JsonElement arrayEl;

            if (root.ValueKind == JsonValueKind.Array)
            {
                arrayEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (!TryFindArrayProperty(root, out arrayEl))
                {
                    error = "LLM 返回 JSON 对象中缺少 items/results 数组字段";
                    return false;
                }
            }
            else
            {
                error = "LLM 返回 JSON 根节点既不是数组也不是对象";
                return false;
            }

            foreach (var el in arrayEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = GetJsonLong(el, "id") ?? GetJsonLong(el, "candidateId");
                if (!id.HasValue || id.Value <= 0)
                {
                    continue;
                }

                var rawRisk = GetJsonString(el, "infringeRiskLevel") ?? GetJsonString(el, "riskLevel");
                var riskLevel = NormalizeRiskLevel(rawRisk);

                var rawStatus = GetJsonString(el, "aiReviewStatus") ?? GetJsonString(el, "status");
                var reviewStatus = NormalizeReviewStatus(rawStatus, riskLevel);

                var reason = GetJsonString(el, "infringeReason") ?? GetJsonString(el, "reason") ?? string.Empty;
                var summary = GetJsonString(el, "aiSummary") ?? GetJsonString(el, "summary") ?? string.Empty;

                var sellingPoints = new List<string>();
                if (el.TryGetProperty("sellingPoints", out var spEl))
                {
                    if (spEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var pt in spEl.EnumerateArray())
                        {
                            if (pt.ValueKind == JsonValueKind.String)
                            {
                                var text = pt.GetString()?.Trim();
                                if (!string.IsNullOrWhiteSpace(text))
                                {
                                    sellingPoints.Add(text);
                                }
                            }
                        }
                    }
                    else if (spEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(spEl.GetString()))
                    {
                        sellingPoints.Add(spEl.GetString()!.Trim());
                    }
                }

                reviewsById[id.Value] = new ParsedAiReview(
                    reviewStatus,
                    riskLevel,
                    reason.Trim(),
                    sellingPoints,
                    summary.Trim());
            }

            if (reviewsById.Count == 0)
            {
                error = "LLM 返回 JSON 数组未包含有效的候选商品审核项";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"LLM 返回 JSON 解析失败: {ex.Message}";
            return false;
        }
    }

    private static string ExtractResponseText(ChatResponse response)
    {
        if (!string.IsNullOrWhiteSpace(response.Text))
        {
            return response.Text;
        }

        return string.Join(
            "\n",
            response.Messages
                .SelectMany(m => m.Contents)
                .OfType<TextContent>()
                .Select(t => t.Text));
    }

    internal static bool TryLocateJsonPayload(string text, out string json)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            json = string.Empty;
            return false;
        }

        // 优先检查 Markdown 代码块，兼容多代码块且前置块非合法 JSON 的场景
        foreach (var block in ExtractCodeFenceBlocks(text))
        {
            if (TryLocateJsonPayloadInText(block, out json))
            {
                return true;
            }
        }

        return TryLocateJsonPayloadInText(text, out json);
    }

    private static List<string> ExtractCodeFenceBlocks(string text)
    {
        var blocks = new List<string>();
        var idx = 0;
        while (idx < text.Length)
        {
            var open = text.IndexOf("```", idx, StringComparison.Ordinal);
            if (open < 0)
            {
                break;
            }

            var lineEnd = text.IndexOf('\n', open + 3);
            if (lineEnd < 0)
            {
                break;
            }

            var bodyStart = lineEnd + 1;
            var close = text.IndexOf("```", bodyStart, StringComparison.Ordinal);
            if (close < 0)
            {
                var remainder = text[bodyStart..].Trim();
                if (remainder.Length > 0)
                {
                    blocks.Add(remainder);
                }
                break;
            }

            var body = text[bodyStart..close].Trim();
            if (body.Length > 0)
            {
                blocks.Add(body);
            }
            idx = close + 3;
        }

        return blocks;
    }

    private static bool TryLocateJsonPayloadInText(string text, out string json)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is not ('[' or '{'))
            {
                continue;
            }

            if (TryScanBalancedJson(text, i, out var endIndex))
            {
                var candidate = text[i..(endIndex + 1)];
                if (IsValidJsonContainer(candidate))
                {
                    json = candidate;
                    return true;
                }
            }
        }

        json = string.Empty;
        return false;
    }

    private static bool TryScanBalancedJson(string text, int startIndex, out int endIndex)
    {
        var stack = new Stack<char>();
        stack.Push(text[startIndex] == '{' ? '}' : ']');

        var inString = false;
        var escaped = false;

        for (var i = startIndex + 1; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            switch (ch)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    stack.Push('}');
                    break;
                case '[':
                    stack.Push(']');
                    break;
                case '}':
                case ']':
                    if (stack.Count == 0 || stack.Pop() != ch)
                    {
                        endIndex = -1;
                        return false;
                    }
                    if (stack.Count == 0)
                    {
                        endIndex = i;
                        return true;
                    }
                    break;
            }
        }

        endIndex = -1;
        return false;
    }

    private static bool IsValidJsonContainer(string candidate)
    {
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            return doc.RootElement.ValueKind is JsonValueKind.Array or JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryFindArrayProperty(JsonElement obj, out JsonElement arrayEl)
    {
        foreach (var key in new[] { "items", "results", "data", "reviews" })
        {
            if (obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Array)
            {
                arrayEl = prop;
                return true;
            }
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                arrayEl = prop.Value;
                return true;
            }
        }

        arrayEl = default;
        return false;
    }

    private static string NormalizeRiskLevel(string? raw)
    {
        var norm = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return norm switch
        {
            "none" or "low" or "medium" or "high" => norm,
            "无" => "none",
            "低" => "low",
            "中" => "medium",
            "高" => "high",
            _ => "low",
        };
    }

    private static string NormalizeReviewStatus(string? raw, string riskLevel)
    {
        var norm = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return norm switch
        {
            "passed" or "pass" or "ok" => "passed",
            "flagged" or "flag" or "warning" => "flagged",
            "rejected" or "reject" => "rejected",
            _ => riskLevel switch
            {
                "high" => "rejected",
                "medium" => "flagged",
                _ => "passed",
            }
        };
    }

    internal static string SerializeSellingPointsBounded(IReadOnlyList<string> points, int maxChars)
    {
        if (maxChars < 2)
        {
            return string.Empty;
        }

        var list = points.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        var json = JsonSerializer.Serialize(list, ToolEnvelope.WireOptions);
        if (json.Length <= maxChars)
        {
            return json;
        }

        while (json.Length > maxChars && list.Count > 1)
        {
            list.RemoveAt(list.Count - 1);
            json = JsonSerializer.Serialize(list, ToolEnvelope.WireOptions);
        }

        if (json.Length <= maxChars || list.Count == 0)
        {
            return json;
        }

        var emptyItemJson = JsonSerializer.Serialize(new[] { string.Empty }, ToolEnvelope.WireOptions);
        if (emptyItemJson.Length > maxChars)
        {
            return "[]";
        }

        var original = list[0];
        var bestJson = emptyItemJson;
        var low = 0;
        var high = Math.Min(original.Length - 1, maxChars);

        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var candidate = TabularProjection.TruncateSafe(original, mid);
            var candidateJson = JsonSerializer.Serialize(new[] { candidate }, ToolEnvelope.WireOptions);
            if (candidateJson.Length <= maxChars)
            {
                bestJson = candidateJson;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return bestJson;
    }

    private static string FormatTable(IReadOnlyList<BatchAiReviewItemResult> items, string format)
    {
        string[] headers =
        [
            "CandidateId", "Title", "AiReviewStatus", "InfringeRiskLevel", "SellingPoints", "AiSummary"
        ];

        var rows = items.Select(item =>
        {
            var pointsText = item.SellingPoints.Count > 0
                ? string.Join("; ", item.SellingPoints)
                : "-";
            var summaryText = !string.IsNullOrWhiteSpace(item.AiSummary)
                ? item.AiSummary
                : item.Error ?? "-";
            return (IReadOnlyList<string?>)
            [
                item.CandidateId.ToString(CultureInfo.InvariantCulture),
                item.Title,
                item.AiReviewStatus,
                item.InfringeRiskLevel ?? "-",
                pointsText,
                summaryText,
            ];
        });

        return TabularProjection.FormatRows(headers, rows, format, maxCellChars: 60);
    }

    private static BatchAiReviewRequest ParseRequestFromJson(JsonElement args)
    {
        List<long>? candidateIds = null;
        string? invalidIdsError = null;

        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("candidateIds", out var idsNode))
        {
            if (idsNode.ValueKind == JsonValueKind.Array)
            {
                candidateIds = [];
                foreach (var item in idsNode.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var id) && id > 0)
                    {
                        candidateIds.Add(id);
                    }
                    else if (item.ValueKind == JsonValueKind.String
                        && long.TryParse(item.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid)
                        && sid > 0)
                    {
                        candidateIds.Add(sid);
                    }
                    else
                    {
                        invalidIdsError = "candidateIds 必须全部为有效的正整数候选商品 ID";
                        break;
                    }
                }
            }
            else if (idsNode.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                invalidIdsError = "candidateIds 必须是正整数数组";
            }
        }

        return new BatchAiReviewRequest
        {
            CandidateIds = candidateIds,
            TaskId = GetJsonString(args, "taskId"),
            Status = GetJsonString(args, "status"),
            Keyword = GetJsonString(args, "keyword"),
            OnlyUnreviewed = GetNullableBool(args, "onlyUnreviewed"),
            Limit = GetNullableInt(args, "limit"),
            BatchSize = GetNullableInt(args, "batchSize"),
            Concurrency = GetNullableInt(args, "concurrency"),
            AgentKey = GetJsonString(args, "agentKey"),
            Format = GetJsonString(args, "format"),
            ForceRefresh = GetNullableBool(args, "forceRefresh"),
            InvalidCandidateIdsError = invalidIdsError,
        };
    }

    private static string NormalizeFormat(string? format) =>
        (format ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "tsv" => "tsv",
            "json" => "json",
            _ => "markdown",
        };

    private static string? GetJsonString(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop))
        {
            return null;
        }
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
    }

    private static long? GetJsonLong(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop))
        {
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val))
        {
            return val;
        }
        if (prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv))
        {
            return sv;
        }
        return null;
    }

    private static int? GetNullableInt(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop))
        {
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var iv))
        {
            return iv;
        }
        if (prop.ValueKind == JsonValueKind.String
            && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv))
        {
            return sv;
        }
        return null;
    }

    private static bool? GetNullableBool(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop))
        {
            return null;
        }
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
        new ToolErrorInfo(code, message, ErrorCodes.IsRetryable(code)),
        new ToolServerInfo(ReviewToolProvider.ApiServerId, "1.0.0", "1.0", elapsedMs),
        traceId,
        false);

    internal sealed record ParsedAiReview(
        string AiReviewStatus,
        string InfringeRiskLevel,
        string InfringeReason,
        IReadOnlyList<string> SellingPoints,
        string AiSummary);

    private sealed record ItemMapOutcome(
        SelectionCandidate Candidate,
        bool Success,
        ParsedAiReview? Review,
        string? Error);

    private sealed record BatchMapOutcome(
        int BatchIndex,
        bool BatchSucceeded,
        string? BatchError,
        IReadOnlyList<ItemMapOutcome> Items);
}

public sealed record BatchAiReviewRequest
{
    public IReadOnlyList<long>? CandidateIds { get; init; }
    public string? TaskId { get; init; }
    public string? Status { get; init; }
    public string? Keyword { get; init; }
    public bool? OnlyUnreviewed { get; init; }
    public int? Limit { get; init; }
    public int? BatchSize { get; init; }
    public int? Concurrency { get; init; }
    public string? AgentKey { get; init; }
    public string? Format { get; init; }
    public bool? ForceRefresh { get; init; }
    internal string? InvalidCandidateIdsError { get; init; }
}

public sealed record BatchAiReviewError(long? CandidateId, string Message);

public sealed record BatchAiReviewItemResult(
    long CandidateId,
    string Title,
    string AiReviewStatus,
    string? InfringeRiskLevel,
    string? InfringeReason,
    IReadOnlyList<string> SellingPoints,
    string? AiSummary,
    string? Error);

public sealed record BatchAiReviewResult(
    string Format,
    int TotalProcessed,
    int ReviewedCount,
    int PassedCount,
    int FlaggedCount,
    int RejectedCount,
    int FailedCount,
    int HighRiskCount,
    int MediumRiskCount,
    int LowRiskCount,
    int NoneRiskCount,
    int BatchesTotal,
    int BatchesSucceeded,
    int BatchesFailed,
    bool Offline,
    string? OfflineReason,
    IReadOnlyList<BatchAiReviewError> Errors,
    IReadOnlyList<BatchAiReviewItemResult> Items,
    string Table);
