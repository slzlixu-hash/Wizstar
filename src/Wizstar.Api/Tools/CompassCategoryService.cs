using System.Text.Json;
using Microsoft.Extensions.Logging;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Api.Tools;

/// <summary>抖店罗盘多级类目节点。</summary>
public sealed record CompassCategoryNode(
    string Id,
    string Name,
    string? ParentId,
    int Depth,
    string Path,
    bool IsLeaf,
    IReadOnlyList<CompassCategoryNode> Children);

/// <summary>实时同步后的完整类目树摘要（零长存储）。</summary>
public sealed record CompassCategoryTreeResult(
    IReadOnlyList<CompassCategoryNode> Roots,
    int TotalNodes,
    int LeafCount,
    DateTimeOffset SyncedAt);

/// <summary>模糊匹配候选类目条目。</summary>
public sealed record CompassCategoryMatch(
    string CategoryId,
    string Name,
    string Path,
    bool IsLeaf,
    int Depth,
    int ChildCount,
    IReadOnlyList<string> SampleChildren,
    int Score);

/// <summary>Agent 模糊查类目返回：命中父级/叶子候选并标明是否需操作者拍板。</summary>
public sealed record CompassCategorySearchResult(
    string Keyword,
    int TotalCategories,
    int MatchedCount,
    bool ExactLeafMatch,
    bool RequiresOperatorConfirmation,
    IReadOnlyList<CompassCategoryMatch> Matches);

/// <summary>
/// 抖店罗盘实时类目服务（零数据库/磁盘长存储）：
/// 1) 每次均向 <c>mcp-douyin-compass.get_compass_categories</c> 实时拉取当前店铺经营类目；
/// 2) 兼容扁平数组与嵌套树构造多级路径；
/// 3) 为 Chat 提供中文电商同义词 + 全路径模糊评分检索，只返回精简 Top 候选，绝不触发 8000 字截断。
/// </summary>
public sealed class CompassCategoryService(IToolProvider mcp, ILogger<CompassCategoryService> logger)
{
    public const string CompassServerId = "mcp-douyin-compass";
    public const string CategoriesToolName = "get_compass_categories";

    private static readonly string[][] SynonymGroups =
    [
        ["衣服", "服装", "服饰", "上衣", "外套", "衣", "穿戴"],
        ["鞋", "鞋子", "鞋靴", "靴", "靴子"],
        ["猫", "猫咪", "猫用"],
        ["狗", "狗狗", "犬", "犬用"],
        ["包", "箱包", "包包", "背包"],
        ["童装", "儿童服装", "儿童服饰", "男童", "女童"],
        ["防晒", "防晒衣", "防晒服", "防晒外套"],
        ["内衣", "居家服", "睡衣", "家居服"],
        ["零食", "食品", "口粮", "主粮", "猫粮", "狗粮"],
        ["宠物", "萌宠"],
    ];

    public async Task<CompassCategoryTreeResult> FetchTreeAsync(
        bool forceRefresh,
        CancellationToken cancellationToken = default,
        string agentKey = "scout")
    {
        var tool = mcp.ListTools().FirstOrDefault(t =>
            string.Equals(t.ServerId, CompassServerId, StringComparison.Ordinal)
            && string.Equals(t.Name, CategoriesToolName, StringComparison.Ordinal));
        if (tool is null)
        {
            throw ApiException.Validation("抖店罗盘 MCP（mcp-douyin-compass）未连接或未提供 get_compass_categories 工具，请先检查探针状态");
        }

        var effectiveAgentKey = string.IsNullOrWhiteSpace(agentKey) ? "scout" : agentKey.Trim();
        var args = JsonSerializer.SerializeToElement(new { forceRefresh });
        var context = new ToolContext(effectiveAgentKey, Guid.NewGuid().ToString("N"), "compass-sync", DryRun: false);
        var envelope = await mcp.InvokeAsync(tool, args, context, cancellationToken).ConfigureAwait(false);
        if (!envelope.Success || envelope.Data is not { } data)
        {
            throw ApiException.Network(envelope.Error?.Message ?? "从抖店罗盘同步类目失败，请确认探针在线且已登录");
        }

        var tree = BuildTree(data);
        logger.LogInformation(
            "实时同步抖店罗盘类目完成: forceRefresh={Force} 一级={Roots} 总节点={Total} 叶子={Leaves}",
            forceRefresh, tree.Roots.Count, tree.TotalNodes, tree.LeafCount);
        return tree;
    }

