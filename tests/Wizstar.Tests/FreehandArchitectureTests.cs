using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Tools;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Tests;

/// <summary>
/// Freehand 架构四方向改造的专项回归测试（按需工具面、Prompt 减负与误差反馈、委派直通与轻量路由、工作记忆与折叠协同）。
/// </summary>
public class FreehandArchitectureTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            try { File.Delete(path); } catch { }
        }
        GC.SuppressFinalize(this);
    }

    private string NewTempFile(string prefix, string ext)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}{ext}");
        _tempFiles.Add(path);
        return path;
    }

    private static string GetRepoRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static IConfiguration BuildTestConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Governance:WriteMode"] = "execute" })
            .Build();

    // ---------------------------------------------------------------- 方向 1：按需工具加载推广与目录提示

    [Fact]
    public void Mcp1688_Config_And_SourcingProfile_EnableOnDemandLoading()
    {
        var root = GetRepoRoot();
        using var mcpDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src", "Wizstar.Api", "config", "mcp-services.json")));
        var node1688 = mcpDoc.RootElement.GetProperty("mcpServers").GetProperty("mcp-1688");
        var toolLoading = node1688.GetProperty("toolLoading");

        Assert.Equal("on_demand", toolLoading.GetProperty("mode").GetString());
        Assert.True(toolLoading.GetProperty("includeGeneric").GetBoolean());
        var deferPrefixes = toolLoading.GetProperty("deferPrefixes").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("1688.", deferPrefixes);
        Assert.Contains("meta.", deferPrefixes);

        var catalog = new AgentCatalog(
            Path.Combine(root, "src", "Wizstar.Api", "config", "agents.yaml"),
            LoggerFactoryHolder.Create<AgentCatalog>());
        var sourcing = catalog.Find("sourcing");
        Assert.NotNull(sourcing);
        Assert.Contains("builtin.search_tools", sourcing!.AllowedTools);
        Assert.Contains("builtin.load_tools", sourcing.AllowedTools);
        Assert.Contains("builtin.read_scratch_notes", sourcing.AllowedTools);
    }

    [Fact]
    public async Task AgentRunner_Mcp1688OnDemand_KeepsDeferredOffTurn1_AndLoadsOnDemand()
    {
        var agentsYaml = NewTempFile("fh-1688-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: sourcing
                name: sourcing
                displayName: 供应链专家
                description: 寻源
                systemPrompt: 你是供应链专家。
                allowedTools:
                  - "mcp-1688.*"
                  - "builtin.search_tools"
                  - "builtin.load_tools"
                  - "builtin.read_scratch_notes"
                maxSteps: 8
                enabled: true
            """);

        var ledgerDb = NewTempFile("fh-1688-ledger", ".db");
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var stub1688 = new Mcp1688StubProvider();
        var builtin = new BuiltinToolsProvider();
        var registry = new ToolRegistry([stub1688, builtin], loggerFactory.CreateLogger<ToolRegistry>());
        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var config = BuildTestConfig();
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        var skuModelFn = ToolRegistry.ModelFunctionName("mcp-1688", "1688.offer.sku_model");
        List<string>? turn1Tools = null;
        string? turn1SystemPrompt = null;
        var seenToolsPerTurn = new List<List<string>>();

        var chat = new CapturingChatClient((messages, options) =>
        {
            var toolNames = options?.Tools?.Select(t => t.Name).ToList() ?? [];
            seenToolsPerTurn.Add(toolNames);
            turn1Tools ??= toolNames;
            turn1SystemPrompt ??= messages.First(m => m.Role == ChatRole.System).Text;

            var toolResults = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolResults.Count == 0)
            {
                return MakeToolCall("builtin__load_tools", """{"toolNames":["mcp-1688.1688.offer.sku_model"]}""");
            }
            if (toolResults.Count == 1)
            {
                return MakeToolCall(skuModelFn, """{"offerId":"665544"}""");
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "已通过按需加载完成 SKU 模型读取。"));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(catalog, registry, invoker, chatProvider, new ConversationStore(), loggerFactory, loggerFactory.CreateLogger<AgentRunner>());

        var result = await runner.RunAsync(new AgentRunOptions("sourcing", "conv-1688-ondemand", "查 665544 的 SKU 模型"));

        Assert.Equal("completed", result.Status);
        Assert.NotNull(turn1Tools);
        // 7 eager semantic + 3 builtin = 10；11 个 deferred (8 个 1688.* + 3 个 meta.*) 均未首轮注入
        Assert.Equal(10, turn1Tools!.Count);
        Assert.DoesNotContain(skuModelFn, turn1Tools);
        Assert.Contains("按需工具目录", turn1SystemPrompt);
        Assert.Contains("1688.offer", turn1SystemPrompt);
        Assert.Contains(skuModelFn, seenToolsPerTurn[1]);
        Assert.Contains("1688.offer.sku_model", stub1688.InvokedTools);
    }

    [Fact]
    public async Task DeferredToolSession_NoMatchAndDenied_ReturnActionableHints()
    {
        var stub = new Mcp1688StubProvider();
        var builtin = new BuiltinToolsProvider();
        var registry = new ToolRegistry([stub, builtin], LoggerFactoryHolder.Create<ToolRegistry>());
        var all = registry.ResolveForAgent(new AgentProfile("sourcing", "sourcing", "寻源", "寻源", "s", ["*"], 8, true));
        var session = new DeferredToolSession(all, [], t => new WizstarToolFunction(t.ModelName, t.Descriptor.Description, t.Descriptor.InputSchemaJson, (_, _) => Task.FromResult("{}")));

        var noMatch = session.Search("totally_nonexistent_xyz");
        Assert.Equal(0, noMatch.Returned);
        Assert.False(string.IsNullOrWhiteSpace(noMatch.Hint));
        Assert.Contains("mcp-1688", noMatch.Hint);

        var denied = session.Activate(["mcp-1688.not_real_tool"]);
        Assert.Single(denied.DeniedOrNotFound);
        Assert.False(string.IsNullOrWhiteSpace(denied.Hint));
        Assert.Contains("builtin__search_tools", denied.Hint);
        await Task.CompletedTask;
    }

    // ---------------------------------------------------------------- 方向 2：Prompt 减负与报错反馈下沉

    [Fact]
    public void AgentsYaml_SystemPromptsAreSlim_AndPreserveSafetyInvariants()
    {
        var root = GetRepoRoot();
        var catalog = new AgentCatalog(
            Path.Combine(root, "src", "Wizstar.Api", "config", "agents.yaml"),
            LoggerFactoryHolder.Create<AgentCatalog>());
        var all = catalog.GetAll().ToList();
        Assert.Equal(8, all.Count);

        var totalChars = all.Sum(a => a.SystemPrompt.Length);
        Assert.InRange(totalChars, 600, 2500);

        Assert.Contains("delegate__dispatch_agent", catalog.Find("commander")!.SystemPrompt);
        Assert.Contains("categoryId", catalog.Find("commander")!.SystemPrompt);
        Assert.Contains("requiresOperatorConfirmation", catalog.Find("scout")!.SystemPrompt);
        Assert.Contains("search_compass_categories", catalog.Find("scout")!.SystemPrompt);
        Assert.Contains("广告法", catalog.Find("creative")!.SystemPrompt);
        Assert.Contains("pending_approval", catalog.Find("publisher")!.SystemPrompt);
        Assert.Contains("8%", catalog.Find("fulfillment")!.SystemPrompt);
    }

    [Fact]
    public async Task ToolErrors_ProvideActionableSelfCorrectionHints()
    {
        var builtin = new BuiltinToolsProvider();
        var queryResultTool = builtin.ListTools().First(t => t.Name == BuiltinToolsProvider.QueryResultToolName);
        var env = await builtin.InvokeAsync(queryResultTool, JsonSerializer.SerializeToElement(new { }), new ToolContext("scout", "t1", "c1", false), CancellationToken.None);
        Assert.False(env.Success);
        Assert.Contains("resultRef", env.Error!.Message);

        var emptyCatalog = new AgentCatalog(WriteSimpleAgentsYaml(), LoggerFactoryHolder.Create<AgentCatalog>());
        AgentRunner? runner = null;
        var delegation = new AgentDelegationToolProvider(emptyCatalog, () => runner!, LoggerFactoryHolder.Create<AgentDelegationToolProvider>());
        var dispatchTool = delegation.ListTools().First(t => t.Name == AgentDelegationToolProvider.DispatchToolName);

        var badRoleEnv = await delegation.InvokeAsync(
            dispatchTool,
            JsonSerializer.SerializeToElement(new { agentKey = "missing_agent", task = "do work" }),
            new ToolContext("commander", "t2", "c2", false),
            CancellationToken.None);
        Assert.False(badRoleEnv.Success);
        Assert.Contains("可用专员", badRoleEnv.Error!.Message);
    }

    // ---------------------------------------------------------------- 方向 3：委派直通与轻量路由

    [Fact]
    public async Task DelegationPassthrough_SkipsCommanderSecondLlmCall_WhenSoleCallInTurn()
    {
        var agentsYaml = WriteSimpleAgentsYaml();
        var ledgerDb = NewTempFile("fh-pass-ledger", ".db");
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var builtin = new BuiltinToolsProvider();
        var config = BuildTestConfig();
        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var conversations = new ConversationStore();

        var commanderCalls = 0;
        var scoutCalls = 0;
        const string expectedSpecialistOutput = "【选品直通结论】女装防晒衣近 7 天热销榜前 3 名价格带 69-129 元。";

        var chat = new CapturingChatClient((messages, _) =>
        {
            var sys = messages.First(m => m.Role == ChatRole.System).Text ?? string.Empty;
            if (sys.Contains("指挥官", StringComparison.Ordinal))
            {
                commanderCalls++;
                return MakeToolCall(
                    "delegate__dispatch_agent",
                    """{"agentKey":"scout","task":"查女装防晒衣热销榜","passthrough":true}""");
            }

            scoutCalls++;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, expectedSpecialistOutput));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        AgentRunner? runner = null;
        var delegation = new AgentDelegationToolProvider(catalog, () => runner!, loggerFactory.CreateLogger<AgentDelegationToolProvider>());
        var registry = new ToolRegistry([builtin, delegation], loggerFactory.CreateLogger<ToolRegistry>());
        runner = new AgentRunner(catalog, registry, invoker, chatProvider, conversations, loggerFactory, loggerFactory.CreateLogger<AgentRunner>());

        var result = await runner.RunAsync(new AgentRunOptions("commander", "conv-passthrough-1", "查女装防晒衣"));

        Assert.Equal("completed", result.Status);
        Assert.Equal(expectedSpecialistOutput, result.Output);
        Assert.Equal(1, commanderCalls); // 省去指挥官二次复述 LLM 回合
        Assert.Equal(1, scoutCalls);
        Assert.Single(result.Trace);
        Assert.Equal("dispatch_agent", result.Trace[0].ToolName);
        Assert.Contains(conversations.GetHistory("conv-passthrough-1", "commander"), m => m.Role == ChatRole.Assistant && m.Text == expectedSpecialistOutput);
    }

    [Fact]
    public async Task DelegationPassthrough_DoesNotShortCircuit_WhenParallelToolsExecutedInSameTurn()
    {
        var agentsYaml = WriteSimpleAgentsYaml();
        var ledgerDb = NewTempFile("fh-nopass-ledger", ".db");
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var builtin = new BuiltinToolsProvider();
        var config = BuildTestConfig();
        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        var commanderCalls = 0;
        var chat = new CapturingChatClient((messages, _) =>
        {
            var sys = messages.First(m => m.Role == ChatRole.System).Text ?? string.Empty;
            if (sys.Contains("指挥官", StringComparison.Ordinal))
            {
                commanderCalls++;
                if (commanderCalls == 1)
                {
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [
                        new FunctionCallContent("c-1", "delegate__dispatch_agent", new Dictionary<string, object?>
                        {
                            ["agentKey"] = "scout",
                            ["task"] = "查女装",
                            ["passthrough"] = true
                        }),
                        new FunctionCallContent("c-2", "builtin__get_workspace_status", new Dictionary<string, object?>())
                    ]));
                }
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "指挥官已汇总多工具结果。"));
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "专员输出"));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        AgentRunner? runner = null;
        var delegation = new AgentDelegationToolProvider(catalog, () => runner!, loggerFactory.CreateLogger<AgentDelegationToolProvider>());
        var registry = new ToolRegistry([builtin, delegation], loggerFactory.CreateLogger<ToolRegistry>());
        runner = new AgentRunner(catalog, registry, invoker, chatProvider, new ConversationStore(), loggerFactory, loggerFactory.CreateLogger<AgentRunner>());

        var result = await runner.RunAsync(new AgentRunOptions("commander", "conv-nopass-1", "综合检查"));
        Assert.Equal(2, commanderCalls);
        Assert.Equal("指挥官已汇总多工具结果。", result.Output);
    }

    [Fact]
    public void AgentDirectRouter_HandlesMentionAlways_AndAutoSingleDomainWithMultiStageGuard()
    {
        var root = GetRepoRoot();
        var catalog = new AgentCatalog(
            Path.Combine(root, "src", "Wizstar.Api", "config", "agents.yaml"),
            LoggerFactoryHolder.Create<AgentCatalog>());

        var mentionKey = AgentDirectRouter.TryRoute(catalog, "commander", "@scout 查女装热销榜");
        Assert.True(mentionKey.Rerouted);
        Assert.Equal("scout", mentionKey.TargetAgentKey);
        Assert.Equal("查女装热销榜", mentionKey.EffectiveMessage);

        var mentionDisplay = AgentDirectRouter.TryRoute(catalog, "commander", "@供应链专家：找保温杯货源");
        Assert.True(mentionDisplay.Rerouted);
        Assert.Equal("sourcing", mentionDisplay.TargetAgentKey);
        Assert.Equal("找保温杯货源", mentionDisplay.EffectiveMessage);

        // 未启用 routeMode 时，普通消息默认留在 commander，兼容既有语义
        var defaultRoute = AgentDirectRouter.TryRoute(catalog, "commander", "帮我去 1688 找货源");
        Assert.False(defaultRoute.Rerouted);
        Assert.Equal("commander", defaultRoute.TargetAgentKey);

        // 启用 auto 后，单域明确任务直连对应专员
        var autoSourcing = AgentDirectRouter.TryRoute(catalog, "commander", "帮我去 1688 找货源比价", routeMode: "auto");
        Assert.True(autoSourcing.Rerouted);
        Assert.Equal("sourcing", autoSourcing.TargetAgentKey);

        // 涉及多阶段/流水线词时保持 commander 统筹
        var multiStage = AgentDirectRouter.TryRoute(catalog, "commander", "按流水线从选品到上架推进 1688 和微信小店", routeMode: "auto");
        Assert.False(multiStage.Rerouted);
        Assert.Equal("commander", multiStage.TargetAgentKey);
    }

    // ---------------------------------------------------------------- 方向 4：主动工作记忆与折叠协同

    [Fact]
    public async Task WorkingMemory_ConversationScopedUpsertAndRead_SurvivesMultiTurnFolding()
    {
        var agentsYaml = WriteSimpleAgentsYaml();
        var ledgerDb = NewTempFile("fh-wm-ledger", ".db");
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var memoryStore = new WorkingMemoryStore();
        var builtin = new BuiltinToolsProvider(workingMemoryStore: memoryStore);
        var registry = new ToolRegistry([builtin], loggerFactory.CreateLogger<ToolRegistry>());

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Governance:WriteMode"] = "execute",
                ["LLM:RecentToolTurnsToKeep"] = "1"
            })
            .Build();
        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        var seenSystemAtTurn4 = string.Empty;
        var seenFoldedTurn1 = string.Empty;

        var chat = new CapturingChatClient((messages, _) =>
        {
            var toolMsgs = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolMsgs.Count == 0)
            {
                return MakeToolCall("builtin__save_scratch_note", """{"key":"chosen_category","content":"cat=20001 宠物服装（已确认）"}""");
            }
            if (toolMsgs.Count == 1)
            {
                return MakeToolCall("builtin__get_workspace_status", "{}");
            }
            if (toolMsgs.Count == 2)
            {
                return MakeToolCall("builtin__read_scratch_notes", """{"key":"chosen_category"}""");
            }

            seenSystemAtTurn4 = messages.First(m => m.Role == ChatRole.System).Text ?? string.Empty;
            seenFoldedTurn1 = toolMsgs[0].Contents.OfType<FunctionResultContent>().First().Result?.ToString() ?? string.Empty;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "已完成记忆同步与检索。"));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(),
            workingMemoryStore: memoryStore);

        var run = await runner.RunAsync(new AgentRunOptions("scout", "conv-wm-1", "记住类目并继续检查"));
        Assert.Equal("completed", run.Status);

        // Turn 1 save_scratch_note 已被折叠，但保留 noteKey=chosen_category 标记
        Assert.StartsWith("[folded ", seenFoldedTurn1, StringComparison.Ordinal);
        Assert.Contains("noteKey=chosen_category", seenFoldedTurn1);

        // 即使 Turn 1 已折叠，WorkingMemoryBlock 仍协同刷新进了 SystemPrompt
        Assert.Contains("【当前会话工作记忆（Working Memory）】", seenSystemAtTurn4);
        Assert.Contains("[chosen_category]", seenSystemAtTurn4);
        Assert.Contains("cat=20001 宠物服装（已确认）", seenSystemAtTurn4);

        // 验证同 key 更新覆盖（不重复堆积）且按会话隔离
        var readEnv = await builtin.InvokeAsync(
            builtin.ListTools().First(t => t.Name == BuiltinToolsProvider.ReadScratchNotesToolName),
            JsonSerializer.SerializeToElement(new { }),
            new ToolContext("scout", "t-read", "conv-wm-1", false),
            CancellationToken.None);
        Assert.True(readEnv.Success);
        Assert.Equal(1, readEnv.Data!.Value.GetProperty("count").GetInt32());

        var otherConvNotes = memoryStore.List("conv-other");
        Assert.Empty(otherConvNotes);
    }

    // ---------------------------------------------------------------- 辅助桩

    private string WriteSimpleAgentsYaml()
    {
        var path = NewTempFile("fh-agents", ".yaml");
        File.WriteAllText(path, """
            agents:
              - key: commander
                name: commander
                displayName: 指挥官
                description: 调度
                systemPrompt: 你是指挥官。
                allowedTools: ["*"]
                maxSteps: 8
                enabled: true
              - key: scout
                name: scout
                displayName: 选品专家
                description: 选品
                systemPrompt: 你是选品专家。
                allowedTools: ["builtin.*"]
                maxSteps: 8
                enabled: true
            """);
        return path;
    }

    private static ChatResponse MakeToolCall(string functionName, string argsJson = "{}")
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

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class CapturingChatClient(Func<List<ChatMessage>, ChatOptions?, ChatResponse> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(messages.ToList(), options));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var msg in response.Messages)
            {
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class Mcp1688StubProvider : IToolProvider
    {
        public string Kind => "mcp";
        public List<string> InvokedTools { get; } = [];

        public IReadOnlyList<ToolDescriptor> ListTools()
        {
            var schema = """{"type":"object","properties":{"offerId":{"type":"string"}}}""";
            var list = new List<ToolDescriptor>
            {
                new("mcp-1688", "search_offers", "搜索货源", schema, RiskLevels.Read, false, "semantic"),
                new("mcp-1688", "search_by_image", "以图搜款", schema, RiskLevels.Read, false, "semantic"),
                new("mcp-1688", "get_offer", "商品详情", schema, RiskLevels.Read, false, "semantic"),
                new("mcp-1688", "get_supplier_profile", "供应商档案", schema, RiskLevels.Read, false, "semantic"),
                new("mcp-1688", "compare_offers", "多品对比", schema, RiskLevels.Read, false, "semantic"),
                new("mcp-1688", "submit_order", "提交采购单", schema, RiskLevels.Irreversible, false, "semantic"),
                new("mcp-1688", "query_order_status", "订单状态", schema, RiskLevels.Read, false, "semantic"),
                new("mcp-1688", "meta.health", "健康探活", schema, RiskLevels.Read, true, "meta"),
                new("mcp-1688", "meta.describe", "服务元信息", schema, RiskLevels.Read, true, "meta"),
                new("mcp-1688", "meta.list_operations", "流水记录", schema, RiskLevels.Read, true, "meta"),
                new("mcp-1688", "1688.offer.search", "原子搜索", schema, RiskLevels.Read, true, "1688.offer"),
                new("mcp-1688", "1688.offer.detail", "原子详情", schema, RiskLevels.Read, true, "1688.offer"),
                new("mcp-1688", "1688.offer.sku_model", "SKU 模型", schema, RiskLevels.Read, true, "1688.offer"),
                new("mcp-1688", "1688.offer.image_search", "原子以图搜", schema, RiskLevels.Read, true, "1688.offer"),
                new("mcp-1688", "1688.shop.profile", "店铺档案", schema, RiskLevels.Read, true, "1688.shop"),
                new("mcp-1688", "1688.session.check_login", "登录探活", schema, RiskLevels.Read, true, "1688.session"),
                new("mcp-1688", "1688.session.login", "扫码登录", schema, RiskLevels.Write, true, "1688.session"),
                new("mcp-1688", "1688.order.submit", "原子下单", schema, RiskLevels.Irreversible, true, "1688.order"),
            };
            return list;
        }

        public Task<ToolEnvelope> InvokeAsync(ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken cancellationToken)
        {
            InvokedTools.Add(tool.Name);
            return Task.FromResult(new ToolEnvelope(
                true,
                JsonSerializer.SerializeToElement(new { ok = true, tool = tool.Name }),
                new ToolUsageInfo("call", 1),
                null,
                new ToolServerInfo("mcp-1688", "1.0.0", "1.0", 1),
                context.TraceId,
                false));
        }
    }
}
