using System.Text;
using System.Text.Json;
using SqlSugar;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Pipelines;

/// <summary>
/// 通用 Agent 流水线工序执行器：
/// 当 <c>type=auto</c> 的工序配置了 <c>agent</c> 且没有专用 <see cref="IPipelineStageExecutor"/> 时，
/// 自动驱动对应专员（可选按 <c>stage.Skill</c> SOP 切片）调用其真实 MCP/内置工具完成工序。
/// </summary>
public sealed class AgentPipelineStageExecutor(
    AgentCatalog catalog,
    AgentRunner runner,
    SkillCatalog skills,
    ILogger<AgentPipelineStageExecutor> logger,
    ISqlSugarClient? db = null,
    Func<string, SkuProject?>? projectLoader = null) : IAgentStageExecutor
{
    private const int MaxNoteChars = 480;

    public async Task<StageExecutionResult> ExecuteAsync(
        PipelineStageContext context,
        CancellationToken cancellationToken)
    {
        var profile = ResolveAgent(context.Stage.Agent);
        if (profile is null)
        {
            return StageExecutionResult.Fail($"未找到工序指定 Agent：{context.Stage.Agent}");
        }
        if (!profile.Enabled)
        {
            return StageExecutionResult.Fail($"Agent「{profile.DisplayName}({profile.Key})」已停用，无法执行工序 {context.Stage.Code}");
        }

        string? resolvedSkillKey = null;
        if (!string.IsNullOrWhiteSpace(context.Stage.Skill))
        {
            var skill = skills.Get(context.Stage.Skill);
            if (skill is null)
            {
                logger.LogWarning(
                    "流水线工序引用了未落盘 Skill，将按 Agent 默认工具继续: project={Project} stage={Stage} skill={Skill}",
                    context.ProjectNo, context.Stage.Code, context.Stage.Skill);
            }
            else if (!skill.Enabled)
            {
                return StageExecutionResult.Fail($"工序 Skill 已停用: {skill.Code}");
            }
            else if (!SkillRules.AppliesToAgent(skill, profile.Key))
            {
                return StageExecutionResult.Fail($"Skill {skill.Code} 绑定给 {skill.Agent}，不能在由 {profile.Key} 负责的工序执行");
            }
            else if (!SkillRules.AllowsAuto(skill.TriggerMode))
            {
                return StageExecutionResult.Fail($"Skill {skill.Code} 仅支持对话触发（trigger_mode={skill.TriggerMode}），不能在自动管线运行");
            }
            else
            {
                resolvedSkillKey = skill.Code;
            }
        }

        var row = TryLoadProjectMeta(context.ProjectNo);
        var prompt = BuildStagePrompt(context, row, resolvedSkillKey);
        var conversationId = $"pipe:{context.ProjectNo}:{profile.Key}:{context.Stage.Code}";

        AgentRunResult result;
        try
        {
            result = await runner.RunAsync(
                new AgentRunOptions(
                    profile.Key,
                    conversationId,
                    prompt,
                    Attachments: null,
                    Tags: null,
                    SkillKey: resolvedSkillKey,
                    FromPipeline: true),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            return StageExecutionResult.Fail($"[{profile.DisplayName}] {ex.Message}");
        }

        logger.LogInformation(
            "Agent 工序执行结束: project={Project} stage={Stage} agent={Agent} skill={Skill} status={Status} tools={Tools} approvals={Approvals}",
            context.ProjectNo, context.Stage.Code, profile.Key, resolvedSkillKey ?? "-",
            result.Status, result.Trace.Count, result.PendingApprovalIds.Count);

        if (result.PendingApprovalIds.Count > 0)
        {
            var ids = string.Join(", ", result.PendingApprovalIds);
            return StageExecutionResult.Pending(
                Truncate($"[{profile.DisplayName}] 触发人工审批（{ids}），请审批后再继续推进：{result.Output}"));
        }

        if (string.Equals(result.Status, "completed", StringComparison.Ordinal))
        {
            return StageExecutionResult.Ok(
                Truncate($"[{profile.DisplayName} · 工具{result.Trace.Count}次] {result.Output}"));
        }

        return StageExecutionResult.Fail(Truncate($"[{profile.DisplayName}] {result.Message}"));
    }

    private AgentProfile? ResolveAgent(string? rawAgentKey)
    {
        var key = (rawAgentKey ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return null;
        }

        var direct = catalog.Find(key);
        if (direct is not null)
        {
            return direct;
        }

        // 兼容历史配方中的别名（selection → scout）
        if (string.Equals(key, "selection", StringComparison.OrdinalIgnoreCase))
        {
            return catalog.Find("scout");
        }

        return null;
    }

    private SkuProject? TryLoadProjectMeta(string projectNo)
    {
        if (projectLoader is not null)
        {
            return projectLoader(projectNo);
        }

        if (db is null)
        {
            return null;
        }

        try
        {
            return db.Queryable<SkuProject>().First(p => p.ProjectNo == projectNo);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "读取流水线商品元信息失败（不阻断执行）: project={Project}", projectNo);
            return null;
        }
    }

    private static string BuildStagePrompt(
        PipelineStageContext context,
        SkuProject? row,
        string? resolvedSkillKey)
    {
        var stage = context.Stage;
        var sb = new StringBuilder();
        sb.AppendLine($"请执行工作流「{context.Recipe.Name}」({context.Recipe.PipelineId}) 的当前工序：");
        sb.AppendLine($"- 项目编号（taskId）：{context.ProjectNo}");
        if (row is not null)
        {
            if (!string.IsNullOrWhiteSpace(row.Title)) sb.AppendLine($"- 商品/任务标题：{row.Title}");
            if (!string.IsNullOrWhiteSpace(row.CategoryName)) sb.AppendLine($"- 类目名称：{row.CategoryName}");
            if (!string.IsNullOrWhiteSpace(row.BatchId)) sb.AppendLine($"- 批次号：{row.BatchId}");
            if (!string.IsNullOrWhiteSpace(row.ParentProjectNo)) sb.AppendLine($"- 关联前置任务（parentProjectNo）：{row.ParentProjectNo}");
            AppendTaskParams(sb, row.TaskParamsJson);
            if (!string.IsNullOrWhiteSpace(row.TaskPrompt)) sb.AppendLine($"- 附加任务要求：{row.TaskPrompt}");
        }
        if (!string.IsNullOrWhiteSpace(context.Project.SelectionSource))
        {
            sb.AppendLine($"- 触发来源：{context.Project.SelectionSource}");
        }
        sb.AppendLine($"- 当前工序：{stage.Name ?? stage.Code}（code={stage.Code}）");
        if (!string.IsNullOrWhiteSpace(resolvedSkillKey))
        {
            sb.AppendLine($"- 已加载 Skill：{resolvedSkillKey}");
        }
        if (!string.IsNullOrWhiteSpace(stage.Mode))
        {
            sb.AppendLine($"- 执行模式：{stage.Mode}");
        }
        if (!string.IsNullOrWhiteSpace(stage.AutoRule))
        {
            sb.AppendLine($"- 口径约束：{stage.AutoRule}");
        }
        if (!string.IsNullOrWhiteSpace(context.Project.StageNote))
        {
            sb.AppendLine($"- 上一步备注：{context.Project.StageNote}");
        }
        sb.AppendLine();
        sb.AppendLine("请使用你已授权的真实工具完成本工序（若工具需要 taskId 请传上述项目编号），最后用简洁清晰的中文汇总执行结果与核心数据；禁止编造工具返回值，若遇工具不可用或参数缺失请如实说明。");
        return sb.ToString();
    }

    private static void AppendTaskParams(StringBuilder sb, string? taskParamsJson)
    {
        if (string.IsNullOrWhiteSpace(taskParamsJson))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(taskParamsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var valueText = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.True => "是",
                    JsonValueKind.False => "否",
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => prop.Value.GetRawText(),
                };
                if (string.IsNullOrWhiteSpace(valueText))
                {
                    continue;
                }

                if (string.Equals(prop.Name, "categoryId", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"- 目标类目 ID（categoryId）：{valueText}");
                }
                else if (string.Equals(prop.Name, "categoryPath", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"- 目标类目路径：{valueText}");
                }
                else if (string.Equals(prop.Name, "categoryIsLeaf", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"- 类目级别：{(valueText == "是" ? "叶子类目" : "父级类目（含下级子类目）")}");
                }
                else
                {
                    sb.AppendLine($"- 任务参数 {prop.Name}：{valueText}");
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON 格式忽略，不阻断工序执行
        }
    }

    private static string Truncate(string? value)
    {
        var text = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= MaxNoteChars ? text : text[..(MaxNoteChars - 1)] + "…";
    }
}
