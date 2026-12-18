using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Wizstar.Agents.Runtime;

/// <summary>单条工作记忆条目（按会话隔离，支持按 key 覆写更新）。</summary>
public sealed record WorkingMemoryNote(
    string Key,
    string Content,
    string AgentKey,
    DateTimeOffset UpdatedAt);

/// <summary>
/// 会话级主动工作记忆仓库：
///  - 支持 <c>builtin__save_scratch_note</c>（按 key 覆写或新增）与 <c>builtin__read_scratch_notes</c>；
///  - 在长多轮执行触发历史折叠时，由 <see cref="AgentRunner"/> 与 <see cref="ToolResultFoldingChatClient"/>
///    协同注入紧凑工作记忆块，避免关键约束（类目 ID、选品结论、待审批单号、成本口径）随早期工具结果一起被折叠丢失。
/// </summary>
public sealed class WorkingMemoryStore
{
    public const int DefaultMaxNotesPerConversation = 24;
    public const int DefaultMaxPromptChars = 1500;
    public const int MaxNoteContentChars = 800;

    public static WorkingMemoryStore SharedFallback { get; } = new();

    private readonly ConcurrentDictionary<string, List<WorkingMemoryNote>> _byConversation = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly int _maxNotesPerConversation;

    public WorkingMemoryStore(int maxNotesPerConversation = DefaultMaxNotesPerConversation)
    {
        _maxNotesPerConversation = Math.Max(4, maxNotesPerConversation);
    }

    public int TotalCount
    {
        get
        {
            lock (_lock)
            {
                return _byConversation.Values.Sum(list => list.Count);
            }
        }
    }

    public (WorkingMemoryNote Note, int ConversationCount, int GlobalCount, bool UpdatedExisting) SaveOrUpdate(
        string conversationId,
        string agentKey,
        string content,
        string? key = null)
    {
        var convKey = NormalizeConversation(conversationId);
        var normalizedKey = string.IsNullOrWhiteSpace(key)
            ? $"note_{Guid.NewGuid().ToString("N")[..8]}"
            : key.Trim();
        if (normalizedKey.Length > 64)
        {
            normalizedKey = normalizedKey[..64];
        }

        var trimmedContent = content.Trim();
        if (trimmedContent.Length > MaxNoteContentChars)
        {
            trimmedContent = trimmedContent[..MaxNoteContentChars] + "…";
        }

        var note = new WorkingMemoryNote(
            normalizedKey,
            trimmedContent,
            string.IsNullOrWhiteSpace(agentKey) ? "unknown" : agentKey.Trim(),
            DateTimeOffset.UtcNow);

        lock (_lock)
        {
            var list = _byConversation.GetOrAdd(convKey, _ => []);
            var idx = list.FindIndex(n => string.Equals(n.Key, normalizedKey, StringComparison.OrdinalIgnoreCase));
            var updatedExisting = idx >= 0;
            if (updatedExisting)
            {
                list.RemoveAt(idx);
            }

            list.Add(note);
            while (list.Count > _maxNotesPerConversation)
            {
                list.RemoveAt(0);
            }

            var globalCount = _byConversation.Values.Sum(x => x.Count);
            return (note, list.Count, globalCount, updatedExisting);
        }
    }

    public IReadOnlyList<WorkingMemoryNote> List(string conversationId, string? key = null)
    {
        var convKey = NormalizeConversation(conversationId);
        lock (_lock)
        {
            if (!_byConversation.TryGetValue(convKey, out var list) || list.Count == 0)
            {
                return [];
            }

            if (!string.IsNullOrWhiteSpace(key))
            {
                var target = key.Trim();
                return list
                    .Where(n => string.Equals(n.Key, target, StringComparison.OrdinalIgnoreCase)
                        || n.Key.Contains(target, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            return [.. list];
        }
    }

    public bool Remove(string conversationId, string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var convKey = NormalizeConversation(conversationId);
        lock (_lock)
        {
            if (!_byConversation.TryGetValue(convKey, out var list))
            {
                return false;
            }

            var removed = list.RemoveAll(n => string.Equals(n.Key, key.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
            if (list.Count == 0)
            {
                _byConversation.TryRemove(convKey, out _);
            }

            return removed;
        }
    }

    public string? FormatPromptBlock(string conversationId, int maxChars = DefaultMaxPromptChars)
    {
        var notes = List(conversationId);
        if (notes.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("【当前会话工作记忆（Working Memory）】");
        foreach (var note in notes.TakeLast(12))
        {
            var singleLine = note.Content.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var line = string.Create(CultureInfo.InvariantCulture, $"- [{note.Key}] ({note.AgentKey}): {singleLine}");
            if (sb.Length + line.Length + 2 > maxChars)
            {
                break;
            }
            sb.AppendLine(line);
        }

        var text = sb.ToString().TrimEnd();
        return text.Contains("- [", StringComparison.Ordinal) ? text : null;
    }

    private static string NormalizeConversation(string? conversationId) =>
        string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId.Trim();
}
