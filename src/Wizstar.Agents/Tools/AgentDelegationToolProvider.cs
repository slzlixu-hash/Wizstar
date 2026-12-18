using System.Diagnostics;
using System.Text.Json;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Contracts;

namespace Wizstar.Agents.Tools;

/// <summary>
/// 指挥官跨 Agent 任务委派工具供给器（ServerId=delegate）：
/// 让指挥官在单聊/总控台对话中通过工具调用把专业子任务分派给领域专员（如 scout / sourcing / publisher），
/// 被委派专员按自身独立人设、MCP 工具授权、记忆体与 HITL 治理链路真实执行后再汇总回传。
/// </summary>
public sealed class AgentDelegationToolProvider(
    AgentCatalog catalog,
    Func<AgentRunner> runnerFactory,
    ILogger<AgentDelegationToolProvider> logger) : IToolProvider
{
    public const string ServerId = "delegate";
    public const string DispatchToolName = "dispatch_agent";
    public const string ListSpecialistsToolName = "list_specialists";

    private const string HostKey = "commander";
    private const int MaxDelegationDepth = 1;
    private const int MaxTaskLength = 6000;

    private static readonly AsyncLocal<int> DelegationDepth = new();

    private const string ListSchemaJson = """{"type":"object","properties":{},"required":[]}""";

    private const string DispatchSchemaJson = """
    {
      "type": "object",
      "properties": {
        "agentKey": {
          "type": "string",
          "description": "目标专员 key：scout（选品专家，可调用 mcp-douyin-compass）/ sourcing（供应链专家，可调用 mcp-1688）/ creative（内容创作）/ publisher（上架专家）/ analyst（数据分析师）/ fulfillment（订单履约）/ service（售后客服）"
        },
        "task": {
          "type": "string",
          "description": "交给目标专员执行的具体任务指令，需写明目标类目/商品/时间窗或约束条件"
        },
        "skillKey": {
          "type": "string",
          "description": "可选：指定该专员启用的 Skill SOP code，例如 compass-nine-rank-sop"
        },
        "passthrough": {
          "type": "boolean",
          "description": "可选：若该单一专员的输出可直接交付用户、无需指挥官二次汇总或改写，传 true 以跳过指挥官二次复述回合（默认 false）"
        }
      },
      "required": ["agentKey", "task"]
    }
    """;

    public string Kind => "builtin";

    public IReadOnlyList<ToolDescriptor> ListTools() =>
    [
        new(
            ServerId,
            ListSpecialistsToolName,
            "查询当前已启用的专职 Agent 名单、职责说明及工具授权摘要，便于指挥官决定分派对象。",
            ListSchemaJson,
            RiskLevels.Read),
        new(
            ServerId,
            DispatchToolName,
            "由指挥官把专业子任务委派给指定专员执行（可选绑定 Skill），专员使用各自授权的 MCP 工具（如 scout 使用 mcp-douyin-compass、sourcing 使用 mcp-1688）与治理链路执行并返回结构化结论、调用轨迹及待审批 ID。专员可选：scout、sourcing、creative、publisher、analyst、fulfillment、service。",
            DispatchSchemaJson,
            RiskLevels.Read)
    ];

    public async Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        ToolEnvelope envelope = tool.Name switch
        {
            ListSpecialistsToolName => ListSpecialists(context),
            DispatchToolName => await DispatchAgentAsync(arguments, context, cancellationToken).ConfigureAwait(false),
            _ => Fail(ErrorCodes.ValidationError, $"委派工具不存在: {tool.Name}", context.TraceId)
        };

        sw.Stop();
        return envelope with
        {
            Server = new ToolServerInfo(ServerId, "1.0.0", "1.0", sw.ElapsedMilliseconds)
        };
    }

    private ToolEnvelope ListSpecialists(ToolContext context)
    {
        var specialists = catalog.GetAll()
            .Where(a => a.Enabled && !string.Equals(a.Key, HostKey, StringComparison.OrdinalIgnoreCase))
            .Select(a => new
            {
                key = a.Key,
                displayName = a.DisplayName,
                description = a.Description,
                allowedTools = a.AllowedTools,
                maxSteps = a.MaxSteps
            })
            .ToList();

        var data = JsonSerializer.SerializeToElement(new { specialists });
        return new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false);
    }

    private async Task<ToolEnvelope> DispatchAgentAsync(
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(context.AgentKey, HostKey, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ErrorCodes.ValidationError,
                $"仅指挥官（commander）允许跨 Agent 委派任务；当前角色 {context.AgentKey} 请在自身授权范围内直接完成或说明能力边界。",
                context.TraceId);
        }

        if (DelegationDepth.Value >= MaxDelegationDepth)
        {
            return Fail(ErrorCodes.ValidationError,
                $"禁止嵌套委派（最大委派深度为 {MaxDelegationDepth}）；请直接基于现有数据给出结论与下一步，勿继续委派。",
                context.TraceId);
        }

        var rawAgentKey = GetStringArg(arguments, "agentKey")?.Trim() ?? string.Empty;
        var task = GetStringArg(arguments, "task")?.Trim() ?? string.Empty;
        var skillKey = GetStringArg(arguments, "skillKey")?.Trim();
        var passthrough = GetBoolArg(arguments, "passthrough", false);

        if (rawAgentKey.Length == 0)
        {
            return Fail(ErrorCodes.ValidationError,
                "参数 agentKey 不能为空；请传入专员 key（或先调用 delegate__list_specialists 查询可用专员）。",
                context.TraceId);
        }
        if (task.Length == 0)
        {
            return Fail(ErrorCodes.ValidationError,
                "参数 task 不能为空；请补充具体任务目标、类目/商品或约束条件。",
                context.TraceId);
        }
        if (task.Length > MaxTaskLength)
        {
            return Fail(ErrorCodes.ValidationError, $"委派任务过长（上限 {MaxTaskLength} 字）", context.TraceId);
        }

        if (string.Equals(rawAgentKey, HostKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawAgentKey, context.AgentKey, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ErrorCodes.ValidationError,
                "不能把任务委派给指挥官自身；请改派对应领域专员（如 scout/sourcing/creative/publisher/analyst/fulfillment/service）。",
                context.TraceId);
        }

        var target = catalog.Find(rawAgentKey);
        if (target is null || !target.Enabled)
        {
            var available = catalog.GetAll()
                .Where(a => a.Enabled && !string.Equals(a.Key, HostKey, StringComparison.OrdinalIgnoreCase))
                .Select(a => $"{a.Key}({a.DisplayName})");
            return Fail(
                ErrorCodes.ValidationError,
                $"目标专员不存在或已停用: {rawAgentKey}；请改选当前可用专员：{string.Join("、", available)}",
                context.TraceId);
        }

        var subConversationId = $"{context.ConversationId}:delegate:{target.Key}";
        AgentRunResult result;

        DelegationDepth.Value += 1;
        try
        {
            result = await runnerFactory().RunAsync(
                new AgentRunOptions(
                    target.Key,
                    subConversationId,
                    task,
                    Attachments: null,
                    Tags: null,
                    SkillKey: string.IsNullOrWhiteSpace(skillKey) ? null : skillKey),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            return Fail(ErrorCodes.ValidationError, ex.Message, context.TraceId);
        }
        finally
        {
            DelegationDepth.Value -= 1;
        }

        logger.LogInformation(
            "指挥官委派完成: target={Agent} status={Status} tools={Tools} approvals={Approvals} {Elapsed}ms",
            target.Key, result.Status, result.Trace.Count, result.PendingApprovalIds.Count, result.ElapsedMs);

        var hasApprovals = result.PendingApprovalIds.Count > 0;
        var succeeded = string.Equals(result.Status, "completed", StringComparison.Ordinal) || hasApprovals;
        var passthroughApplied = passthrough
            && succeeded
            && !string.IsNullOrWhiteSpace(result.Output)
            && DelegationPassthroughSession.Current is not null;
        if (passthroughApplied)
        {
            DelegationPassthroughSession.Current!.RecordPassthrough(
                result.AgentKey,
                target.DisplayName,
                result.Output);
        }

        var payload = new
        {
            agentKey = result.AgentKey,
            agentName = target.DisplayName,
            conversationId = result.ConversationId,
            status = result.Status,
            mode = result.Mode,
            model = result.Model,
            skill = result.Skill,
            elapsedMs = result.ElapsedMs,
            assembledTools = result.AssembledTools,
            passthrough = passthroughApplied,
            output = result.Output,
            message = result.Message,
            toolCalls = result.Trace.Select(t => new
            {
                step = t.Step,
                serverId = t.ServerId,
                toolName = t.ToolName,
                status = t.Status,
                durationMs = t.DurationMs,
                approvalId = t.ApprovalId,
                excerpt = t.Excerpt
            }).ToList(),
            pendingApprovalIds = result.PendingApprovalIds,
            approvalRequired = hasApprovals,
            approvalId = hasApprovals ? (Guid?)result.PendingApprovalIds[0] : null
        };

        var data = JsonSerializer.SerializeToElement(payload);
        var error = succeeded
            ? null
            : new ToolErrorInfo(ErrorCodes.InternalError, result.Message, false);

        return new ToolEnvelope(
            succeeded,
            data,
            new ToolUsageInfo("call", Math.Max(1, result.Trace.Count)),
            error,
            null,
            context.TraceId,
            false);
    }

    private static bool GetBoolArg(JsonElement arguments, string name, bool fallback)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback
        };
    }

    private static string? GetStringArg(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static ToolEnvelope Fail(int code, string message, string traceId) => new(
        false,
        null,
        new ToolUsageInfo("call", 1),
        new ToolErrorInfo(code, message, ErrorCodes.IsRetryable(code)),
        null,
        traceId,
        false);
}
