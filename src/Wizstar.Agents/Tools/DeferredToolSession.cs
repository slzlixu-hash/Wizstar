using System.Text;
using Microsoft.Extensions.AI;
using Wizstar.Agents.Governance;

namespace Wizstar.Agents.Tools;

public sealed record DeferredSearchMatch(
    string ToolName,
    string RawName,
    string ServerId,
    string FunctionName,
    string? Category,
    string Risk,
    bool Deferred,
    bool Loaded,
    string Description);

public sealed record DeferredSearchResult(
    int TotalAuthorized,
    int TotalMatched,
    int Returned,
    IReadOnlyList<DeferredSearchMatch> Tools,
    string? Hint = null);

public sealed record ActivatedToolInfo(
    string ToolName,
    string FunctionName,
    string Risk,
    string? Category);

public sealed record DeferredActivationResult(
    IReadOnlyList<ActivatedToolInfo> Loaded,
    IReadOnlyList<string> AlreadyLoaded,
    IReadOnlyList<string> DeniedOrNotFound,
    int ActiveToolCount,
    int ActivatedDeferredCount,
    int MaxActivatedTools,
    string? Hint = null);

/// <summary>
/// 单次 Agent 运行（ExecuteCoreAsync）的按需工具会话：
///  - 持有已经过 AgentProfile + AgentMcpPolicyStore + Skill 三重过滤的 AuthorizedTools；
///  - 维护首轮已装配及后续动态激活到 ChatOptions.Tools 的实时列表（FunctionInvokingChatClient 保留同一 List 引用）；
///  - 通过 AsyncLocal 栈隔离嵌套委派会话（如 commander -> publisher），防止动态加载的工具跨会话泄漏。
/// </summary>
public sealed class DeferredToolSession
{
    public const int DefaultMaxActivatedTools = 32;
    public const int MaxLoadBatchSize = 10;

    private static readonly AsyncLocal<DeferredToolSession?> CurrentSession = new();
    private static readonly char[] QuerySeparators = [' ', '\t', '\r', '\n', '.', '/', '_', '-'];

    private readonly object _lock = new();
    private readonly IReadOnlyList<RegisteredTool> _authorizedTools;
    private readonly IList<AITool> _liveTools;
    private readonly Func<RegisteredTool, AIFunction> _functionFactory;
    private readonly HashSet<string> _activeModelNames = new(StringComparer.Ordinal);
    private readonly int _maxActivatedTools;
    private int _activatedDeferredCount;

    public DeferredToolSession(
        IReadOnlyList<RegisteredTool> authorizedTools,
        IList<AITool> liveTools,
        Func<RegisteredTool, AIFunction> functionFactory,
        int maxActivatedTools = DefaultMaxActivatedTools)
    {
        _authorizedTools = authorizedTools;
        _liveTools = liveTools;
        _functionFactory = functionFactory;
        _maxActivatedTools = maxActivatedTools > 0 ? maxActivatedTools : DefaultMaxActivatedTools;

        foreach (var tool in liveTools)
        {
            if (!string.IsNullOrWhiteSpace(tool.Name))
            {
                _activeModelNames.Add(tool.Name);
            }
        }
    }

    public static DeferredToolSession? Current => CurrentSession.Value;

    public int DeferredCount => _authorizedTools.Count(t => t.Descriptor.Deferred);

    public int MaxActivatedTools => _maxActivatedTools;

    public static IDisposable Push(DeferredToolSession session)
    {
        var previous = CurrentSession.Value;
        CurrentSession.Value = session;
        return new Scope(previous);
    }

