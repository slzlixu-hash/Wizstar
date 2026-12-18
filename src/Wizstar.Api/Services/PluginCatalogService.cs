using Wizstar.Agents.Profiles;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Api.Services;

/// <summary>插件目录条目：把底层 MCP 服务与平台内置复合能力收敛成开关友好的能力包。</summary>
public sealed record PluginCatalogItem(
    string Id,
    string Name,
    string Description,
    string Kind,
    string Icon,
    string State,
    int ToolCount,
    bool OnDemand,
    IReadOnlyList<string> ToolPatterns,
    string? ServerId);

public sealed record AgentPluginView(
    string Id,
    string Name,
    string Description,
    string Kind,
    string Icon,
    string State,
    int ToolCount,
    bool Enabled,
    bool HasCustomSlice,
    string? ServerId);

/// <summary>
/// 插件能力包目录：
///  - 把「MCP 服务的海量接口」与「Api-* 复合能力」聚合成类似 Accio「插件」Tab 的直观能力开关；
///  - 开关操作会同步更新 Agent 的 allowedTools（并在开启时清理阻断该 MCP 的空切片）；
///  - 依然保留高阶「MCP 逐工具切片（agent-mcp-policies.json）」兼容，高级用户可按需微调。
/// </summary>
public sealed class PluginCatalogService(
    McpCatalog mcpCatalog,
    IEnumerable<IToolProvider> toolProviders,
    AgentCatalog agentCatalog,
    AgentStore agentStore,
    AgentMcpPolicyStore policyStore,
    ILogger<PluginCatalogService> logger)
{
    private sealed record BuiltinPackDef(
        string Id,
        string Name,
        string Description,
        string Icon,
        string ServerId,
        IReadOnlyList<string> ToolPatterns);

    private static readonly IReadOnlyList<BuiltinPackDef> BuiltinPacks =
    [
        new(
            "pack-compass-category",
            "抖店罗盘实时类目树",
            "按关键词模糊检索抖店经营类目与叶子 ID，避免全量类目树超长截断。",
            "compass",
            "Api-CompassCategory",
            ["Api-CompassCategory.*"]),
        new(
            "pack-compass-ninerank",
            "罗盘九榜入池引擎",
            "自动合并去重抖店罗盘九大榜单并写入候选池，完成两表标题查重。",
            "layers",
            "Api-CompassNineRank",
            ["Api-CompassNineRank.*"]),
        new(
            "pack-candidate-pool",
            "候选商品池管理",
            "查询、筛选与推进选品候选池商品状态，沉淀可立项清单。",
            "database",
            "Api-CandidatePool",
            ["Api-CandidatePool.*"]),
        new(
            "pack-sourcing-calc",
            "批量 1688 寻源与毛利核算",
            "针对候选商品批量以图搜同款并按佣金、运费核算预估毛利率。",
            "calculator",
            "Api-Sourcing",
            ["Api-Sourcing.*"]),
        new(
            "pack-ai-review",
            "AI 批量初审打分",
            "基于规则与大模型 Map-Reduce 批量初审候选款风险与立项潜力。",
            "shield",
            "Api-Review",
            ["Api-Review.*"]),
        new(
            "pack-scratch-note",
            "工作台便签与纪要",
            "支持专家在会话中记录与读取工作记忆便签、风控备注与待办事项。",
            "file-text",
            "builtin",
            ["builtin.save_scratch_note", "builtin.read_scratch_notes"]),
    ];

    private static readonly IReadOnlyDictionary<string, (string Title, string Desc, string Icon)> KnownMcpMeta =
        new Dictionary<string, (string, string, string)>(StringComparer.OrdinalIgnoreCase)
        {
            ["mcp-1688"] = ("1688 采购工具集", "连接 1688 货源库：以图搜同款、比价、起订量、工厂资质与采购单检索。", "package"),
            ["mcp-douyin-compass"] = ("抖店罗盘选品", "读取抖店罗盘实时类目榜单、搜索飙升词与竞品热度数据。", "trending-up"),
            ["mcp-google-flow"] = ("Google Flow 素材工坊", "调用 Google Flow 生成商品场景图、分镜渲染与带货短视频。", "film"),
            ["mcp-weixin-shop"] = ("微信小店店铺工具集", "管理微信小店商品草稿、类目属性校验、素材上传与安全上架。", "shopping-bag"),
        };

    public IReadOnlyList<PluginCatalogItem> ListCatalog()
    {
        var allTools = toolProviders.SelectMany(p => p.ListTools()).ToList();
        var items = new List<PluginCatalogItem>();

        foreach (var snapshot in mcpCatalog.ListSnapshots())
        {
            var cfg = mcpCatalog.GetConfig(snapshot.Id);
            var onDemand = cfg?.ToolLoading is { } tl
                && !string.Equals(McpToolLoadingConfig.NormalizeMode(tl.Mode), McpToolLoadingConfig.ModeEager, StringComparison.Ordinal);

            var meta = KnownMcpMeta.TryGetValue(snapshot.Id, out var known)
                ? known
                : (snapshot.Name, $"外部 MCP 服务（{snapshot.Transport.ToUpperInvariant()} · {snapshot.Url ?? snapshot.Id}）", "plug");

            var patterns = new List<string> { $"{snapshot.Id}.*" };
            if (onDemand)
            {
                patterns.Add("builtin.search_tools");
                patterns.Add("builtin.load_tools");
            }

            items.Add(new PluginCatalogItem(
                snapshot.Id,
                string.IsNullOrWhiteSpace(snapshot.Name) ? meta.Item1 : snapshot.Name,
                meta.Item2,
                "mcp",
                meta.Item3,
                snapshot.State,
                snapshot.ToolCount,
                onDemand,
                patterns,
                snapshot.Id));
        }

        foreach (var pack in BuiltinPacks)
        {
            var count = allTools.Count(t => string.Equals(t.ServerId, pack.ServerId, StringComparison.OrdinalIgnoreCase));
            items.Add(new PluginCatalogItem(
                pack.Id,
                pack.Name,
                pack.Description,
                "platform",
                pack.Icon,
                count > 0 ? "ready" : "offline",
                count,
                false,
                pack.ToolPatterns,
                null));
        }

        return items;
    }

    public IReadOnlyList<AgentPluginView> ListForAgent(string agentKey)
    {
        var profile = agentCatalog.Find(agentKey)
            ?? throw ApiException.Validation($"专家不存在: {agentKey}");

        var catalog = ListCatalog();
        var slices = policyStore.GetAgentSlices(profile.Key);
        var wildcard = profile.AllowedTools.Contains("*", StringComparer.Ordinal);

        return catalog.Select(item =>
        {
            var primary = item.ToolPatterns[0];
            var hasPattern = wildcard
                || profile.AllowedTools.Any(a => PatternCovers(a, primary));

            IReadOnlyList<string>? slice = null;
            var hasSlice = !string.IsNullOrWhiteSpace(item.ServerId) && slices.TryGetValue(item.ServerId, out slice);

            var enabled = hasSlice
                ? slice!.Count > 0 && hasPattern
                : hasPattern;

            return new AgentPluginView(
                item.Id,
                item.Name,
                item.Description,
                item.Kind,
                item.Icon,
                item.State,
                item.ToolCount,
                enabled,
                hasSlice && slice!.Count > 0,
                item.ServerId);
        }).ToList();
    }

    public IReadOnlyList<AgentPluginView> SetAgentPlugins(string agentKey, IReadOnlyList<string> enabledPluginIds)
    {
        var profile = agentCatalog.Find(agentKey)
            ?? throw ApiException.Validation($"专家不存在: {agentKey}");

        var catalog = ListCatalog();
        var byId = catalog.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var requested = (enabledPluginIds ?? [])
            .Select(id => (id ?? string.Empty).Trim())
            .Where(id => id.Length > 0 && byId.ContainsKey(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var hasWildcard = profile.AllowedTools.Contains("*", StringComparer.Ordinal);

        if (hasWildcard)
        {
            // 对通配授权角色（如 commander）：通过 MCP 切片保留精细控制
            foreach (var item in catalog.Where(c => !string.IsNullOrWhiteSpace(c.ServerId)))
            {
                if (requested.Contains(item.Id))
                {
                    policyStore.ClearSlice(profile.Key, item.ServerId!);
                }
                else
                {
                    policyStore.SetSlice(profile.Key, item.ServerId!, []);
                }
            }
        }
        else
        {
            // 移除所有插件管理的旧模式，保留基础内置与委派工具（如 get_workspace_status / query_result / delegate.*）
            var managedPatterns = catalog
                .SelectMany(c => c.ToolPatterns)
                .Where(p => p != "builtin.search_tools" && p != "builtin.load_tools")
                .ToHashSet(StringComparer.Ordinal);

            var nextTools = profile.AllowedTools
                .Where(t => !managedPatterns.Contains(t))
                .Where(t => !IsCoveredByRemovedMcp(t, catalog, requested))
                .ToList();

            var needsOnDemand = false;
            foreach (var pluginId in requested)
            {
                var item = byId[pluginId];
                foreach (var pattern in item.ToolPatterns)
                {
                    if (!nextTools.Contains(pattern, StringComparer.Ordinal))
                    {
                        nextTools.Add(pattern);
                    }
                }
                if (item.OnDemand)
                {
                    needsOnDemand = true;
                }
                if (!string.IsNullOrWhiteSpace(item.ServerId))
                {
                    var slice = policyStore.GetSlice(profile.Key, item.ServerId);
                    if (slice is { Count: 0 })
                    {
                        policyStore.ClearSlice(profile.Key, item.ServerId);
                    }
                }
            }

            if (!needsOnDemand)
            {
                nextTools.RemoveAll(t => t is "builtin.search_tools" or "builtin.load_tools");
            }

            // 清理被关闭插件的空/旧切片，避免切换后残留
            foreach (var item in catalog.Where(c => !string.IsNullOrWhiteSpace(c.ServerId) && !requested.Contains(c.Id)))
            {
                if (policyStore.GetSlice(profile.Key, item.ServerId!) is not null)
                {
                    policyStore.ClearSlice(profile.Key, item.ServerId!);
                }
            }

            if (!nextTools.Contains("builtin.get_workspace_status", StringComparer.Ordinal))
            {
                nextTools.Add("builtin.get_workspace_status");
            }
            if (!nextTools.Contains("builtin.query_result", StringComparer.Ordinal))
            {
                nextTools.Add("builtin.query_result");
            }

            agentStore.Update(profile.Key, new AgentUpdateDraft(AllowedTools: nextTools));
        }

        logger.LogInformation("专家插件已更新: agent={Agent} plugins=[{Plugins}]",
            profile.Key, string.Join(", ", requested));

        return ListForAgent(profile.Key);
    }

    /// <summary>将插件 ID 列表展开为 allowedTools（供克隆模板与对话创建专家使用）。</summary>
    public List<string> ResolveAllowedToolsForPlugins(IEnumerable<string> pluginIds)
    {
        var byId = ListCatalog().ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var tools = new List<string>
        {
            "builtin.get_workspace_status",
            "builtin.query_result"
        };

        foreach (var id in pluginIds ?? [])
        {
            if (!byId.TryGetValue((id ?? string.Empty).Trim(), out var item))
            {
                continue;
            }
            foreach (var pattern in item.ToolPatterns)
            {
                if (!tools.Contains(pattern, StringComparer.Ordinal))
                {
                    tools.Add(pattern);
                }
            }
        }

        return tools;
    }

    private static bool IsCoveredByRemovedMcp(
        string allowedEntry,
        IReadOnlyList<PluginCatalogItem> catalog,
        HashSet<string> requested)
    {
        foreach (var item in catalog)
        {
            if (string.IsNullOrWhiteSpace(item.ServerId) || requested.Contains(item.Id))
            {
                continue;
            }
            if (string.Equals(allowedEntry, item.ServerId + ".*", StringComparison.Ordinal)
                || allowedEntry.StartsWith(item.ServerId + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool PatternCovers(string allowedEntry, string targetPattern)
    {
        if (string.Equals(allowedEntry, "*", StringComparison.Ordinal)
            || string.Equals(allowedEntry, targetPattern, StringComparison.Ordinal))
        {
            return true;
        }

        if (targetPattern.EndsWith(".*", StringComparison.Ordinal))
        {
            var serverPrefix = targetPattern[..^1];
            return allowedEntry.StartsWith(serverPrefix, StringComparison.Ordinal);
        }

        return false;
    }
}
