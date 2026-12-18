using System.Diagnostics;
using System.Text.Json;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Mcp;

/// <summary>
/// MCP 工具桥接（即插即用 Step 3）：把已连接 MCP 服务的工具缓存暴露成 IToolProvider，
/// 由 ToolRegistry 按 Agent 通配授权装配成 AIFunction——新 MCP 接入后 Agent 无感可用。
///
/// 容错与优雅降级（即拔不崩）：
///  - 离线 / 故障服务的工具自动从装配清单剔除（动态工具过滤器），运行日志注明剔除；
///  - 工具调用失败 / 超时封装为合法信封回传模型（50001 可重试），不断整条对话流。
/// </summary>
public sealed class McpToolProvider(
    McpCatalog catalog,
    ILogger<McpToolProvider> logger,
    IMcpCredentialProvider? credentialProvider = null,
    McpExecutionGate? executionGate = null) : IToolProvider, ITenantScopeResolver
{
    public IReadOnlyList<ToolDescriptor> ListTools()
    {
        catalog.ReloadIfChanged();

        var tools = new List<ToolDescriptor>();
        var skipped = new List<string>();

        foreach (var snapshot in catalog.ListSnapshots())
        {
            // 动态工具过滤器：非 Connected 状态的服务一律剔除，绝不带失效 Endpoint 去跑
            if (!string.Equals(snapshot.State, McpServiceState.Connected, StringComparison.Ordinal))
            {
                skipped.Add($"{snapshot.Id}({snapshot.State})");
                continue;
            }

            var state = catalog.GetState(snapshot.Id);
            if (state is null)
            {
                continue;
            }

            var cfg = catalog.GetConfig(snapshot.Id);
            var totalTools = state.Tools.Count;
            foreach (var tool in state.Tools)
            {
                var deferred = IsDeferred(cfg?.ToolLoading, tool, totalTools);
                var category = InferCategory(tool);
                tools.Add(new ToolDescriptor(
                    snapshot.Id,
                    tool.Name,
                    tool.Description,
                    tool.InputSchemaJson,
                    tool.DeclaredRisk,
                    deferred,
                    category));
            }
        }

        if (skipped.Count > 0)
        {
            logger.LogDebug("MCP 工具装配剔除离线服务: {Skipped}", string.Join(", ", skipped));
        }

        return tools;
    }

    public string? TryResolveTenantScope(ToolDescriptor tool, JsonElement arguments, ToolContext context) =>
        credentialProvider?.TryResolveTenantScope(tool.ServerId, arguments, context);

    public Task<ToolEnvelope> InvokeAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        CancellationToken cancellationToken)
    {
        var shopCredential = credentialProvider?.TryResolveShopCredential(tool.ServerId, arguments, context);
        return InvokeWithCredentialAsync(tool, arguments, context, shopCredential, cancellationToken);
    }

    /// <summary>按显式店铺凭证（X-Shop-Credential）调用 MCP 工具，供后台/直调接口指定目标店铺时使用。</summary>
    public Task<ToolEnvelope> InvokeWithCredentialAsync(
        string serverId,
        string toolName,
        JsonElement arguments,
        ToolContext context,
        string? shopCredential,
        CancellationToken cancellationToken = default)
    {
        var descriptor = new ToolDescriptor(serverId, toolName, string.Empty, "{}", null);
        return InvokeWithCredentialAsync(descriptor, arguments, context, shopCredential, cancellationToken);
    }

    /// <summary>按显式店铺凭证（X-Shop-Credential）调用 MCP 工具。</summary>
    public async Task<ToolEnvelope> InvokeWithCredentialAsync(
        ToolDescriptor tool,
        JsonElement arguments,
        ToolContext context,
        string? shopCredential,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var cfg = catalog.GetConfig(tool.ServerId);
        McpGateLease? gateLease = null;

        if (executionGate is not null)
        {
            try
            {
                var gateResult = await executionGate
                    .TryAcquireAsync(tool.ServerId, cfg?.Concurrency, cancellationToken)
                    .ConfigureAwait(false);
                if (!gateResult.Acquired)
                {
                    stopwatch.Stop();
                    return new ToolEnvelope(
                        false, null, new ToolUsageInfo("call", 0),
                        new ToolErrorInfo(ErrorCodes.NetworkError, gateResult.RejectReason ?? $"服务 {tool.ServerId} 并发繁忙", true),
                        new ToolServerInfo(tool.ServerId, "unknown", "1.0", stopwatch.ElapsedMilliseconds),
                        context.TraceId, false);
                }
                gateLease = gateResult.Lease;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                return new ToolEnvelope(
                    false, null, new ToolUsageInfo("call", 0),
                    new ToolErrorInfo(ErrorCodes.NetworkError, $"服务 {tool.ServerId} 排队等待超时", true),
                    new ToolServerInfo(tool.ServerId, "unknown", "1.0", stopwatch.ElapsedMilliseconds),
                    context.TraceId, false);
            }
        }

        try
        {
            var client = catalog.GetSharedClient(tool.ServerId);
            var callContext = new McpCallContext(context.AgentKey, context.TraceId, context.ConversationId);
            var raw = await client.CallToolAsync(
                tool.Name,
                arguments.GetRawText(),
                shopCredential,
                callContext,
                cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            var data = ParseData(raw);
            var serverInfo = catalog.GetState(tool.ServerId);
            var envelope = new ToolEnvelope(
                true,
                data,
                new ToolUsageInfo("call", 1),
                null,
                new ToolServerInfo(tool.ServerId, serverInfo?.ServerVersion ?? "unknown", "1.0", stopwatch.ElapsedMilliseconds),
                context.TraceId,
                false);
            return envelope;
        }
        catch (McpProtocolException ex)
        {
            stopwatch.Stop();
            var code = ex.Code > 0 ? ex.Code : ErrorCodes.InternalError;
            var msg = code == ErrorCodes.ValidationError
                ? $"{ex.Message}（请对照 {tool.Name} 的参数 Schema 修正字段名与类型后再试）"
                : ex.Message;
            return new ToolEnvelope(
                false, null, new ToolUsageInfo("call", 1),
                new ToolErrorInfo(code, msg, ErrorCodes.IsRetryable(code)),
                new ToolServerInfo(tool.ServerId, "unknown", "1.0", stopwatch.ElapsedMilliseconds),
                context.TraceId, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new ToolEnvelope(
                false, null, new ToolUsageInfo("call", 1),
                new ToolErrorInfo(ErrorCodes.NetworkError, $"服务 {tool.ServerId} 工具 {tool.Name} 调用超时，可重试只读查询或缩减分页范围。", true),
                new ToolServerInfo(tool.ServerId, "unknown", "1.0", stopwatch.ElapsedMilliseconds),
                context.TraceId, false);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            // 统一异常拦截：服务不可达封装为合法信封回传模型，不整条 SSE 中断崩溃
            return new ToolEnvelope(
                false, null, new ToolUsageInfo("call", 1),
                new ToolErrorInfo(ErrorCodes.NetworkError, $"服务 {tool.ServerId} 暂不可达：{ex.Message}（请如实告知服务连接状态，勿编造结果）", true),
                new ToolServerInfo(tool.ServerId, "unknown", "1.0", stopwatch.ElapsedMilliseconds),
                context.TraceId, false);
        }
        finally
        {
            if (gateLease is not null)
            {
                await gateLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>服务端已按规范返回统一信封时直接透传；否则包一层 {text: raw}。</summary>
    private static JsonElement ParseData(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("success", out var success)
                && success.ValueKind == JsonValueKind.True
                && document.RootElement.TryGetProperty("data", out var data))
            {
                return data.Clone();
            }

            return JsonSerializer.SerializeToElement(new { text = raw });
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { text = raw });
        }
    }

    private static bool IsDeferred(McpToolLoadingConfig? cfg, McpToolInfo tool, int totalTools)
    {
        if (cfg is null)
        {
            return false;
        }

        var mode = McpToolLoadingConfig.NormalizeMode(cfg.Mode);
        if (string.Equals(mode, McpToolLoadingConfig.ModeEager, StringComparison.Ordinal))
        {
            return false;
        }

        if (string.Equals(mode, McpToolLoadingConfig.ModeAuto, StringComparison.Ordinal)
            && totalTools <= cfg.AutoDeferThreshold)
        {
            return false;
        }

        if (cfg.EagerTools is { Length: > 0 }
            && cfg.EagerTools.Contains(tool.Name, StringComparer.Ordinal))
        {
            return false;
        }

        if (cfg.EagerTiers is { Length: > 0 }
            && !string.IsNullOrWhiteSpace(tool.Tier)
            && cfg.EagerTiers.Contains(tool.Tier, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (cfg.DeferPrefixes is { Length: > 0 })
        {
            return cfg.DeferPrefixes.Any(prefix =>
                !string.IsNullOrEmpty(prefix) && tool.Name.StartsWith(prefix, StringComparison.Ordinal));
        }

        if (string.Equals(tool.Tier, "generic", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (cfg.EagerTiers is { Length: > 0 })
        {
            return true;
        }

        return string.Equals(mode, McpToolLoadingConfig.ModeAuto, StringComparison.Ordinal);
    }

    private static string? InferCategory(McpToolInfo tool)
    {
        if (!string.IsNullOrWhiteSpace(tool.Category))
        {
            return tool.Category;
        }

        if (tool.Name.StartsWith("meta.", StringComparison.Ordinal))
        {
            return "meta";
        }

        if (tool.Name.StartsWith("1688.", StringComparison.Ordinal))
        {
            var segments = tool.Name.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                return $"1688.{segments[1]}";
            }
        }

        if (tool.Name.StartsWith("shop.", StringComparison.Ordinal))
        {
            var segments = tool.Name.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 3)
            {
                return $"wechat.{segments[1]}";
            }
        }

        return null;
    }
}