    public string? BuildCatalogPromptHint()
    {
        var deferred = _authorizedTools.Where(t => t.Descriptor.Deferred).ToList();
        if (deferred.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("【按需工具目录（Deferred Tools）】");
        sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"当前有 {deferred.Count} 个按需扩展工具未在首轮全量注入（保持上下文精简）：");

        foreach (var group in deferred.GroupBy(t => t.Descriptor.ServerId, StringComparer.Ordinal))
        {
            var categories = group
                .Select(t => t.Descriptor.Category)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.Ordinal)
                .Take(8)
                .ToList();

            var sampleTools = group
                .Select(t => t.Descriptor.Name)
                .Distinct(StringComparer.Ordinal)
                .Take(4)
                .ToList();

            var categoryText = categories.Count > 0
                ? $"，分类：{string.Join(" / ", categories)}"
                : string.Empty;
            var sampleText = sampleTools.Count > 0
                ? $"，示例：{string.Join(" / ", sampleTools)}"
                : string.Empty;
            sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"- `{group.Key}`（{group.Count()} 个{categoryText}{sampleText}）");
        }

        sb.Append("需要上述领域接口时，先调用 `builtin__search_tools` 检索，再调用 `builtin__load_tools` 激活目标工具，下一轮即可直接调用；无需时请勿加载。");
        return sb.ToString();
    }

    public DeferredSearchResult Search(
        string? query,
        string? serverId = null,
        string? category = null,
        string? risk = null,
        bool includeLoaded = true,
        int limit = 15)
    {
        var effectiveLimit = Math.Clamp(limit, 1, 50);
        var trimmedQuery = (query ?? string.Empty).Trim();
        var tokens = trimmedQuery.Length == 0
            ? []
            : trimmedQuery.Split(QuerySeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        HashSet<string> loadedSnapshot;
        lock (_lock)
        {
            loadedSnapshot = new HashSet<string>(_activeModelNames, StringComparer.Ordinal);
        }

        var scored = new List<(RegisteredTool Tool, bool IsLoaded, int Score)>();
        foreach (var tool in _authorizedTools)
        {
            if (!string.IsNullOrWhiteSpace(serverId)
                && !string.Equals(tool.Descriptor.ServerId, serverId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(category)
                && (string.IsNullOrWhiteSpace(tool.Descriptor.Category)
                    || !tool.Descriptor.Category.Contains(category.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var classifiedRisk = RiskClassifier.Classify(tool.Descriptor);
            if (!string.IsNullOrWhiteSpace(risk)
                && !string.Equals(classifiedRisk, risk.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var isLoaded = loadedSnapshot.Contains(tool.ModelName);
            if (!includeLoaded && isLoaded)
            {
                continue;
            }

            var score = ScoreTool(tool, trimmedQuery, tokens);
            if (tokens.Length > 0 && score <= 0)
            {
                continue;
            }

            scored.Add((tool, isLoaded, score));
        }

        var ordered = scored
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Tool.Descriptor.Deferred)
            .ThenBy(x => x.Tool.Descriptor.Name, StringComparer.Ordinal)
            .ToList();

        var matches = ordered
            .Take(effectiveLimit)
            .Select(x => new DeferredSearchMatch(
                $"{x.Tool.Descriptor.ServerId}.{x.Tool.Descriptor.Name}",
                x.Tool.Descriptor.Name,
                x.Tool.Descriptor.ServerId,
                x.Tool.ModelName,
                x.Tool.Descriptor.Category,
                RiskClassifier.Classify(x.Tool.Descriptor),
                x.Tool.Descriptor.Deferred,
                x.IsLoaded,
                Truncate(x.Tool.Descriptor.Description, 160)))
            .ToList();

        string? hint = null;
        if (matches.Count == 0 && _authorizedTools.Count > 0)
        {
            var availableServers = _authorizedTools
                .Select(t => t.Descriptor.ServerId)
                .Distinct(StringComparer.Ordinal)
                .Take(5);
            hint = $"未匹配到符合条件的可调用工具。可放宽 query（或留空 query 仅按 serverId 浏览），已授权服务：{string.Join("、", availableServers)}。";
        }

        return new DeferredSearchResult(_authorizedTools.Count, ordered.Count, matches.Count, matches, hint);
    }

    public DeferredActivationResult Activate(IReadOnlyList<string> toolNames)
    {
        var loaded = new List<ActivatedToolInfo>();
        var alreadyLoaded = new List<string>();
        var deniedOrNotFound = new List<string>();

        var processed = 0;
        foreach (var raw in toolNames)
        {
            var requested = (raw ?? string.Empty).Trim();
            if (requested.Length == 0)
            {
                continue;
            }

            if (processed >= MaxLoadBatchSize)
            {
                deniedOrNotFound.Add(requested);
                continue;
            }
            processed++;

            var match = ResolveAuthorizedTool(requested);
            if (match is null)
            {
                deniedOrNotFound.Add(requested);
                continue;
            }

            var canonical = $"{match.Descriptor.ServerId}.{match.Descriptor.Name}";
            lock (_lock)
            {
                if (_activeModelNames.Contains(match.ModelName))
                {
                    alreadyLoaded.Add(canonical);
                    continue;
                }

                if (_activatedDeferredCount >= _maxActivatedTools)
                {
                    deniedOrNotFound.Add(canonical);
                    continue;
                }

                var function = _functionFactory(match);
                _liveTools.Add(function);
                _activeModelNames.Add(match.ModelName);
                _activatedDeferredCount++;

                loaded.Add(new ActivatedToolInfo(
                    canonical,
                    match.ModelName,
                    RiskClassifier.Classify(match.Descriptor),
                    match.Descriptor.Category));
            }
        }

        lock (_lock)
        {
            string? hint = deniedOrNotFound.Count > 0
                ? "存在未找到或未授权的工具（或单次超过 10 个/已达上限）；请先调用 builtin__search_tools 确认精确 toolName（serverId.toolName）后再加载。"
                : null;
            return new DeferredActivationResult(
                loaded,
                alreadyLoaded,
                deniedOrNotFound,
                _liveTools.Count,
                _activatedDeferredCount,
                _maxActivatedTools,
                hint);
        }
    }

    private RegisteredTool? ResolveAuthorizedTool(string requested)
    {
        foreach (var tool in _authorizedTools)
        {
            var canonical = $"{tool.Descriptor.ServerId}.{tool.Descriptor.Name}";
            if (string.Equals(canonical, requested, StringComparison.OrdinalIgnoreCase))
            {
                return tool;
            }
        }

        foreach (var tool in _authorizedTools)
        {
            if (string.Equals(tool.ModelName, requested, StringComparison.OrdinalIgnoreCase))
            {
                return tool;
            }
        }

        var byRawName = _authorizedTools
            .Where(t => string.Equals(t.Descriptor.Name, requested, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return byRawName.Count == 1 ? byRawName[0] : null;
    }

    private static int ScoreTool(RegisteredTool tool, string fullQuery, string[] tokens)
    {
        if (tokens.Length == 0)
        {
            return tool.Descriptor.Deferred ? 1 : 0;
        }

        var name = tool.Descriptor.Name;
        var category = tool.Descriptor.Category ?? string.Empty;
        var desc = tool.Descriptor.Description;
        var serverId = tool.Descriptor.ServerId;

        var totalScore = 0;
        if (string.Equals(name, fullQuery, StringComparison.OrdinalIgnoreCase)
            || string.Equals($"{serverId}.{name}", fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            totalScore += 100;
        }
        else if (name.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            totalScore += 30;
        }

        foreach (var token in tokens)
        {
            var tokenScore = 0;
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 20;
            }
            if (category.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 10;
            }
            if (desc.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 5;
            }
            if (serverId.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenScore += 4;
            }

            if (tokenScore == 0)
            {
                return 0;
            }

            totalScore += tokenScore;
        }

        return totalScore;
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
    }

    private sealed class Scope(DeferredToolSession? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentSession.Value = previous;
        }
    }
}
