#nullable disable
using System;
using SqlSugar;

namespace Wizstar.Data.Entities.Business
{
    /// <summary>
    /// 候选池商品的跨电商平台销售价参考样本（抖音/淘宝/天猫/拼多多/京东/小红书/微信小店/亚马逊等），
    /// 用于计算全网畅销价格带、指导自身销售定价与倒推最高可接受采购成本。
    /// </summary>
    [SugarTable("candidate_market_price")]
    public partial class CandidateMarketPrice
    {
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true, ColumnName = "id")]
        public long Id { get; set; }

        [SugarColumn(ColumnName = "candidate_id")]
        public long CandidateId { get; set; }

        /// <summary>电商平台：douyin | taobao | tmall | pinduoduo | jd | xiaohongshu | weixin_shop | amazon | other。</summary>
        [SugarColumn(ColumnName = "platform_code", Length = 32)]
        public string PlatformCode { get; set; }

        [SugarColumn(ColumnName = "shop_name", Length = 256, IsNullable = true)]
        public string ShopName { get; set; }

        [SugarColumn(ColumnName = "product_title", Length = 512, IsNullable = true)]
        public string ProductTitle { get; set; }

        [SugarColumn(ColumnName = "product_url", Length = 1024, IsNullable = true)]
        public string ProductUrl { get; set; }

        /// <summary>实际畅销在售价（分）。</summary>
        [SugarColumn(ColumnName = "sale_price_cents")]
        public int SalePriceCents { get; set; }

        /// <summary>划线价 / 原价（分）。</summary>
        [SugarColumn(ColumnName = "original_price_cents")]
        public int OriginalPriceCents { get; set; }

        [SugarColumn(ColumnName = "monthly_sales_text", Length = 128, IsNullable = true)]
        public string MonthlySalesText { get; set; }

        [SugarColumn(ColumnName = "sales_rank_note", Length = 256, IsNullable = true)]
        public string SalesRankNote { get; set; }

        /// <summary>采集方式：compass_auto | ai_research | manual | mcp_fetch。</summary>
        [SugarColumn(ColumnName = "source_type", Length = 32)]
        public string SourceType { get; set; }

        [SugarColumn(ColumnName = "notes", Length = 512, IsNullable = true)]
        public string Notes { get; set; }

        [SugarColumn(ColumnName = "captured_at")]
        public DateTime CapturedAt { get; set; }

        [SugarColumn(ColumnName = "created_at")]
        public DateTime CreatedAt { get; set; }

        [SugarColumn(ColumnName = "updated_at")]
        public DateTime UpdatedAt { get; set; }
    }
}
