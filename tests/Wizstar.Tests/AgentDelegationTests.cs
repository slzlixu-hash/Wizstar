using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Tests;

public class AgentDelegationTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-delegate-{Guid.NewGuid():N}.db");
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try { File.Delete(file); } catch { }
        }
        try { File.Delete(_dbPath); } catch { }
    }

    private sealed class FakeCompassProvider : IToolProvider
    {
        public int Calls { get; private set; }
        public string? LastAgentKey { get; private set; }
        public string? LastCategory { get; private set; }

        public IReadOnlyList<ToolDescriptor> ListTools() =>
        [
            new(
                "mcp-douyin-compass",
                "get_compass_product_rank",
                "拉取抖音罗盘热销商品榜",
                """{"type":"object","properties":{"category":{"type":"string"}}}""",
                RiskLevels.Read)
        ];

        public Task<ToolEnvelope> InvokeAsync(
            ToolDescriptor tool,
            JsonElement arguments,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastAgentKey = context.AgentKey;
            LastCategory = arguments.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;

            var data = JsonSerializer.SerializeToElement(new
            {
                category = LastCategory ?? "女装",
                items = new[]
                {
                    new { title = "冰丝防晒衣女夏款", priceRange = "89-129", heatScore = 9820 }
                }
            });
            return Task.FromResult(new ToolEnvelope(
                true, data, new ToolUsageInfo("call", 1), null,
                new ToolServerInfo("mcp-douyin-compass", "1.0.0", "1.0", 5),
                context.TraceId, false));
        }
    }

    private (
        AgentRunner Runner,
        AgentCatalog Catalog,
        ToolRegistry Registry,
        AgentDelegationToolProvider DelegationProvider,
        InMemoryApprovalStore Approvals,
        FakeCompassProvider Compass) BuildStack(IChatClient chatClient, bool blockCommanderCompass = true)
    {
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var yamlPath = Path.Combine(Path.GetTempPath(), $"wizstar-del-agents-{Guid.NewGuid():N}.yaml");
        _tempFiles.Add(yamlPath);
        File.WriteAllText(yamlPath, """
            agents:
              - key: commander
                name: commander
                displayName: 指挥官
                description: 团队调度
                systemPrompt: 你是指挥官。
                allowedTools: ["*"]
                maxSteps: 10
                enabled: true
              - key: scout
                name: scout
                displayName: 选品专家
                description: 从罗盘找机会款
                systemPrompt: 你是选品专家。
                allowedTools:
                  - "mcp-douyin-compass.*"
                  - "builtin.*"
                maxSteps: 8
                enabled: true
              - key: sourcing
                name: sourcing
                displayName: 供应链专家
                description: 1688 找货
                systemPrompt: 你是供应链专家。
                allowedTools: ["builtin.get_workspace_status"]
                maxSteps: 8
                enabled: true
            """);

        AgentMcpPolicyStore? policy = null;
        if (blockCommanderCompass)
        {
            var policyPath = Path.Combine(Path.GetTempPath(), $"wizstar-del-policy-{Guid.NewGuid():N}.json");
            _tempFiles.Add(policyPath);
            policy = new AgentMcpPolicyStore(policyPath, loggerFactory.CreateLogger<AgentMcpPolicyStore>());
            policy.SetSlice("commander", "mcp-douyin-compass", []);
        }

        var catalog = new AgentCatalog(yamlPath, loggerFactory.CreateLogger<AgentCatalog>());
        var compass = new FakeCompassProvider();
        AgentRunner? runner = null;
        var delegation = new AgentDelegationToolProvider(
            catalog,
            () => runner!,
            loggerFactory.CreateLogger<AgentDelegationToolProvider>());
        var registry = new ToolRegistry(
            [new BuiltinToolsProvider(), compass, delegation],
            loggerFactory.CreateLogger<ToolRegistry>());

        var approvals = new InMemoryApprovalStore();
        var ledger = new OperationLedger(_dbPath, loggerFactory.CreateLogger<OperationLedger>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Governance:WriteMode"] = "execute" })
            .Build();
        var invoker = new ToolInvoker(approvals, ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var chatProvider = new ChatClientProvider(
            new DummyHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chatClient);

        runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(), null, null, null, policy);

        return (runner, catalog, registry, delegation, approvals, compass);
    }

    [Fact]
    public async Task CommanderDispatchesScout_ExecutesCompassToolUnderScoutContext()
    {
        var chat = new ScriptedChatClient([
            () => MakeToolCall("delegate__dispatch_agent", """{"agentKey":"scout","task":"查抖音罗盘女装热销榜"}"""),
            () => MakeToolCall("mcp-douyin-compass__get_compass_product_rank", """{"category":"女装"}"""),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "选品专家已从罗盘拉取：冰丝防晒衣女夏款（89-129 元）。")),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "已委派选品专家查询女装热销榜，候选：冰丝防晒衣女夏款。"))
        ]);

        var (runner, _, _, _, _, compass) = BuildStack(chat);

        var result = await runner.RunAsync(new AgentRunOptions("commander", "conv-cmd-1", "让选品Agent用罗盘找女装热销款"));

        Assert.Equal("completed", result.Status);
        Assert.Contains("冰丝防晒衣女夏款", result.Output);
        Assert.Equal(1, compass.Calls);
        Assert.Equal("scout", compass.LastAgentKey);
        Assert.Equal("女装", compass.LastCategory);

        var trace = Assert.Single(result.Trace);
        Assert.Equal("delegate", trace.ServerId);
        Assert.Equal("dispatch_agent", trace.ToolName);
        Assert.Equal("executed", trace.Status);
        Assert.Contains("\"agentKey\":\"scout\"", trace.Excerpt);
    }

    [Fact]
    public async Task SpecialistCannotAccessDelegateTools_OrInvokeDelegation()
    {
        var chat = new ScriptedChatClient([() => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))]);
        var (_, catalog, registry, delegation, _, _) = BuildStack(chat);

        var scoutProfile = catalog.Find("scout")!;
        var scoutTools = registry.ResolveForAgent(scoutProfile);
        Assert.DoesNotContain(scoutTools, t => t.Descriptor.ServerId == AgentDelegationToolProvider.ServerId);

        var dispatchTool = delegation.ListTools().First(t => t.Name == AgentDelegationToolProvider.DispatchToolName);
        using var args = JsonDocument.Parse("""{"agentKey":"sourcing","task":"找货"}""");
        var byScout = await delegation.InvokeAsync(
            dispatchTool, args.RootElement, new ToolContext("scout", "tr-1", "conv-1", false), CancellationToken.None);

        Assert.False(byScout.Success);
        Assert.Equal(ErrorCodes.ValidationError, byScout.Error?.Code);

        using var selfArgs = JsonDocument.Parse("""{"agentKey":"commander","task":"自指派"}""");
        var toSelf = await delegation.InvokeAsync(
            dispatchTool, selfArgs.RootElement, new ToolContext("commander", "tr-2", "conv-2", false), CancellationToken.None);

        Assert.False(toSelf.Success);
        Assert.Equal(ErrorCodes.ValidationError, toSelf.Error?.Code);
    }

    [Fact]
    public async Task DelegatedSpecialistIrreversibleTool_BubblesPendingApprovalIdsToCommander()
    {
        var chat = new ScriptedChatClient([
            () => MakeToolCall("delegate__dispatch_agent", """{"agentKey":"scout","task":"触发不可逆操作测试"}"""),
            () => MakeToolCall("builtin__publish_announcement", """{"title":"测试公告","body":"内容"}"""),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "不可逆操作已提交人工审批。")),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "已转人工审批，请等待批复。"))
        ]);

        var (runner, _, _, _, approvals, _) = BuildStack(chat);

        var result = await runner.RunAsync(new AgentRunOptions("commander", "conv-hitl-del", "派单测试审批透传"));

        Assert.Equal("completed", result.Status);
        var pending = Assert.Single(result.PendingApprovalIds);
        var approvalRecord = Assert.Single(approvals.List());
        Assert.Equal(pending, approvalRecord.Id);
        Assert.Equal("scout", approvalRecord.AgentKey);

        var trace = Assert.Single(result.Trace);
        Assert.Equal("pending_approval", trace.Status);
        Assert.Equal(pending, trace.ApprovalId);
    }

    [Fact]
    public async Task ListSpecialists_ReturnsEnabledNonCommanderRoles()
    {
        var chat = new ScriptedChatClient([() => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))]);
        var (_, _, _, delegation, _, _) = BuildStack(chat);

        var listTool = delegation.ListTools().First(t => t.Name == AgentDelegationToolProvider.ListSpecialistsToolName);
        using var empty = JsonDocument.Parse("{}");
        var env = await delegation.InvokeAsync(
            listTool, empty.RootElement, new ToolContext("commander", "tr-list", "conv-list", false), CancellationToken.None);

        Assert.True(env.Success);
        var items = env.Data!.Value.GetProperty("specialists");
        Assert.Equal(2, items.GetArrayLength());
        var keys = items.EnumerateArray().Select(e => e.GetProperty("key").GetString()).ToList();
        Assert.Contains("scout", keys);
        Assert.Contains("sourcing", keys);
        Assert.DoesNotContain("commander", keys);
    }

    private static ChatResponse MakeToolCall(string functionName, string argsJson)
    {
        using var document = JsonDocument.Parse(argsJson);
        var arguments = new Dictionary<string, object?>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent($"call-{Guid.NewGuid():N}", functionName, arguments)]));
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
