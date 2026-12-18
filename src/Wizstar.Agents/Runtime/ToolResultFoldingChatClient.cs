using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Agents.Runtime;

/// <summary>
/// 多轮工具调用历史折叠客户端（F7）：
/// 在 <see cref="FunctionInvokingChatClient"/> 与底层模型客户端之间透明拦截消息列表，
/// 保留最近 <see cref="RecentToolTurnsToKeep"/> 轮工具结果原文，将更早的 <see cref="ChatRole.Tool"/>
/// 消息折叠为紧凑单行摘要（保留 tool、callId、status、resultRef、条目数与错误信息），
/// 不修改调用方传入的 ChatMessage 实例，不释放共享的底层 <see cref="IChatClient"/>。
/// </summary>
public sealed class ToolResultFoldingChatClient : DelegatingChatClient
{
    private static readonly string[] KnownArrayKeys =
    [
        "items", "top", "offers", "rows", "products", "candidates", "records", "list", "results"
    ];

    private const string WorkingMemoryMarker = "【当前会话工作记忆（Working Memory）】";

    private readonly Func<string?>? _workingMemoryProvider;

    public ToolResultFoldingChatClient(
        IChatClient innerClient,
        int recentToolTurnsToKeep = 2,
        Func<string?>? workingMemoryProvider = null)
        : base(innerClient)
    {
        RecentToolTurnsToKeep = Math.Max(0, recentToolTurnsToKeep);
        _workingMemoryProvider = workingMemoryProvider;
    }

    public int RecentToolTurnsToKeep { get; }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return base.GetResponseAsync(FoldMessages(messages), options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return base.GetStreamingResponseAsync(FoldMessages(messages), options, cancellationToken);
    }

#pragma warning disable CA2215 // 底层 handle.Client 由 ChatClientProvider 缓存并复用，此处绝不释放 InnerClient。
    protected override void Dispose(bool disposing)
    {
        // intentionally no-op
    }
#pragma warning restore CA2215

    /// <summary>
    /// 返回折叠后的只读消息列表：仅当工具轮次数超过 <see cref="RecentToolTurnsToKeep"/> 时，
    /// 对较早轮次的 <see cref="ChatRole.Tool"/> 消息构造新对象替换其中的 <see cref="FunctionResultContent"/>。
    /// </summary>
    public IReadOnlyList<ChatMessage> FoldMessages(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var source = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        if (source.Count == 0)
        {
            return source;
        }

        // 连续的 ChatRole.Tool 消息归为同一工具轮次（例如同一轮并行触发多个 tool_call 后依次回传）
        var toolTurns = new List<(int Start, int End)>();
        var index = 0;
        while (index < source.Count)
        {
            if (source[index].Role == ChatRole.Tool)
            {
                var start = index;
                while (index + 1 < source.Count && source[index + 1].Role == ChatRole.Tool)
                {
                    index++;
                }
                toolTurns.Add((start, index));
            }
            index++;
        }

        if (toolTurns.Count <= RecentToolTurnsToKeep)
        {
            return source;
        }

        var foldTurnCount = toolTurns.Count - RecentToolTurnsToKeep;
        var foldedIndices = new HashSet<int>();
        for (var t = 0; t < foldTurnCount; t++)
        {
            var (start, end) = toolTurns[t];
            for (var i = start; i <= end; i++)
            {
                foldedIndices.Add(i);
            }
        }

        // 建立 CallId -> ToolName 映射，确保普通 ToolEnvelope 结果也能在折叠摘要里保留工具名
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var msg in source)
        {
            if (msg.Role != ChatRole.Assistant)
            {
                continue;
            }
            foreach (var fcc in msg.Contents.OfType<FunctionCallContent>())
            {
                if (!string.IsNullOrWhiteSpace(fcc.CallId) && !string.IsNullOrWhiteSpace(fcc.Name))
                {
                    callNames[fcc.CallId] = fcc.Name;
                }
            }
        }

        var result = new List<ChatMessage>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var msg = source[i];
            if (!foldedIndices.Contains(i))
            {
                result.Add(msg);
                continue;
            }

            var newContents = new List<AIContent>(msg.Contents.Count);
            foreach (var content in msg.Contents)
            {
                if (content is FunctionResultContent frc)
                {
                    callNames.TryGetValue(frc.CallId, out var toolName);
                    var summary = SummarizeToolResult(frc, toolName);
                    newContents.Add(new FunctionResultContent(frc.CallId, summary));
                }
                else
                {
                    newContents.Add(content);
                }
            }

