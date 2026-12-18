using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Tools;

/// <summary>定价与毛利推演假设参数（支持前端滑动/微调后复用同一公式）。</summary>
public sealed record PricingAssumptions(
    int TargetRetailCents = 0,
    double TargetMarginRate = 0.35,
    int FulfillmentShippingCents = 350,
    double PlatformCommissionRate = 0.05,
    double ReturnLossRate = 0.08,
    double AdRate = 0.12);

/// <summary>全网销售价分析 + 利润推演 + 倒推最高可接受采购成本。</summary>
public sealed record SourcingPricingAnalysis(
    int SampleCount,
    int MarketMinCents,
    int MarketMedianCents,
    int MarketAvgCents,
    int MarketMaxCents,
    int RecommendedRetailCents,
    int AppliedRetailCents,
    int SupplierUnitPriceCents,
    int SupplierShippingCents,
    int FulfillmentShippingCents,
    int PlatformFeeCents,
    int ReturnLossCents,
    int AdCostCents,
    int TotalCostCents,
    int GrossProfitCents,
    double GrossMarginRate,
    int MaxAcceptablePurchaseCents,
    bool MeetsTargetMargin);

/// <summary>单条或批量 URL 选品解析结果。</summary>
public sealed record ParsedUrlCandidate(
    string Url,
    string PlatformCode,
    string ProductId,
    string Title,
    int PriceCents);

public static class SourcingPricingHelper
{
    public static SourcingPricingAnalysis Analyze(
        int candidateSuggestedCents,
        CandidateSupplierQuote? selectedSupplier,
        IReadOnlyList<CandidateMarketPrice> marketPrices,
        PricingAssumptions? assumptions = null)
    {
        var opts = assumptions ?? new PricingAssumptions();
        var validMarket = marketPrices
            .Where(m => m.SalePriceCents > 0)
            .Select(m => m.SalePriceCents)
            .OrderBy(p => p)
            .ToList();

        int min = 0, median = 0, avg = 0, max = 0;
        if (validMarket.Count > 0)
        {
            min = validMarket[0];
            max = validMarket[^1];
            median = validMarket.Count % 2 == 1
                ? validMarket[validMarket.Count / 2]
                : (int)Math.Round((validMarket[validMarket.Count / 2 - 1] + validMarket[validMarket.Count / 2]) / 2.0);
            avg = (int)Math.Round(validMarket.Average());
        }

        // 推荐零售价：有跨平台畅销价带时取中位价，否则回退罗盘建议价
        var recommended = median > 0 ? median : Math.Max(0, candidateSuggestedCents);
        var appliedRetail = opts.TargetRetailCents > 0 ? opts.TargetRetailCents : recommended;

        var unitPrice = selectedSupplier is not null ? Math.Max(0, selectedSupplier.UnitPriceCents) : 0;
        var supplierShipping = selectedSupplier is not null ? Math.Max(0, selectedSupplier.ShippingFeeCents) : 0;
        var fulfillmentShipping = Math.Max(0, opts.FulfillmentShippingCents);

        var commissionRate = Math.Clamp(opts.PlatformCommissionRate, 0, 0.9);
        var returnRate = Math.Clamp(opts.ReturnLossRate, 0, 0.9);
        var adRate = Math.Clamp(opts.AdRate, 0, 0.9);
        var targetMargin = Math.Clamp(opts.TargetMarginRate, 0, 0.9);

        var platformFee = (int)Math.Round(appliedRetail * commissionRate);
        var returnLoss = (int)Math.Round(appliedRetail * returnRate);
        var adCost = (int)Math.Round(appliedRetail * adRate);

        var totalCost = unitPrice + supplierShipping + fulfillmentShipping + platformFee + returnLoss + adCost;
        var grossProfit = appliedRetail - totalCost;
        var grossMargin = appliedRetail > 0 ? Math.Round((double)grossProfit / appliedRetail, 4) : 0d;

        // 反推最高可接受裸采购价（不含首件运费/履约费）
        var maxRateBudget = Math.Max(0, 1.0 - targetMargin - commissionRate - returnRate - adRate);
        var maxPurchaseRaw = appliedRetail > 0
            ? (int)Math.Floor(appliedRetail * maxRateBudget) - fulfillmentShipping - supplierShipping
            : 0;
        var maxAcceptablePurchase = Math.Max(0, maxPurchaseRaw);

        var meetsTarget = appliedRetail > 0 && selectedSupplier is not null && grossMargin >= targetMargin;

        return new SourcingPricingAnalysis(
            validMarket.Count,
            min,
            median,
            avg,
            max,
            recommended,
            appliedRetail,
            unitPrice,
            supplierShipping,
            fulfillmentShipping,
            platformFee,
            returnLoss,
            adCost,
            totalCost,
            grossProfit,
            grossMargin,
            maxAcceptablePurchase,
            meetsTarget);
    }
}

