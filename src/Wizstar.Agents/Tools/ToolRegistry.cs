using System.Security.Cryptography;
using System.Text;

namespace Wizstar.Agents.Tools;

/// <summary>解析后的注册条目：描述符 + 供给器 + 模型可见函数名。</summary>
public sealed record RegisteredTool(ToolDescriptor Descriptor, IToolProvider Provider, string ModelName);

/// <summary>
/// 工具注册表：把所有 IToolProvider 的工具按 Agent 的通配授权清单装配成函数集。
///
/// 2026-11-13 起取消「单次运行工具数硬上限」（原 MaxToolsPerRun）：装配范围完全由
/// agents.yaml 的 allowedTools 授权清单决定，本类只做通配匹配与模型函数名去重，
/// 不再因数量超限拒绝启动。工具可见面的收敛责任前移到授权配置；单个 MCP 服务的
/// 语义工具数仍建议遵守规范 §3 的 ≤10（那是服务侧约定，不是平台硬约束）。
/// </summary>
public sealed class ToolRegistry(
    IEnumerable<IToolProvider> providers,
    ILogger<ToolRegistry> logger,
    Profiles.AgentMcpPolicyStore? policyStore = null)
{
    private readonly IToolProvider[] _providers = providers.ToArray();

    /// <summary>
    /// 按 Agent 授权清单装配工具。授权条目支持 "*"、"serverId.*"、"serverId.tool"。
    /// 若存在 Agent × MCP 服务精确切片，则以该切片完全覆盖该服务的默认授权；
    /// filter 用于运行时动态过滤（如离线服务剔除、dry-run 场景），返回 false 的工具被剔除。
    /// </summary>
    public IReadOnlyList<RegisteredTool> ResolveForAgent(
        Profiles.AgentProfile agent,
        Func<ToolDescriptor, bool>? filter = null,
        Profiles.AgentMcpPolicyStore? policyOverride = null)
    {
        var effectivePolicy = policyOverride ?? policyStore;
        var allTools = new List<(ToolDescriptor Descriptor, IToolProvider Provider)>();
        foreach (var provider in _providers)
        {
            foreach (var tool in provider.ListTools())
            {
                allTools.Add((tool, provider));
            }
        }

        var selected = new List<RegisteredTool>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (descriptor, provider) in allTools)
        {
            if (filter is not null && !filter(descriptor))
            {
                continue;
            }

            var slice = effectivePolicy?.GetSlice(agent.Key, descriptor.ServerId);
            var allowed = slice is not null
                ? MatchesPatternList(slice, descriptor.Name)
                : IsAllowed(agent.AllowedTools, descriptor);
            if (!allowed)
            {
                continue;
            }

            var modelName = ModelFunctionName(descriptor.ServerId, descriptor.Name);
            if (!seen.Add(modelName))
            {
                continue;
            }

            selected.Add(new RegisteredTool(descriptor, provider, modelName));
        }

        logger.LogInformation(
            "Agent 工具装配完成: agent={AgentKey} 工具={Count} ({Tools})",
            agent.Key, selected.Count,
            string.Join(", ", selected.Select(t => t.ModelName)));

        return selected;
    }

    /// <summary>与模型可见函数名对应的反向查找（tool_call 事件归位用）。</summary>
    public static string ModelFunctionName(string serverId, string toolName)
    {
        var serverPart = SanitizeRaw(serverId);
        var toolPart = SanitizeRaw(toolName);

        if (serverPart.Length <= 40 && toolPart.Length <= 40 && serverPart.Length + 2 + toolPart.Length <= 64)
        {
            return $"{serverPart}__{toolPart}";
        }

        var serverPrefix = serverPart.Length <= 24 ? serverPart : serverPart[..24];
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{serverId}.{toolName}"));
        var hash6 = Convert.ToHexString(hashBytes)[..6].ToLowerInvariant();
        var maxToolLen = Math.Max(8, 64 - serverPrefix.Length - 2 - 7);
        var toolPrefix = toolPart.Length <= maxToolLen ? toolPart : toolPart[..maxToolLen];
        return $"{serverPrefix}__{toolPrefix}_{hash6}";
    }

    /// <summary>模型函数名必须是 ^[a-zA-Z0-9_-]{1,64}$（OpenAI 约束）。</summary>
    private static string SanitizeRaw(string value)
    {
        var chars = value.Select(ch =>
            ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' ? ch : '-');
        return new string(chars.ToArray());
    }

    internal static bool IsAllowed(IReadOnlyList<string> allowed, ToolDescriptor descriptor)
    {
        if (allowed.Count == 0)
        {
            return false; // 未声明授权清单 = 一个工具都不给（最小权限）
        }

        var canonical = descriptor.ServerId + "." + descriptor.Name;
        foreach (var entry in allowed)
        {
            var pattern = (entry ?? string.Empty).Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            if (pattern == "*")
            {
                return true;
            }

            if (pattern.EndsWith(".*", StringComparison.Ordinal)
                && canonical.StartsWith(pattern[..^1], StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(pattern, canonical, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MatchesPatternList(IReadOnlyList<string> patterns, string toolName)
    {
        if (patterns.Count == 0)
        {
            return false;
        }

        foreach (var raw in patterns)
        {
            var pattern = (raw ?? string.Empty).Trim();
            if (pattern.Length == 0)
            {
                continue;
            }

            if (string.Equals(pattern, "*", StringComparison.Ordinal)
                || (pattern.EndsWith(".*", StringComparison.Ordinal)
                    && toolName.StartsWith(pattern[..^1], StringComparison.Ordinal))
                || string.Equals(pattern, toolName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
