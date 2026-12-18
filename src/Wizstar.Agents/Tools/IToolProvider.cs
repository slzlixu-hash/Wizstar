using System.Text.Json;
using Wizstar.Contracts;

namespace Wizstar.Agents.Tools;

/// <summary>
/// 工具描述符：来自任意 IToolProvider（内置工具 / MCP 服务）。
/// DeclaredRisk 是服务端显式声明的 x-risk（规范 §3.2），只升不降。
/// </summary>
public sealed record ToolDescriptor(
    string ServerId,
    string Name,
    string Description,
    string? InputSchemaJson,
    string? DeclaredRisk,
    bool Deferred = false,
    string? Category = null);

/// <summary>
/// 一次工具调用的执行上下文。DryRun 由治理层按 write 风险与配置决定。
/// </summary>
public sealed record ToolContext(
    string AgentKey,
    string TraceId,
    string ConversationId,
    bool DryRun)
{
    /// <summary>从上下文派生幂等 scope（规范 §4.1：账本主键隔离跨服务操作）。</summary>
    public string Scope(ToolDescriptor tool) => $"{tool.ServerId}.{tool.Name}";
}

/// <summary>
/// 工具供给器：内置工具与 MCP 工具共用这一个抽象。
/// AgentRunner / ToolInvoker 只面对 Provider，不感知工具来自哪里（即插即用 Step 3 的基础）。
/// </summary>
public interface IToolProvider
{
    /// <summary>工具来源类别：mcp（外部 MCP 服务）/ builtin（内置演示）/ api（Api 层复合工具）。
    /// 供工具目录按「MCP 服务 vs 其它工具」分区展示，不作为授权/治理依据。</summary>
    string Kind => "mcp";

    /// <summary>当前可见的工具清单。离线服务的工具必须被上层自动剔除（规范：即拔不崩）。</summary>
    IReadOnlyList<ToolDescriptor> ListTools();

    /// <summary>执行一个工具调用，返回统一信封（规范 §5.1）。</summary>
    Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken);
}

/// <summary>
/// 可选的租户范围解析接口：用于多店铺/多租户共用同一 MCP 时隔离幂等账本与审批键。
/// 返回值仅允许包含非敏感标识（如 "shop:wx_jjlp"），严禁包含 Secret 或明文凭证。
/// </summary>
public interface ITenantScopeResolver
{
    string? TryResolveTenantScope(ToolDescriptor tool, JsonElement arguments, ToolContext context);
}
