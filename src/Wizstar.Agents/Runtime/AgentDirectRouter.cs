using Wizstar.Agents.Profiles;

namespace Wizstar.Agents.Runtime;

/// <summary>轻量直连路由结果。</summary>
public sealed record AgentDirectRouteResult(
    string TargetAgentKey,
    string EffectiveMessage,
    bool Rerouted,
    string? RouteReason);

/// <summary>
/// 轻量直连路由器：
///  1. 显式点名（如 <c>@scout ...</c> / <c>@选品专家 ...</c>）发送给 <c>commander</c> 时，零延迟直达对应专员；
///  2. 当调用方传入 <c>routeMode="auto"</c> 或 <c>"direct"</c> 且消息明确属于单一专员领域（无跨阶段/流水线字样）时，
///     直接命中目标专员执行，跳过指挥官一次路由 LLM 往返与一次结果复述回合。
/// </summary>
public static class AgentDirectRouter
{
    public const string CommanderKey = "commander";

    private static readonly string[] MultiStageSignals =
    [
        "流水线", "全流程", "从选品到", "一条龙", "阻塞点", "待人工审批", "待审批", "委派", "分派", "协同", "多专员"
    ];

    private static readonly (string AgentKey, string[] Keywords)[] DomainRoutes =
    [
        ("scout", ["抖音罗盘", "罗盘榜单", "热销榜", "飙升榜", "九榜", "选品榜", "搜索词热度"]),
        ("sourcing", ["1688", "以图搜同款", "搜同款", "找货源", "供应商对比", "起订量"]),
        ("creative", ["主图文案", "详情页卖点", "短视频脚本", "带货脚本", "分镜文案"]),
        ("publisher", ["微信小店", "草稿箱", "商品上架", "正式上架", "运费模板", "类目属性映射"]),
        ("analyst", ["经营指标", "执行成功率", "平均耗时", "工序耗时", "渠道转化"]),
        ("fulfillment", ["订单履约", "滞留订单", "分仓", "预估毛利低于", "批量打单"]),
        ("service", ["售后工单", "安抚回复", "退换货", "仅退款", "客诉原因"])
    ];

    public static AgentDirectRouteResult TryRoute(
        AgentCatalog catalog,
        string requestedAgentKey,
        string? message,
        string? skillKey = null,
        string? routeMode = null)
    {
        var originalMessage = message ?? string.Empty;
        if (!string.Equals(requestedAgentKey, CommanderKey, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(originalMessage)
            || !string.IsNullOrWhiteSpace(skillKey))
        {
            return new AgentDirectRouteResult(requestedAgentKey, originalMessage, false, null);
        }

        // ① 显式 @mention 直连（始终生效）
        if (TryMatchMention(catalog, originalMessage, out var mentionedKey, out var strippedMessage))
        {
            return new AgentDirectRouteResult(mentionedKey, strippedMessage, true, $"mention:{mentionedKey}");
        }

        // ② 显式启用 auto/direct 时，走确定性单域意图直连（不额外调 LLM）
        if (!string.Equals(routeMode, "auto", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(routeMode, "direct", StringComparison.OrdinalIgnoreCase))
        {
            return new AgentDirectRouteResult(requestedAgentKey, originalMessage, false, null);
        }

        foreach (var blocker in MultiStageSignals)
        {
            if (originalMessage.Contains(blocker, StringComparison.OrdinalIgnoreCase))
            {
                return new AgentDirectRouteResult(requestedAgentKey, originalMessage, false, null);
            }
        }

        string? matchedAgent = null;
        foreach (var (agentKey, keywords) in DomainRoutes)
        {
            var profile = catalog.Find(agentKey);
            if (profile is null || !profile.Enabled)
            {
                continue;
            }

            if (keywords.Any(kw => originalMessage.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                if (matchedAgent is not null && !string.Equals(matchedAgent, agentKey, StringComparison.OrdinalIgnoreCase))
                {
                    // 命中多个领域，退回 commander 统筹协调
                    return new AgentDirectRouteResult(requestedAgentKey, originalMessage, false, null);
                }

                matchedAgent = agentKey;
            }
        }

        return matchedAgent is not null
            ? new AgentDirectRouteResult(matchedAgent, originalMessage, true, $"domain:{matchedAgent}")
            : new AgentDirectRouteResult(requestedAgentKey, originalMessage, false, null);
    }

    private static bool TryMatchMention(
        AgentCatalog catalog,
        string message,
        out string targetKey,
        out string strippedMessage)
    {
        targetKey = string.Empty;
        strippedMessage = message;

        var trimmed = message.TrimStart();
        if (!trimmed.StartsWith('@') || trimmed.Length < 2)
        {
            return false;
        }

        var specialists = catalog.GetAll()
            .Where(a => a.Enabled && !string.Equals(a.Key, CommanderKey, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => Math.Max(a.Key.Length, a.DisplayName.Length));

        foreach (var profile in specialists)
        {
            if (TryStripPrefix(trimmed, profile.Key, out var rest)
                || (!string.IsNullOrWhiteSpace(profile.DisplayName) && TryStripPrefix(trimmed, profile.DisplayName, out rest)))
            {
                if (!string.IsNullOrWhiteSpace(rest))
                {
                    targetKey = profile.Key;
                    strippedMessage = rest;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryStripPrefix(string trimmedMessage, string token, out string rest)
    {
        rest = string.Empty;
        var candidate = "@" + token;
        if (!trimmedMessage.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmedMessage.Length == candidate.Length)
        {
            return false;
        }

        var nextChar = trimmedMessage[candidate.Length];
        if (!char.IsWhiteSpace(nextChar) && nextChar is not (':' or '：' or ',' or '，'))
        {
            return false;
        }

        rest = trimmedMessage[(candidate.Length + 1)..].TrimStart(' ', '\t', ':', '：', ',', '，');
        return rest.Length > 0;
    }
}
