using System.Text.Json;
using Microsoft.Extensions.AI;
using Wizstar.Contracts;

namespace Wizstar.Agents.Tools;

/// <summary>
/// 把一个 ToolDescriptor 包装成 MAF 的 <see cref="AIFunction"/>。
///
/// 这一层是工具执行的唯一入口：模型的每次 tool_call 都经由
/// <see cref="Runtime.ToolInvoker"/>（风险分级 → 幂等账本 → HITL 审批 → Provider 执行），
/// 因此治理机制天然生效，不存在「自动循环绕过审批」的旁路。
///
/// 口径：
///  - 参数：模型给的 arguments 原样转 JSON 交给工具层，不做二次校验（工具自己按 inputSchema 报错）；
///  - 结果：超过可配置阈值（默认 16,000 字符）时写入 <see cref="ResultSpillStore"/>，
///    按 JSON 数组元素边界截断并返回紧凑信封（resultRef / totalChars / totalItems / truncatedAtArrayBoundary / ttlSeconds / summary / preview）；
///  - 失败：一律作为合法 tool 结果回给模型（而不是抛断整个循环），模型可换参重试或换路。
/// </summary>
public sealed class WizstarToolFunction : AIFunction
{
    public const int DefaultMaxResultChars = 16000;
    private const int MaxPreviewItems = 25;

    private readonly Func<JsonElement, CancellationToken, Task<string>> _invoke;
    private readonly int _maxResultChars;
    private readonly ResultSpillStore? _spillStore;
    private readonly bool _disableSpill;

    public WizstarToolFunction(
        string name,
        string description,
        string? inputSchemaJson,
        Func<JsonElement, CancellationToken, Task<string>> invoke)
        : this(name, description, inputSchemaJson, invoke, DefaultMaxResultChars, null, false)
    {
    }

    public WizstarToolFunction(
        string name,
        string description,
        string? inputSchemaJson,
        Func<JsonElement, CancellationToken, Task<string>> invoke,
        int maxResultChars = DefaultMaxResultChars,
        ResultSpillStore? spillStore = null,
        bool disableSpill = false)
    {
        Name = name;
        Description = string.IsNullOrWhiteSpace(description) ? name : description;
        _invoke = invoke;
        _maxResultChars = maxResultChars > 0 ? maxResultChars : DefaultMaxResultChars;
        _spillStore = spillStore;
        _disableSpill = disableSpill;
        Schema = Governance.ToolSchemaUtil.ParseSchema(inputSchemaJson);
    }

    /// <summary>模型看到的函数名（已按 OpenAI 约束清洗，见 ToolRegistry.ModelFunctionName）。</summary>
    public override string Name { get; }

    public override string Description { get; }

    public override JsonElement JsonSchema => Schema;

    private JsonElement Schema { get; }

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        JsonElement payload;
        try
        {
            var json = JsonSerializer.Serialize(
                arguments.ToDictionary(pair => pair.Key, pair => pair.Value));
            using var document = JsonDocument.Parse(json);
            payload = document.RootElement.Clone();
        }
        catch (Exception ex)
        {
            return EnvelopeJson.Fail(ErrorCodes.ValidationError,
                $"参数无法序列化：{ex.Message}。请严格对照工具参数 Schema 传入 JSON 对象（避免未定义字段或类型不匹配）。");
        }

