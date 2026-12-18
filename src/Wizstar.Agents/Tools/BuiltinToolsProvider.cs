using System.Text.Json;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Runtime;
using Wizstar.Contracts;

namespace Wizstar.Agents.Tools;

/// <summary>
/// 内置演示与协同工具供给器（ServerId=builtin）：
///   get_workspace_status   → read（工作台探活）
///   query_result           → read（超长结果暂存区检索）
///   search_tools/load_tools→ read（按需扩展工具目录检索与动态加载）
///   read_scratch_notes     → read（读取当前会话工作记忆便签）
///   save_scratch_note      → write（保存/按 key 更新会话工作记忆，支持 dry-run）
///   publish_announcement   → irreversible（强制挂起等人工审批）
/// </summary>
public sealed class BuiltinToolsProvider(
    ResultSpillStore? spillStore = null,
    WorkingMemoryStore? workingMemoryStore = null) : IToolProvider
{
    public const string ServerId = "builtin";
    public const string QueryResultToolName = "query_result";
    public const string SearchToolsToolName = "search_tools";
    public const string LoadToolsToolName = "load_tools";
    public const string ReadScratchNotesToolName = "read_scratch_notes";

    private readonly ResultSpillStore _spillStore = spillStore ?? ResultSpillStore.SharedFallback;
    private readonly WorkingMemoryStore _workingMemory = workingMemoryStore ?? WorkingMemoryStore.SharedFallback;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

    public string Version => "1.0.0";

    public string Kind => "builtin";

    public IReadOnlyList<ToolDescriptor> ListTools() =>
    [
        new(
            ServerId,
            "get_workspace_status",
            "查询工作台运行状态：启动时间、已存便签数、当前模式。",
            """{"type":"object","properties":{},"required":[]}""",
            RiskLevels.Read),
        new(
            ServerId,
            QueryResultToolName,
            "按关键词、过滤条件、排序与分页检索超长工具结果暂存区（通过 resultRef 访问，支持 json / markdown / tsv 输出）。",
            """{"type":"object","required":["ref"],"properties":{"ref":{"type":"string","description":"超长工具结果返回的 resultRef（例如 res_a1b2c3d4e5f6）"},"keyword":{"type":"string","description":"可选：按关键词大小写不敏感检索"},"filter":{"type":["string","object"],"description":"可选：过滤条件对象（如 {\"price\":{\"gte\":100}}）或表达式（如 \"price>=100 && status=ok\"）"},"sortBy":{"type":"string","description":"可选：排序字段名（支持点路径如 supplier.years）"},"sortDir":{"type":"string","enum":["asc","desc"],"description":"可选：排序方向，默认 asc"},"offset":{"type":"integer","description":"可选：分页偏移量，默认 0"},"limit":{"type":"integer","description":"可选：每页条数，默认 20，范围 1~200"},"format":{"type":"string","enum":["json","markdown","tsv"],"description":"可选：输出格式，默认 json；大批量浏览推荐 markdown 或 tsv"}}}""",
            RiskLevels.Read),
        new(
            ServerId,
            SearchToolsToolName,
            "按关键词、服务或分类检索当前 Agent 已授权的按需工具目录（返回 toolName、functionName、category、risk 与 loaded 状态）。",
            """{"type":"object","properties":{"query":{"type":"string","description":"可选：搜索关键词（如 freight、product、order、退款、运费模板）"},"serverId":{"type":"string","description":"可选：限定 MCP 服务 ID（如 mcp-weixin-shop）"},"category":{"type":"string","description":"可选：按分类过滤（如 wechat.product、wechat.delivery）"},"risk":{"type":"string","enum":["read","write","irreversible"],"description":"可选：按风险等级过滤"},"includeLoaded":{"type":"boolean","description":"可选：是否包含已加载的工具，默认 true"},"limit":{"type":"integer","description":"可选：最多返回条数，默认 15，范围 1~50"}},"required":[]}""",
            RiskLevels.Read),
        new(
            ServerId,
            LoadToolsToolName,
            "按需激活 1~10 个已授权的按需工具到当前对话工具列表，激活后可在下一轮直接调用对应 functionName。",
            """{"type":"object","required":["toolNames"],"properties":{"toolNames":{"type":"array","items":{"type":"string"},"description":"要加载的工具名列表（支持 serverId.toolName 或 raw toolName，单次最多 10 个）"}}}""",
            RiskLevels.Read),
        new(
            ServerId,
            "save_scratch_note",
            "保存或按 key 更新一条会话工作记忆便签（关键结论/选定类目 ID/待办约束可在历史折叠后保留；可逆写操作）。",
            """{"type":"object","required":["content"],"properties":{"content":{"type":"string","description":"便签正文（建议简明扼要保留关键 ID、结论或约束）"},"key":{"type":"string","description":"可选：记忆键名（如 chosen_category / cost_baseline），传入相同 key 将就地更新而非重复堆积"}}}""",
            RiskLevels.Write),
        new(
            ServerId,
            ReadScratchNotesToolName,
            "读取当前会话保存的工作记忆便签列表（支持按 key 过滤），在多轮工具折叠后快速找回已记录的关键结论。",
            """{"type":"object","properties":{"key":{"type":"string","description":"可选：按便签 key 精确或模糊过滤"}},"required":[]}""",
            RiskLevels.Read),
        new(
            ServerId,
            "publish_announcement",
            "发布公告（不可逆操作：对外可见，需要人工审批后才能真正执行）。",
            """{"type":"object","required":["title","body"],"properties":{"title":{"type":"string","description":"公告标题"},"body":{"type":"string","description":"公告正文"}}}""",
            RiskLevels.Irreversible)
    ];

    public async Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        ToolEnvelope envelope = tool.Name switch
        {
            "get_workspace_status" => GetWorkspaceStatus(context),
            QueryResultToolName => await QueryResultAsync(arguments, context, cancellationToken).ConfigureAwait(false),
            SearchToolsToolName => SearchTools(arguments, context),
            LoadToolsToolName => LoadTools(arguments, context),
            ReadScratchNotesToolName => ReadScratchNotes(arguments, context),
            "save_scratch_note" => SaveNote(arguments, context),
            "publish_announcement" => PublishAnnouncement(arguments, context),
            _ => Fail(ErrorCodes.ValidationError, $"内置工具不存在: {tool.Name}")
        };

        stopwatch.Stop();
        return envelope with { Server = new ToolServerInfo(ServerId, Version, "1.0", stopwatch.ElapsedMilliseconds) };
    }

    private ToolEnvelope GetWorkspaceStatus(ToolContext context)
    {
        var data = JsonSerializer.SerializeToElement(new
        {
            serverId = ServerId,
            uptimeSeconds = (long)(DateTimeOffset.Now - _startedAt).TotalSeconds,
            totalNotes = _workingMemory.TotalCount,
            conversationNotes = _workingMemory.List(context.ConversationId).Count,
            dryRun = context.DryRun
        });
        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private ToolEnvelope SaveNote(JsonElement arguments, ToolContext context)
    {
        var content = GetStringArg(arguments, "content");
        var key = GetStringArg(arguments, "key");
        if (string.IsNullOrWhiteSpace(content))
        {
            return Fail(ErrorCodes.ValidationError, "参数 content 不能为空；请提供需要跨轮记住的简明关键事实或约束。");
        }

        if (context.DryRun)
        {
            var preview = JsonSerializer.SerializeToElement(new
            {
                dryRun = true,
                key = string.IsNullOrWhiteSpace(key) ? "(auto)" : key.Trim(),
                wouldSave = content,
                message = "试运行：本次为 dry-run，便签未落盘"
            });
            return new ToolEnvelope(true, preview, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
        }

        var (note, conversationCount, globalCount, updatedExisting) = _workingMemory.SaveOrUpdate(
            context.ConversationId, context.AgentKey, content, key);
        var data = JsonSerializer.SerializeToElement(new
        {
            saved = true,
            updated = updatedExisting,
            key = note.Key,
            conversationNotes = conversationCount,
            totalNotes = globalCount
        });
        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private ToolEnvelope ReadScratchNotes(JsonElement arguments, ToolContext context)
    {
        var key = GetStringArg(arguments, "key");
        var notes = _workingMemory.List(context.ConversationId, key);
        var data = JsonSerializer.SerializeToElement(new
        {
            conversationId = context.ConversationId,
            count = notes.Count,
            notes = notes.Select(n => new
            {
                key = n.Key,
                content = n.Content,
                agentKey = n.AgentKey,
                updatedAt = n.UpdatedAt
            })
        }, ToolEnvelope.WireOptions);
        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private ToolEnvelope PublishAnnouncement(JsonElement arguments, ToolContext context)
    {
        var title = GetStringArg(arguments, "title");
        var body = GetStringArg(arguments, "body");
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(body))
        {
            return Fail(ErrorCodes.ValidationError, "参数 title / body 不能为空");
        }

        if (context.DryRun)
        {
            var preview = JsonSerializer.SerializeToElement(new
            {
                dryRun = true,
                wouldPublish = new { title, body },
                message = "试运行：公告未发布"
            });
            return new ToolEnvelope(true, preview, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
        }

        var published = JsonSerializer.SerializeToElement(new
        {
            published = true,
            announcementId = "ann-" + Guid.NewGuid().ToString("N")[..8],
            title
        });
        return new ToolEnvelope(true, published, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private async Task<ToolEnvelope> QueryResultAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var refId = GetStringArg(arguments, "ref") ?? GetStringArg(arguments, "resultRef");
        if (string.IsNullOrWhiteSpace(refId))
        {
            return Fail(ErrorCodes.ValidationError, "参数 ref 不能为空；请从超长工具返回信封的 resultRef 字段（如 res_xxx）取值传入。") with { TraceId = context.TraceId };
        }

        var keyword = GetStringArg(arguments, "keyword");
        JsonElement? filter = null;
        if (arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("filter", out var filterEl)
            && filterEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            filter = filterEl.Clone();
        }

        var sortBy = GetStringArg(arguments, "sortBy");
        var sortDir = GetStringArg(arguments, "sortDir") ?? "asc";
        var offset = GetIntArg(arguments, "offset", 0);
        var limit = GetIntArg(arguments, "limit", 20);
        var format = GetStringArg(arguments, "format") ?? "json";

        var result = await _spillStore.QueryAsync(
            new SpillQueryRequest(refId, keyword, filter, sortBy, sortDir, offset, limit, format),
            cancellationToken).ConfigureAwait(false);

        if (result.Status != SpillLookupStatus.Found)
        {
            return Fail(ErrorCodes.ValidationError,
                (result.ErrorMessage ?? $"未找到引用 {refId}") + "；若暂存已过期，请重新调用源工具获取最新数据。") with { TraceId = context.TraceId };
        }

        JsonElement data = result.Format is "markdown" or "tsv"
            ? JsonSerializer.SerializeToElement(new
            {
                resultRef = result.RefId,
                totalItems = result.TotalItems,
                totalMatched = result.TotalMatched,
                offset = result.Offset,
                limit = result.Limit,
                hasMore = result.HasMore,
                format = result.Format,
                columns = result.Columns,
                table = result.Table
            }, ToolEnvelope.WireOptions)
            : JsonSerializer.SerializeToElement(new
            {
                resultRef = result.RefId,
                totalItems = result.TotalItems,
                totalMatched = result.TotalMatched,
                offset = result.Offset,
                limit = result.Limit,
                hasMore = result.HasMore,
                format = result.Format,
                items = result.Items
            }, ToolEnvelope.WireOptions);

        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private static ToolEnvelope SearchTools(JsonElement arguments, ToolContext context)
    {
        var session = DeferredToolSession.Current;
        if (session is null)
        {
            return Fail(ErrorCodes.ValidationError, "当前会话未启用按需工具目录") with { TraceId = context.TraceId };
        }

        var query = GetStringArg(arguments, "query");
        var serverId = GetStringArg(arguments, "serverId");
        var category = GetStringArg(arguments, "category");
        var risk = GetStringArg(arguments, "risk");
        var includeLoaded = GetBoolArg(arguments, "includeLoaded", true);
        var limit = GetIntArg(arguments, "limit", 15);

        var result = session.Search(query, serverId, category, risk, includeLoaded, limit);
        var data = JsonSerializer.SerializeToElement(result, ToolEnvelope.WireOptions);
        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private static ToolEnvelope LoadTools(JsonElement arguments, ToolContext context)
    {
        var session = DeferredToolSession.Current;
        if (session is null)
        {
            return Fail(ErrorCodes.ValidationError, "当前会话未启用按需工具目录") with { TraceId = context.TraceId };
        }

        var names = GetStringArrayArg(arguments, "toolNames");
        if (names.Count == 0)
        {
            var single = GetStringArg(arguments, "toolName");
            if (!string.IsNullOrWhiteSpace(single))
            {
                names = [single];
            }
        }

        if (names.Count == 0)
        {
            return Fail(ErrorCodes.ValidationError, "参数 toolNames 不能为空") with { TraceId = context.TraceId };
        }

        var result = session.Activate(names);
        var data = JsonSerializer.SerializeToElement(result, ToolEnvelope.WireOptions);
        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private static bool GetBoolArg(JsonElement arguments, string name, bool fallback)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback
        };
    }

    private static List<string> GetStringArrayArg(JsonElement arguments, string name)
    {
        var list = new List<string>();
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            return list;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var text = (item.GetString() ?? string.Empty).Trim();
                    if (text.Length > 0)
                    {
                        list.Add(text);
                    }
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            var text = (value.GetString() ?? string.Empty).Trim();
            if (text.Length > 0)
            {
                list.Add(text);
            }
        }

        return list;
    }

    private static string? GetStringArg(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int GetIntArg(JsonElement arguments, string name, int fallback)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var num))
        {
            return num;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static ToolEnvelope Fail(int code, string message) => new(
        false,
        null,
        new ToolUsageInfo("call", 1),
        new ToolErrorInfo(code, message, ErrorCodes.IsRetryable(code)),
        null,
        string.Empty,
        false);
}
