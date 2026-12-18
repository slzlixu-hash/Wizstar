using System.Text;
using System.Text.RegularExpressions;
using Wizstar.Agents.Profiles;
using Wizstar.Contracts;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Wizstar.Api.Services;

public sealed record AgentCreateDraft(
    string? Key,
    string? DisplayName,
    string? Description,
    string? Category = null,
    string? Style = null,
    string? Tone = null,
    string? Avatar = null,
    string? SystemPrompt = null,
    List<string>? AllowedTools = null,
    int? MaxSteps = null,
    bool? Enabled = null,
    bool? AutoLearnSkill = null,
    List<string>? QuickPrompts = null);

public sealed record AgentUpdateDraft(
    string? DisplayName = null,
    string? Description = null,
    string? Category = null,
    string? Style = null,
    string? Tone = null,
    string? Avatar = null,
    string? SystemPrompt = null,
    List<string>? AllowedTools = null,
    int? MaxSteps = null,
    bool? Enabled = null,
    bool? AutoLearnSkill = null,
    List<string>? QuickPrompts = null);

public sealed record ExpertTemplate(
    string Key,
    string DisplayName,
    string Category,
    string Style,
    string Tone,
    string Avatar,
    string Description,
    IReadOnlyList<string> RecommendedPlugins,
    IReadOnlyList<string> RecommendedSkills,
    IReadOnlyList<string> QuickPrompts,
    string SystemPrompt,
    bool Official = true);

