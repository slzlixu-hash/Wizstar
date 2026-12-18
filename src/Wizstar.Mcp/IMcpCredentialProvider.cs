using System.Text.Json;
using Wizstar.Agents.Tools;

namespace Wizstar.Mcp;

/// <summary>
/// 动态店铺凭证解析器：在每次 MCP tools/call 执行前按服务与上下文解析 Base64Url 编码的 X-Shop-Credential。
/// 实现方不得把凭证明文写入日志、JSON-RPC 参数或 Prompt。
/// </summary>
public interface IMcpCredentialProvider
{
    string? TryResolveShopCredential(string serverId, JsonElement arguments, ToolContext context);

    /// <summary>返回非敏感租户/店铺范围标识（如 "shop:wx_jjlp"），用于隔离跨店铺幂等账本与审批键。</summary>
    string? TryResolveTenantScope(string serverId, JsonElement arguments, ToolContext context) => null;
}
