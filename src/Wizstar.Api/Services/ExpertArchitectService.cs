using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;

namespace Wizstar.Api.Services;

public sealed record ArchitectMessage(string Role, string Content);

public sealed record ExpertBlueprint(
    string Key,
    string DisplayName,
    string Category,
    string Style,
    string Tone,
    string Avatar,
    string Description,
    string SystemPrompt,
    IReadOnlyList<string> RecommendedPlugins,
    IReadOnlyList<string> RecommendedSkills,
    IReadOnlyList<string> QuickPrompts);

public sealed record ArchitectChatResult(
    string Mode,
    string Reply,
    ExpertBlueprint Blueprint);

/// <summary>
/// 对话式 / 引导式专家架构师：
///  - 根据用户自然语言描述（支持多轮对话微调），自动生成或更新完整的「专家蓝图」；
///  - 有真实大模型时走 LLM 结构化输出；离线或解析失败时无缝回退本地电商领域启发式规则，确保零阻力可创建。
/// </summary>
public sealed partial class ExpertArchitectService(
    ChatClientProvider chatProvider,
    PluginCatalogService pluginCatalog,
    SkillCatalog skillCatalog,
    ILogger<ExpertArchitectService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [GeneratedRegex(@"\{[\s\S]*\}", RegexOptions.Compiled)]
    private static partial Regex JsonObjectRegex();

    public async Task<ArchitectChatResult> DesignAsync(
        IReadOnlyList<ArchitectMessage> messages,
        ExpertBlueprint? currentDraft,
        CancellationToken ct = default)
    {
        var userMessages = (messages ?? [])
            .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.Content))
            .ToList();
        var latestUser = userMessages.LastOrDefault(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content?.Trim()
            ?? userMessages.LastOrDefault()?.Content?.Trim()
            ?? string.Empty;

        var plugins = pluginCatalog.ListCatalog();
        var skills = skillCatalog.All().Where(s => s.Enabled).ToList();
        var handle = chatProvider.Get();

        if (string.Equals(handle.Mode, "live", StringComparison.OrdinalIgnoreCase) && latestUser.Length > 0)
        {
            try
            {
                var llmResult = await TryDesignWithLlmAsync(handle.Client, userMessages, currentDraft, plugins, skills, ct)
                    .ConfigureAwait(false);
                if (llmResult is not null)
                {
                    return llmResult;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "对话建专家调用大模型失败，回退规则引擎");
            }
        }

        var fallback = BuildHeuristicBlueprint(latestUser, currentDraft, plugins, skills);
        var reply = BuildHeuristicReply(fallback, plugins);
        return new ArchitectChatResult(
            string.Equals(handle.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "rule_fallback" : "offline",
            reply,
            fallback);
    }

    private async Task<ArchitectChatResult?> TryDesignWithLlmAsync(
        IChatClient client,
        IReadOnlyList<ArchitectMessage> messages,
        ExpertBlueprint? currentDraft,
        IReadOnlyList<PluginCatalogItem> plugins,
        IReadOnlyList<SkillDefinition> skills,
        CancellationToken ct)
    {
        var pluginList = string.Join("\n", plugins.Select(p => $"- {p.Id}: {p.Name}（{p.Description}）"));
        var skillList = string.Join("\n", skills.Select(s => $"- {s.Code}: {s.Name}（分类：{s.Category ?? "通用"}；{s.Description ?? ""}）"));

        var sb = new StringBuilder();
        sb.AppendLine("你是 Wizstar 电商 AI 团队的「专家架构师」，负责通过对话帮用户快速设计好用的 AI 专家。");
        sb.AppendLine("请只输出一个合法 JSON 对象（不要用 Markdown 代码块以外的废话），格式严格如下：");
        sb.AppendLine("""
            {
              "reply": "用简短友好的中文告诉用户你设计/调整了什么，并可提示还能微调哪里",
              "blueprint": {
                "key": "英文小写短标识，如 women-sunscreen-scout",
                "displayName": "中文专家名，如 防晒衣选品专家",
                "category": "选品洞察|供应链采购|内容创作|店铺上架|经营分析|履约售后|通用",
                "style": "专业|友好|创意|简洁|随意|专家",
                "tone": "cyan|green|blue|violet|amber|rose|slate",
                "avatar": "scout|sourcing|creative|publisher|analyst|fulfillment|service",
                "description": "1-2句直白说明这个专家做什么",
                "systemPrompt": "结构化且可执行的中文人设指令",
                "recommendedPlugins": ["必须从下方插件 id 中挑选"],
                "recommendedSkills": ["必须从下方技能 code 中挑选"],
                "quickPrompts": ["2-3条推荐快捷指令"]
              }
            }
            """);
        sb.AppendLine("\n【可用插件】\n" + pluginList);
        sb.AppendLine("\n【可用技能】\n" + skillList);
        if (currentDraft is not null)
        {
            sb.AppendLine("\n【当前已有草稿（请在此基础上按用户最新要求增量调整）】\n"
                + JsonSerializer.Serialize(currentDraft, JsonOptions));
        }

        var chatMessages = new List<ChatMessage> { new(ChatRole.System, sb.ToString()) };
        foreach (var msg in messages.TakeLast(10))
        {
            var role = string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? ChatRole.Assistant
                : ChatRole.User;
            chatMessages.Add(new ChatMessage(role, msg.Content));
        }

        var response = await client.GetResponseAsync(
            chatMessages,
            new ChatOptions { MaxOutputTokens = 1600, Temperature = 0.4f },
            ct).ConfigureAwait(false);

        var rawText = string.Concat(response.Messages.SelectMany(m => m.Contents).OfType<TextContent>().Select(t => t.Text)).Trim();
        var match = JsonObjectRegex().Match(rawText);
        if (!match.Success)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(match.Value);
        var root = doc.RootElement;
        if (!root.TryGetProperty("blueprint", out var bpNode) || bpNode.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var validPlugins = plugins.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var validSkills = skills.Select(s => s.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var parsed = JsonSerializer.Deserialize<ExpertBlueprint>(bpNode.GetRawText(), JsonOptions);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.DisplayName))
        {
            return null;
        }

        var normalized = NormalizeBlueprint(parsed, validPlugins, validSkills);
        var reply = root.TryGetProperty("reply", out var replyNode) && replyNode.ValueKind == JsonValueKind.String
            ? replyNode.GetString() ?? BuildHeuristicReply(normalized, plugins)
            : BuildHeuristicReply(normalized, plugins);

        return new ArchitectChatResult("live", reply, normalized);
    }

    private static ExpertBlueprint BuildHeuristicBlueprint(
        string prompt,
        ExpertBlueprint? current,
        IReadOnlyList<PluginCatalogItem> plugins,
        IReadOnlyList<SkillDefinition> skills)
    {
        var text = prompt ?? string.Empty;
        var lower = text.ToLowerInvariant();
        var validPlugins = plugins.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var validSkills = skills.Select(s => s.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var style = current?.Style ?? "专业";
        foreach (var candidate in new[] { "专业", "友好", "创意", "简洁", "随意", "专家" })
        {
            if (text.Contains(candidate, StringComparison.Ordinal))
            {
                style = candidate;
                break;
            }
        }

        var pickedPlugins = new HashSet<string>(current?.RecommendedPlugins ?? [], StringComparer.OrdinalIgnoreCase);
        var pickedSkills = new HashSet<string>(current?.RecommendedSkills ?? [], StringComparer.OrdinalIgnoreCase);
        var category = current?.Category ?? "通用";
        var tone = current?.Tone ?? "cyan";
        var avatar = current?.Avatar ?? "scout";
        var displayName = current?.DisplayName ?? string.Empty;
        var key = current?.Key ?? string.Empty;

        if (ContainsAny(lower, "选品", "罗盘", "榜单", "爆款", "热销", "市场", "compass"))
        {
            category = "选品洞察";
            tone = "cyan";
            avatar = "scout";
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "选品分析专家";
            if (string.IsNullOrWhiteSpace(key)) key = "custom-scout";
            AddIfValid(pickedPlugins, validPlugins, "mcp-douyin-compass", "pack-compass-category", "pack-candidate-pool");
            AddIfValid(pickedSkills, validSkills, "trend-spotting-sop", "compass-nine-rank-sop");
        }

        if (ContainsAny(lower, "1688", "采购", "找货", "供应商", "比价", "议价", "货源", "工厂"))
        {
            if (category == "通用") category = "供应链采购";
            tone = "green";
            avatar = "sourcing";
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "1688 采购专家";
            if (string.IsNullOrWhiteSpace(key)) key = "custom-sourcing";
            AddIfValid(pickedPlugins, validPlugins, "mcp-1688", "pack-candidate-pool", "pack-sourcing-calc");
            AddIfValid(pickedSkills, validSkills, "supplier-qualification-check", "price-negotiation-sop");
        }

        if (ContainsAny(lower, "内容", "文案", "主图", "视频", "脚本", "创意", "flow", "视觉", "广告"))
        {
            if (category == "通用") category = "内容创作";
            tone = "rose";
            avatar = "creative";
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "电商内容编导";
            if (string.IsNullOrWhiteSpace(key)) key = "custom-creative";
            AddIfValid(pickedPlugins, validPlugins, "mcp-google-flow", "mcp-1688");
            AddIfValid(pickedSkills, validSkills, "product-visual-storyboard", "ad-law-compliance-check");
        }

        if (ContainsAny(lower, "上架", "微信小店", "小店", "草稿", "类目", "刊登", "publish"))
        {
            if (category == "通用") category = "店铺上架";
            tone = "blue";
            avatar = "publisher";
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "店铺上架专家";
            if (string.IsNullOrWhiteSpace(key)) key = "custom-publisher";
            AddIfValid(pickedPlugins, validPlugins, "mcp-weixin-shop", "mcp-1688");
            AddIfValid(pickedSkills, validSkills, "category-attribute-mapping", "anti-duplicate-listing-sop");
        }

        if (ContainsAny(lower, "分析", "数据", "毛利", "复盘", "指标"))
        {
            if (category == "通用") category = "经营分析";
            tone = "amber";
            avatar = "analyst";
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "经营数据分析专家";
            if (string.IsNullOrWhiteSpace(key)) key = "custom-analyst";
            AddIfValid(pickedPlugins, validPlugins, "pack-candidate-pool", "pack-sourcing-calc", "pack-ai-review");
            AddIfValid(pickedSkills, validSkills, "margin-risk-assessment");
        }

        if (ContainsAny(lower, "售后", "客服", "退货", "退款", "履约", "订单"))
        {
            if (category == "通用") category = "履约售后";
            tone = "slate";
            avatar = "service";
            if (string.IsNullOrWhiteSpace(displayName)) displayName = "售后风控专家";
            if (string.IsNullOrWhiteSpace(key)) key = "custom-service";
            AddIfValid(pickedPlugins, validPlugins, "pack-scratch-note");
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = "电商运营专家";
            key = "custom-expert";
        }

        if (pickedPlugins.Count == 0)
        {
            AddIfValid(pickedPlugins, validPlugins, "pack-scratch-note");
        }

        var description = text.Length > 0
            ? (text.Length <= 80 ? text : text[..80] + "…")
            : (current?.Description ?? $"专注于{category}任务的智能专家。");

        var systemPrompt = AgentStore.BuildDefaultPrompt(displayName, description, style);
        var quickPrompts = current?.QuickPrompts is { Count: > 0 }
            ? current.QuickPrompts
            : [$"帮我处理当前{category}任务", $"输出一份{displayName}核查清单"];

        return NormalizeBlueprint(new ExpertBlueprint(
            key,
            displayName,
            category,
            style,
            tone,
            avatar,
            description,
            systemPrompt,
            pickedPlugins.ToList(),
            pickedSkills.ToList(),
            quickPrompts), validPlugins, validSkills);
    }

    private static ExpertBlueprint NormalizeBlueprint(
        ExpertBlueprint raw,
        HashSet<string> validPlugins,
        HashSet<string> validSkills)
    {
        var key = Regex.Replace((raw.Key ?? "custom-expert").Trim().ToLowerInvariant(), "[^a-z0-9-_]+", "-").Trim('-');
        if (key.Length < 2) key = "custom-expert";

        var style = AgentStore.NormalizeStyle(raw.Style);
        var displayName = raw.DisplayName.Trim();
        var description = string.IsNullOrWhiteSpace(raw.Description) ? $"{displayName}，协助处理日常电商业务。" : raw.Description.Trim();
        var systemPrompt = string.IsNullOrWhiteSpace(raw.SystemPrompt)
            ? AgentStore.BuildDefaultPrompt(displayName, description, style)
            : raw.SystemPrompt.Trim();

        return new ExpertBlueprint(
            key,
            displayName,
            string.IsNullOrWhiteSpace(raw.Category) ? "通用" : raw.Category.Trim(),
            style,
            string.IsNullOrWhiteSpace(raw.Tone) ? "cyan" : raw.Tone.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(raw.Avatar) ? "scout" : raw.Avatar.Trim().ToLowerInvariant(),
            description,
            systemPrompt,
            (raw.RecommendedPlugins ?? []).Where(validPlugins.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            (raw.RecommendedSkills ?? []).Where(validSkills.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            (raw.QuickPrompts ?? []).Where(q => !string.IsNullOrWhiteSpace(q)).Take(4).ToList());
    }

    private static string BuildHeuristicReply(ExpertBlueprint bp, IReadOnlyList<PluginCatalogItem> plugins)
    {
        var byId = plugins.ToDictionary(p => p.Id, p => p.Name, StringComparer.OrdinalIgnoreCase);
        var pluginNames = bp.RecommendedPlugins
            .Select(id => byId.TryGetValue(id, out var n) ? n : id)
            .ToList();
        var pluginText = pluginNames.Count > 0 ? string.Join("、", pluginNames) : "基础工作台能力";
        return $"已为你设计好「{bp.DisplayName}」（风格：{bp.Style}，分类：{bp.Category}），并自动配置插件：{pluginText}。" +
               "你可以在右侧预览并直接创建，也可以继续告诉我需要调整插件或风格。";
    }

    private static void AddIfValid(HashSet<string> target, HashSet<string> valid, params string[] ids)
    {
        foreach (var id in ids)
        {
            if (valid.Contains(id))
            {
                target.Add(id);
            }
        }
    }

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.OrdinalIgnoreCase));
}
