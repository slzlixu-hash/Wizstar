using System.Text.Json;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Tools;
using Wizstar.Api.Services;
using Wizstar.Contracts;

namespace Wizstar.Api.Tools;

/// <summary>
/// Map-Reduce 批量 AI 初审复合工具（Api-Review.batch_ai_review）：
/// 委托 BatchAiReviewService 按 10 条/批并行调用 LLM 完成侵权初筛与卖点提炼，并持久化写回选品候选池。
/// </summary>
public sealed class ReviewToolProvider(BatchAiReviewService batchAiReviewService) : IToolProvider
{
    public const string ApiServerId = "Api-Review";
    public const string ToolName = "batch_ai_review";

    public string Kind => "api";

    private const string InputSchemaJson = """
    {
      "type": "object",
      "properties": {
        "candidateIds": {
          "type": "array",
          "items": { "type": "integer" },
          "description": "指定待初审的候选商品 ID 列表；不传时按下方过滤条件自动筛选"
        },
        "taskId": { "type": "string", "description": "按任务单编号筛选" },
        "status": { "type": "string", "enum": ["pending", "shortlisted", "rejected", "promoted", "all"], "description": "按候选状态筛选" },
        "keyword": { "type": "string", "description": "关键词筛选（匹配 Title / ProductId / TaskId）" },
        "onlyUnreviewed": { "type": "boolean", "description": "按条件筛选时是否只处理未完成 AI 初审（pending/null/failed）的候选，默认 true" },
        "forceRefresh": { "type": "boolean", "description": "是否强制重审已有结果的候选，默认 false" },
        "limit": { "type": "integer", "description": "最多处理候选数，默认 50，范围 1..200" },
        "batchSize": { "type": "integer", "description": "每批并发分片大小，默认 10，范围 1..20" },
        "concurrency": { "type": "integer", "description": "LLM 并发批次数上限，默认 3，范围 1..5" },
        "agentKey": { "type": "string", "description": "用于解析模型配置的 Agent Key，默认 scout" },
        "format": { "type": "string", "enum": ["markdown", "tsv", "json"], "description": "输出格式，默认 markdown" }
      }
    }
    """;

    public ToolDescriptor Descriptor { get; } = new(
        ApiServerId,
        ToolName,
        "按 Map-Reduce 批处理模式（默认 10 条/批、有界并发）对候选商品执行 AI 侵权初筛与卖点提炼并持久化落库，返回汇总统计与紧凑表格或 JSON。",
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

        return batchAiReviewService.RunToolAsync(arguments, context, cancellationToken);
    }

    public Task<ToolEnvelope> RunAsync(JsonElement arguments, CancellationToken cancellationToken) =>
        batchAiReviewService.RunToolAsync(
            arguments,
            new ToolContext("scout", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), false),
            cancellationToken);
}
