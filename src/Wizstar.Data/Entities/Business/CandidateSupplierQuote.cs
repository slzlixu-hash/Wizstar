#nullable disable
using System;
using SqlSugar;

namespace Wizstar.Data.Entities.Business
{
    /// <summary>
    /// 候选池商品的供应商报价对比表（1688 / 线下工厂 / 拼多多批发 / 聚水潭ERP 等多渠道可扩展）。
    /// 严格归属漏斗顶部候选池（关联 selection_candidate.id），不污染 sku_project 正式主表。
    /// </summary>
    [SugarTable("candidate_supplier_quote")]
    public partial class CandidateSupplierQuote
    {
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true, ColumnName = "id")]
        public long Id { get; set; }

        [SugarColumn(ColumnName = "candidate_id")]
        public long CandidateId { get; set; }

        /// <summary>寻源通道标识：1688 | manual_factory | pinduoduo_wholesale | jushuitan_erp。</summary>
        [SugarColumn(ColumnName = "provider_code", Length = 32)]
        public string ProviderCode { get; set; }

        [SugarColumn(ColumnName = "supplier_name", Length = 256)]
        public string SupplierName { get; set; }

        [SugarColumn(ColumnName = "supplier_url", Length = 1024, IsNullable = true)]
        public string SupplierUrl { get; set; }

        [SugarColumn(ColumnName = "offer_id", Length = 128, IsNullable = true)]
        public string OfferId { get; set; }

        [SugarColumn(ColumnName = "offer_url", Length = 1024, IsNullable = true)]
        public string OfferUrl { get; set; }

        [SugarColumn(ColumnName = "image_url", Length = 1024, IsNullable = true)]
        public string ImageUrl { get; set; }

        [SugarColumn(ColumnName = "title", Length = 512, IsNullable = true)]
        public string Title { get; set; }

        /// <summary>单件采购价（分）。</summary>
        [SugarColumn(ColumnName = "unit_price_cents")]
        public int UnitPriceCents { get; set; }

        /// <summary>首件采购运费（分）。</summary>
        [SugarColumn(ColumnName = "shipping_fee_cents")]
        public int ShippingFeeCents { get; set; }

        [SugarColumn(ColumnName = "moq")]
        public int Moq { get; set; }

        [SugarColumn(ColumnName = "factory_score", IsNullable = true)]
        public decimal? FactoryScore { get; set; }

        [SugarColumn(ColumnName = "dispatch_address", Length = 128, IsNullable = true)]
        public string DispatchAddress { get; set; }

        /// <summary>同款识别口径：exact（同款）| similar（相似款）。</summary>
        [SugarColumn(ColumnName = "match_type", Length = 32)]
        public string MatchType { get; set; }

        [SugarColumn(ColumnName = "is_selected")]
        public bool IsSelected { get; set; }

        [SugarColumn(ColumnName = "notes", Length = 512, IsNullable = true)]
        public string Notes { get; set; }

        [SugarColumn(ColumnName = "raw_json", Length = 4000, IsNullable = true)]
        public string RawJson { get; set; }

        [SugarColumn(ColumnName = "created_at")]
        public DateTime CreatedAt { get; set; }

        [SugarColumn(ColumnName = "updated_at")]
        public DateTime UpdatedAt { get; set; }
    }
}