    public async Task<CompassCategorySearchResult> SearchAsync(
        string keyword,
        int limit = 12,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default,
        string agentKey = "scout")
    {
        var query = (keyword ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            throw ApiException.Validation("keyword 不能为空");
        }

        var tree = await FetchTreeAsync(forceRefresh, cancellationToken, agentKey).ConfigureAwait(false);
        return SearchTree(tree.Roots, query, Math.Clamp(limit, 1, 25));
    }

    /// <summary>从各种常见罗盘 JSON 形态重建完整多级树（纯函数，便于单测）。</summary>
    public static CompassCategoryTreeResult BuildTree(JsonElement payload)
    {
        var unwrapped = UnwrapPayload(payload);
        var flat = new List<RawNode>();
        CollectRawNodes(unwrapped, null, 0, flat);

        var deduped = new Dictionary<string, RawNode>(StringComparer.Ordinal);
        foreach (var row in flat)
        {
            if (string.IsNullOrWhiteSpace(row.Id) || row.Id == "0")
            {
                continue;
            }
            if (!deduped.TryGetValue(row.Id, out var existing))
            {
                deduped[row.Id] = row;
            }
            else if (string.IsNullOrWhiteSpace(existing.ParentId) && !string.IsNullOrWhiteSpace(row.ParentId))
            {
                deduped[row.Id] = row;
            }
        }

        var childrenMap = new Dictionary<string, List<RawNode>>(StringComparer.Ordinal);
        var topRaw = new List<RawNode>();
        foreach (var node in deduped.Values)
        {
            if (!string.IsNullOrWhiteSpace(node.ParentId)
                && !string.Equals(node.ParentId, node.Id, StringComparison.Ordinal)
                && deduped.ContainsKey(node.ParentId))
            {
                if (!childrenMap.TryGetValue(node.ParentId, out var bucket))
                {
                    bucket = [];
                    childrenMap[node.ParentId] = bucket;
                }
                bucket.Add(node);
            }
            else
            {
                topRaw.Add(node);
            }
        }

        var totalNodes = 0;
        var leafCount = 0;
        var visited = new HashSet<string>(StringComparer.Ordinal);

        List<CompassCategoryNode> Materialize(List<RawNode> list, string? parentPath, int depth)
        {
            var ordered = list
                .OrderBy(n => n.Depth)
                .ThenBy(n => n.Name, StringComparer.Ordinal)
                .ToList();

            var built = new List<CompassCategoryNode>(ordered.Count);
            foreach (var item in ordered)
            {
                if (!visited.Add(item.Id))
                {
                    continue;
                }
                var path = string.IsNullOrEmpty(parentPath) ? item.Name : $"{parentPath} / {item.Name}";
                var childRaw = childrenMap.GetValueOrDefault(item.Id);
                IReadOnlyList<CompassCategoryNode> children = childRaw is { Count: > 0 }
                    ? Materialize(childRaw, path, depth + 1)
                    : [];

                var isLeaf = children.Count == 0;
                totalNodes++;
                if (isLeaf) leafCount++;

                built.Add(new CompassCategoryNode(item.Id, item.Name, item.ParentId, depth, path, isLeaf, children));
            }
            return built;
        }

        var roots = Materialize(topRaw, null, 0);
        return new CompassCategoryTreeResult(roots, totalNodes, leafCount, DateTimeOffset.UtcNow);
    }