public static partial class UrlCandidateParser
{
    public static IReadOnlyList<ParsedUrlCandidate> ParseBatch(string? rawText, int maxItems = 50)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return [];
        var lines = rawText
            .Split(['\r', '\n', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = new List<ParsedUrlCandidate>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in lines)
        {
            if (results.Count >= maxItems) break;
            // 支持「URL | 自定义标题 | 售价(元)」或单纯 URL
            var parts = rawLine.Split('|', StringSplitOptions.TrimEntries);
            var urlPart = parts[0];
            if (!Uri.TryCreate(urlPart, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                continue;
            }
            var normalizedUrl = uri.ToString();
            if (!seenUrls.Add(normalizedUrl)) continue;

            var platform = DetectPlatform(uri.Host);
            var pid = ExtractProductId(uri, normalizedUrl);
            var customTitle = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1])
                ? parts[1].Trim()
                : $"[{PlatformDisplayName(platform)}] 待解析商品 {pid}";

            var priceCents = 0;
            if (parts.Length > 2 && decimal.TryParse(parts[2].Replace("¥", "").Trim(), out var yuan) && yuan > 0)
            {
                priceCents = (int)Math.Round(yuan * 100m);
            }

            results.Add(new ParsedUrlCandidate(normalizedUrl, platform, pid, customTitle, priceCents));
        }

        return results;
    }

    public static string DetectPlatform(string? host)
    {
        var h = (host ?? string.Empty).ToLowerInvariant();
        if (h.Contains("jinritemai") || h.Contains("douyin")) return "douyin";
        if (h.Contains("tmall")) return "tmall";
        if (h.Contains("taobao")) return "taobao";
        if (h.Contains("yangkeduo") || h.Contains("pinduoduo")) return "pinduoduo";
        if (h.Contains("jd.com") || h.Contains("3.cn")) return "jd";
        if (h.Contains("1688.com")) return "1688";
        if (h.Contains("xiaohongshu")) return "xiaohongshu";
        if (h.Contains("weixin") || h.Contains("qq.com")) return "weixin_shop";
        if (h.Contains("amazon")) return "amazon";
        return "other";
    }

    private static string PlatformDisplayName(string code) => code switch
    {
        "douyin" => "抖音电商",
        "tmall" => "天猫",
        "taobao" => "淘宝",
        "pinduoduo" => "拼多多",
        "jd" => "京东",
        "1688" => "1688",
        "xiaohongshu" => "小红书",
        "weixin_shop" => "微信小店",
        "amazon" => "Amazon",
        _ => "外部链接",
    };

    private static string ExtractProductId(Uri uri, string fullUrl)
    {
        // 先检查常见 query 参数
        var queryMatch = QueryIdRegex().Match(uri.Query);
        if (queryMatch.Success) return queryMatch.Groups[1].Value;

        // 再检查路径中的数字 ID（如 /offer/674199987929.html 或 /1000123456.html）
        var pathMatch = PathIdRegex().Match(uri.AbsolutePath);
        if (pathMatch.Success) return pathMatch.Groups[1].Value;

        // 无数字 ID 时使用稳定 URL 摘要
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullUrl));
        return "url-" + Convert.ToHexString(hash[..8]).ToLowerInvariant();
    }

    [GeneratedRegex(@"(?:^|[?&])(?:id|itemId|goods_id|offerId|product_id|skuId)=([A-Za-z0-9_-]{4,40})", RegexOptions.IgnoreCase)]
    private static partial Regex QueryIdRegex();

    [GeneratedRegex(@"/(\d{6,20})(?:\.html|/|$)")]
    private static partial Regex PathIdRegex();
}
