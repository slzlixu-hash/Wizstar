using SqlSugar;
using Wizstar.Data.Entities;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Data;

/// <summary>
/// SqlSugar 接入：本地 MySQL Wizstar 库，CodeFirst。
/// 启动时调用 <see cref="Initialize"/>：库不存在则创建，然后按实体同步表结构。
/// </summary>
public static class DbInitializer
{
    private static readonly Type[] EntityTypes =
    [
        typeof(AgentSessionRecord),
        typeof(ApprovalRecord),
        typeof(OperationRecord),
        // 统一审计轨迹（轨迹日志界面）
        typeof(AuditLogRecord),
        typeof(LlmAgentBindingRecord),
        // 登录账号表（sys_user）：首次启动由 AuthService 种子写入默认管理员
        typeof(SysUser),
        // 商品立项主表：工作流字段（pipeline_id/current_stage/stage_status/stage_note）靠这里补列
        typeof(SkuProject),
        // 选品候选池（漏斗顶部）：与 sku_project 严格分层，正式上架才写主表
        typeof(SelectionCandidate),
        // 候选池供应商报价对比（1688/自有工厂/多平台寻源）与全网在售价分析样本
        typeof(CandidateSupplierQuote),
        typeof(CandidateMarketPrice),
        // 长期规则：tags / expires_at / hit_count / sample_count / sync_agent_keys 等自学习字段靠这里补列
        typeof(AgentMemory),
        // 本地知识库：enabled 启停字段靠这里补列
        typeof(AgentKnowledgeItem),
        // 业务矩阵、货源/素材/规格/刊登/审计、选品批次、MCP 绑定与审计
        typeof(StoreInstance),
        typeof(StoreDailyQuota),
        typeof(SkuSourcing),
        typeof(SkuMedia),
        typeof(SkuVariant),
        typeof(SkuChannelListing),
        typeof(SkuPipelineAudit),
        typeof(SelectionBatch),
        typeof(McpServerBinding),
        typeof(McpCallAudit),
    ];

    /// <summary>向测试与诊断暴露当前注册的全部 CodeFirst 实体类型。</summary>
    public static IReadOnlyList<Type> RegisteredEntityTypes => EntityTypes;

    /// <summary>用默认连接串直接初始化（供命令行 / 测试使用）。</summary>
    public static void Initialize(string connectionString, Action<string>? log = null)
    {
        using var db = CreateClient(connectionString);
        // 库不存在则创建（CREATE DATABASE IF NOT EXISTS Wizstar ... utf8mb4）
        db.DbMaintenance.CreateDatabase();
        // 按实体建表 / 补列（只增不改：已存在列不会删除或改类型）
        db.CodeFirst.InitTables(EntityTypes);
        // 既有库由 DbFirst 建表：后加的列会被补成 NOT NULL（无默认值），插入商品会失败。
        // CodeFirst 不会放宽已存在列，这里做一次幂等归一（仅当列存在且 NOT NULL 时 ALTER）。
        NormalizeNullableColumns(db, "sku_project",
            "pipeline_id", "current_stage", "stage_status", "stage_note",
            "selected_stages_json", "parent_project_no", "task_params_json", "task_prompt");
        // 记忆表由 DbFirst 建表：自学习候选需要 verified_by/verified_at/source_ref 可空
        NormalizeNullableColumns(db, "agent_memory",
            "verified_by", "verified_at", "source_ref", "tags", "expires_at",
            "hit_count", "sample_count", "sync_agent_keys");
        NormalizeNullableColumns(db, "sys_user", "avatar");
        NormalizeNullableColumns(db, "selection_candidate",
            "image_url", "rank_types", "metrics_json", "reject_reason",
            "ai_review_status", "infringe_risk_level", "infringe_reason",
            "selling_points_json", "ai_summary", "ai_reviewed_at");
        NormalizeNullableColumns(db, "store_instance",
            "app_secret_cipher", "browser_env_id", "settings_json", "last_sync_at");
        NormalizeNullableColumns(db, "sku_sourcing",
            "supplier_shop_url", "supplier_offer_url", "factory_score", "dispatch_address", "raw_payload_json");
        NormalizeNullableColumns(db, "sku_media",
            "thumbnail_url", "width", "height", "duration_sec");
        NormalizeNullableColumns(db, "sku_variant",
            "sku_code", "source_sku_id", "spec_image_url");
        NormalizeNullableColumns(db, "sku_channel_listing",
            "online_product_id", "channel_category_id", "channel_title", "online_price",
            "audit_reject_reason", "published_at", "last_sync_at");
        NormalizeNullableColumns(db, "sku_pipeline_audit",
            "operator", "notes", "elapsed_ms");
        NormalizeNullableColumns(db, "selection_batch",
            "target_category", "created_by");
        NormalizeNullableColumns(db, "mcp_server_binding",
            "description", "endpoint", "api_key_cipher", "authorized_agents_json",
            "tools_json", "last_connected_at", "last_connect_error");
        NormalizeNullableColumns(db, "mcp_call_audit",
            "project_id", "args_json", "approved_by", "approved_at",
            "response_envelope_json", "elapsed_ms");
        log?.Invoke($"SqlSugar CodeFirst 完成：{string.Join(", ", EntityTypes.Select(t => t.Name))}");
    }