    /// <summary>按关键词 + 中文电商同义词在多级类目树中评分排序（纯函数，便于单测）。</summary>
    public static CompassCategorySearchResult SearchTree(
        IReadOnlyList<CompassCategoryNode> roots,
        string keyword,
        int limit = 12)
    {
        var query = (keyword ?? string.Empty).Trim();
        var allNodes = new List<CompassCategoryNode>();
        Flatten(roots, allNodes);

        if (query.Length == 0 || allNodes.Count == 0)
        {
            return new CompassCategorySearchResult(query, allNodes.Count, 0, false, true, []);
        }

        var variants = ExpandSynonyms(query);
        var bigrams = ExtractBigrams(query, variants);
        var scored = new List<CompassCategoryMatch>();

        foreach (var node in allNodes)
        {
            var score = ScoreNode(node, query, variants, bigrams);
            if (score <= 0)
            {
                continue;
            }

            var sampleChildren = node.Children
                .Take(5)
                .Select(c => c.Name)
                .ToList();

            scored.Add(new CompassCategoryMatch(
                node.Id,
                node.Name,
                node.Path,
                node.IsLeaf,
                node.Depth,
                node.Children.Count,
                sampleChildren,
                score));
        }

        var top = scored
            .OrderByDescending(m => m.Score)
            .ThenByDescending(m => m.IsLeaf)
            .ThenBy(m => m.Depth)
            .ThenBy(m => m.Path, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 25))
            .ToList();

        var exactNameLeafCount = top.Count(m =>
            m.IsLeaf && string.Equals(m.Name, query, StringComparison.OrdinalIgnoreCase));
        var exactLeafMatch = top.Count > 0
            && top[0].IsLeaf
            && string.Equals(top[0].Name, query, StringComparison.OrdinalIgnoreCase);
        var requiresConfirm = !(exactLeafMatch && exactNameLeafCount == 1);

