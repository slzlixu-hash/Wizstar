using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Api.Tools;

/// <summary>
/// Agent 层九榜复合工具（选品 Agent 专用）。
///
/// 职责边界：MCP 服务只做数据抓取；合并去重、两表标题查重、候选池入库都在 Agent 层。
/// 因为 scout 的 maxSteps=8 且工具结果会被截断到 8000 字，不能让模型自己串行调 9 次。
///
/// 流程：9 榜串行调 MCP → 按 productId 去重并保留溯源 → 调内部 API 检查
/// selection_candidate / sku_project 标题 → 未命中的写候选池 → 返回统计与失败榜清单。
///
/// 单榜失败只记 failedRanks，不伪造数据、不拖垮整次运行；全部失败才返回失败信封。
/// 候选池写入属于采集数据落库（漏斗顶部），不触发人工审批。
/// </summary>
public sealed class CompassNineRankTool(
    Mcp.McpToolProvider mcp,
    IHttpClientFactory httpFactory,
    IConfiguration configuration,
    ILogger<CompassNineRankTool> logger) : IToolProvider
{
    private const string ServerId = "mcp-douyin-compass";
    /// <summary>Api 层工具的 serverId，以 Api 开头以便与真正的 MCP 服务分组区分。</summary>
    private const string ApiServerId = "Api-CompassNineRank";

    /// <summary>Api 层复合工具，工具目录里归「其它工具调用」，非 MCP 服务。</summary>
    public string Kind => "api";
    private const string RankTool = "get_compass_product_rank";
    private const string InternalHeader = "X-Wizstar-Internal"; // 与 Api.SelectionCandidateEndpoints 一致

    private static readonly (string Rule, string Label)[] NineRanks =
    [
        ("rank_total", "总榜"),
        ("rank_search", "搜索榜"),
        ("rank_live", "直播榜"),
        ("rank_card", "商品卡榜"),
        ("rank_author", "达人带货榜"),
        ("rank_video", "短视频榜"),
        ("rank_realtime", "实时爆品挖掘榜"),
        ("rank_refund_after_buy", "退后购买榜"),
        ("rank_peer_low_refund", "同行低退榜"),
    ];

    private const string InputSchemaJson = """
    {
      "type": "object",
      "properties": {
        "taskId": { "type": "string", "description": "sku_project 任务单编号，如 T-20261125-01" },
        "categoryId": { "type": "string", "description": "罗盘叶子类目 id（类目路径最后一级）" },
        "categoryName": { "type": "string", "description": "类目显示名，仅用于结果说明" },
        "dateRange": { "type": "string", "description": "日期窗：1/7/30，默认 7" },
        "pages": { "type": "integer", "description": "每榜抓取页数，默认 1，最大 20" },
        "limit": { "type": "integer", "description": "每榜返回 top 商品条数上限，默认 200，范围 1..1000" },
        "topLimit": { "type": "integer", "description": "同 limit（每榜返回 top 商品条数上限，默认 200，范围 1..1000）" }
      },
      "required": ["taskId", "categoryId"]
    }
    """;

    /// <summary>供 HTTP 直调端点与 ToolRegistry 共用同一个描述符。</summary>
    public ToolDescriptor Descriptor { get; } = new(
        ApiServerId,
        "get_compass_nine_rank_candidates",
        "按类目串行抓取抖音罗盘 9 个榜单，按 productId 去重并做两表标题查重，将未重复商品写入选品候选池；返回每榜成败与入库统计。",
        InputSchemaJson,
        RiskLevels.Read);

    public IReadOnlyList<ToolDescriptor> ListTools() => [Descriptor];

    public Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken cancellationToken) =>
        RunAsync(arguments, context.AgentKey, context.TraceId, cancellationToken);

    /// <summary>一键抓取端点直接调用（不经模型循环）。</summary>
    public Task<ToolEnvelope> RunAsync(JsonElement arguments, CancellationToken cancellationToken) =>
        RunAsync(arguments, "scout", Guid.NewGuid().ToString("N"), cancellationToken);

    private async Task<ToolEnvelope> RunAsync(
        JsonElement args, string agentKey, string traceId, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var taskId = GetString(args, "taskId");
        var categoryId = GetString(args, "categoryId");
        var categoryName = GetString(args, "categoryName");
        var dateRange = GetString(args, "dateRange", "7");
        var pages = Math.Clamp(GetInt(args, "pages", 1), 1, 20);
        var limit = Math.Clamp(GetInt(args, "limit", GetInt(args, "topLimit", 200)), 1, 1000);

        JsonElement? data = JsonSerializer.SerializeToElement(new
        {
            taskId,
            categoryId,
            categoryName,
            dateRange,
            pages,
            limit,
            requestedRanks = NineRanks.Length,
            succeededRanks = 0,
            failedRanks = Array.Empty<object>(),
            rankResults = Array.Empty<object>(),
            rawRows = 0,
            uniqueProducts = 0,
            ingested = 0,
        });

        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(categoryId))
        {
            return Fail(ErrorCodes.ValidationError, "taskId 与 categoryId 不能为空", data, sw, traceId);
        }

        var rankTool = mcp.ListTools().FirstOrDefault(t =>
            string.Equals(t.ServerId, ServerId, StringComparison.Ordinal)
            && string.Equals(t.Name, RankTool, StringComparison.Ordinal));
        if (rankTool is null)
        {
            return Fail(ErrorCodes.NetworkError, "罗盘 MCP 未连接或工具未登记，请先确认 5206 服务与探针状态", data, sw, traceId);
        }

        // ① 9 榜串行抓取（只读工具，不触发审批）
        var rankResults = new List<object>();
        var failedRanks = new List<object>();
        var merged = new Dictionary<string, MergedCandidate>(StringComparer.Ordinal);
        int rawRows = 0;

        // 时间预算：单榜 90s（MCP 内部单榜预算 60s，这里兜桥接层卡死）、整次 7 分钟。
        // 没有这层，9 榜串行遇到「类目选不中 / 桥接不返回」会把一次抓取拖到 9 分钟以上，
        // 前端早超时了，用户看到的就是「一直转圈最后没数据」。
        const int PerRankBudgetSeconds = 130;
        const int OverallBudgetSeconds = 720;
        var overallDeadline = DateTime.UtcNow.AddSeconds(OverallBudgetSeconds);
        JsonElement? categoryFallback = null;
        var fallbackRanks = new List<object>();

        foreach (var (rule, label) in NineRanks)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = (int)(overallDeadline - DateTime.UtcNow).TotalSeconds;
            if (remaining <= 5)
            {
                failedRanks.Add(new { ruleId = rule, rank = label, code = ErrorCodes.NetworkError, message = $"整次抓取已超出总预算 {OverallBudgetSeconds}s，该榜跳过" });
                rankResults.Add(new { ruleId = rule, rank = label, success = false, rows = 0 });
                continue;
            }

            using var rankCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rankCts.CancelAfter(TimeSpan.FromSeconds(Math.Min(PerRankBudgetSeconds, remaining)));
            try
            {
                var rankArgs = JsonSerializer.SerializeToElement(new
                {
                    rankType = rule,
                    categoryId,
                    dateRange,
                    pages,
                    limit,
                    topLimit = limit,
                });
                var envelope = await mcp.InvokeAsync(
                    rankTool, rankArgs, new ToolContext(agentKey, traceId, traceId, false), rankCts.Token).ConfigureAwait(false);

                if (!envelope.Success || envelope.Data is not { } payload)
                {
                    failedRanks.Add(new { ruleId = rule, rank = label, code = envelope.Error?.Code ?? ErrorCodes.InternalError, message = envelope.Error?.Message ?? "工具返回失败" });
                    rankResults.Add(new { ruleId = rule, rank = label, success = false, rows = 0 });
                    continue;
                }

                // MCP 失败信封会被 ParseData 包成 {text:"..."}，这里如实记为失败，不伪造榜单数据
                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("text", out var textNode))
                {
                    string msg = textNode.GetString() ?? "工具返回非结构化结果";
                    failedRanks.Add(new { ruleId = rule, rank = label, code = ErrorCodes.BusinessRejected, message = msg.Length > 400 ? msg[..400] : msg });
                    rankResults.Add(new { ruleId = rule, rank = label, success = false, rows = 0 });
                    continue;
                }

                var rows = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("top", out var top)
                    && top.ValueKind == JsonValueKind.Array ? top.EnumerateArray().ToList() : [];

                int rowsCount = 0;
                foreach (var row in rows)
                {
                    if (row.ValueKind != JsonValueKind.Object) continue;
                    var productId = GetString(row, "productId");
                    var title = GetString(row, "title");
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    if (string.IsNullOrWhiteSpace(productId)) productId = TitleNormalizer.Normalize(title);

                    rawRows++;
                    rowsCount++;
                    int rank = GetInt(row, "rank", 99);
                    if (!merged.TryGetValue(productId, out var item))
                    {
                        item = new MergedCandidate
                        {
                            ProductId = productId,
                            Title = title,
                            ImageUrl = GetString(row, "imageUrl"),
                            PriceMinCents = GetInt(row, "priceMinCents"),
                            PriceSuggestedCents = GetInt(row, "priceSuggestedCents", GetInt(row, "priceMinCents")),
                            PriceMaxCents = GetInt(row, "priceMaxCents", GetInt(row, "priceMinCents")),
                            BestRank = rank,
                        };
                        merged[productId] = item;
                    }
                    else
                    {
                        item.BestRank = Math.Min(item.BestRank, rank);
                    }
                    item.HitCount++;
                    if (!item.RankTypes.Contains(rule)) item.RankTypes.Add(rule);
                    MergeMetrics(item.Metrics, row);
                }

                int total = payload.ValueKind == JsonValueKind.Object ? GetInt(payload, "total", rowsCount) : rowsCount;

                // 类目降级事实（MCP 侧自动降级到上级类目时才有）：必须原样带给调用方，
                // 否则用户会以为「按我要的叶子抓到了」，实际范围大一级。
                JsonElement? rankFallback = payload.ValueKind == JsonValueKind.Object
                    && payload.TryGetProperty("categoryFallback", out var fbNode)
                    && fbNode.ValueKind == JsonValueKind.Object
                    ? fbNode.Clone() : null;
                if (rankFallback is { } fbVal)
                {
                    categoryFallback ??= fbVal;
                    fallbackRanks.Add(new { ruleId = rule, rank = label, categoryFallback = fbVal });
                }

                rankResults.Add(new
                {
                    ruleId = rule,
                    rank = label,
                    success = true,
                    total,
                    rows = rowsCount,
                    capturedRows = payload.ValueKind == JsonValueKind.Object ? GetInt(payload, "capturedRows", rowsCount) : rowsCount,
                    categoryFallback = rankFallback,
                    notes = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.Array
                        ? n.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).ToArray()
                        : Array.Empty<string>(),
                });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failedRanks.Add(new { ruleId = rule, rank = label, code = ErrorCodes.NetworkError, message = $"单榜抓取超时（>{PerRankBudgetSeconds}s）" });
                rankResults.Add(new { ruleId = rule, rank = label, success = false, rows = 0 });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "九榜抓取单榜失败: rule={Rule} task={TaskId}", rule, taskId);
                failedRanks.Add(new { ruleId = rule, rank = label, code = ErrorCodes.InternalError, message = ex.Message });
            }
        }

        data = JsonSerializer.SerializeToElement(new
        {
            taskId,
            categoryId,
            categoryName,
            dateRange,
            pages,
            limit,
            requestedRanks = NineRanks.Length,
            succeededRanks = NineRanks.Length - failedRanks.Count,
            failedRanks,
            rankResults,
            rawRows,
            uniqueProducts = merged.Count,
            ingested = 0,
            categoryFallback,
            categoryFallbackRanks = fallbackRanks,
        });

        if (merged.Count == 0)
        {
            return Fail(ErrorCodes.NetworkError, "九榜均未抓到商品，候选池未写入；请检查罗盘探针与类目参数", data, sw, traceId);
        }

        // ② 内部 API：两表标题查重 → ③ 幂等入库
        var client = httpFactory.CreateClient("internal");
        var baseUrl = (configuration["InternalApi:BaseUrl"] ?? "http://127.0.0.1:5301").TrimEnd('/');
        var titles = merged.Values.Select(x => (object)x.Title).ToList();

        var existing = new HashSet<string>(StringComparer.Ordinal);
        var needsBackfill = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var checkBody = JsonSerializer.Serialize(new { titles });
            var checkResp = await PostInternalAsync(client, baseUrl + "/api/internal/candidates/check", checkBody, ct).ConfigureAwait(false);
            using var checkDoc = JsonDocument.Parse(checkResp);
            if (checkDoc.RootElement.TryGetProperty("success", out var okNode) && okNode.ValueKind == JsonValueKind.True
                && checkDoc.RootElement.TryGetProperty("data", out var d))
            {
                if (d.TryGetProperty("exists", out var map) && map.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in map.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.True) existing.Add(prop.Name);
                    }
                }
                if (d.TryGetProperty("needsBackfill", out var bf) && bf.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in bf.EnumerateArray())
                    {
                        var val = el.GetString();
                        if (!string.IsNullOrEmpty(val)) needsBackfill.Add(val);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "内部查重 API 不可用，停止入库以避免重复: task={TaskId}", taskId);
            return Fail(ErrorCodes.NetworkError, "内部查重服务不可用，本次未写入候选池", data, sw, traceId);
        }

        var candidates = merged.Values
            .Where(x =>
            {
                var norm = TitleNormalizer.Normalize(x.Title);
                return !existing.Contains(norm) || needsBackfill.Contains(norm);
            })
            .Select(x => new
            {
                productId = x.ProductId,
                title = x.Title,
                imageUrl = x.ImageUrl,
                priceMinCents = x.PriceMinCents,
                priceSuggestedCents = x.PriceSuggestedCents,
                priceMaxCents = x.PriceMaxCents,
                rankTypes = string.Join(',', x.RankTypes),
                bestRank = x.BestRank,
                hitCount = x.HitCount,
                metricsJson = JsonSerializer.Serialize(x.Metrics),
                payAmountCents = MetricMid(x.Metrics, "new_pay_amt"),
                clicks = MetricMid(x.Metrics, "product_click_cnt"),
                orders = MetricMid(x.Metrics, "pay_combo_cnt"),
                payRate = MetricRate(x.Metrics, "product_click_pay_cnt_ratio"),
            }).ToList();

        int inserted = 0;
        object? ingestStats = null;
        try
        {
            var ingestBody = JsonSerializer.Serialize(new
            {
                taskId,
                sourceServer = "mcp-douyin-compass",
                items = candidates,
            });
            var ingestResp = await PostInternalAsync(client, baseUrl + "/api/internal/candidates/ingest", ingestBody, ct).ConfigureAwait(false);
            using var ingestDoc = JsonDocument.Parse(ingestResp);
            if (ingestDoc.RootElement.TryGetProperty("data", out var d))
            {
                ingestStats = JsonSerializer.Deserialize<object>(d.GetRawText());
                if (ingestDoc.RootElement.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True
                    && d.TryGetProperty("inserted", out var ins))
                {
                    inserted = ins.GetInt32();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "内部入库 API 不可用: task={TaskId}", taskId);
            return Fail(ErrorCodes.NetworkError, "候选池入库服务不可用，本次未写入", data, sw, traceId);
        }

        sw.Stop();
        data = JsonSerializer.SerializeToElement(new
        {
            taskId,
            categoryId,
            categoryName,
            dateRange,
            pages,
            limit,
            requestedRanks = NineRanks.Length,
            succeededRanks = NineRanks.Length - failedRanks.Count,
            failedRanks,
            rankResults,
            rawRows,
            uniqueProducts = merged.Count,
            existingTitlesSkipped = existing.Count,
            ingestStats,
            ingested = inserted,
            // 类目降级：非 null 说明所选叶子在罗盘页面级联里选不中，实际按上级类目采集。
            // 界面必须明确展示（不能让用户误以为是精确类目数据）。
            categoryFallback,
            categoryFallbackRanks = fallbackRanks,
            dataSource = "agent-layer-ui-driven-capture",
        });

        return new ToolEnvelope(
            true, data, new ToolUsageInfo("call", NineRanks.Length), null,
            new ToolServerInfo("builtin", "1.0.0", "1.0", sw.ElapsedMilliseconds), traceId, false);
    }

    private static async Task<string> PostInternalAsync(HttpClient client, string url, string body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation(InternalHeader, "1");
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static ToolEnvelope Fail(int code, string message, JsonElement? data,
        System.Diagnostics.Stopwatch sw, string traceId) => new(
        false, data, new ToolUsageInfo("call", 1),
        new ToolErrorInfo(code, message, ErrorCodes.IsRetryable(code)),
        new ToolServerInfo("builtin", "1.0.0", "1.0", sw.ElapsedMilliseconds), traceId, false);

    private static string GetString(JsonElement node, string name, string fallback = "")
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? fallback,
            JsonValueKind.Number => value.GetRawText(),
            _ => fallback,
        };
    }

    private static int GetInt(JsonElement node, string name, int fallback = 0)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)) return n;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var s)) return s;
        return fallback;
    }

    /// <summary>从指标字典取中值：精确值优先，否则 min/max 折中；折算成 long 便于 SQL 筛选。</summary>
    private static long MetricMid(Dictionary<string, double> metrics, string key)
    {
        if (metrics.TryGetValue(key, out var exact)) return (long)Math.Round(exact);
        var hasMin = metrics.TryGetValue(key + "_min", out var lo);
        var hasMax = metrics.TryGetValue(key + "_max", out var hi);
        if (hasMin && hasMax) return (long)Math.Round((lo + hi) / 2);
        if (hasMax) return (long)Math.Round(hi);
        if (hasMin) return (long)Math.Round(lo);
        return 0;
    }

    /// <summary>转化率是 0~1 比率，需 double 保留小数。</summary>
    private static double MetricRate(Dictionary<string, double> metrics, string key)
    {
        if (metrics.TryGetValue(key, out var exact)) return exact;
        var hasMin = metrics.TryGetValue(key + "_min", out var lo);
        var hasMax = metrics.TryGetValue(key + "_max", out var hi);
        if (hasMin && hasMax) return (lo + hi) / 2;
        if (hasMax) return hi;
        if (hasMin) return lo;
        return 0;
    }

    private static void MergeMetrics(Dictionary<string, double> target, JsonElement row)
    {
        // 只保留核心指标的区间端点，避免把整条商品塞进 metrics_json（会被 8000 字截断）
        string[] keys =
        [
            "new_pay_amt_min", "new_pay_amt_max", "product_click_cnt_min", "product_click_cnt_max",
            "pay_combo_cnt_min", "pay_combo_cnt_max", "product_click_pay_cnt_ratio_min",
            "product_click_pay_cnt_ratio_max", "new_pay_amt", "product_click_cnt", "pay_combo_cnt",
        ];
        foreach (var key in keys)
        {
            if (!row.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number) continue;
            if (!value.TryGetDouble(out var n)) continue;
            if (!target.TryGetValue(key, out var old))
            {
                target[key] = n;
            }
            else if (key.EndsWith("_max", StringComparison.Ordinal))
            {
                target[key] = Math.Max(old, n);
            }
            else if (key.EndsWith("_min", StringComparison.Ordinal))
            {
                target[key] = Math.Min(old, n);
            }
        }
    }

    private sealed class MergedCandidate
    {
        public string ProductId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string ImageUrl { get; init; } = string.Empty;
        public int PriceMinCents { get; init; }
        public int PriceSuggestedCents { get; init; }
        public int PriceMaxCents { get; init; }
        public int BestRank { get; set; }
        public int HitCount { get; set; }
        public List<string> RankTypes { get; } = [];
        public Dictionary<string, double> Metrics { get; } = [];
    }
}
