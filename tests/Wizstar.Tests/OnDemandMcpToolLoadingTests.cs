using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Wizstar.Agents.Audit;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Tests;

public class OnDemandMcpToolLoadingTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { }
            }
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

    private static readonly string[] TestEagerTiers = ["meta", "semantic"];
    private static readonly string[] TestDeferPrefixes = ["shop."];

    [Fact]
    public async Task McpCatalogAndProvider_IncludeGenericWithOnDemand_CachesAllToolsAndMarksGenericDeferred()
    {
        using var server = new FakeWeixinShopOnDemandServer();
        server.Start();

        var cfgPath = NewTempFile("mcp-ondemand-cfg", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-weixin-shop"] = new
                {
                    name = "wx-ondemand",
                    transport = "http",
                    authType = "none",
                    url = server.BaseUrl,
                    toolLoading = new
                    {
                        mode = "on_demand",
                        includeGeneric = true,
                        eagerTiers = TestEagerTiers,
                        deferPrefixes = TestDeferPrefixes
                    }
                }
            }
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = cfgPath })
            .Build();
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());

        Assert.True(await reconciler.HandshakeAsync("mcp-weixin-shop"));
        Assert.Equal("true", server.LastIncludeGenericHeader);

        var snapshot = Assert.Single(catalog.ListSnapshots());
        Assert.Equal(42, snapshot.ToolCount);

        var provider = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>());
        var descriptors = provider.ListTools();
        Assert.Equal(42, descriptors.Count);

        var eager = descriptors.Where(d => !d.Deferred).ToList();
        var deferred = descriptors.Where(d => d.Deferred).ToList();
        Assert.Equal(12, eager.Count);
        Assert.Equal(30, deferred.Count);
        Assert.All(eager, d => Assert.False(d.Name.StartsWith("shop.", StringComparison.Ordinal)));
        Assert.All(deferred, d =>
        {
            Assert.StartsWith("shop.", d.Name, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(d.Category));
        });
    }

    [Fact]
    public void ToolRegistry_ModelFunctionName_LongWeixinShopNames_StayWithin64CharsAndNeverCollide()
    {
        var collidingPairs = new[]
        {
            "shop.delivery.merchant.getfreighttemplatedetail",
            "shop.delivery.merchant.getfreighttemplatelist",
            "shop.delivery.ewaybill_gettemplate",
            "shop.delivery.ewaybill_gettemplatebyid",
            "shop.cooperation.gift.get_present",
            "shop.cooperation.gift.get_present_list",
            "shop.cooperation.gift.set_present_receiver",
            "shop.cooperation.gift.set_present_wishmessage"
        };

        var openaiPattern = new Regex("^[a-zA-Z0-9_-]{1,64}$", RegexOptions.Compiled);
        var mappedPairs = collidingPairs.Select(name => ToolRegistry.ModelFunctionName("mcp-weixin-shop", name)).ToList();
        Assert.All(mappedPairs, fn => Assert.Matches(openaiPattern, fn));
        Assert.Equal(collidingPairs.Length, mappedPairs.Distinct(StringComparer.Ordinal).Count());

        // Short names remain 100% backward compatible
        Assert.Equal("builtin__query_result", ToolRegistry.ModelFunctionName("builtin", "query_result"));
        Assert.Equal("mcp-weixin-shop__save_product_draft", ToolRegistry.ModelFunctionName("mcp-weixin-shop", "save_product_draft"));

        // Verify all 288 operations in Catalog/operations.json have zero collisions and <= 64 chars
        var opsPath = Path.Combine(GetRepoRoot(), "tools", "mcp-weixin-shop", "Catalog", "operations.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(opsPath));
        var ops = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement
            : doc.RootElement.GetProperty("operations");

        var allToolNames = new List<string>();
        foreach (var op in ops.EnumerateArray())
        {
            var mod = op.GetProperty("module").GetString()!;
            var eng = op.GetProperty("englishName").GetString()!;
            allToolNames.Add($"shop.{mod}.{eng}");
        }

        var allMapped = allToolNames.Select(n => ToolRegistry.ModelFunctionName("mcp-weixin-shop", n)).ToList();
        Assert.Equal(288, allToolNames.Count);
        Assert.All(allMapped, fn => Assert.Matches(openaiPattern, fn));
        Assert.Equal(allToolNames.Count, allMapped.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void RiskClassifier_DottedShopTools_RespectsReadAndRaisesDangerousLeaves()
    {
        var readProduct = new ToolDescriptor("mcp-weixin-shop", "shop.product.getproduct", "get", "{}", RiskLevels.Read, true, "wechat.product");
        var readFreight = new ToolDescriptor("mcp-weixin-shop", "shop.delivery.merchant.getfreighttemplatelist", "list", "{}", RiskLevels.Read, true, "wechat.delivery");
        var writeAdd = new ToolDescriptor("mcp-weixin-shop", "shop.product.addproduct", "add", "{}", RiskLevels.Write, true, "wechat.product");
        var cancelOrder = new ToolDescriptor("mcp-weixin-shop", "shop.order.cancel", "cancel", "{}", RiskLevels.Irreversible, true, "wechat.order");
        var refundLeaf = new ToolDescriptor("mcp-weixin-shop", "shop.aftersale.aftersale.refundpricediff", "refund", "{}", RiskLevels.Read, true, "wechat.aftersale");
        var listingLeaf = new ToolDescriptor("mcp-weixin-shop", "shop.product.listingproduct", "listing", "{}", RiskLevels.Irreversible, true, "wechat.product");

        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(readProduct));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(readFreight));
        Assert.Equal(RiskLevels.Write, RiskClassifier.Classify(writeAdd));
        Assert.Equal(RiskLevels.Irreversible, RiskClassifier.Classify(cancelOrder));
        Assert.Equal(RiskLevels.Irreversible, RiskClassifier.Classify(refundLeaf));
        Assert.Equal(RiskLevels.Irreversible, RiskClassifier.Classify(listingLeaf));

        var builtin = new BuiltinToolsProvider();
        var searchDesc = Assert.Single(builtin.ListTools(), t => t.Name == BuiltinToolsProvider.SearchToolsToolName);
        var loadDesc = Assert.Single(builtin.ListTools(), t => t.Name == BuiltinToolsProvider.LoadToolsToolName);
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(searchDesc));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(loadDesc));
    }

    [Fact]
    public void RiskClassifier_1688CompareAndFilterTools_ClassifiedAsRead()
    {
        var compare = new ToolDescriptor("mcp-1688", "compare_suppliers", "compare", "{}", RiskLevels.Read);
        var filter = new ToolDescriptor("mcp-1688", "filter_suppliers", "filter", "{}", RiskLevels.Read);
        var offerDetail = new ToolDescriptor("mcp-1688", "1688.offer.detail", "detail", "{}", RiskLevels.Read);
        var skuModel = new ToolDescriptor("mcp-1688", "1688.offer.sku_model", "sku", "{}", RiskLevels.Read);
        var imgSearch = new ToolDescriptor("mcp-1688", "1688.offer.image_search", "img", "{}", RiskLevels.Read);
        var profile = new ToolDescriptor("mcp-1688", "1688.shop.profile", "profile", "{}", RiskLevels.Read);
        var checkLogin = new ToolDescriptor("mcp-1688", "1688.session.check_login", "login", "{}", RiskLevels.Read);
        var saveDraft = new ToolDescriptor("mcp-1688", "save_sourcing_draft", "draft", "{}", RiskLevels.Write);
        var publishOrder = new ToolDescriptor("mcp-1688", "publish_sourcing_order", "order", "{}", RiskLevels.Irreversible);

        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(compare));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(filter));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(offerDetail));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(skuModel));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(imgSearch));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(profile));
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(checkLogin));
        Assert.Equal(RiskLevels.Write, RiskClassifier.Classify(saveDraft));
        Assert.Equal(RiskLevels.Irreversible, RiskClassifier.Classify(publishOrder));
    }

    [Fact]
    public async Task ToolInvoker_StrictSchemaWithoutOperationId_DoesNotInjectOperationIdToProvider()
    {
        var ledgerDb = NewTempFile("invoker-strict-schema", ".db");
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, BuildTestConfig(), loggerFactory.CreateLogger<ToolInvoker>());

        JsonElement? strictCaptured = null;
        JsonElement? opIdCaptured = null;

        var strictSchema = """{"type":"object","additionalProperties":false,"properties":{"note":{"type":"string"}}}""";
        var withOpIdSchema = """{"type":"object","additionalProperties":false,"properties":{"note":{"type":"string"},"operationId":{"type":"string"}}}""";

        var strictDesc = new ToolDescriptor("mcp-test", "update_strict_item", "strict", strictSchema, RiskLevels.Write);
        var withOpDesc = new ToolDescriptor("mcp-test", "save_with_opid", "opid", withOpIdSchema, RiskLevels.Write);

        var strictProvider = new InlineCapturingProvider(strictDesc, args => { strictCaptured = args.Clone(); });
        var withOpProvider = new InlineCapturingProvider(withOpDesc, args => { opIdCaptured = args.Clone(); });

        var ctx = new ToolContext("sourcing", "conv-strict-1", "trace-strict-1", false);
        using var argDoc = JsonDocument.Parse("""{"note":"hello"}""");

        var res1 = await invoker.InvokeAsync(new RegisteredTool(strictDesc, strictProvider, ToolRegistry.ModelFunctionName(strictDesc.ServerId, strictDesc.Name)), argDoc.RootElement, ctx, 1, CancellationToken.None);
        var res2 = await invoker.InvokeAsync(new RegisteredTool(withOpDesc, withOpProvider, ToolRegistry.ModelFunctionName(withOpDesc.ServerId, withOpDesc.Name)), argDoc.RootElement, ctx, 2, CancellationToken.None);

        Assert.Contains("\"success\":true", res1);
        Assert.Contains("\"success\":true", res2);
        Assert.NotNull(strictCaptured);
        Assert.False(strictCaptured!.Value.TryGetProperty("operationId", out _));
        Assert.NotNull(opIdCaptured);
        Assert.True(opIdCaptured!.Value.TryGetProperty("operationId", out var injected));
        Assert.StartsWith("op-", injected.GetString());
    }

    private sealed class InlineCapturingProvider(ToolDescriptor descriptor, Action<JsonElement> onInvoke) : IToolProvider
    {
        public string ProviderId => descriptor.ServerId;
        public IReadOnlyList<ToolDescriptor> ListTools() => [descriptor];
        public Task<ToolEnvelope> InvokeAsync(ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken ct)
        {
            onInvoke(arguments);
            return Task.FromResult(new ToolEnvelope(
                true,
                JsonSerializer.SerializeToElement(new { ok = true }),
                new ToolUsageInfo("call", 1),
                null,
                new ToolServerInfo(descriptor.ServerId, "1.0.0", "1.0", 1),
                context.TraceId,
                false));
        }
    }

    [Fact]
    public async Task AgentRunner_InitialChatOptions_RemainsCompact_AndDoesNotInjectDeferredTools()
    {
        var agentsYaml = WriteAgentsYaml(maxSteps: 6);
        var ledgerDb = NewTempFile("ondemand-compact-ledger", ".db");

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var shopStub = new WeixinShopStubProvider(deferredCount: 250);
        var builtin = new BuiltinToolsProvider();
        var registry = new ToolRegistry([shopStub, builtin], loggerFactory.CreateLogger<ToolRegistry>());

        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var config = BuildTestConfig();
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        List<string>? turn1Tools = null;
        string? turn1SystemPrompt = null;
        var chat = new CapturingChatClient((messages, options) =>
        {
            turn1Tools ??= options?.Tools?.Select(t => t.Name).ToList() ?? [];
            turn1SystemPrompt ??= messages.First(m => m.Role == ChatRole.System).Text;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "已确认可用工具。"));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(catalog, registry, invoker, chatProvider, new ConversationStore(), loggerFactory, loggerFactory.CreateLogger<AgentRunner>());

        int? metaAssembledTools = null;
        AgentRunResult? doneResult = null;
        await foreach (var evt in runner.StreamAsync(new AgentRunOptions("publisher", "conv-compact-1", "检查可用工具")))
        {
            if (evt is AgentRunEvent.Meta meta)
            {
                metaAssembledTools = meta.AssembledTools;
            }
            else if (evt is AgentRunEvent.Done done)
            {
                doneResult = done.Result;
            }
        }

        Assert.NotNull(turn1Tools);
        Assert.Equal(6, turn1Tools!.Count); // 3 eager shop tools + 3 builtin tools (search_tools, load_tools, query_result)
        Assert.DoesNotContain(turn1Tools, name => name.Contains("shop-delivery", StringComparison.Ordinal) || name.Contains("shop-product", StringComparison.Ordinal));
        Assert.Contains("builtin__search_tools", turn1Tools);
        Assert.Contains("builtin__load_tools", turn1Tools);
        Assert.Equal(turn1Tools.Count, metaAssembledTools);
        Assert.NotNull(doneResult);
        Assert.Equal("completed", doneResult!.Status);
        Assert.Contains("按需工具目录", turn1SystemPrompt);
        Assert.Contains("250", turn1SystemPrompt);
    }

    [Fact]
    public async Task AgentRunner_SearchThenLoadTools_ActivatesDeferredToolForNextTurn_AndExecutes()
    {
        var agentsYaml = WriteAgentsYaml(maxSteps: 10);
        var ledgerDb = NewTempFile("ondemand-exec-ledger", ".db");

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var shopStub = new WeixinShopStubProvider(deferredCount: 40);
        var builtin = new BuiltinToolsProvider();
        var registry = new ToolRegistry([shopStub, builtin], loggerFactory.CreateLogger<ToolRegistry>());

        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var config = BuildTestConfig();
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var auditTrail = new CapturingAuditTrail();

        var expectedModelFn = ToolRegistry.ModelFunctionName("mcp-weixin-shop", "shop.delivery.merchant.getfreighttemplatelist");
        var turnSnapshots = new List<List<string>>();

        var chat = new CapturingChatClient((messages, options) =>
        {
            var toolNames = options?.Tools?.Select(t => t.Name).ToList() ?? [];
            turnSnapshots.Add(toolNames);

            var toolResults = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolResults.Count == 0)
            {
                Assert.DoesNotContain(expectedModelFn, toolNames);
                return MakeToolCall("builtin__search_tools", """{"query":"freight","serverId":"mcp-weixin-shop"}""");
            }

            if (toolResults.Count == 1)
            {
                var searchJson = ExtractFunctionResultText(toolResults[0])!;
                Assert.Contains("shop.delivery.merchant.getfreighttemplatelist", searchJson);
                return MakeToolCall("builtin__load_tools", """{"toolNames":["shop.delivery.merchant.getfreighttemplatelist"]}""");
            }

            if (toolResults.Count == 2)
            {
                Assert.Contains(expectedModelFn, toolNames);
                return MakeToolCall(expectedModelFn, """{"body":{"offset":0,"limit":10}}""");
            }

            var deferredResult = ExtractFunctionResultText(toolResults[2])!;
            Assert.Contains("标准运费模板", deferredResult);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "已检索并查询运费模板列表：标准运费模板。"));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(), auditTrail: auditTrail);

        var run = await runner.RunAsync(new AgentRunOptions("publisher", "conv-load-exec", "查询运费模板"));

        Assert.Equal("completed", run.Status);
        Assert.Equal(3, run.Trace.Count);
        Assert.Equal("search_tools", run.Trace[0].ToolName);
        Assert.Equal("load_tools", run.Trace[1].ToolName);
        Assert.Equal("shop.delivery.merchant.getfreighttemplatelist", run.Trace[2].ToolName);
        Assert.Contains("shop.delivery.merchant.getfreighttemplatelist", shopStub.InvokedToolNames);
        Assert.Contains(auditTrail.Entries, e => e.Action == "shop.delivery.merchant.getfreighttemplatelist" && e.Status == "executed");
    }

    [Fact]
    public async Task AgentRunner_GovernanceAndAuthorization_BlockUnauthorizedAndEnforceHitlOnLoadedDeferredTools()
    {
        var agentsYaml = WriteAgentsYaml(maxSteps: 10);
        var policyJson = NewTempFile("ondemand-policy", ".json");
        File.WriteAllText(policyJson, """
            {
              "publisher": {
                "mcp-weixin-shop": ["save_product_draft", "shop.product.*"]
              }
            }
            """);
        var ledgerDb = NewTempFile("ondemand-gov-ledger", ".db");

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var policyStore = new AgentMcpPolicyStore(policyJson, loggerFactory.CreateLogger<AgentMcpPolicyStore>());
        var shopStub = new WeixinShopStubProvider(deferredCount: 40);
        var builtin = new BuiltinToolsProvider();
        var registry = new ToolRegistry([shopStub, builtin], loggerFactory.CreateLogger<ToolRegistry>());

        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var approvals = new InMemoryApprovalStore();
        var config = BuildTestConfig();
        var invoker = new ToolInvoker(approvals, ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        // Sub-case A: policy blocks shop.funds.withdraw; search_tools & load_tools must reject it
        var unauthorizedFn = ToolRegistry.ModelFunctionName("mcp-weixin-shop", "shop.funds.withdraw");
        var chatA = new CapturingChatClient((messages, options) =>
        {
            var toolResults = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolResults.Count == 0)
            {
                return MakeToolCall("builtin__search_tools", """{"query":"withdraw"}""");
            }
            if (toolResults.Count == 1)
            {
                var searchText = ExtractFunctionResultText(toolResults[0])!;
                Assert.DoesNotContain("shop.funds.withdraw", searchText);
                return MakeToolCall("builtin__load_tools", """{"toolNames":["shop.funds.withdraw"]}""");
            }
            if (toolResults.Count == 2)
            {
                var loadText = ExtractFunctionResultText(toolResults[1])!;
                Assert.Contains("shop.funds.withdraw", loadText);
                Assert.Contains("deniedOrNotFound", loadText);
                Assert.DoesNotContain(unauthorizedFn, options!.Tools!.Select(t => t.Name));
                return MakeToolCall(unauthorizedFn, """{}""");
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "无权加载提现工具。"));
        });

        var chatProviderA = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chatA);
        var runnerA = new AgentRunner(
            catalog, registry, invoker, chatProviderA, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(), mcpPolicyStore: policyStore);

        var runA = await runnerA.RunAsync(new AgentRunOptions("publisher", "conv-gov-a", "尝试加载未授权工具"));
        Assert.Equal("completed", runA.Status);
        Assert.DoesNotContain("shop.funds.withdraw", shopStub.InvokedToolNames);

        // Sub-case B: authorized irreversible deferred tool triggers HITL approval before execution
        var listingFn = ToolRegistry.ModelFunctionName("mcp-weixin-shop", "shop.product.listingproduct");
        var chatB = new CapturingChatClient((messages, options) =>
        {
            var toolResults = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolResults.Count == 0)
            {
                return MakeToolCall("builtin__load_tools", """{"toolNames":["shop.product.listingproduct"]}""");
            }
            if (toolResults.Count == 1)
            {
                var loadResult = ExtractFunctionResultText(toolResults[0]);
                var names = options!.Tools!.Select(t => t.Name).ToList();
                Assert.True(names.Contains(listingFn, StringComparer.Ordinal),
                    $"Missing {listingFn}. Tools=[{string.Join(", ", names)}]. load_tools={loadResult}");
                return MakeToolCall(listingFn, """{"operationId":"op-listing-1","body":{"product_id":"123"}}""");
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "上架操作已挂起等待人工审批。"));
        });

        var chatProviderB = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chatB);
        var runnerB = new AgentRunner(
            catalog, registry, invoker, chatProviderB, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(), mcpPolicyStore: policyStore);

        var runB = await runnerB.RunAsync(new AgentRunOptions("publisher", "conv-gov-b", "执行商品上架"));
        Assert.Equal("completed", runB.Status);
        var approvalId = Assert.Single(runB.PendingApprovalIds);
        Assert.DoesNotContain("shop.product.listingproduct", shopStub.InvokedToolNames);

        var decided = approvals.Decide(approvalId, ApprovalStatus.Approved, "ok");
        Assert.NotNull(decided);
        Assert.Equal(ApprovalStatus.Approved, decided!.Status);
        Assert.DoesNotContain("shop.product.listingproduct", shopStub.InvokedToolNames);

        var runB2 = await runnerB.RunAsync(new AgentRunOptions("publisher", "conv-gov-b2", "审批通过后继续执行上架"));
        Assert.Equal("completed", runB2.Status);
        Assert.Empty(runB2.PendingApprovalIds);
        Assert.Contains("shop.product.listingproduct", shopStub.InvokedToolNames);
    }

    [Fact]
    public async Task AgentRunner_DelegatedSpecialistSession_IsolatesActivatedToolsFromParentCommander()
    {
        var agentsYaml = NewTempFile("ondemand-delegate-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: commander
                name: commander
                displayName: 指挥官
                description: 调度
                systemPrompt: 你是指挥官。
                allowedTools:
                  - "delegate.*"
                  - "builtin.get_workspace_status"
                maxSteps: 6
                enabled: true
              - key: publisher
                name: publisher
                displayName: 上架专家
                description: 上架
                systemPrompt: 你是上架专家。
                allowedTools:
                  - "mcp-weixin-shop.*"
                  - "builtin.search_tools"
                  - "builtin.load_tools"
                maxSteps: 8
                enabled: true
            """);

        var ledgerDb = NewTempFile("ondemand-delegate-ledger", ".db");
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var shopStub = new WeixinShopStubProvider(deferredCount: 20);
        var builtin = new BuiltinToolsProvider();
        var config = BuildTestConfig();
        using var ledger = new OperationLedger(ledgerDb, loggerFactory.CreateLogger<OperationLedger>());
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        var freightFn = ToolRegistry.ModelFunctionName("mcp-weixin-shop", "shop.delivery.merchant.getfreighttemplatelist");
        List<string>? commanderToolsAfterDelegation = null;

        var chat = new CapturingChatClient((messages, options) =>
        {
            var systemPrompt = messages.First(m => m.Role == ChatRole.System).Text ?? string.Empty;
            var toolResults = messages.Where(m => m.Role == ChatRole.Tool).ToList();

            if (systemPrompt.Contains("是指挥官", StringComparison.Ordinal))
            {
                if (toolResults.Count == 0)
                {
                    return MakeToolCall("delegate__dispatch_agent", """{"agentKey":"publisher","task":"查询运费模板"}""");
                }
                commanderToolsAfterDelegation = options!.Tools!.Select(t => t.Name).ToList();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "指挥官已收到上架专家结果。"));
            }

            if (toolResults.Count == 0)
            {
                return MakeToolCall("builtin__load_tools", """{"toolNames":["shop.delivery.merchant.getfreighttemplatelist"]}""");
            }
            if (toolResults.Count == 1)
            {
                Assert.Contains(freightFn, options!.Tools!.Select(t => t.Name));
                return MakeToolCall(freightFn, """{"body":{}}""");
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "上架专家已查询模板。"));
        });

        var chatProvider = new ChatClientProvider(new SimpleHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var conversations = new ConversationStore();
        AgentRunner? runner = null;
        var delegation = new AgentDelegationToolProvider(catalog, () => runner!, loggerFactory.CreateLogger<AgentDelegationToolProvider>());
        var registry = new ToolRegistry([shopStub, builtin, delegation], loggerFactory.CreateLogger<ToolRegistry>());
        runner = new AgentRunner(catalog, registry, invoker, chatProvider, conversations, loggerFactory, loggerFactory.CreateLogger<AgentRunner>());

        var result = await runner.RunAsync(new AgentRunOptions("commander", "conv-cmd-isolate", "委派上架专家查运费模板"));

        Assert.Equal("completed", result.Status);
        Assert.NotNull(commanderToolsAfterDelegation);
        Assert.DoesNotContain(freightFn, commanderToolsAfterDelegation!);
        Assert.Null(DeferredToolSession.Current);
    }

    private string WriteAgentsYaml(int maxSteps)
    {
        var path = NewTempFile("ondemand-agents", ".yaml");
        File.WriteAllText(path, $"""
            agents:
              - key: publisher
                name: publisher
                displayName: 上架专家
                description: 上架
                systemPrompt: |
                  你是上架专家。
                allowedTools:
                  - "mcp-weixin-shop.*"
                  - "builtin.search_tools"
                  - "builtin.load_tools"
                  - "builtin.query_result"
                maxSteps: {maxSteps}
                enabled: true
            """);
        return path;
    }

    private static IConfiguration BuildTestConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Governance:WriteMode"] = "execute" })
            .Build();

    private static string? ExtractFunctionResultText(ChatMessage message) =>
        message.Contents.OfType<FunctionResultContent>().FirstOrDefault()?.Result?.ToString();

    private static ChatResponse MakeToolCall(string functionName, string argsJson)
    {
        using var document = JsonDocument.Parse(argsJson);
        var arguments = new Dictionary<string, object?>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Null)
            {
                arguments[property.Name] = property.Value.Clone();
            }
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent($"call-{Guid.NewGuid():N}", functionName, arguments)]));
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class CapturingAuditTrail : IAuditTrail
    {
        public List<AuditTrailEntry> Entries { get; } = [];

        public Task RecordAsync(AuditTrailEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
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

    private sealed class WeixinShopStubProvider(int deferredCount) : IToolProvider
    {
        public string Kind => "mcp";
        public List<string> InvokedToolNames { get; } = [];

        public IReadOnlyList<ToolDescriptor> ListTools()
        {
            var list = new List<ToolDescriptor>
            {
                new("mcp-weixin-shop", "meta.health", "健康探活", """{"type":"object","properties":{}}""", RiskLevels.Read, false, "meta"),
                new("mcp-weixin-shop", "search_products", "搜索商品", """{"type":"object","properties":{}}""", RiskLevels.Read, false, "semantic"),
                new("mcp-weixin-shop", "save_product_draft", "保存草稿", """{"type":"object","properties":{}}""", RiskLevels.Write, false, "semantic"),
                new("mcp-weixin-shop", "shop.delivery.merchant.getfreighttemplatelist", "获取运费模板列表（物流）", """{"type":"object","properties":{"body":{"type":"object"}}}""", RiskLevels.Read, true, "wechat.delivery"),
                new("mcp-weixin-shop", "shop.product.listingproduct", "商品正式上架（商品）", """{"type":"object","properties":{"operationId":{"type":"string"},"body":{"type":"object"}}}""", RiskLevels.Irreversible, true, "wechat.product"),
                new("mcp-weixin-shop", "shop.funds.withdraw", "资金提现（资金）", """{"type":"object","properties":{"operationId":{"type":"string"}}}""", RiskLevels.Irreversible, true, "wechat.funds"),
            };

            for (var i = 0; i < Math.Max(0, deferredCount - 3); i++)
            {
                list.Add(new ToolDescriptor(
                    "mcp-weixin-shop",
                    $"shop.product.extra_op_{i:D3}",
                    $"扩展接口 {i}",
                    """{"type":"object","properties":{"body":{"type":"object"}}}""",
                    RiskLevels.Read,
                    true,
                    "wechat.product"));
            }

            return list;
        }

        public Task<ToolEnvelope> InvokeAsync(
            ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken cancellationToken)
        {
            InvokedToolNames.Add(tool.Name);
            var payload = tool.Name switch
            {
                "shop.delivery.merchant.getfreighttemplatelist" => JsonSerializer.SerializeToElement(new
                {
                    templates = new[] { new { templateId = "tpl-1", name = "标准运费模板" } }
                }, ToolEnvelope.WireOptions),
                _ => JsonSerializer.SerializeToElement(new { ok = true, tool = tool.Name }, ToolEnvelope.WireOptions)
            };
            return Task.FromResult(new ToolEnvelope(true, payload, new ToolUsageInfo("call", 1), null, null, context.TraceId, false));
        }
    }

    private sealed class FakeWeixinShopOnDemandServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string BaseUrl { get; }
        public string? LastIncludeGenericHeader { get; private set; }

        public FakeWeixinShopOnDemandServer()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        }

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; }
                    try { await HandleAsync(ctx); } catch { }
                }
            });
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : (long?)null;
            var method = doc.RootElement.GetProperty("method").GetString();

            switch (method)
            {
                case "initialize":
                    await WriteJson(ctx.Response, new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new { protocolVersion = McpJsonRpcClient.ProtocolVersion, capabilities = new { tools = new { } }, serverInfo = new { name = "mcp-weixin-shop", version = "1.0.0" } }
                    });
                    break;
                case "notifications/initialized":
                    ctx.Response.StatusCode = 202;
                    ctx.Response.Close();
                    break;
                case "tools/list":
                    LastIncludeGenericHeader = ctx.Request.Headers["X-Mcp-Include-Generic"];
                    var includeGeneric = string.Equals(LastIncludeGenericHeader, "true", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(LastIncludeGenericHeader, "1", StringComparison.Ordinal);

                    var tools = new List<object>();
                    for (var i = 0; i < 3; i++)
                    {
                        tools.Add(new
                        {
                            name = $"meta.tool_{i}",
                            title = $"元工具 {i}",
                            description = "meta",
                            inputSchema = new { type = "object" },
                            _meta = new { tier = "meta", category = "meta" }
                        });
                    }
                    for (var i = 0; i < 9; i++)
                    {
                        tools.Add(new
                        {
                            name = $"semantic_tool_{i}",
                            title = $"语义工具 {i}",
                            description = "semantic",
                            inputSchema = new { type = "object" },
                            _meta = new { tier = "semantic", category = "semantic" }
                        });
                    }
                    if (includeGeneric)
                    {
                        for (var i = 0; i < 30; i++)
                        {
                            tools.Add(new
                            {
                                name = $"shop.product.get_generic_{i:D2}",
                                title = $"通用商品接口 {i}",
                                description = "generic",
                                inputSchema = new { type = "object" },
                                _meta = new { tier = "generic", category = "wechat.product", moduleCn = "商品" }
                            });
                        }
                    }

                    await WriteJson(ctx.Response, new { jsonrpc = "2.0", id, result = new { tools } });
                    break;
            }
        }

        private static async Task WriteJson(HttpListenerResponse resp, object payload)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            resp.StatusCode = 200;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes);
            resp.Close();
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            GC.SuppressFinalize(this);
        }
    }
}
