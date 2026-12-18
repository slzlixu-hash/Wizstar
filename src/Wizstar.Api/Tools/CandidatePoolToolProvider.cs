using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SqlSugar;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Tools;

/// <summary>
/// 选品候选池复合查询工具（Api-CandidatePool.query_candidates）：
/// 在后端 C#/SQL 完成筛选、供应商报价与市场比价批量关联、SourcingPricingHelper 毛利推演、排序与分页，
/// 默认返回紧凑 Markdown/TSV 表格，避免把全量 JSON 灌入 LLM 上下文。
/// </summary>
public sealed class CandidatePoolToolProvider(
    ISqlSugarClient db,
    ILogger<CandidatePoolToolProvider> logger) : IToolProvider
{
    public const string ApiServerId = "Api-CandidatePool";
    public const string ToolName = "query_candidates";

    private const int DefaultLimit = 20;
    private const int MaxLimit = 200;
    private const int TitleMaxChars = 40;

    private static readonly PropertyInfo? AiReviewStatusProperty =
        typeof(SelectionCandidate).GetProperty("AiReviewStatus", BindingFlags.Public | BindingFlags.Instance);

    public string Kind => "api";

    private const string InputSchemaJson = """
    {
      "type": "object",
      "properties": {
        "taskId": { "type": "string", "description": "任务单编号过滤（如 T-20261125-01），不传或 all 表示不限" },
        "status": { "type": "string", "enum": ["pending", "shortlisted", "rejected", "promoted", "all"], "description": "候选状态过滤，默认不限" },
        "keyword": { "type": "string", "description": "关键词过滤（匹配 Title / ProductId / TaskId）" },
        "rankType": { "type": "string", "description": "榜单来源子串过滤（匹配 RankTypes）" },
        "priceMinCents": { "type": "integer", "description": "建议零售价下限（分）" },
        "priceMaxCents": { "type": "integer", "description": "建议零售价上限（分）" },
        "minMarginRate": { "type": "number", "description": "最低毛利率阈值（0~1，如 0.35；需已关联有效供应商报价）" },
        "aiReviewStatus": { "type": "string", "description": "AI 初审状态过滤（如 pending/passed/rejected；字段就绪后生效）" },
        "hasSupplier": { "type": "boolean", "description": "是否仅看已有/未有供应商报价的候选" },
        "sortBy": { "type": "string", "enum": ["rank", "hit", "price", "sales", "clicks", "orders", "rate", "margin", "created"], "description": "排序字段，默认 rank" },
        "sortDir": { "type": "string", "enum": ["asc", "desc"], "description": "排序方向 asc 或 desc" },
        "offset": { "type": "integer", "description": "分页偏移量，默认 0，最小 0" },
        "limit": { "type": "integer", "description": "每页条数，默认 20，范围 1..200" },
        "format": { "type": "string", "enum": ["markdown", "tsv", "json"], "description": "输出格式，默认 markdown" }
      }
    }
    """;

    public ToolDescriptor Descriptor { get; } = new(
        ApiServerId,
        ToolName,
        "查询与筛选选品候选池（selection_candidate），批量关联 1688 供应商报价与市场比价并通过 SourcingPricingHelper 计算毛利，返回汇总统计与紧凑 Markdown/TSV/JSON 分页结果。",
        InputSchemaJson,
        RiskLevels.Read);

    public IReadOnlyList<ToolDescriptor> ListTools() => [Descriptor];

    public Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(tool.Name, ToolName, StringComparison.Ordinal))
        {
            return Task.FromResult(Fail(
                ErrorCodes.ValidationError,
                $"未知工具: {tool.ServerId}.{tool.Name}",
                context.TraceId,
                0));
        }

        return RunInternalAsync(arguments, context.TraceId, cancellationToken);
    }

    public Task<ToolEnvelope> RunAsync(JsonElement arguments, CancellationToken cancellationToken) =>
        RunInternalAsync(arguments, Guid.NewGuid().ToString("N"), cancellationToken);

    private async Task<ToolEnvelope> RunInternalAsync(
        JsonElement arguments,
        string traceId,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var taskId = GetString(arguments, "taskId");
        var status = GetString(arguments, "status");
        var keyword = GetString(arguments, "keyword");
        var rankType = GetString(arguments, "rankType");
        var priceMinCents = GetNullableInt(arguments, "priceMinCents");
        var priceMaxCents = GetNullableInt(arguments, "priceMaxCents");
        var minMarginRate = GetNullableDouble(arguments, "minMarginRate");
        var aiReviewStatus = GetString(arguments, "aiReviewStatus");
        var hasSupplier = GetNullableBool(arguments, "hasSupplier");
        var sortBy = (GetString(arguments, "sortBy") ?? "rank").Trim().ToLowerInvariant();
        var sortDir = GetString(arguments, "sortDir")?.Trim().ToLowerInvariant();
        var offset = Math.Max(0, GetNullableInt(arguments, "offset") ?? 0);
        var limit = Math.Clamp(GetNullableInt(arguments, "limit") ?? DefaultLimit, 1, MaxLimit);
        var format = NormalizeFormat(GetString(arguments, "format"));

        if (priceMinCents.HasValue && priceMaxCents.HasValue && priceMinCents.Value > priceMaxCents.Value)
        {
            sw.Stop();
            return Fail(ErrorCodes.ValidationError, "priceMinCents 不能大于 priceMaxCents", traceId, sw.ElapsedMilliseconds);
        }

        try
        {
            var query = db.Queryable<SelectionCandidate>();

            if (!string.IsNullOrWhiteSpace(taskId) && !string.Equals(taskId.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                var tid = taskId.Trim();
                query = query.Where(x => x.TaskId == tid);
            }

            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                var st = status.Trim().ToLowerInvariant();
                query = query.Where(x => x.Status == st);
            }

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                var kw = keyword.Trim();
                query = query.Where(x => x.Title.Contains(kw) || x.ProductId.Contains(kw) || x.TaskId.Contains(kw));
            }

            if (!string.IsNullOrWhiteSpace(rankType) && !string.Equals(rankType.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                var rt = rankType.Trim();
                query = query.Where(x => x.RankTypes != null && x.RankTypes.Contains(rt));
            }

            if (priceMinCents.HasValue)
            {
                var minP = priceMinCents.Value;
                query = query.Where(x => x.PriceSuggestedCents >= minP);
            }

            if (priceMaxCents.HasValue)
            {
                var maxP = priceMaxCents.Value;
                query = query.Where(x => x.PriceSuggestedCents <= maxP);
            }

            var candidates = await query.ToListAsync(ct).ConfigureAwait(false);

            var aiReviewSupported = AiReviewStatusProperty is not null;
            string? aiReviewNote = null;
            if (!string.IsNullOrWhiteSpace(aiReviewStatus) && !string.Equals(aiReviewStatus.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            {
                if (!aiReviewSupported)
                {
                    aiReviewNote = "SelectionCandidate.AiReviewStatus not yet supported (pending M1.3); aiReviewStatus filter was not applied.";
                }
                else
                {
                    var targetAi = aiReviewStatus.Trim().ToLowerInvariant();
                    candidates = candidates.Where(c =>
                    {
                        var raw = (AiReviewStatusProperty!.GetValue(c) as string)?.Trim();
                        var effective = string.IsNullOrEmpty(raw) ? "pending" : raw.ToLowerInvariant();
                        return string.Equals(effective, targetAi, StringComparison.Ordinal);
                    }).ToList();
                }
            }

            var candidateIds = candidates.Select(c => c.Id).ToList();

            var quotesByCandidate = candidateIds.Count == 0
                ? new Dictionary<long, List<CandidateSupplierQuote>>()
                : (await db.Queryable<CandidateSupplierQuote>()
                    .Where(q => candidateIds.Contains(q.CandidateId))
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

            var pricesByCandidate = candidateIds.Count == 0
                ? new Dictionary<long, List<CandidateMarketPrice>>()
                : (await db.Queryable<CandidateMarketPrice>()
                    .Where(m => candidateIds.Contains(m.CandidateId))
                    .ToListAsync(ct).ConfigureAwait(false))
                    .GroupBy(m => m.CandidateId)
                    .ToDictionary(g => g.Key, g => g.ToList());

            var joined = new List<CandidateRow>(candidates.Count);
            foreach (var c in candidates)
            {
                var quotes = quotesByCandidate.GetValueOrDefault(c.Id) ?? [];
                var selectedQuote = quotes.FirstOrDefault(q => q.IsSelected) ?? quotes.FirstOrDefault();
                var mPrices = pricesByCandidate.GetValueOrDefault(c.Id) ?? [];
                var pricing = SourcingPricingHelper.Analyze(c.PriceSuggestedCents, selectedQuote, mPrices);

                if (hasSupplier.HasValue)
                {
                    if (hasSupplier.Value && selectedQuote is null) continue;
                    if (!hasSupplier.Value && selectedQuote is not null) continue;
                }

                if (minMarginRate.HasValue)
                {
                    if (selectedQuote is null || pricing.GrossMarginRate < minMarginRate.Value)
                    {
                        continue;
                    }
                }

                var aiVal = aiReviewSupported ? AiReviewStatusProperty!.GetValue(c) as string : null;
                joined.Add(new CandidateRow(c, selectedQuote, quotes.Count, mPrices.Count, pricing, aiVal));
            }

            var sorted = SortRows(joined, sortBy, sortDir);
            var totalMatched = sorted.Count;
            var withSupplierRows = sorted.Where(r => r.SelectedQuote is not null).ToList();
            var withSupplierCount = withSupplierRows.Count;
            var meetsMarginCount = sorted.Count(r => r.Pricing.MeetsTargetMargin);
            var marginSample = withSupplierRows.Where(r => r.Pricing.AppliedRetailCents > 0).ToList();
            var avgMarginRate = marginSample.Count > 0
                ? Math.Round(marginSample.Average(r => r.Pricing.GrossMarginRate), 4)
                : 0d;

            var statusCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["pending"] = 0,
                ["shortlisted"] = 0,
                ["rejected"] = 0,
                ["promoted"] = 0,
            };
            foreach (var row in sorted)
            {
                var stKey = string.IsNullOrWhiteSpace(row.Candidate.Status) ? "pending" : row.Candidate.Status.Trim().ToLowerInvariant();
                statusCounts[stKey] = statusCounts.GetValueOrDefault(stKey) + 1;
            }

            var page = sorted.Skip(offset).Take(limit).ToList();
            var hasMore = offset + page.Count < totalMatched;

            var summary = BuildSummary(
                totalMatched,
                withSupplierCount,
                meetsMarginCount,
                avgMarginRate,
                statusCounts,
                aiReviewSupported,
                aiReviewNote);

            sw.Stop();

            object dataObj = format switch
            {
                "json" => new
                {
                    totalMatched,
                    offset,
                    limit,
                    hasMore,
                    format = "json",
                    summary,
                    items = page.Select(r => new
                    {
                        id = r.Candidate.Id,
                        taskId = r.Candidate.TaskId,
                        productId = r.Candidate.ProductId,
                        title = r.Candidate.Title,
                        status = r.Candidate.Status,
                        bestRank = r.Candidate.BestRank,
                        hitCount = r.Candidate.HitCount,
                        priceSuggestedCents = r.Candidate.PriceSuggestedCents,
                        retailCents = r.Pricing.AppliedRetailCents,
                        costCents = r.SelectedQuote is not null ? r.Pricing.TotalCostCents : (int?)null,
                        supplierCostCents = r.SelectedQuote is not null
                            ? r.SelectedQuote.UnitPriceCents + r.SelectedQuote.ShippingFeeCents
                            : (int?)null,
                        marginRate = r.SelectedQuote is not null ? r.Pricing.GrossMarginRate : (double?)null,
                        meetsTarget = r.Pricing.MeetsTargetMargin,
                        hasSupplier = r.SelectedQuote is not null,
                        supplierCount = r.SupplierCount,
                        marketPriceCount = r.MarketPriceCount,
                        selectedOfferId = r.SelectedQuote?.OfferId,
                        supplierName = r.SelectedQuote?.SupplierName,
                        orders = r.Candidate.Orders,
                        clicks = r.Candidate.Clicks,
                        payAmountCents = r.Candidate.PayAmountCents,
                        payRate = r.Candidate.PayRate,
                        rankTypes = r.Candidate.RankTypes,
                        aiReviewStatus = r.AiReviewStatus,
                        createdAt = r.Candidate.CreatedAt,
                    }).ToList(),
                },
                "tsv" => new
                {
                    totalMatched,
                    offset,
                    limit,
                    hasMore,
                    format = "tsv",
                    summary,
                    table = FormatTable(page, markdown: false),
                },
                _ => new
                {
                    totalMatched,
                    offset,
                    limit,
                    hasMore,
                    format = "markdown",
                    summary,
                    table = FormatTable(page, markdown: true),
                },
            };

            var data = JsonSerializer.SerializeToElement(dataObj, ToolEnvelope.WireOptions);
            return new ToolEnvelope(
                true,
                data,
                new ToolUsageInfo("call", 1),
                null,
                new ToolServerInfo(ApiServerId, "1.0.0", "1.0", sw.ElapsedMilliseconds),
                traceId,
                false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            logger.LogError(ex, "CandidatePoolToolProvider 查询失败: traceId={TraceId}", traceId);
            return Fail(ErrorCodes.InternalError, $"候选池查询失败: {ex.Message}", traceId, sw.ElapsedMilliseconds);
        }
    }

    private static Dictionary<string, object?> BuildSummary(
        int totalMatched,
        int withSupplierCount,
        int meetsMarginCount,
        double avgMarginRate,
        Dictionary<string, int> statusCounts,
        bool aiReviewSupported,
        string? aiReviewNote)
    {
        var summary = new Dictionary<string, object?>
        {
            ["totalMatched"] = totalMatched,
            ["withSupplierCount"] = withSupplierCount,
            ["meetsMarginCount"] = meetsMarginCount,
            ["avgMarginRate"] = avgMarginRate,
            ["statusCounts"] = statusCounts,
            ["aiReviewStatusSupported"] = aiReviewSupported,
        };
        if (!string.IsNullOrWhiteSpace(aiReviewNote))
        {
            summary["aiReviewStatusNote"] = aiReviewNote;
        }
        return summary;
    }

    private static List<CandidateRow> SortRows(List<CandidateRow> rows, string sortBy, string? sortDir)
    {
        var desc = sortDir switch
        {
            "desc" => true,
            "asc" => false,
            _ => sortBy is "hit" or "sales" or "clicks" or "orders" or "rate" or "margin" or "created",
        };

        return sortBy switch
        {
            "hit" => (desc
                ? rows.OrderByDescending(r => r.Candidate.HitCount)
                : rows.OrderBy(r => r.Candidate.HitCount))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "price" => (desc
                ? rows.OrderByDescending(r => r.Candidate.PriceSuggestedCents)
                : rows.OrderBy(r => r.Candidate.PriceSuggestedCents))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "sales" => (desc
                ? rows.OrderByDescending(r => r.Candidate.PayAmountCents)
                : rows.OrderBy(r => r.Candidate.PayAmountCents))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "clicks" => (desc
                ? rows.OrderByDescending(r => r.Candidate.Clicks)
                : rows.OrderBy(r => r.Candidate.Clicks))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "orders" => (desc
                ? rows.OrderByDescending(r => r.Candidate.Orders)
                : rows.OrderBy(r => r.Candidate.Orders))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "rate" => (desc
                ? rows.OrderByDescending(r => r.Candidate.PayRate)
                : rows.OrderBy(r => r.Candidate.PayRate))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "margin" => (desc
                ? rows.OrderByDescending(r => r.SelectedQuote is not null)
                    .ThenByDescending(r => r.Pricing.GrossMarginRate)
                : rows.OrderByDescending(r => r.SelectedQuote is not null)
                    .ThenBy(r => r.Pricing.GrossMarginRate))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            "created" => (desc
                ? rows.OrderByDescending(r => r.Candidate.CreatedAt)
                : rows.OrderBy(r => r.Candidate.CreatedAt))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
            _ => (desc
                ? rows.OrderByDescending(r => r.Candidate.BestRank)
                : rows.OrderBy(r => r.Candidate.BestRank))
                .ThenByDescending(r => r.Candidate.Id).ToList(),
        };
    }

    private static string FormatTable(List<CandidateRow> rows, bool markdown)
    {
        string[] headers =
        [
            "Id", "TaskId", "Title", "Status", "BestRank",
            "RetailCents", "CostCents", "MarginRate", "MeetsTarget", "Orders"
        ];

        var sb = new StringBuilder();
        if (markdown)
        {
            sb.Append("| ").Append(string.Join(" | ", headers)).AppendLine(" |");
            sb.Append("| ").Append(string.Join(" | ", headers.Select(_ => "---"))).AppendLine(" |");
            foreach (var r in rows)
            {
                var c = r.Candidate;
                var costCell = r.SelectedQuote is not null
                    ? r.Pricing.TotalCostCents.ToString(CultureInfo.InvariantCulture)
                    : "-";
                var marginCell = r.SelectedQuote is not null
                    ? r.Pricing.GrossMarginRate.ToString("0.####", CultureInfo.InvariantCulture)
                    : "-";
                var cells = new[]
                {
                    c.Id.ToString(CultureInfo.InvariantCulture),
                    SanitizeCell(c.TaskId, markdown: true, maxLen: 32),
                    SanitizeCell(c.Title, markdown: true, maxLen: TitleMaxChars),
                    SanitizeCell(c.Status, markdown: true, maxLen: 16),
                    c.BestRank.ToString(CultureInfo.InvariantCulture),
                    r.Pricing.AppliedRetailCents.ToString(CultureInfo.InvariantCulture),
                    costCell,
                    marginCell,
                    r.Pricing.MeetsTargetMargin ? "true" : "false",
                    c.Orders.ToString(CultureInfo.InvariantCulture),
                };
                sb.Append("| ").Append(string.Join(" | ", cells)).AppendLine(" |");
            }
        }
        else
        {
            sb.AppendLine(string.Join('\t', headers));
            foreach (var r in rows)
            {
                var c = r.Candidate;
                var costCell = r.SelectedQuote is not null
                    ? r.Pricing.TotalCostCents.ToString(CultureInfo.InvariantCulture)
                    : "-";
                var marginCell = r.SelectedQuote is not null
                    ? r.Pricing.GrossMarginRate.ToString("0.####", CultureInfo.InvariantCulture)
                    : "-";
                var cells = new[]
                {
                    c.Id.ToString(CultureInfo.InvariantCulture),
                    SanitizeCell(c.TaskId, markdown: false, maxLen: 32),
                    SanitizeCell(c.Title, markdown: false, maxLen: TitleMaxChars),
                    SanitizeCell(c.Status, markdown: false, maxLen: 16),
                    c.BestRank.ToString(CultureInfo.InvariantCulture),
                    r.Pricing.AppliedRetailCents.ToString(CultureInfo.InvariantCulture),
                    costCell,
                    marginCell,
                    r.Pricing.MeetsTargetMargin ? "true" : "false",
                    c.Orders.ToString(CultureInfo.InvariantCulture),
                };
                sb.AppendLine(string.Join('\t', cells));
            }
        }

        return sb.ToString().TrimEnd();
    }

    internal static string SanitizeCell(string? raw, bool markdown, int maxLen)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var cleaned = raw.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        cleaned = TruncateSafe(cleaned, maxLen);
        if (markdown)
        {
            cleaned = cleaned.Replace("|", "\\|", StringComparison.Ordinal);
        }
        return cleaned;
    }

    internal static string TruncateSafe(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            var cutSmall = Math.Max(0, maxLength);
            if (cutSmall > 0 && char.IsHighSurrogate(text[cutSmall - 1]))
            {
                cutSmall--;
            }
            return text[..cutSmall];
        }

        var cut = maxLength - 3;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }
        return text[..cut] + "...";
    }

    private static string NormalizeFormat(string? format) =>
        (format ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "tsv" => "tsv",
            "json" => "json",
            _ => "markdown",
        };

    private static string? GetString(JsonElement node, string name)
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
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv))
        {
            return sv;
        }
        return null;
    }

    private static double? GetNullableDouble(JsonElement node, string name)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var prop))
        {
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var dv))
        {
            return dv;
        }
        if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sv))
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

    private static ToolEnvelope Fail(int code, string message, string traceId, long elapsedMs) => new(
        false,
        null,
        new ToolUsageInfo("call", 1),
        new ToolErrorInfo(code, message, code == ErrorCodes.NetworkError),
        new ToolServerInfo(ApiServerId, "1.0.0", "1.0", elapsedMs),
        traceId,
        false);

    private sealed record CandidateRow(
        SelectionCandidate Candidate,
        CandidateSupplierQuote? SelectedQuote,
        int SupplierCount,
        int MarketPriceCount,
        SourcingPricingAnalysis Pricing,
        string? AiReviewStatus);
}