    /// <summary>把指定表的列放宽为可空（幂等；仅处理确实存在且 NOT NULL 的列）。</summary>
    private static void NormalizeNullableColumns(SqlSugarClient db, string table, params string[] columns)
    {
        try
        {
            var list = string.Join(",", columns.Select(c => "'" + c.Replace("'", "''") + "'"));
            var existing = db.Ado.SqlQuery<ColumnState>(
                $"SELECT COLUMN_NAME AS COLUMN_NAME, IS_NULLABLE AS IS_NULLABLE FROM information_schema.COLUMNS " +
                $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}' AND COLUMN_NAME IN ({list})");

            foreach (var column in existing.Where(c => !string.Equals(c.IS_NULLABLE, "YES", StringComparison.OrdinalIgnoreCase)))
            {
                var def = ColumnDefinitions.GetValueOrDefault(column.COLUMN_NAME, "VARCHAR(255)");
                db.Ado.ExecuteCommand(
                    $"ALTER TABLE `{table}` MODIFY COLUMN `{column.COLUMN_NAME}` {def} NULL DEFAULT NULL");
            }
        }
        catch (Exception)
        {
            // 归一失败不阻塞启动：实体侧已声明可空，新库不受影响；旧库会在插入时暴露真实错误
        }
    }

    /// <summary>工作流列的 DDL 类型（与实体 Length 保持一致）。</summary>
    private static readonly Dictionary<string, string> ColumnDefinitions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pipeline_id"] = "VARCHAR(64)",
        ["current_stage"] = "VARCHAR(64)",
        ["stage_status"] = "VARCHAR(32)",
        ["stage_note"] = "VARCHAR(512)",
        ["selected_stages_json"] = "VARCHAR(1024)",
        ["parent_project_no"] = "VARCHAR(64)",
        ["task_params_json"] = "VARCHAR(2000)",
        ["task_prompt"] = "VARCHAR(1000)",
        ["verified_by"] = "VARCHAR(255)",
        ["verified_at"] = "DATETIME",
        ["source_ref"] = "VARCHAR(255)",
        ["tags"] = "VARCHAR(256)",
        ["expires_at"] = "DATETIME",
        ["hit_count"] = "INT",
        ["sample_count"] = "INT",
        ["sync_agent_keys"] = "VARCHAR(256)",
        ["avatar"] = "MEDIUMTEXT",
        // selection_candidate 可空列及 M1 AI 初审列
        ["image_url"] = "VARCHAR(1024)",
        ["rank_types"] = "VARCHAR(512)",
        ["metrics_json"] = "VARCHAR(4000)",
        ["reject_reason"] = "VARCHAR(128)",
        ["ai_review_status"] = "VARCHAR(32)",
        ["infringe_risk_level"] = "VARCHAR(32)",
        ["infringe_reason"] = "VARCHAR(512)",
        ["selling_points_json"] = "VARCHAR(2000)",
        ["ai_summary"] = "VARCHAR(1000)",
        ["ai_reviewed_at"] = "DATETIME",
        // store_instance
        ["app_secret_cipher"] = "VARBINARY(512)",
        ["browser_env_id"] = "VARCHAR(64)",
        ["settings_json"] = "JSON",
        ["last_sync_at"] = "DATETIME",
        // sku_sourcing
        ["supplier_shop_url"] = "VARCHAR(512)",
        ["supplier_offer_url"] = "VARCHAR(512)",
        ["factory_score"] = "DECIMAL(3,2)",
        ["dispatch_address"] = "VARCHAR(128)",
        ["raw_payload_json"] = "JSON",
        // sku_media
        ["thumbnail_url"] = "VARCHAR(512)",
        ["width"] = "INT",
        ["height"] = "INT",
        ["duration_sec"] = "INT",
        // sku_variant
        ["sku_code"] = "VARCHAR(64)",
        ["source_sku_id"] = "VARCHAR(64)",
        ["spec_image_url"] = "VARCHAR(512)",
        // sku_channel_listing
        ["online_product_id"] = "VARCHAR(128)",
        ["channel_category_id"] = "VARCHAR(64)",
        ["channel_title"] = "VARCHAR(255)",
        ["online_price"] = "DECIMAL(10,2)",
        ["audit_reject_reason"] = "VARCHAR(255)",
        ["published_at"] = "DATETIME",
        // sku_pipeline_audit
        ["operator"] = "VARCHAR(64)",
        ["notes"] = "VARCHAR(512)",
        ["elapsed_ms"] = "INT",
        // selection_batch
        ["target_category"] = "VARCHAR(64)",
        ["created_by"] = "VARCHAR(64)",
        // mcp_server_binding
        ["description"] = "VARCHAR(255)",
        ["endpoint"] = "VARCHAR(255)",
        ["api_key_cipher"] = "VARBINARY(512)",
        ["authorized_agents_json"] = "JSON",
        ["tools_json"] = "LONGTEXT",
        ["last_connected_at"] = "DATETIME",
        ["last_connect_error"] = "VARCHAR(512)",
        // mcp_call_audit
        ["project_id"] = "BIGINT",
        ["args_json"] = "JSON",
        ["approved_by"] = "VARCHAR(64)",
        ["approved_at"] = "DATETIME",
        ["response_envelope_json"] = "LONGTEXT",
    };

    /// <summary>information_schema 查询结果。</summary>
    private sealed class ColumnState
    {
        public string COLUMN_NAME { get; set; } = string.Empty;

        public string IS_NULLABLE { get; set; } = string.Empty;
    }

    /// <summary>标准连接配置（MySQL，自动关闭连接）。</summary>
    private static ConnectionConfig BuildConfig(string connectionString) => new()
    {
        ConnectionString = connectionString,
        DbType = DbType.MySql,
        IsAutoCloseConnection = true,
        InitKeyType = InitKeyType.Attribute,
    };

    /// <summary>构建标准 SqlSugar 客户端（供命令行 / 一次性初始化使用）。</summary>
    public static SqlSugarClient CreateClient(string connectionString) =>
        new SqlSugarClient(BuildConfig(connectionString));

    /// <summary>
    /// 构建线程安全客户端：注册成 Singleton 供多个 HTTP 请求共享时必须用 SqlSugarScope，
    /// 否则并发查询会抛 "This MySqlConnection is already in use"（A2 并行预取实测踩到）。
    /// </summary>
    public static ISqlSugarClient CreateScopeClient(string connectionString) =>
        new SqlSugarScope(BuildConfig(connectionString));
}
