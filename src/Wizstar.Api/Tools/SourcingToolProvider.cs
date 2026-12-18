using System.Text.Json;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Tools;
using Wizstar.Api.Services;
using Wizstar.Contracts;

namespace Wizstar.Api.Tools;

/// <summary>
/// 批量 1688 寻源与毛利核算复合工具（Api-Sourcing.batch_source_and_margin）：
/// 委托 BatchSourcingService 在后端批量复用或调用 mcp-1688 采集货源、去重落库并计算毛利。
/// </summary>
public sealed class SourcingToolProvider(BatchSourcingService batchSourcingService) : IToolProvider
{
    public const string ApiServerId = "Api-Sourcing";
    public const string ToolName = "batch_source_and_margin";

    public string Kind => "api";

    private const string InputSchemaJson = """
    {
      "type": "object",
      "properties": {
        "candidateIds": {
          "type": "array",
          "items": { "type": "integer" },
          "description": "指定待寻源的候选商品 ID 列表；不传时按下方过滤条件自动筛选"
        },
        "taskId": { "type": "string", "description": "按任务单编号筛选" },
        "status": { "type": "string", "enum": ["pending", "shortlisted", "rejected", "promoted", "all"], "description": "按候选状态筛选" },
        "keyword": { "type": "string", "description": "关键词筛选（匹配 Title / ProductId / TaskId）" },
        "onlyWithoutSupplier": { "type": "boolean", "description": "按条件筛选时是否只选尚无供应商报价的候选，默认 true" },
        "limit": { "type": "integer", "description": "最多处理候选数，默认 20，范围 1..100" },
        "mode": { "type": "string", "enum": ["auto", "image", "keyword"], "description": "寻源模式：auto（有图优先以图搜款，失败或 0 结果回退关键词）、image、keyword，默认 auto" },
        "maxOffersPerCandidate": { "type": "integer", "description": "每个候选最多保存的 1688 报价数，默认 5，范围 1..20" },
        "forceRefresh": { "type": "boolean", "description": "是否强制重新抓取已存在报价的候选，默认 false（别名 refreshExisting）" },
        "refreshExisting": { "type": "boolean", "description": "forceRefresh 别名" },
        "concurrency": { "type": "integer", "description": "1688 并发调用上限，默认 2，范围 1..3" },
        "delayMs": { "type": "integer", "description": "每次 1688 请求前节流延迟（毫秒），默认 0，范围 0..10000" },
        "targetMarginRate": { "type": "number", "description": "目标毛利率覆盖值（默认 0.35）" },
        "fulfillmentShippingCents": { "type": "integer", "description": "尾程履约运费覆盖值（分，默认 350）" },
        "platformCommissionRate": { "type": "number", "description": "平台佣金率覆盖值（默认 0.05）" },
        "returnLossRate": { "type": "number", "description": "退货损耗率覆盖值（默认 0.08）" },
        "adRate": { "type": "number", "description": "广告投放占比覆盖值（默认 0.12）" },
        "targetRetailCents": { "type": "integer", "description": "目标零售价覆盖值（分，0 表示使用市场中位价或建议价）" },
        "format": { "type": "string", "enum": ["markdown", "tsv", "json"], "description": "输出格式，默认 markdown" }
      }
    }
    """;

    public ToolDescriptor Descriptor { get; } = new(
        ApiServerId,
        ToolName,
        "批量为候选商品执行 1688 以图/关键词寻源（支持复用已有报价、有界并发、去重落库与保留人工主选），并通过 SourcingPricingHelper 核算毛利与达标状态，返回紧凑汇总表。",
        InputSchemaJson,
        RiskLevels.Write);

    public IReadOnlyList<ToolDescriptor> ListTools() => [Descriptor];

    public Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(tool.Name, ToolName, StringComparison.Ordinal))
        {
            return Task.FromResult(new ToolEnvelope(
                false,
                null,
                new ToolUsageInfo("call", 1),
                new ToolErrorInfo(ErrorCodes.ValidationError, $"未知工具: {tool.ServerId}.{tool.Name}", false),
                new ToolServerInfo(ApiServerId, "1.0.0", "1.0", 0),
                context.TraceId,
                false));
        }

        return batchSourcingService.RunToolAsync(arguments, context, cancellationToken);
    }

    public Task<ToolEnvelope> RunAsync(JsonElement arguments, CancellationToken cancellationToken) =>
        batchSourcingService.RunToolAsync(
            arguments,
            new ToolContext("sourcing", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), false),
            cancellationToken);
}
