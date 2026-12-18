using Wizstar.Api.Tools;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Tests;

/// <summary>
/// 选品 & 1688 找货工作台单测：
///   - 全网销售价分析 + 利润率计算 + 倒推最高可接受采购成本
///   - 单/多 URL 批量导入解析与平台识别
///   - 候选供应商报价 & 市场比价实体默认约束
/// </summary>
public class SourcingWorkbenchTests
{
    [Fact]
    public void Analyze_ComputesMarketBandAndMaxAcceptablePurchase()
    {
        var supplier = new CandidateSupplierQuote
        {
            ProviderCode = "1688",
            SupplierName = "义乌测试工厂",
            UnitPriceCents = 1800,
            ShippingFeeCents = 200,
            Moq = 2,
            IsSelected = true,
        };

        var markets = new List<CandidateMarketPrice>
        {
            new() { PlatformCode = "pinduoduo", SalePriceCents = 4900 },
            new() { PlatformCode = "douyin", SalePriceCents = 5900 },
            new() { PlatformCode = "taobao", SalePriceCents = 6900 },
            new() { PlatformCode = "tmall", SalePriceCents = 7900 },
        };

        var res = SourcingPricingHelper.Analyze(
            candidateSuggestedCents: 5500,
            selectedSupplier: supplier,
            marketPrices: markets,
            new PricingAssumptions(
                TargetRetailCents: 0,
                TargetMarginRate: 0.35,
                FulfillmentShippingCents: 350,
                PlatformCommissionRate: 0.05,
                ReturnLossRate: 0.08,
                AdRate: 0.12));

        Assert.Equal(4, res.SampleCount);
        Assert.Equal(4900, res.MarketMinCents);
        Assert.Equal(6400, res.MarketMedianCents); // (5900+6900)/2
        Assert.Equal(7900, res.MarketMaxCents);
        Assert.Equal(6400, res.RecommendedRetailCents);
        Assert.Equal(6400, res.AppliedRetailCents);

        // 总成本 = 1800 + 200 + 350 + 320 + 512 + 768 = 3950
        Assert.Equal(3950, res.TotalCostCents);
        Assert.Equal(2450, res.GrossProfitCents);
        Assert.True(res.GrossMarginRate > 0.38);
        Assert.True(res.MeetsTargetMargin);

        // 倒推最高可接受裸采购价：6400 * (1 - 0.35 - 0.05 - 0.08 - 0.12) - 350 - 200 = 2560 - 550 = 2010
        Assert.Equal(2010, res.MaxAcceptablePurchaseCents);
    }

    [Fact]
    public void Analyze_ZeroRetail_ReturnsZeroMarginAndZeroPurchaseCeiling()
    {
        var res = SourcingPricingHelper.Analyze(0, null, []);
        Assert.Equal(0, res.AppliedRetailCents);
        Assert.Equal(0, res.GrossMarginRate);
        Assert.Equal(0, res.MaxAcceptablePurchaseCents);
        Assert.False(res.MeetsTargetMargin);
    }

    [Fact]
    public void UrlParser_RecognizesPlatformsAndCustomTitlePrice()
    {
        var raw = """
            https://haohuo.jinritemai.com/views/product/item2?id=371234567890 | 宠物防水雨衣 | 39.9
            https://detail.1688.com/offer/674199987929.html
            https://item.taobao.com/item.htm?id=99887766
            https://mobile.yangkeduo.com/goods.html?goods_id=123456789
            not-a-valid-url
            https://item.jd.com/1000889922.html | 京东测试款 | ¥68
            """;

        var items = UrlCandidateParser.ParseBatch(raw);
        Assert.Equal(5, items.Count);

        Assert.Equal("douyin", items[0].PlatformCode);
        Assert.Equal("371234567890", items[0].ProductId);
        Assert.Equal("宠物防水雨衣", items[0].Title);
        Assert.Equal(3990, items[0].PriceCents);

        Assert.Equal("1688", items[1].PlatformCode);
        Assert.Equal("674199987929", items[1].ProductId);

        Assert.Equal("taobao", items[2].PlatformCode);
        Assert.Equal("99887766", items[2].ProductId);

        Assert.Equal("pinduoduo", items[3].PlatformCode);
        Assert.Equal("123456789", items[3].ProductId);

        Assert.Equal("jd", items[4].PlatformCode);
        Assert.Equal("1000889922", items[4].ProductId);
        Assert.Equal(6800, items[4].PriceCents);
    }

    [Fact]
    public void UrlParser_DeduplicatesSameUrl()
    {
        var raw = """
            https://detail.1688.com/offer/674199987929.html
            https://detail.1688.com/offer/674199987929.html
            """;
        var items = UrlCandidateParser.ParseBatch(raw);
        Assert.Single(items);
    }
}