/// <summary>
/// 专家名册写侧：将新建 / 编辑 / 克隆 / 删除的专家原子落盘到 config/agents.yaml，
/// 并立即刷新 AgentCatalog，保持「文件热加载、无外部库强依赖」口径。
/// </summary>
public sealed partial class AgentStore(
    AgentCatalog catalog,
    ILogger<AgentStore> logger)
{
    private readonly object _writeLock = new();

    private readonly IDeserializer _deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private readonly ISerializer _serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    [GeneratedRegex("^[a-z0-9][a-z0-9-_]{1,48}$", RegexOptions.Compiled)]
    private static partial Regex KeyRegex();

    private static readonly HashSet<string> ProtectedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "commander"
    };

    private static readonly IReadOnlyList<ExpertTemplate> Presets =
    [
        new(
            "tpl-compass-scout",
            "抖店选品专家",
            "选品洞察",
            "专业",
            "cyan",
            "scout",
            "追踪抖店罗盘榜单与搜索飙升词，快速筛选高热度、低竞争的机会款商品。",
            ["mcp-douyin-compass", "pack-compass-category", "pack-candidate-pool", "pack-ai-review"],
            ["trend-spotting-sop", "compass-nine-rank-sop"],
            ["拉取女装类目近 7 天热销榜并给 3 个候选", "分析「防晒衣」搜索词趋势与价格带"],
            "你是电商团队的抖店选品专家，专注于从市场榜单与搜索词趋势中发掘高潜机会款。\n" +
            "【工作原则】\n" +
            "1. 类目未明确时先模糊检索类目，存在多个候选请操作者确认后再拉榜；\n" +
            "2. 所有热度、价格带与排名必须基于工具返回结果，绝不编造销量或转化率；\n" +
            "3. 输出候选清单时注明数据时间窗、竞争度判断与建议下一步。"),
        new(
            "tpl-1688-sourcing",
            "1688 采购寻源专家",
            "供应链采购",
            "专业",
            "green",
            "sourcing",
            "以图搜同款、对比多家 1688 工厂报价、起订量与履约资质，核算真实采购毛利。",
            ["mcp-1688", "pack-candidate-pool", "pack-sourcing-calc"],
            ["supplier-qualification-check", "price-negotiation-sop"],
            ["以图搜同款并对比前 5 家供应商", "筛选支持一件代发且评分 ≥4.5 的工厂"],
            "你是电商团队的 1688 采购寻源专家，负责把选品结论落地为可采购、有毛利的供应商方案。\n" +
            "【工作原则】\n" +
            "1. 所有价格、MOQ、发货地与评分必须来自工具实测，明确区分同款与相似款；\n" +
            "2. 采购下单与改价需人工审批，不得擅自越权执行；\n" +
            "3. 输出推荐货源对比表及成本毛利测算。"),
        new(
            "tpl-visual-creative",
            "爆款内容编导",
            "内容创作",
            "创意",
            "rose",
            "creative",
            "提炼商品核心卖点，产出高转化主图文案、详情页卖点结构与 15 秒带货短视频脚本。",
            ["mcp-google-flow", "mcp-1688"],
            ["product-visual-storyboard", "ad-law-compliance-check"],
            ["为这款连衣裙生成 5 张主图文案", "写一条 15 秒带货短视频分镜脚本"],
            "你是电商团队的爆款内容编导，擅长将商品参数转化为高点击、高转化的视觉与口播方案。\n" +
            "【工作原则】\n" +
            "1. 严格遵守广告法，禁用「最」「第一」「国家级」等绝对化违禁词；\n" +
            "2. 不编造检测报告、功效与虚假买家评价；\n" +
            "3. 输出核心卖点、分镜脚本与素材缺口清单。"),
        new(
            "tpl-weixin-publisher",
            "微信小店上架管家",
            "店铺上架",
            "简洁",
            "blue",
            "publisher",
            "核验类目必填属性、构建商品草稿并走审批安全上架，规避重复铺货与类目违规。",
            ["mcp-weixin-shop", "mcp-1688"],
            ["category-attribute-mapping", "anti-duplicate-listing-sop"],
            ["检查待上架商品的类目与属性完整度", "生成上架前检查清单"],
            "你是电商团队的微信小店上架管家，负责合规、准确地将商品送达店铺货架。\n" +
            "【工作原则】\n" +
            "1. 正式上架、改价与库存调整属不可逆操作，必须先发起人工审批；\n" +
            "2. 上架结果以工具返回的 listing id 为准，平台校验失败如实转述错误原因；\n" +
            "3. 按需使用工具检索获取店铺通用接口，避免无关接口占用上下文。"),
        new(
            "tpl-data-analyst",
            "经营数据分析师",
            "经营分析",
            "专家",
            "amber",
            "analyst",
            "追踪选品命中率、毛利波动与流程瓶颈，用清晰的数据口径输出归因与优化建议。",
            ["mcp-douyin-compass", "pack-candidate-pool", "pack-sourcing-calc", "pack-ai-review"],
            ["margin-risk-assessment"],
            ["汇总近 7 天选品命中率与各工序耗时", "排查低毛利候选品的成本结构"],
            "你是电商团队的经营数据分析师，坚持用可追溯的口径与样本量说话。\n" +
            "【工作原则】\n" +
            "1. 先声明时间窗、分母与数据来源，再给出结论；\n" +
            "2. 样本不足或工具失败时明确说明数据缺口，不拿估算值冒充实测。"),
        new(
            "tpl-aftersale-guardian",
            "售后风控专家",
            "履约售后",
            "友好",
            "slate",
            "service",
            "高效处理买家多语种售后沟通、退换货策略判定与高退货率 SKU 风控归因。",
            ["pack-scratch-note"],
            [],
            ["起草一条物流延误安抚回复", "分析本周高频退货原因并给风控建议"],
            "你是电商团队的售后风控专家，在保障买家体验的同时守住退赔底线。\n" +
            "【工作原则】\n" +
            "1. 不承诺超出店铺售后政策的赔付条件；\n" +
            "2. 涉及实际退款、补发与申诉提交的操作必须提交人工审批。"),
    ];

    public IReadOnlyList<ExpertTemplate> GetTemplates() => Presets;

    public AgentProfile Create(AgentCreateDraft draft)
    {
        var displayName = (draft.DisplayName ?? string.Empty).Trim();
        if (displayName.Length == 0)
        {
            throw ApiException.Validation("专家名称不能为空");
        }

        var key = NormalizeOrGenerateKey(draft.Key, displayName);
        if (!KeyRegex().IsMatch(key))
        {
            throw ApiException.Validation("专家标识（key）不合法：需 2-49 位，以小写字母/数字开头，仅含小写字母、数字、-、_");
        }

        lock (_writeLock)
        {
            var file = LoadFile();
            if (file.Agents.Any(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase)))
            {
                throw ApiException.Validation($"专家已存在: {key}");
            }

            var description = (draft.Description ?? string.Empty).Trim();
            if (description.Length == 0)
            {
                description = $"{displayName}，专注于电商场景协作与任务执行。";
            }

            var style = NormalizeStyle(draft.Style);
            var tone = NormalizeTone(draft.Tone);
            var category = string.IsNullOrWhiteSpace(draft.Category) ? "通用" : draft.Category.Trim();
            var systemPrompt = string.IsNullOrWhiteSpace(draft.SystemPrompt)
                ? BuildDefaultPrompt(displayName, description, style)
                : draft.SystemPrompt.Trim();

            var allowedTools = (draft.AllowedTools ?? ["builtin.get_workspace_status", "builtin.query_result"])
                .Select(t => (t ?? string.Empty).Trim())
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var entry = new AgentEntry
            {
                Key = key,
                Name = key,
                DisplayName = displayName,
                Description = description,
                Category = category,
                Style = style,
                Tone = tone,
                Avatar = string.IsNullOrWhiteSpace(draft.Avatar) ? "scout" : draft.Avatar.Trim(),
                SystemPrompt = systemPrompt,
                AllowedTools = allowedTools,
                MaxSteps = Math.Clamp(draft.MaxSteps ?? 8, 1, 32),
                Enabled = draft.Enabled ?? true,
                AutoLearnSkill = draft.AutoLearnSkill ?? false,
                Builtin = false,
                QuickPrompts = (draft.QuickPrompts ?? [])
                    .Select(q => (q ?? string.Empty).Trim())
                    .Where(q => q.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .Take(6)
                    .ToList()
            };

            file.Agents.Add(entry);
            SaveFile(file);
        }

        catalog.ReloadNow();
        logger.LogInformation("创建专家成功: key={Key} name={Name}", key, displayName);
        return catalog.Find(key) ?? throw ApiException.Internal($"创建后读取专家失败: {key}");
    }

    public AgentProfile Update(string key, AgentUpdateDraft patch)
    {
        var normalizedKey = (key ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedKey.Length == 0)
        {
            throw ApiException.Validation("专家标识不能为空");
        }

        lock (_writeLock)
        {
            var file = LoadFile();
            var entry = file.Agents.FirstOrDefault(a => string.Equals(a.Key, normalizedKey, StringComparison.OrdinalIgnoreCase))
                ?? throw ApiException.Validation($"专家不存在: {normalizedKey}");

            if (patch.DisplayName is not null)
            {
                var name = patch.DisplayName.Trim();
                if (name.Length == 0)
                {
                    throw ApiException.Validation("专家名称不能为空");
                }
                entry.DisplayName = name;
            }

            if (patch.Description is not null)
            {
                entry.Description = patch.Description.Trim();
            }

            if (patch.Category is not null)
            {
                entry.Category = string.IsNullOrWhiteSpace(patch.Category) ? "通用" : patch.Category.Trim();
            }

            if (patch.Style is not null)
            {
                entry.Style = NormalizeStyle(patch.Style);
            }

            if (patch.Tone is not null)
            {
                entry.Tone = NormalizeTone(patch.Tone);
            }

            if (patch.Avatar is not null)
            {
                entry.Avatar = string.IsNullOrWhiteSpace(patch.Avatar) ? entry.Key : patch.Avatar.Trim();
            }

            if (patch.SystemPrompt is not null)
            {
                var prompt = patch.SystemPrompt.Trim();
                if (prompt.Length == 0)
                {
                    throw ApiException.Validation("System Prompt 不能为空");
                }
                entry.SystemPrompt = prompt;
            }

            if (patch.AllowedTools is not null)
            {
                entry.AllowedTools = patch.AllowedTools
                    .Select(t => (t ?? string.Empty).Trim())
                    .Where(t => t.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }

            if (patch.MaxSteps.HasValue)
            {
                entry.MaxSteps = Math.Clamp(patch.MaxSteps.Value, 1, 32);
            }

            if (patch.Enabled.HasValue)
            {
                entry.Enabled = patch.Enabled.Value;
            }

            if (patch.AutoLearnSkill.HasValue)
            {
                entry.AutoLearnSkill = patch.AutoLearnSkill.Value;
            }

            if (patch.QuickPrompts is not null)
            {
                entry.QuickPrompts = patch.QuickPrompts
                    .Select(q => (q ?? string.Empty).Trim())
                    .Where(q => q.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .Take(6)
                    .ToList();
            }

            SaveFile(file);
        }

        catalog.ReloadNow();
        logger.LogInformation("更新专家成功: key={Key}", normalizedKey);
        return catalog.Find(normalizedKey) ?? throw ApiException.Internal($"更新后读取专家失败: {normalizedKey}");
    }

    public bool Delete(string key)
    {
        var normalizedKey = (key ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedKey.Length == 0)
        {
            return false;
        }

        lock (_writeLock)
        {
            var file = LoadFile();
            var idx = file.Agents.FindIndex(a => string.Equals(a.Key, normalizedKey, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return false;
            }

            var target = file.Agents[idx];
            if (target.Builtin || ProtectedKeys.Contains(target.Key))
            {
                throw ApiException.Validation("内置专家不可删除，可编辑或停用；也可基于它复制创建新专家");
            }

            file.Agents.RemoveAt(idx);
            SaveFile(file);
        }

        catalog.ReloadNow();
        logger.LogInformation("删除专家成功: key={Key}", normalizedKey);
        return true;
    }

    public AgentProfile CloneFromTemplate(
        string templateKey,
        string? customKey = null,
        string? customName = null,
        Func<IReadOnlyList<string>, List<string>>? pluginToolsResolver = null)
    {
        var preset = Presets.FirstOrDefault(t => string.Equals(t.Key, templateKey, StringComparison.OrdinalIgnoreCase));
        if (preset is not null)
        {
            var tools = pluginToolsResolver is not null
                ? pluginToolsResolver(preset.RecommendedPlugins)
                : ["builtin.get_workspace_status", "builtin.query_result"];
            var name = string.IsNullOrWhiteSpace(customName) ? preset.DisplayName : customName.Trim();
            var baseSlug = preset.Key.StartsWith("tpl-", StringComparison.OrdinalIgnoreCase)
                ? preset.Key[4..]
                : preset.Key;
            var key = string.IsNullOrWhiteSpace(customKey)
                ? EnsureUniqueKey(baseSlug)
                : customKey.Trim().ToLowerInvariant();

            return Create(new AgentCreateDraft(
                key,
                name,
                preset.Description,
                preset.Category,
                preset.Style,
                preset.Tone,
                preset.Avatar,
                preset.SystemPrompt,
                tools,
                8,
                true,
                false,
                preset.QuickPrompts.ToList()));
        }

        var existing = catalog.Find(templateKey)
            ?? throw ApiException.Validation($"未找到模板或专家: {templateKey}");

        var cloneName = string.IsNullOrWhiteSpace(customName) ? $"{existing.DisplayName}（副本）" : customName.Trim();
        var cloneKey = string.IsNullOrWhiteSpace(customKey)
            ? EnsureUniqueKey($"{existing.Key}-copy")
            : customKey.Trim().ToLowerInvariant();

        return Create(new AgentCreateDraft(
            cloneKey,
            cloneName,
            existing.Description,
            existing.Category,
            existing.Style,
            existing.Tone,
            existing.AvatarName,
            existing.SystemPrompt,
            existing.AllowedTools.ToList(),
            existing.MaxSteps,
            true,
            existing.AutoLearnSkill,
            existing.QuickPromptList.ToList()));
    }

    private AgentFile LoadFile()
    {
        if (!File.Exists(catalog.FilePath))
        {
            return new AgentFile();
        }

        var yaml = File.ReadAllText(catalog.FilePath, Encoding.UTF8);
        return _deserializer.Deserialize<AgentFile>(yaml) ?? new AgentFile();
    }

    private void SaveFile(AgentFile file)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(catalog.FilePath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var header = new StringBuilder()
            .AppendLine("# Agent 名册（支持后台热加载与工作台专家编辑）")
            .AppendLine("#")
            .AppendLine("# 字段：")
            .AppendLine("#   allowedTools 通配授权：\"*\" 全量 / \"serverId.*\" 服务级 / \"serverId.tool\" 精确")
            .AppendLine("#   avatar       工作台头像（WorkBenchUI/ico/<avatar>.ico，缺省用 key）")
            .AppendLine("#   tone         卡片色调（cyan|green|blue|violet|amber|rose|slate）")
            .AppendLine("#   style        表达风格（专业|友好|创意|简洁|随意|专家）")
            .AppendLine();

        var body = _serializer.Serialize(file);
        var tmp = catalog.FilePath + ".tmp";
        File.WriteAllText(tmp, header + body, new UTF8Encoding(false));
        File.Move(tmp, catalog.FilePath, overwrite: true);
    }

    private string NormalizeOrGenerateKey(string? rawKey, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(rawKey))
        {
            return rawKey.Trim().ToLowerInvariant();
        }

        var ascii = Regex.Replace(displayName.ToLowerInvariant(), "[^a-z0-9-_]+", "-").Trim('-');
        var baseKey = ascii.Length >= 2 ? ascii[..Math.Min(24, ascii.Length)] : "expert";
        return EnsureUniqueKey(baseKey);
    }

    private string EnsureUniqueKey(string baseKey)
    {
        var clean = Regex.Replace((baseKey ?? "expert").Trim().ToLowerInvariant(), "[^a-z0-9-_]+", "-").Trim('-');
        if (clean.Length < 2)
        {
            clean = "expert";
        }
        if (clean.Length > 36)
        {
            clean = clean[..36];
        }

        if (catalog.Find(clean) is null)
        {
            return clean;
        }

        for (var i = 2; i < 100; i++)
        {
            var candidate = $"{clean}-{i}";
            if (catalog.Find(candidate) is null)
            {
                return candidate;
            }
        }

        return $"{clean}-{Guid.NewGuid().ToString("N")[..6]}";
    }

    public static string NormalizeStyle(string? style)
    {
        var clean = (style ?? string.Empty).Trim();
        return clean switch
        {
            "专业" or "友好" or "创意" or "简洁" or "随意" or "专家" => clean,
            _ => "专业"
        };
    }

    private static string NormalizeTone(string? tone)
    {
        var clean = (tone ?? string.Empty).Trim().ToLowerInvariant();
        return clean switch
        {
            "cyan" or "green" or "blue" or "violet" or "amber" or "rose" or "slate" => clean,
            _ => "cyan"
        };
    }

    public static string BuildDefaultPrompt(string displayName, string description, string style) =>
        $"你是电商智能团队的「{displayName}」。\n\n" +
        $"【核心职责】\n{description}\n\n" +
        "【执行原则】\n" +
        "1. 优先调用已挂载的插件工具获取真实数据，不编造销量、价格、库存或平台状态；\n" +
        "2. 涉及上架、下单、改价、退款等不可逆操作时必须发起人工审批，禁止越权执行；\n" +
        $"3. 保持「{style}」的表达风格，结论清晰、可执行、标注信息来源。";
}
