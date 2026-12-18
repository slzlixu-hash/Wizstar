using YamlDotNet.Serialization;

namespace Wizstar.Agents.Skills;

/// <summary>
/// 一个 Skill = 连接大模型与 MCP 工具的“作业指导书”（SOP）：
/// 限定执行 Agent、精确切片的工具清单、SOP Prompt 与运行参数。
/// 落盘为 <c>skills/&lt;code&gt;.yaml</c>，保存后热加载。
/// </summary>
public sealed class SkillDefinition
{
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>授权执行 Agent（agents.yaml 的 key；兼容单 Agent 写法）。</summary>
    public string Agent { get; set; } = string.Empty;

    /// <summary>多 Agent 共享安装清单（支持同时绑定多个专家，或 "*" 全局可用）。</summary>
    public List<string> Agents { get; set; } = [];

    /// <summary>技能分类（供专家技能目录分组展示，如：选品洞察 / 供应链与核价 / 内容与合规）。</summary>
    public string? Category { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>chat：对话调用；auto：自动管线触发。</summary>
    public string TriggerMode { get; set; } = "chat";

    /// <summary>精确挂载的工具：serverId.tool / serverId.* / *。</summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>SOP 核心作业指令，运行时拼进该 Agent 的 System Prompt。</summary>
    public string Prompt { get; set; } = string.Empty;

    public double Temperature { get; set; } = 0.7;

    public int MaxOutputTokens { get; set; } = 2048;

    public int Retry { get; set; } = 2;

    [YamlIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourcePath { get; set; }
}

public sealed record SkillIssue(string Level, string Message);

public static class SkillRules
{
    public static readonly System.Text.RegularExpressions.Regex CodePattern =
        new("^[a-z0-9][a-z0-9-_]{1,63}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public const string TriggerChat = "chat";
    public const string TriggerAuto = "auto";
    public const string TriggerBoth = "both";

    public static bool IsValidCode(string? code) =>
        !string.IsNullOrWhiteSpace(code) && CodePattern.IsMatch(code.Trim());

    /// <summary>触发模式支持 chat / auto / both（也兼容 chat,auto 写法）。</summary>
    public static IReadOnlyList<string> TriggerModes(string? mode)
    {
        var parts = (mode ?? string.Empty)
            .Split([',', '，', '+', ' ', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .ToList();
        var chat = parts.Count == 0 || parts.Contains(TriggerChat) || parts.Contains(TriggerBoth);
        var auto = parts.Contains(TriggerAuto) || parts.Contains(TriggerBoth);
        var modes = new List<string>();
        if (chat) modes.Add(TriggerChat);
        if (auto) modes.Add(TriggerAuto);
        return modes.Count == 0 ? [TriggerChat] : modes;
    }

    public static bool AllowsChat(string? mode) => TriggerModes(mode).Contains(TriggerChat);

    public static bool AllowsAuto(string? mode) => TriggerModes(mode).Contains(TriggerAuto);

    /// <summary>判断技能是否适用于指定 Agent（同时兼容单字段 agent 与多字段 agents）。</summary>
    public static bool AppliesToAgent(SkillDefinition? skill, string? agentKey)
    {
        if (skill is null || string.IsNullOrWhiteSpace(agentKey))
        {
            return false;
        }

        var key = agentKey.Trim();
        if (string.Equals(skill.Agent, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(skill.Agent, "*", StringComparison.Ordinal))
        {
            return true;
        }

        return skill.Agents.Any(a =>
            string.Equals(a, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "*", StringComparison.Ordinal));
    }

    public static string NormalizeTriggerMode(string? mode)
    {
        var modes = TriggerModes(mode);
        if (modes.Count >= 2) return TriggerBoth;
        return modes[0];
    }

    public static SkillDefinition Normalize(SkillDefinition draft)
    {
        var primaryAgent = (draft.Agent ?? string.Empty).Trim();
        var mergedAgents = (draft.Agents ?? [])
            .Select(a => (a ?? string.Empty).Trim())
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (primaryAgent.Length > 0 && !mergedAgents.Contains(primaryAgent, StringComparer.OrdinalIgnoreCase))
        {
            mergedAgents.Insert(0, primaryAgent);
        }
        else if (primaryAgent.Length == 0 && mergedAgents.Count > 0)
        {
            primaryAgent = mergedAgents[0];
        }

        return new()
        {
            Code = (draft.Code ?? string.Empty).Trim(),
            Name = (draft.Name ?? string.Empty).Trim(),
            Description = string.IsNullOrWhiteSpace(draft.Description) ? null : draft.Description.Trim(),
            Agent = primaryAgent,
            Agents = mergedAgents,
            Category = string.IsNullOrWhiteSpace(draft.Category) ? null : draft.Category.Trim(),
            Enabled = draft.Enabled,
            TriggerMode = NormalizeTriggerMode(draft.TriggerMode),
            AllowedTools = (draft.AllowedTools ?? [])
                .Select(t => (t ?? string.Empty).Trim())
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            Prompt = (draft.Prompt ?? string.Empty).Trim(),
            Temperature = Math.Clamp(draft.Temperature, 0d, 2d),
            MaxOutputTokens = Math.Clamp(draft.MaxOutputTokens, 128, 32_000),
            Retry = Math.Clamp(draft.Retry, 0, 5),
            SourcePath = draft.SourcePath,
        };
    }
}