            result.Add(new ChatMessage(ChatRole.Tool, newContents)
            {
                AuthorName = msg.AuthorName
            });
        }

        // 协同工作记忆：折叠发生后刷新或注入最新 Working Memory 块（仅新建系统消息副本，绝不修改原始消息）
        var memoryBlock = _workingMemoryProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(memoryBlock) && result.Count > 0 && result[0].Role == ChatRole.System)
        {
            var sysText = result[0].Text ?? string.Empty;
            var markerIdx = sysText.IndexOf(WorkingMemoryMarker, StringComparison.Ordinal);
            var updatedSysText = markerIdx >= 0
                ? sysText[..markerIdx].TrimEnd() + "\n\n" + memoryBlock
                : sysText.TrimEnd() + "\n\n" + memoryBlock;
            result[0] = new ChatMessage(ChatRole.System, updatedSysText)
            {
                AuthorName = result[0].AuthorName
            };
        }

        return result;
    }

    internal static string SummarizeToolResult(FunctionResultContent frc, string? knownToolName)
    {
        var raw = ExtractRawString(frc.Result);
        var trimmed = raw.Trim();

        // 幂等保护：已折叠摘要直接单行规范化返回
        if (trimmed.StartsWith("[folded ", StringComparison.Ordinal))
        {
            return SanitizeSingleLine(trimmed);
        }

        var tool = string.IsNullOrWhiteSpace(knownToolName) ? "unknown" : knownToolName.Trim();
        var status = "ok";
        string? resultRef = null;
        int? itemCount = null;
        int? totalMatched = null;
        int? chars = raw.Length > 0 ? raw.Length : null;
        string? errorMsg = null;
        string? note = null;
        string? approvalId = null;
        string? noteKey = null;

        if (frc.Exception is not null)
        {
            status = "error";
            errorMsg = string.IsNullOrWhiteSpace(frc.Exception.Message)
                ? frc.Exception.GetType().Name
                : frc.Exception.Message;
        }

        if (trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;

                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("resultRef", out var refProp)
                    && root.TryGetProperty("summary", out var summaryProp))
                {
                    // ResultSpillStore 紧凑信封
                    resultRef = refProp.ValueKind == JsonValueKind.String ? refProp.GetString() : null;
                    if (summaryProp.ValueKind == JsonValueKind.Object)
                    {
                        if (summaryProp.TryGetProperty("toolName", out var tn)
                            && tn.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(tn.GetString()))
                        {
                            tool = tn.GetString()!.Trim();
                        }
                        if (summaryProp.TryGetProperty("envelopeSuccess", out var es)
                            && es.ValueKind == JsonValueKind.False
                            && status == "ok")
                        {
                            status = "error";
                        }
                    }

                    if (root.TryGetProperty("totalItems", out var ti) && ti.TryGetInt32(out var tiVal) && tiVal > 0)
                    {
                        itemCount = tiVal;
                    }
                    if (root.TryGetProperty("totalChars", out var tc) && tc.TryGetInt32(out var tcVal))
                    {
                        chars = tcVal;
                    }
                }
                else if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("success", out var successProp)
                    && successProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    // 标准 ToolEnvelope
                    var success = successProp.GetBoolean();
                    if (!success)
                    {
                        status = "error";
                        if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                        {
                            if (errProp.TryGetProperty("code", out var codeProp)
                                && codeProp.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                            {
                                status = $"error:{codeProp.ToString().Trim()}";
                            }
                            if (errProp.TryGetProperty("message", out var msgProp)
                                && msgProp.ValueKind == JsonValueKind.String)
                            {
                                errorMsg ??= msgProp.GetString();
                            }
                        }
                    }
                    else if (root.TryGetProperty("replayed", out var repProp) && repProp.ValueKind == JsonValueKind.True)
                    {
                        status = "ok(replayed)";
                    }

                    if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
                    {
                        if (dataProp.TryGetProperty("approvalRequired", out var appProp) && appProp.ValueKind == JsonValueKind.True)
                        {
                            status = "pending_approval";
                            if (dataProp.TryGetProperty("approvalId", out var appIdProp) && appIdProp.ValueKind == JsonValueKind.String)
                            {
                                approvalId = appIdProp.GetString();
                            }
                        }
                        else if (dataProp.TryGetProperty("stepBudgetExceeded", out var budProp) && budProp.ValueKind == JsonValueKind.True)
                        {
                            status = "budget_exceeded";
                        }

                        if (dataProp.TryGetProperty("saved", out var savedProp)
                            && savedProp.ValueKind == JsonValueKind.True
                            && dataProp.TryGetProperty("key", out var noteKeyProp)
                            && noteKeyProp.ValueKind == JsonValueKind.String)
                        {
                            noteKey = noteKeyProp.GetString();
                        }

                        if (dataProp.TryGetProperty("resultRef", out var dRef) && dRef.ValueKind == JsonValueKind.String)
                        {
                            resultRef ??= dRef.GetString();
                        }

                        ExtractObjectMetrics(dataProp, ref totalMatched, ref itemCount);

                        if (!success && string.IsNullOrWhiteSpace(errorMsg)
                            && dataProp.TryGetProperty("message", out var dm)
                            && dm.ValueKind == JsonValueKind.String)
                        {
                            errorMsg = dm.GetString();
                        }
                    }
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("resultRef", out var rProp) && rProp.ValueKind == JsonValueKind.String)
                    {
                        resultRef = rProp.GetString();
                    }
                    ExtractObjectMetrics(root, ref totalMatched, ref itemCount);
                }
                else if (root.ValueKind == JsonValueKind.Array)
                {
                    itemCount = root.GetArrayLength();
                }
            }
            catch (JsonException)
            {
                note = trimmed;
            }
        }
        else if (trimmed.Length > 0)
        {
            var tableRows = CountTabularRows(trimmed);
            if (tableRows > 0)
            {
                itemCount = tableRows;
            }
            else
            {
                note = trimmed;
            }
        }

        var sb = new StringBuilder("[folded ");
        sb.Append("tool=").Append(SanitizeToken(tool));
        if (!string.IsNullOrWhiteSpace(frc.CallId))
        {
            sb.Append(" callId=").Append(SanitizeToken(frc.CallId));
        }
        sb.Append(" status=").Append(SanitizeToken(status));
        if (!string.IsNullOrWhiteSpace(resultRef))
        {
            sb.Append(" resultRef=").Append(SanitizeToken(resultRef));
        }
        if (!string.IsNullOrWhiteSpace(approvalId))
        {
            sb.Append(" approvalId=").Append(SanitizeToken(approvalId));
        }
        if (!string.IsNullOrWhiteSpace(noteKey))
        {
            sb.Append(" noteKey=").Append(SanitizeToken(noteKey));
        }
        if (itemCount.HasValue)
        {
            sb.Append(" items=").Append(itemCount.Value);
        }
        if (totalMatched.HasValue && totalMatched != itemCount)
        {
            sb.Append(" matched=").Append(totalMatched.Value);
        }
        if (chars.HasValue)
        {
            sb.Append(" chars=").Append(chars.Value);
        }
        if (!string.IsNullOrWhiteSpace(errorMsg))
        {
            var cleanedErr = TabularProjection.TruncateSafe(SanitizeSingleLine(errorMsg).Replace("\"", "'", StringComparison.Ordinal), 100);
            sb.Append(" error=\"").Append(cleanedErr).Append('"');
        }
        else if (!string.IsNullOrWhiteSpace(note))
        {
            var cleanedNote = TabularProjection.TruncateSafe(SanitizeSingleLine(note).Replace("\"", "'", StringComparison.Ordinal), 60);
            sb.Append(" note=\"").Append(cleanedNote).Append('"');
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static void ExtractObjectMetrics(JsonElement obj, ref int? totalMatched, ref int? itemCount)
    {
        totalMatched ??= TryReadInt(obj, "totalMatched")
            ?? TryReadInt(obj, "totalProcessed")
            ?? TryReadInt(obj, "totalItems")
            ?? TryReadInt(obj, "total");

        if (obj.TryGetProperty("summary", out var summaryObj) && summaryObj.ValueKind == JsonValueKind.Object)
        {
            totalMatched ??= TryReadInt(summaryObj, "totalMatched")
                ?? TryReadInt(summaryObj, "totalProcessed")
                ?? TryReadInt(summaryObj, "totalItems")
                ?? TryReadInt(summaryObj, "total");
        }

        foreach (var key in KnownArrayKeys)
        {
            if (obj.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                itemCount = arr.GetArrayLength();
                break;
            }
        }

        if (!itemCount.HasValue)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    itemCount = prop.Value.GetArrayLength();
                    break;
                }
            }
        }

        if (!itemCount.HasValue
            && obj.TryGetProperty("table", out var tableProp)
            && tableProp.ValueKind == JsonValueKind.String)
        {
            var rows = CountTabularRows(tableProp.GetString());
            if (rows >= 0)
            {
                itemCount = rows;
            }
        }
    }

    private static int CountTabularRows(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return -1;
        }

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            return -1;
        }

        if (lines.Length >= 2 && lines[0].StartsWith('|') && lines[1].StartsWith("| ---", StringComparison.Ordinal))
        {
            return Math.Max(0, lines.Length - 2);
        }

        if (lines[0].Contains('\t', StringComparison.Ordinal))
        {
            return Math.Max(0, lines.Length - 1);
        }

        return -1;
    }

    private static int? TryReadInt(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val))
        {
            return val;
        }
        return null;
    }

    private static string ExtractRawString(object? result) =>
        result switch
        {
            null => string.Empty,
            string s => s,
            JsonElement el => el.GetRawText(),
            _ => JsonSerializer.Serialize(result, ToolEnvelope.WireOptions)
        };

    private static string SanitizeSingleLine(string text) =>
        text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string SanitizeToken(string text) =>
        SanitizeSingleLine(text).Replace(' ', '_');
}
