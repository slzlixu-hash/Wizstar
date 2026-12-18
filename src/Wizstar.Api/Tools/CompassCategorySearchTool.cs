using System.Diagnostics;
using System.Text.Json;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Api.Tools;

/// <summary>
/// 抖店罗盘实时类目模糊搜索复合工具（Api-CompassCategory.search_compass_categories）：
/// 在后端遍历实时全量类目树，只返回精简 Top 候选与完整路径，避免 24 万字类目树被 8000 字截断。
/// </summary>
public sealed class CompassCategorySearchTool(CompassCategoryService categoryService) : IToolProvider
{
    public const string ServerId = "Api-CompassCategory";
    public const string ToolName = "search_compass_categories";

    public string Kind => "api";

    private const string InputSchemaJson = """
    {
      "type": "object",
      "properties": {
        "keyword": {
          "type": "string",
          "description": "运营提供的类目或品类关键词（如：宠物衣服、防晒衣、猫咪零食）"
        },
        "limit": {
          "type": "integer",
          "description": "最多返回的候选条数，默认 12，范围 1~25"
        },
        "forceRefresh": {
          "type": "boolean",
          "description": "是否要求探针强制刷新店铺最新类目，默认 false"
        }
      },
      "required": ["keyword"]
    }
    """;

    public ToolDescriptor Descriptor { get; } = new(
        ServerId,
        ToolName,
        "按关键词实时检索抖店罗盘最新行业类目树（支持中文同义词如 衣服↔服装），返回带完整层级路径与 categoryId 的 Top 候选清单及是否需操作者确认。替代直接拉取 24 万字全量类目。",
        InputSchemaJson,
        RiskLevels.Read);

    public IReadOnlyList<ToolDescriptor> ListTools() => [Descriptor];

    public async Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var keyword = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("keyword", out var kwNode)
            && kwNode.ValueKind == JsonValueKind.String
                ? kwNode.GetString()?.Trim() ?? string.Empty
                : string.Empty;

        var limit = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("limit", out var limNode)
            && limNode.ValueKind == JsonValueKind.Number
            && limNode.TryGetInt32(out var limVal)
                ? Math.Clamp(limVal, 1, 25)
                : 12;

        var forceRefresh = arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("forceRefresh", out var frNode)
            && frNode.ValueKind == JsonValueKind.True;

        if (keyword.Length == 0)
        {
            sw.Stop();
            return Fail(ErrorCodes.ValidationError, "参数 keyword 不能为空；请传入简短中文类目词（如 女装、宠物服装），严禁转调全量 get_compass_categories。", context.TraceId, sw.ElapsedMilliseconds);
        }

        try
        {
            var result = await categoryService.SearchAsync(keyword, limit, forceRefresh, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            var data = JsonSerializer.SerializeToElement(new
            {
                keyword = result.Keyword,
                totalCategories = result.TotalCategories,
                matchedCount = result.MatchedCount,
                exactLeafMatch = result.ExactLeafMatch,
                requiresOperatorConfirmation = result.RequiresOperatorConfirmation,
                instruction = result.Matches.Count == 0
                    ? "未在当前店铺罗盘类目中检索到匹配项，请向操作者确认换词或手动核实类目。"
                    : result.RequiresOperatorConfirmation
                        ? "请向操作者列出下方候选类目（含序号、完整路径、categoryId 与父/叶子属性），请操作者拍板确认后再执行抓榜。"
                        : "唯一精确匹配，可直接执行抓榜。",
                matches = result.Matches.Select(m => new
                {
                    categoryId = m.CategoryId,
                    name = m.Name,
                    path = m.Path,
                    isLeaf = m.IsLeaf,
                    nodeType = m.IsLeaf ? "叶子" : "父级(含下级)",
                    childCount = m.ChildCount,
                    sampleChildren = m.SampleChildren,
                }).ToList(),
            });
            return new ToolEnvelope(
                true, data, new ToolUsageInfo("call", 1), null,
                new ToolServerInfo(ServerId, "1.0.0", "1.0", sw.ElapsedMilliseconds),
                context.TraceId, false);
        }
        catch (ApiException ex)
        {
            sw.Stop();
            return Fail(ErrorCodes.NetworkError, ex.Message, context.TraceId, sw.ElapsedMilliseconds);
        }
    }

    private static ToolEnvelope Fail(int code, string message, string traceId, long elapsedMs) => new(
        false, null, new ToolUsageInfo("call", 1),
        new ToolErrorInfo(code, message, code == ErrorCodes.NetworkError),
        new ToolServerInfo(ServerId, "1.0.0", "1.0", elapsedMs),
        traceId, false);
}