        return new CompassCategorySearchResult(
            query,
            allNodes.Count,
            scored.Count,
            exactLeafMatch,
            requiresConfirm,
            top);
    }

    private static int ScoreNode(
        CompassCategoryNode node,
        string query,
        IReadOnlyList<string> variants,
        IReadOnlyList<string> bigrams)
    {
        var name = node.Name;
        var path = node.Path;
        var score = 0;

        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 100);
        }
        else if (variants.Any(v => string.Equals(name, v, StringComparison.OrdinalIgnoreCase)))
        {
            score = Math.Max(score, 90);
        }
        else if (name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (name.Length >= 2 && query.Contains(name, StringComparison.OrdinalIgnoreCase)))
        {
            score = Math.Max(score, 65);
        }
        else if (variants.Any(v => v.Length >= 2
            && (name.Contains(v, StringComparison.OrdinalIgnoreCase)
                || (name.Length >= 2 && v.Contains(name, StringComparison.OrdinalIgnoreCase)))))
        {
            score = Math.Max(score, 58);
        }

        if (path.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            score = Math.Max(score, 52);
        }
        else if (variants.Any(v => v.Length >= 2 && path.Contains(v, StringComparison.OrdinalIgnoreCase)))
        {
            score = Math.Max(score, 48);
        }

        if (bigrams.Count > 0)
        {
            var hitBigrams = bigrams.Count(bg => path.Contains(bg, StringComparison.OrdinalIgnoreCase));
            var nameHits = bigrams.Count(bg => name.Contains(bg, StringComparison.OrdinalIgnoreCase));
            if (hitBigrams > 0)
            {
                var pathRatio = (double)hitBigrams / bigrams.Count;
                var bigramScore = (int)Math.Round(pathRatio * 42) + Math.Min(18, nameHits * 8);
                // 避免只有 1 个弱 bigram 凑巧撞上长路径噪声：至少要求命中 2 个 bigram 或名称直中
                if (bigrams.Count == 1 || hitBigrams >= 2 || nameHits >= 1 || score > 0)
                {
                    score += bigramScore;
                }
            }
        }

        if (score > 0 && node.IsLeaf)
        {
            score += 15;
        }

        return score;
    }

    private static List<string> ExpandSynonyms(string query)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { query };
        var parts = query
            .Split([' ', '/', '>', '＞', '-', '_', ',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        foreach (var part in parts)
        {
            set.Add(part);
        }

        var snapshot = set.ToList();
        foreach (var term in snapshot)
        {
            foreach (var group in SynonymGroups)
            {
                foreach (var src in group)
                {
                    if (!term.Contains(src, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    foreach (var dst in group)
                    {
                        set.Add(dst);
                        set.Add(term.Replace(src, dst, StringComparison.OrdinalIgnoreCase));
                    }
                }
            }
        }

        return set.Where(x => x.Length > 0).ToList();
    }

    private static List<string> ExtractBigrams(string query, IReadOnlyList<string> variants)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddFrom(string text)
        {
            var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c is not ('/' or '>' or '＞' or '-' or ',')).ToArray());
            if (clean.Length <= 1) return;
            for (var i = 0; i < clean.Length - 1; i++)
            {
                set.Add(clean.Substring(i, 2));
            }
        }

        AddFrom(query);
        foreach (var variant in variants.Take(16))
        {
            AddFrom(variant);
        }
        return set.ToList();
    }

    private static void Flatten(IReadOnlyList<CompassCategoryNode> nodes, List<CompassCategoryNode> target)
    {
        foreach (var n in nodes)
        {
            target.Add(n);
            if (n.Children.Count > 0)
            {
                Flatten(n.Children, target);
            }
        }
    }

    private static JsonElement UnwrapPayload(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("text", out var textNode) && textNode.ValueKind == JsonValueKind.String)
            {
                var raw = textNode.GetString();
                var trimmed = raw?.TrimStart();
                if (!string.IsNullOrEmpty(trimmed) && (trimmed.StartsWith('{') || trimmed.StartsWith('[')))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw!);
                        return UnwrapPayload(doc.RootElement.Clone());
                    }
                    catch (JsonException)
                    {
                        // 非 JSON 文本忽略
                    }
                }
            }

            if (payload.TryGetProperty("data", out var dataNode)
                && dataNode.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                return UnwrapPayload(dataNode);
            }
            if (payload.TryGetProperty("items", out var itemsNode) && itemsNode.ValueKind == JsonValueKind.Array)
            {
                return itemsNode;
            }
            if (payload.TryGetProperty("categories", out var catsNode) && catsNode.ValueKind == JsonValueKind.Array)
            {
                return catsNode;
            }
        }
        return payload;
    }

    private static void CollectRawNodes(JsonElement element, string? inheritedParent, int depth, List<RawNode> output)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var id = ReadId(item, "id", "cate_id", "categoryId", "category_id", "value");
            var name = ReadString(item, "name", "cate_name", "categoryName", "label") ?? id;
            var explicitParent = ReadId(item, "parentId", "parentCateId", "parent_cate_id", "pid");
            var parentId = !string.IsNullOrWhiteSpace(explicitParent) && explicitParent != "0"
                ? explicitParent
                : inheritedParent;
            var nodeDepth = ReadInt(item, "depth", depth);

            if (!string.IsNullOrWhiteSpace(id) && id != "0")
            {
                output.Add(new RawNode(id, name ?? id, parentId, nodeDepth));
            }

            foreach (var childProp in new[] { "children", "items", "sub_cate_list", "cate_list" })
            {
                if (item.TryGetProperty(childProp, out var childrenEl) && childrenEl.ValueKind == JsonValueKind.Array)
                {
                    CollectRawNodes(childrenEl, string.IsNullOrWhiteSpace(id) ? inheritedParent : id, nodeDepth + 1, output);
                    break;
                }
            }
        }
    }

    private static string? ReadString(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!obj.TryGetProperty(key, out var val)) continue;
            if (val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }

    private static string? ReadId(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!obj.TryGetProperty(key, out var val)) continue;
            if (val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
            if (val.ValueKind == JsonValueKind.Number)
            {
                return val.GetRawText();
            }
        }
        return null;
    }

    private static int ReadInt(JsonElement obj, string key, int fallback)
    {
        if (obj.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var num))
        {
            return num;
        }
        return fallback;
    }

    private sealed record RawNode(string Id, string Name, string? ParentId, int Depth);
}
