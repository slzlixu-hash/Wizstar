#nullable disable
using System;
using SqlSugar;

namespace Wizstar.Data.Entities.Business
{
    /// <summary>
    /// 选品候选池（漏斗顶部）：Scout 从抖音罗盘 / 聚水潭 / URL 抓回来的原始商品。
    ///
    /// 与 sku_project（正式商品主表）严格分层：
    ///  - 候选池可堆积几十万条淘汰数据，带 reject_reason 可追溯；
    ///  - 只有正式上架时才写入 sku_project，本表不承担 SKU 编号、素材、刊登记录。
    ///
    /// 去重口径：抓取时按 productId 去同批重复，再按 title_norm 查本表 + sku_project.title，
    /// 命中即不入库、不展示（榜单接口整页返回，无法按单商品跳过请求）。
    /// </summary>
    [SugarTable("selection_candidate")]
    public partial class SelectionCandidate
    {
        [SugarColumn(IsPrimaryKey = true, IsIdentity = true, ColumnName = "id")]
        public long Id { get; set; }

        /// <summary>关联 sku_project.project_no（个人任务 / 指派任务的任务单编号）。</summary>
        [SugarColumn(ColumnName = "task_id", Length = 64)]
        public string TaskId { get; set; }

        /// <summary>采集来源：mcp-douyin-compass | mcp-jst | url。</summary>
        [SugarColumn(ColumnName = "source_server", Length = 64)]
        public string SourceServer { get; set; }

        /// <summary>平台侧商品 id（同批去重键）。</summary>
        [SugarColumn(ColumnName = "product_id", Length = 128)]
        public string ProductId { get; set; }

        /// <summary>原始标题（真实数据，不改写）。</summary>
        [SugarColumn(ColumnName = "title", Length = 512)]
        public string Title { get; set; }

        /// <summary>归一化标题：NFKC + 全角转半角 + 去空白标点 + 小写；跨表查重键。</summary>
        [SugarColumn(ColumnName = "title_norm", Length = 512)]
        public string TitleNorm { get; set; }

        [SugarColumn(ColumnName = "image_url", Length = 1024, IsNullable = true)]
        public string ImageUrl { get; set; }

        [SugarColumn(ColumnName = "price_min_cents")]
        public int PriceMinCents { get; set; }

        [SugarColumn(ColumnName = "price_suggested_cents")]
        public int PriceSuggestedCents { get; set; }

        [SugarColumn(ColumnName = "price_max_cents")]
        public int PriceMaxCents { get; set; }

        /// <summary>上榜榜单 ruleId 列表（逗号拼接），保留溯源。</summary>
        [SugarColumn(ColumnName = "rank_types", Length = 512, IsNullable = true)]
        public string RankTypes { get; set; }

        /// <summary>最好名次（越小越好）。</summary>
        [SugarColumn(ColumnName = "best_rank")]
        public int BestRank { get; set; }

        /// <summary>上榜次数。</summary>
        [SugarColumn(ColumnName = "hit_count")]
        public int HitCount { get; set; }

        /// <summary>各榜原始指标 JSON（区间中值等），不丢字段。</summary>
        [SugarColumn(ColumnName = "metrics_json", Length = 4000, IsNullable = true)]
        public string MetricsJson { get; set; }

        /// <summary>指标折算列：销售额中值（分），供列表筛选/排序（避免 JSON 函数慢查）。</summary>
        [SugarColumn(ColumnName = "pay_amount_cents")]
        public long PayAmountCents { get; set; }

        /// <summary>指标折算列：点击量中值。</summary>
        [SugarColumn(ColumnName = "clicks")]
        public long Clicks { get; set; }

        /// <summary>指标折算列：销量中值。</summary>
        [SugarColumn(ColumnName = "orders")]
        public long Orders { get; set; }

        /// <summary>指标折算列：点击支付转化率中值（0~1）。</summary>
        [SugarColumn(ColumnName = "pay_rate")]
        public double PayRate { get; set; }

        /// <summary>pending（待评估）| rejected（已淘汰）| promoted（已上架，仅正式上架流程写入）。</summary>
        [SugarColumn(ColumnName = "status", Length = 32)]
        public string Status { get; set; }

        /// <summary>淘汰原因：毛利不足 | 退货率高 | 同质化 | 重复 | 人工淘汰。</summary>
        [SugarColumn(ColumnName = "reject_reason", Length = 128, IsNullable = true)]
        public string RejectReason { get; set; }

        /// <summary>AI 初审状态：pending | passed | flagged | rejected | failed（null 视为 pending）。</summary>
        [SugarColumn(ColumnName = "ai_review_status", Length = 32, IsNullable = true)]
        public string AiReviewStatus { get; set; }

        /// <summary>AI 判定的侵权风险等级：none | low | medium | high。</summary>
        [SugarColumn(ColumnName = "infringe_risk_level", Length = 32, IsNullable = true)]
        public string InfringeRiskLevel { get; set; }

        /// <summary>AI 侵权风险判定依据（品牌词、外观专利、禁限售说明等）。</summary>
        [SugarColumn(ColumnName = "infringe_reason", Length = 512, IsNullable = true)]
        public string InfringeReason { get; set; }

        /// <summary>AI 提炼核心卖点 JSON 数组字符串。</summary>
        [SugarColumn(ColumnName = "selling_points_json", Length = 2000, IsNullable = true)]
        public string SellingPointsJson { get; set; }

        /// <summary>AI 初审一句话总结。</summary>
        [SugarColumn(ColumnName = "ai_summary", Length = 1000, IsNullable = true)]
        public string AiSummary { get; set; }

        /// <summary>最近一次 AI 初审完成时间。</summary>
        [SugarColumn(ColumnName = "ai_reviewed_at", IsNullable = true)]
        public DateTime? AiReviewedAt { get; set; }

        [SugarColumn(ColumnName = "created_at")]
        public DateTime CreatedAt { get; set; }

        [SugarColumn(ColumnName = "updated_at")]
        public DateTime UpdatedAt { get; set; }
    }
}