        try
        {
            var result = await _invoke(payload, cancellationToken).ConfigureAwait(false);
            if (result.Length <= _maxResultChars)
            {
                return result;
            }

            if (_disableSpill || IsQueryResultFunction(Name))
            {
                return CapWithoutSpill(result, _maxResultChars);
            }

            var store = _spillStore ?? ResultSpillStore.SharedFallback;
            var entry = await store.SpillAsync(Name, result, cancellationToken: cancellationToken).ConfigureAwait(false);
            return BuildSpillEnvelope(entry, _maxResultChars);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient / 工具层超时会抛 OperationCanceledException——
            // 这不是用户主动取消，必须转成合法 tool 结果，否则会打断整条对话
            return EnvelopeJson.Fail(ErrorCodes.NetworkError,
                $"工具 {Name} 调用超时或连接中断；若为只读查询可稍后重试，写操作请先核实结果勿盲目重复提交。",
                retryable: true);
        }
        catch (OperationCanceledException)
        {
            throw; // 真实的用户/宿主取消，按原语义中断
        }
        catch (Exception ex)
        {
            return EnvelopeJson.Fail(ErrorCodes.InternalError, ex.Message);
        }
    }

    private static bool IsQueryResultFunction(string name) =>
        string.Equals(name, "builtin__query_result", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "builtin.query_result", StringComparison.OrdinalIgnoreCase);

    internal static string BuildSpillEnvelope(SpillEntry entry, int maxResultChars)
    {
        var hint = $"完整结果已暂存，请调用 builtin__query_result(ref=\"{entry.RefId}\", ...) 按关键词、过滤、排序或分页查询。";

        if (entry.Items.Count > 0)
        {
            var includeMeta = entry.SummaryMetadata.Count > 0;
            var includeHint = true;

            // 确保空预览基础信封能放进预算
            var baseJson = SerializeArraySpillEnvelope(entry, [], includeMeta, includeHint, hint);
            if (baseJson.Length > maxResultChars && includeMeta)
            {
                includeMeta = false;
                baseJson = SerializeArraySpillEnvelope(entry, [], includeMeta, includeHint, hint);
            }
            if (baseJson.Length > maxResultChars && includeHint)
            {
                includeHint = false;
                baseJson = SerializeArraySpillEnvelope(entry, [], includeMeta, includeHint, hint);
            }

            var preview = new List<JsonElement>();
            var remainingBudget = Math.Max(0, maxResultChars - baseJson.Length - 16);
            var used = 0;
            var cap = Math.Min(entry.Items.Count, MaxPreviewItems);

            for (var i = 0; i < cap; i++)
            {
                var itemJson = JsonSerializer.Serialize(entry.Items[i], ToolEnvelope.WireOptions);
                var cost = itemJson.Length + (preview.Count > 0 ? 1 : 0);
                if (used + cost > remainingBudget)
                {
                    break; // 严格在 JSON 数组元素边界停止，绝不切碎对象
                }

                preview.Add(entry.Items[i]);
                used += cost;
            }

            var finalJson = SerializeArraySpillEnvelope(entry, preview, includeMeta, includeHint, hint);
            while (finalJson.Length > maxResultChars && preview.Count > 0)
            {
                preview.RemoveAt(preview.Count - 1);
                finalJson = SerializeArraySpillEnvelope(entry, preview, includeMeta, includeHint, hint);
            }

            return finalJson;
        }

        // 无数组条目（大文本或单一超大 JSON 对象）：安全截取字符串预览并确保整体为合法 JSON
        var includeTextMeta = entry.SummaryMetadata.Count > 0;
        var includeTextHint = true;
        var emptyTextBase = SerializeTextSpillEnvelope(entry, string.Empty, includeTextMeta, includeTextHint, hint);
        if (emptyTextBase.Length > maxResultChars && includeTextMeta)
        {
            includeTextMeta = false;
            emptyTextBase = SerializeTextSpillEnvelope(entry, string.Empty, includeTextMeta, includeTextHint, hint);
        }
        if (emptyTextBase.Length > maxResultChars && includeTextHint)
        {
            includeTextHint = false;
            emptyTextBase = SerializeTextSpillEnvelope(entry, string.Empty, includeTextMeta, includeTextHint, hint);
        }

        var availableForText = Math.Max(0, maxResultChars - emptyTextBase.Length);
        if (availableForText <= 2)
        {
            return emptyTextBase;
        }

        // 用二分查找确定最大可放进 JSON 信封的原始字符前缀长度（处理转义膨胀）
        var raw = entry.RawContent;
        var low = 0;
        var high = Math.Min(raw.Length, availableForText);
        var bestJson = emptyTextBase;

        while (low <= high)
        {
            var mid = (low + high) / 2;
            var excerpt = mid == 0
                ? string.Empty
                : (mid < raw.Length ? raw[..mid] + "…" : raw[..mid]);
            var candidate = SerializeTextSpillEnvelope(entry, excerpt, includeTextMeta, includeTextHint, hint);
            if (candidate.Length <= maxResultChars)
            {
                bestJson = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return bestJson;
    }

    private static string SerializeArraySpillEnvelope(
        SpillEntry entry,
        List<JsonElement> preview,
        bool includeMeta,
        bool includeHint,
        string hint)
    {
        var summary = BuildSummaryDictionary(entry, preview.Count, includeMeta, includeHint ? hint : null);
        var envelope = new
        {
            resultRef = entry.RefId,
            totalChars = entry.TotalChars,
            totalItems = entry.TotalItems,
            truncatedAtArrayBoundary = true,
            ttlSeconds = entry.TtlSeconds,
            summary,
            preview
        };
        return JsonSerializer.Serialize(envelope, ToolEnvelope.WireOptions);
    }

    private static string SerializeTextSpillEnvelope(
        SpillEntry entry,
        string preview,
        bool includeMeta,
        bool includeHint,
        string hint)
    {
        var summary = BuildSummaryDictionary(entry, 0, includeMeta, includeHint ? hint : null);
        var envelope = new
        {
            resultRef = entry.RefId,
            totalChars = entry.TotalChars,
            totalItems = 0,
            truncatedAtArrayBoundary = false,
            ttlSeconds = entry.TtlSeconds,
            summary,
            preview
        };
        return JsonSerializer.Serialize(envelope, ToolEnvelope.WireOptions);
    }

    private static Dictionary<string, object?> BuildSummaryDictionary(
        SpillEntry entry,
        int previewCount,
        bool includeMeta,
        string? hint)
    {
        var summary = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["toolName"] = entry.ToolName
        };
        if (!string.IsNullOrEmpty(entry.ItemsKey))
        {
            summary["itemsKey"] = entry.ItemsKey;
        }
        if (entry.Items.Count > 0)
        {
            summary["previewCount"] = previewCount;
        }
        if (entry.EnvelopeSuccess.HasValue)
        {
            summary["envelopeSuccess"] = entry.EnvelopeSuccess.Value;
        }
        if (includeMeta && entry.SummaryMetadata.Count > 0)
        {
            summary["metadata"] = entry.SummaryMetadata;
        }
        if (!string.IsNullOrEmpty(hint))
        {
            summary["hint"] = hint;
        }
        return summary;
    }

    /// <summary>
    /// 防止 builtin__query_result 自身超长时递归暂存：仅按 JSON 数组边界收缩或安全截断。
    /// </summary>
    internal static string CapWithoutSpill(string result, int maxResultChars)
    {
        try
        {
            using var doc = JsonDocument.Parse(result);
            var root = doc.RootElement;

            // 如果是 ToolEnvelope 且 data 含 items 数组，则从尾部收缩 items 并标注 hasMore=true
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("success", out var successProp)
                && root.TryGetProperty("data", out var dataProp)
                && dataProp.ValueKind == JsonValueKind.Object
                && dataProp.TryGetProperty("items", out var itemsProp)
                && itemsProp.ValueKind == JsonValueKind.Array)
            {
                var items = itemsProp.EnumerateArray().Select(x => x.Clone()).ToList();
                var env = ToolEnvelope.FromJson(result);
                if (env is not null)
                {
                    var count = items.Count;
                    while (count >= 0)
                    {
                        var sliced = items.Take(count).ToList();
                        var newData = RebuildObjectWithItems(dataProp, sliced, truncated: true);
                        var candidate = (env with { Data = newData }).ToJson();
                        if (candidate.Length <= maxResultChars || count == 0)
                        {
                            if (candidate.Length <= maxResultChars)
                            {
                                return candidate;
                            }
                            break;
                        }

                        // 快速减半收缩，最后精确步减
                        count = count > 8 ? count / 2 : count - 1;
                    }
                }
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                var items = root.EnumerateArray().Select(x => x.Clone()).ToList();
                var count = items.Count;
                while (count >= 0)
                {
                    var candidate = JsonSerializer.Serialize(items.Take(count), ToolEnvelope.WireOptions);
                    if (candidate.Length <= maxResultChars)
                    {
                        return candidate;
                    }
                    count = count > 8 ? count / 2 : count - 1;
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON 回退下面处理
        }

        // 兜底：若无法通过收缩 items 数组收口（如超大 markdown/tsv 表格），返回合法截断信封
        var overhead = EnvelopeJson.Ok(
            JsonSerializer.SerializeToElement(new { truncated = true, totalChars = result.Length, preview = "" }, ToolEnvelope.WireOptions),
            string.Empty,
            serverName: "builtin").Length;
        var budget = Math.Max(0, maxResultChars - overhead);
        var low = 0;
        var high = Math.Min(result.Length, budget);
        var best = EnvelopeJson.Ok(
            JsonSerializer.SerializeToElement(new { truncated = true, totalChars = result.Length, preview = "" }, ToolEnvelope.WireOptions),
            string.Empty,
            serverName: "builtin");

        while (low <= high)
        {
            var mid = (low + high) / 2;
            var snippet = mid == 0 ? string.Empty : (mid < result.Length ? result[..mid] + "…" : result[..mid]);
            var data = JsonSerializer.SerializeToElement(
                new { truncated = true, totalChars = result.Length, preview = snippet },
                ToolEnvelope.WireOptions);
            var candidate = EnvelopeJson.Ok(data, string.Empty, serverName: "builtin");
            if (candidate.Length <= maxResultChars)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return best;
    }

    private static JsonElement RebuildObjectWithItems(JsonElement dataObj, List<JsonElement> slicedItems, bool truncated)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in dataObj.EnumerateObject())
        {
            if (string.Equals(prop.Name, "items", StringComparison.Ordinal))
            {
                dict["items"] = slicedItems;
            }
            else if (string.Equals(prop.Name, "hasMore", StringComparison.Ordinal) && truncated)
            {
                dict["hasMore"] = true;
            }
            else
            {
                dict[prop.Name] = prop.Value.Clone();
            }
        }

        if (truncated)
        {
            dict["truncatedAtArrayBoundary"] = true;
        }

        return JsonSerializer.SerializeToElement(dict, ToolEnvelope.WireOptions);
    }
}

/// <summary>信封 JSON 快捷构造（工具结果统一从这里出去）。</summary>
public static class EnvelopeJson
{
    public static string Ok(JsonElement? data, string traceId, bool replayed = false, string serverName = "builtin", long elapsedMs = 0)
    {
        var envelope = new ToolEnvelope(
            true, data, new ToolUsageInfo("call", 1), null,
            new ToolServerInfo(serverName, "1.0.0", "1.0", elapsedMs),
            traceId, replayed);
        return envelope.ToJson();
    }

    public static string Fail(int code, string message, bool retryable = false, string traceId = "", long elapsedMs = 0)
    {
        var envelope = new ToolEnvelope(
            false, null, new ToolUsageInfo("call", 1),
            new ToolErrorInfo(code, message, retryable),
            new ToolServerInfo("builtin", "1.0.0", "1.0", elapsedMs),
            traceId, false);
        return envelope.ToJson();
    }
}
