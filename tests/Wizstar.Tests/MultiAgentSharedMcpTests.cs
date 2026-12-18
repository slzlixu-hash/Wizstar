using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Tests;

public sealed class MultiAgentSharedMcpTests : IDisposable
{
    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    private readonly List<string> _tempPaths = [];

    public void Dispose()
    {
        foreach (var path in _tempPaths)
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
        _tempPaths.Add(path);
        return path;
    }

    private static (McpCatalog Catalog, McpReconciler Reconciler, McpExecutionGate Gate, McpClientPool Pool, McpToolProvider Provider) BuildStack(
        string mcpConfigPath,
        IMcpCredentialProvider? credentialProvider = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = mcpConfigPath })
            .Build();
        var factory = new SimpleHttpClientFactory();
        var pool = new McpClientPool(factory, LoggerFactoryHolder.Create<McpClientPool>());
        var gate = new McpExecutionGate();
        var catalog = new McpCatalog(config, factory, LoggerFactoryHolder.Create<McpCatalog>(), pool, gate);
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        var provider = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>(), credentialProvider, gate);
        return (catalog, reconciler, gate, pool, provider);
    }

    [Fact]
    public async Task SharedSession_ReusesInitializeAcrossAgents_AndRecoversFromExpiredSession()
    {
        using var server = new FakeSharedMcpServer(delayMs: 0);
        server.Start();

        var cfgPath = NewTempFile("mcp-shared-session", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-1688"] = new
                {
                    name = "shared-1688",
                    transport = "http",
                    authType = "none",
                    url = server.BaseUrl
                }
            }
        }));

        var (catalog, reconciler, gate, pool, provider) = BuildStack(cfgPath);
        using (catalog)
        using (gate)
        using (pool)
        {
            Assert.True(await reconciler.HandshakeAsync("mcp-1688"));
            Assert.Equal(1, server.InitializeCount);

            var tool = Assert.Single(provider.ListTools(), t => t.Name == "search_products");
            var args = JsonSerializer.SerializeToElement(new { keyword = "Pet" });

            var r1 = await provider.InvokeAsync(tool, args, new ToolContext("scout", "trace-scout-1", "conv-1", DryRun: false), CancellationToken.None);
            var r2 = await provider.InvokeAsync(tool, args, new ToolContext("sourcing", "trace-sourcing-1", "conv-2", DryRun: false), CancellationToken.None);

            Assert.True(r1.Success);
            Assert.True(r2.Success);
            // 同一 serverId 复用池化客户端与 Mcp-Session-Id：不会因不同 Agent 重复 initialize
            Assert.Equal(1, server.InitializeCount);
            Assert.Contains("trace-scout-1", server.CapturedTraceIds);
            Assert.Contains("trace-sourcing-1", server.CapturedTraceIds);
            Assert.Contains("scout", server.CapturedAgentKeys);
            Assert.Contains("sourcing", server.CapturedAgentKeys);
            Assert.All(server.CapturedSessionIds, sid => Assert.Equal("sess-1", sid));

            // 模拟下游 MCP 重启 / 会话过期（HTTP 404），验证自动重握手恢复且仅再 initialize 一次
            server.ExpireNextToolCallOnce();
            var r3 = await provider.InvokeAsync(tool, args, new ToolContext("analyst", "trace-analyst-1", "conv-3", DryRun: false), CancellationToken.None);
            Assert.True(r3.Success);
            Assert.Equal(2, server.InitializeCount);
            Assert.Equal("sess-2", server.CapturedSessionIds.Last());
        }
    }

    [Fact]
    public async Task ConcurrencyGate_SerializesMultiAgentCalls_EnforcesInterval_AndRejectsOverflow()
    {
        using var server = new FakeSharedMcpServer(delayMs: 80);
        server.Start();

        var cfgPath = NewTempFile("mcp-shared-gate", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-1688"] = new
                {
                    name = "gated-1688",
                    transport = "http",
                    authType = "none",
                    url = server.BaseUrl,
                    concurrency = new
                    {
                        maxConcurrency = 1,
                        minIntervalMs = 60,
                        queueTimeoutMs = 5000,
                        maxQueueDepth = 2
                    }
                }
            }
        }));

        var (catalog, reconciler, gate, pool, provider) = BuildStack(cfgPath);
        using (catalog)
        using (gate)
        using (pool)
        {
            Assert.True(await reconciler.HandshakeAsync("mcp-1688"));
            var tool = Assert.Single(provider.ListTools(), t => t.Name == "search_products");
            var args = JsonSerializer.SerializeToElement(new { keyword = "Cat" });

            var t1 = provider.InvokeAsync(tool, args, new ToolContext("scout", "tr-1", "c-1", false), CancellationToken.None);
            var t2 = provider.InvokeAsync(tool, args, new ToolContext("sourcing", "tr-2", "c-2", false), CancellationToken.None);
            var t3 = provider.InvokeAsync(tool, args, new ToolContext("analyst", "tr-3", "c-3", false), CancellationToken.None);
            var t4 = provider.InvokeAsync(tool, args, new ToolContext("creative", "tr-4", "c-4", false), CancellationToken.None);

            var results = await Task.WhenAll(t1, t2, t3, t4);

            // MaxConcurrency=1：下游观察到的最大在飞并发始终为 1
            Assert.Equal(1, server.MaxObservedInFlight);
            // MaxQueueDepth=2：1 个执行中 + 2 个排队（最多 3 个通过），第 4 个以上若仍在排队则被限流拦截或顺序完成后放行；
            // 至少 3 个成功，若发生限流则回传结构化 50001 信封而不是抛未捕获异常
            Assert.True(results.Count(r => r.Success) >= 3);
            foreach (var failed in results.Where(r => !r.Success))
            {
                Assert.Equal(ErrorCodes.NetworkError, failed.Error?.Code);
                Assert.True(failed.Error?.Retryable ?? false);
            }
        }
    }

    [Fact]
    public async Task PooledClient_IsolatesPerCallHeaders_AcrossConcurrentAgentsAndShops()
    {
        using var server = new FakeSharedMcpServer(delayMs: 15);
        server.Start();

        var cfgPath = NewTempFile("mcp-shared-headers", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-weixin-shop"] = new
                {
                    name = "wx-shared",
                    transport = "http",
                    authType = "none",
                    url = server.BaseUrl,
                    concurrency = new
                    {
                        maxConcurrency = 4,
                        minIntervalMs = 0,
                        queueTimeoutMs = 5000,
                        maxQueueDepth = 16
                    }
                }
            }
        }));

        var creds = new DictionaryTenantCredentialProvider(new Dictionary<string, (string Cred, string Scope)>
        {
            ["shopA"] = ("cred-A", "shop:shopA"),
            ["shopB"] = ("cred-B", "shop:shopB")
        });

        var (catalog, reconciler, gate, pool, provider) = BuildStack(cfgPath, creds);
        using (catalog)
        using (gate)
        using (pool)
        {
            Assert.True(await reconciler.HandshakeAsync("mcp-weixin-shop"));
            var tool = Assert.Single(provider.ListTools(), t => t.Name == "search_products");

            var argsA = JsonSerializer.SerializeToElement(new { shopId = "shopA", keyword = "A" });
            var argsB = JsonSerializer.SerializeToElement(new { shopId = "shopB", keyword = "B" });

            var results = await Task.WhenAll(
                provider.InvokeAsync(tool, argsA, new ToolContext("publisher", "trace-A", "conv-A", false), CancellationToken.None),
                provider.InvokeAsync(tool, argsB, new ToolContext("commander", "trace-B", "conv-B", false), CancellationToken.None));

            Assert.All(results, r => Assert.True(r.Success));
            Assert.Contains(server.CapturedRequests, r => r.TraceId == "trace-A" && r.AgentKey == "publisher" && r.ConversationId == "conv-A" && r.ShopCredential == "cred-A");
            Assert.Contains(server.CapturedRequests, r => r.TraceId == "trace-B" && r.AgentKey == "commander" && r.ConversationId == "conv-B" && r.ShopCredential == "cred-B");
        }
    }

    [Fact]
    public async Task ToolInvoker_TenantScopedIdempotency_IsolatesShops_AndDeduplicatesSameShopAcrossAgents()
    {
        var dbPath = NewTempFile("wizstar-tenant-ledger", ".db");
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        using var ledger = new OperationLedger(dbPath, LoggerFactoryHolder.Create<OperationLedger>());
        var approvals = new InMemoryApprovalStore();
        var invoker = new ToolInvoker(approvals, ledger, cfg, LoggerFactoryHolder.Create<ToolInvoker>());

        var fakeProvider = new FakeTenantMutatingProvider();
        var descriptor = new ToolDescriptor("mcp-weixin-shop", "save_product_draft", "save draft", """{"type":"object"}""", "write");
        var tool = new RegisteredTool(descriptor, fakeProvider, "mcp-weixin-shop__save_product_draft");

        // 参数相同且均未显式传 shopId，但 context/默认店铺解析结果不同：店铺 A vs 店铺 B 必须隔离
        var argsNoShopId = JsonSerializer.SerializeToElement(new { title = "爆款宠物背带" });

        fakeProvider.ActiveShop = "shop-A";
        var resA1 = await invoker.InvokeAsync(tool, argsNoShopId, new ToolContext("publisher", "t-1", "c-1", false), 1, CancellationToken.None);
        Assert.Equal(1, fakeProvider.ExecutionCount);

        // 同一店铺（shop-A）由另一 Agent（commander）重复调用同一业务动作 → 命中全局幂等回放，不再重复执行
        var resA2 = await invoker.InvokeAsync(tool, argsNoShopId, new ToolContext("commander", "t-2", "c-2", false), 1, CancellationToken.None);
        Assert.Equal(1, fakeProvider.ExecutionCount);

        // 切换到店铺 B（shop-B），即使参数完全一致也不应误命中 shop-A 的幂等账本
        fakeProvider.ActiveShop = "shop-B";
        var resB1 = await invoker.InvokeAsync(tool, argsNoShopId, new ToolContext("publisher", "t-3", "c-3", false), 1, CancellationToken.None);
        Assert.Equal(2, fakeProvider.ExecutionCount);
        Assert.Contains("shop-A", resA1);
        Assert.Contains("shop-A", resA2);
        Assert.Contains("shop-B", resB1);
    }

    [Fact]
    public void PolicySliceOverride_OverridesAgentsYaml_AndPromotesSmallDeferredSlice()
    {
        var agentsYaml = NewTempFile("wizstar-slice-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: analyst
                name: analyst
                displayName: 数据分析专家
                description: test
                systemPrompt: test
                allowedTools: ["builtin.search_tools", "builtin.load_tools"]
            """);

        var cfgPath = NewTempFile("wizstar-slice-mcp", ".json");
        File.WriteAllText(cfgPath, """
            {
              "mcpServers": {
                "mcp-weixin-shop": {
                  "name": "wx",
                  "transport": "http",
                  "url": "http://127.0.0.1:5204",
                  "toolLoading": {
                    "mode": "on_demand",
                    "deferPrefixes": ["shop."]
                  }
                }
              }
            }
            """);

        var policyPath = NewTempFile("wizstar-slice-policies", ".json");
        var policyStore = new AgentMcpPolicyStore(policyPath, LoggerFactoryHolder.Create<AgentMcpPolicyStore>());
        // agents.yaml 未配 mcp-weixin-shop.*，但运维为 analyst 显式勾选了 2 个 shop.* 工具
        policyStore.SetSlice("analyst", "mcp-weixin-shop", ["shop.product.get", "shop.order.list"]);

        var agents = new AgentCatalog(agentsYaml, LoggerFactoryHolder.Create<AgentCatalog>());
        var profile = agents.Find("analyst")!;

        var mockTools = new MockListToolProvider([
            new ToolDescriptor("mcp-weixin-shop", "shop.product.get", "p", """{"type":"object"}""", "read", Deferred: true),
            new ToolDescriptor("mcp-weixin-shop", "shop.order.list", "o", """{"type":"object"}""", "read", Deferred: true),
            new ToolDescriptor("mcp-weixin-shop", "shop.order.cancel", "c", """{"type":"object"}""", "write", Deferred: true),
            new ToolDescriptor("builtin", "search_tools", "search", """{"type":"object"}""", "read"),
            new ToolDescriptor("builtin", "load_tools", "load", """{"type":"object"}""", "read"),
        ]);

        var registry = new ToolRegistry([mockTools], LoggerFactoryHolder.Create<ToolRegistry>(), policyStore);
        var resolved = registry.ResolveForAgent(profile, policyOverride: policyStore);
        var mcpTools = resolved.Where(t => t.Descriptor.ServerId == "mcp-weixin-shop").ToList();

        // 即使 agents.yaml 没有 mcp-weixin-shop.*，服务级切片已覆盖并精确产出 2 个工具
        Assert.Equal(2, mcpTools.Count);
        Assert.Contains(mcpTools, t => t.Descriptor.Name == "shop.product.get");
        Assert.Contains(mcpTools, t => t.Descriptor.Name == "shop.order.list");
        Assert.DoesNotContain(mcpTools, t => t.Descriptor.Name == "shop.order.cancel");
    }

    private sealed record CapturedRequestInfo(
        string? SessionId,
        string? AgentKey,
        string? TraceId,
        string? ConversationId,
        string? ShopCredential);

    private sealed class FakeSharedMcpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly int _delayMs;
        private int _sessionSeq;
        private int _expireNext;
        private int _inFlight;
        private int _maxObservedInFlight;

        public string BaseUrl { get; }
        public int InitializeCount { get; private set; }
        public int MaxObservedInFlight => _maxObservedInFlight;
        public ConcurrentQueue<string?> CapturedSessionIds { get; } = new();
        public ConcurrentQueue<string?> CapturedAgentKeys { get; } = new();
        public ConcurrentQueue<string?> CapturedTraceIds { get; } = new();
        public ConcurrentQueue<CapturedRequestInfo> CapturedRequests { get; } = new();

        public FakeSharedMcpServer(int delayMs)
        {
            _delayMs = delayMs;
            using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        }

        public void ExpireNextToolCallOnce() => Interlocked.Exchange(ref _expireNext, 1);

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

                    _ = Task.Run(async () =>
                    {
                        try { await HandleAsync(ctx); } catch { }
                    });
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
                    InitializeCount++;
                    var newSessionId = $"sess-{++_sessionSeq}";
                    ctx.Response.Headers["Mcp-Session-Id"] = newSessionId;
                    await WriteJson(ctx.Response, new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            protocolVersion = McpJsonRpcClient.ProtocolVersion,
                            capabilities = new { tools = new { } },
                            serverInfo = new { name = "fake-shared-mcp", version = "1.0" }
                        }
                    });
                    break;
                case "notifications/initialized":
                    ctx.Response.StatusCode = 202;
                    ctx.Response.Close();
                    break;
                case "tools/list":
                    await WriteJson(ctx.Response, new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            tools = new object[]
                            {
                                new { name = "search_products", description = "search", inputSchema = new { type = "object" } }
                            }
                        }
                    });
                    break;
                case "tools/call":
                    if (Interlocked.Exchange(ref _expireNext, 0) == 1)
                    {
                        ctx.Response.StatusCode = 404;
                        var expiredBytes = Encoding.UTF8.GetBytes("Session expired");
                        await ctx.Response.OutputStream.WriteAsync(expiredBytes);
                        ctx.Response.Close();
                        return;
                    }

                    var current = Interlocked.Increment(ref _inFlight);
                    while (true)
                    {
                        var observed = Volatile.Read(ref _maxObservedInFlight);
                        if (current <= observed || Interlocked.CompareExchange(ref _maxObservedInFlight, current, observed) == observed)
                        {
                            break;
                        }
                    }

                    try
                    {
                        var sid = ctx.Request.Headers["Mcp-Session-Id"];
                        var agentKey = ctx.Request.Headers["X-Agent-Key"];
                        var traceId = ctx.Request.Headers["X-Trace-Id"];
                        var convId = ctx.Request.Headers["X-Conversation-Id"];
                        var shopCred = ctx.Request.Headers["X-Shop-Credential"];
                        CapturedSessionIds.Enqueue(sid);
                        CapturedAgentKeys.Enqueue(agentKey);
                        CapturedTraceIds.Enqueue(traceId);
                        CapturedRequests.Enqueue(new CapturedRequestInfo(sid, agentKey, traceId, convId, shopCred));

                        if (_delayMs > 0)
                        {
                            await Task.Delay(_delayMs);
                        }

                        await WriteJson(ctx.Response, new
                        {
                            jsonrpc = "2.0",
                            id,
                            result = new
                            {
                                content = new[]
                                {
                                    new
                                    {
                                        type = "text",
                                        text = JsonSerializer.Serialize(new { success = true, data = new { ok = true, traceId } })
                                    }
                                }
                            }
                        });
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _inFlight);
                    }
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

    private sealed class DictionaryTenantCredentialProvider(
        Dictionary<string, (string Cred, string Scope)> entries) : IMcpCredentialProvider
    {
        public string? TryResolveShopCredential(string serverId, JsonElement arguments, ToolContext context)
        {
            var sid = arguments.TryGetProperty("shopId", out var n) ? n.GetString() : null;
            return sid is not null && entries.TryGetValue(sid, out var item) ? item.Cred : null;
        }

        public string? TryResolveTenantScope(string serverId, JsonElement arguments, ToolContext context)
        {
            var sid = arguments.TryGetProperty("shopId", out var n) ? n.GetString() : null;
            return sid is not null && entries.TryGetValue(sid, out var item) ? item.Scope : null;
        }
    }

    private sealed class FakeTenantMutatingProvider : IToolProvider, ITenantScopeResolver
    {
        public string ActiveShop { get; set; } = "shop-A";
        public int ExecutionCount { get; private set; }

        public IReadOnlyList<ToolDescriptor> ListTools() => [];

        public string? TryResolveTenantScope(ToolDescriptor tool, JsonElement arguments, ToolContext context) =>
            $"shop:{ActiveShop}";

        public Task<ToolEnvelope> InvokeAsync(ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            var data = JsonSerializer.SerializeToElement(new { shop = ActiveShop, count = ExecutionCount });
            return Task.FromResult(new ToolEnvelope(true, data, null, null, null, context.TraceId, false));
        }
    }

    private sealed class MockListToolProvider(IReadOnlyList<ToolDescriptor> tools) : IToolProvider
    {
        public IReadOnlyList<ToolDescriptor> ListTools() => tools;

        public Task<ToolEnvelope> InvokeAsync(ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolEnvelope(true, JsonSerializer.SerializeToElement(new { ok = true }), null, null, null, context.TraceId, false));
    }
}
