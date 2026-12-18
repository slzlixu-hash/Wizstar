using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Tools;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Tests;

public class M31McpAndConfigTests : IDisposable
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

    [Fact]
    public void McpServicesJson_And_AgentPolicies_AlignForWeixinShop()
    {
        var root = GetRepoRoot();
        var mcpJsonPath = Path.Combine(root, "src", "Wizstar.Api", "config", "mcp-services.json");
        var agentsYamlPath = Path.Combine(root, "src", "Wizstar.Api", "config", "agents.yaml");
        var policyJsonPath = Path.Combine(root, "src", "Wizstar.Api", "config", "agent-mcp-policies.json");

        using var mcpDoc = JsonDocument.Parse(File.ReadAllText(mcpJsonPath));
        var servers = mcpDoc.RootElement.GetProperty("mcpServers");
        Assert.False(servers.TryGetProperty("mcp-google-flow", out _));

        Assert.True(servers.TryGetProperty("mcp-weixin-shop", out var wxNode));
        Assert.Equal("http://127.0.0.1:5204", wxNode.GetProperty("url").GetString());
        Assert.Equal("hmac", wxNode.GetProperty("authType").GetString());
        Assert.True(wxNode.TryGetProperty("toolLoading", out var wxToolLoading));
        Assert.Equal("on_demand", wxToolLoading.GetProperty("mode").GetString());
        Assert.True(wxToolLoading.GetProperty("includeGeneric").GetBoolean());
        Assert.True(wxNode.TryGetProperty("concurrency", out var wxConcurrency));
        Assert.Equal(4, wxConcurrency.GetProperty("maxConcurrency").GetInt32());

        Assert.True(servers.TryGetProperty("mcp-1688", out var node1688));
        Assert.Equal(1, node1688.GetProperty("concurrency").GetProperty("maxConcurrency").GetInt32());
        Assert.True(servers.TryGetProperty("mcp-douyin-compass", out var nodeCompass));
        Assert.Equal(1, nodeCompass.GetProperty("concurrency").GetProperty("maxConcurrency").GetInt32());

        var catalog = new AgentCatalog(agentsYamlPath, LoggerFactoryHolder.Create<AgentCatalog>());
        var creative = catalog.Find("creative");
        var publisher = catalog.Find("publisher");
        Assert.NotNull(creative);
        Assert.NotNull(publisher);
        Assert.DoesNotContain("mcp-google-flow.*", creative!.AllowedTools);
        Assert.Contains("mcp-1688.get_offer", creative.AllowedTools);
        Assert.Contains("mcp-weixin-shop.*", publisher!.AllowedTools);
        Assert.Contains("builtin.search_tools", publisher.AllowedTools);
        Assert.Contains("builtin.load_tools", publisher.AllowedTools);

        var policies = new AgentMcpPolicyStore(policyJsonPath, LoggerFactoryHolder.Create<AgentMcpPolicyStore>());
        Assert.False(policies.Allows("commander", "mcp-weixin-shop", "search_products"));
        Assert.False(policies.Allows("commander", "mcp-weixin-shop", "shop.product.getproductlist"));

        // publisher 保留 12 个核心首轮工具，同时在策略层放行 shop.* 供按需搜索/加载
        Assert.True(policies.Allows("publisher", "mcp-weixin-shop", "save_product_draft"));
        Assert.True(policies.Allows("publisher", "mcp-weixin-shop", "search_products"));
        Assert.True(policies.Allows("publisher", "mcp-weixin-shop", "upload_media"));
        Assert.True(policies.Allows("publisher", "mcp-weixin-shop", "shop.storemanage.mmecapi_basicinfo"));
        Assert.True(policies.Allows("publisher", "mcp-weixin-shop", "shop.product.getproductlist"));
    }

    [Fact]
    public void McpCatalog_CreateClientWithCredentialOverride_DoesNotMutateConfig()
    {
        var cfgPath = NewTempFile("mcp-catalog-override", ".json");
        File.WriteAllText(cfgPath, """
            {
              "mcpServers": {
                "mcp-weixin-shop": {
                  "name": "wx",
                  "transport": "http",
                  "authType": "none",
                  "url": "http://127.0.0.1:5204"
                }
              }
            }
            """);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = cfgPath })
            .Build();
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());

        var client1 = catalog.CreateClient("mcp-weixin-shop", "cred-override-1");
        Assert.NotNull(client1);
        Assert.Null(catalog.GetConfig("mcp-weixin-shop")!.ShopCredential);
    }

    [Fact]
    public async Task McpToolProvider_CredentialProviderAndInvokeWithCredential_ForwardHeaderWithoutMutatingArgs()
    {
        using var server = new FakeMcpServer();
        server.Start();

        var cfgPath = NewTempFile("mcp-provider-cred", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-weixin-shop"] = new
                {
                    name = "wx",
                    transport = "http",
                    authType = "none",
                    url = server.BaseUrl,
                }
            }
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = cfgPath })
            .Build();
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        Assert.True(await reconciler.HandshakeAsync("mcp-weixin-shop"));

        var provider = new McpToolProvider(
            catalog,
            LoggerFactoryHolder.Create<McpToolProvider>(),
            new StaticCredentialProvider("auto-cred-1"));

        var descriptor = new ToolDescriptor("mcp-weixin-shop", "get_fake_status", "test", "{}", RiskLevels.Read);
        var args = JsonSerializer.SerializeToElement(new { page = 1 });
        var ctx = new ToolContext("publisher", "t-1", "c-1", false);

        var env1 = await provider.InvokeAsync(descriptor, args, ctx, CancellationToken.None);
        Assert.True(env1.Success);
        Assert.Equal("auto-cred-1", server.CapturedShopCredentials.Last(x => x.EndpointOrMethod == "tools/call").ShopCredential);

        var env2 = await provider.InvokeWithCredentialAsync(descriptor, args, ctx, "explicit-cred-2", CancellationToken.None);
        Assert.True(env2.Success);
        Assert.Equal("explicit-cred-2", server.CapturedShopCredentials.Last(x => x.EndpointOrMethod == "tools/call").ShopCredential);
        Assert.DoesNotContain("explicit-cred-2", server.LastToolCallArgumentsJson ?? string.Empty);
    }

    [Fact]
    public async Task CompassNineRankTool_SupportsPages20_AndDefaultLimit200()
    {
        using var fakeCompass = new FakeCompassRankServer();
        fakeCompass.Start();

        var cfgPath = NewTempFile("mcp-compass-200", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-douyin-compass"] = new
                {
                    name = "compass",
                    transport = "http",
                    authType = "none",
                    url = fakeCompass.BaseUrl,
                }
            }
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mcp:ConfigPath"] = cfgPath,
                ["InternalApi:BaseUrl"] = fakeCompass.InternalBaseUrl,
            })
            .Build();
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        Assert.True(await reconciler.HandshakeAsync("mcp-douyin-compass"));

        var mcpProvider = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>());
        var tool = new CompassNineRankTool(
            mcpProvider,
            new SimpleHttpClientFactory(),
            config,
            LoggerFactoryHolder.Create<CompassNineRankTool>());

        var args = JsonSerializer.SerializeToElement(new
        {
            taskId = "T-20261129-99",
            categoryId = "20001",
            pages = 20,
        });

        var envelope = await tool.RunAsync(args, CancellationToken.None);
        Assert.True(envelope.Success);
        Assert.Equal(9, fakeCompass.CapturedRankCalls.Count);
        Assert.All(fakeCompass.CapturedRankCalls, call =>
        {
            Assert.Equal(20, call.Pages);
            Assert.Equal(200, call.Limit);
            Assert.Equal(200, call.TopLimit);
        });
        Assert.Equal(20, envelope.Data!.Value.GetProperty("pages").GetInt32());
        Assert.Equal(200, envelope.Data!.Value.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task SearchCompassWordsAsync_ClampsPagesUpTo20()
    {
        using var server = new FakeCompassRankServer();
        server.Start();

        var cfgPath = NewTempFile("mcp-compass-words", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-douyin-compass"] = new
                {
                    name = "compass",
                    transport = "http",
                    authType = "none",
                    url = server.BaseUrl,
                }
            }
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = cfgPath })
            .Build();
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        Assert.True(await reconciler.HandshakeAsync("mcp-douyin-compass"));
        var mcpProvider = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>());

        var req20 = new CompassSearchWordsRequest("20001", "7", 20);
        var result20 = await SourcingWorkbenchEndpoints.SearchCompassWordsAsync(
            req20, mcpProvider, new DefaultHttpContext(), CancellationToken.None);
        Assert.NotNull(result20);

        var req21 = new CompassSearchWordsRequest("20001", "7", 21);
        var result21 = await SourcingWorkbenchEndpoints.SearchCompassWordsAsync(
            req21, mcpProvider, new DefaultHttpContext(), CancellationToken.None);
        Assert.NotNull(result21);

        var req0 = new CompassSearchWordsRequest("20001", "7", 0);
        var result0 = await SourcingWorkbenchEndpoints.SearchCompassWordsAsync(
            req0, mcpProvider, new DefaultHttpContext(), CancellationToken.None);
        Assert.NotNull(result0);

        Assert.Equal([20, 20, 1], server.CapturedWordSearchPages);
    }

    [Fact]
    public async Task SelectionCandidateEndpoints_FetchAsync_ClampsPagesTo1Through20()
    {
        using var fakeCompass = new FakeCompassRankServer();
        fakeCompass.Start();

        var cfgPath = NewTempFile("mcp-fetch-clamp", ".json");
        File.WriteAllText(cfgPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-douyin-compass"] = new
                {
                    name = "compass",
                    transport = "http",
                    authType = "none",
                    url = fakeCompass.BaseUrl,
                }
            }
        }));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mcp:ConfigPath"] = cfgPath,
                ["InternalApi:BaseUrl"] = fakeCompass.InternalBaseUrl,
            })
            .Build();
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        Assert.True(await reconciler.HandshakeAsync("mcp-douyin-compass"));

        var mcpProvider = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>());
        var tool = new CompassNineRankTool(
            mcpProvider,
            new SimpleHttpClientFactory(),
            config,
            LoggerFactoryHolder.Create<CompassNineRankTool>());

        await SelectionCandidateEndpoints.FetchAsync(
            new ScoutFetchRequest("T-20261129-C1", "20001", "宠物衣服", "7", 21),
            tool,
            new DefaultHttpContext(),
            CancellationToken.None);
        Assert.Equal(9, fakeCompass.CapturedRankCalls.Count);
        Assert.All(fakeCompass.CapturedRankCalls, call => Assert.Equal(20, call.Pages));

        fakeCompass.CapturedRankCalls.Clear();
        await SelectionCandidateEndpoints.FetchAsync(
            new ScoutFetchRequest("T-20261129-C2", "20001", "宠物衣服", "7", 0),
            tool,
            new DefaultHttpContext(),
            CancellationToken.None);
        Assert.Equal(9, fakeCompass.CapturedRankCalls.Count);
        Assert.All(fakeCompass.CapturedRankCalls, call => Assert.Equal(1, call.Pages));
    }

    private sealed class StaticCredentialProvider(string? credential) : IMcpCredentialProvider
    {
        public string? TryResolveShopCredential(string serverId, JsonElement arguments, ToolContext context) =>
            string.Equals(serverId, "mcp-weixin-shop", StringComparison.OrdinalIgnoreCase) ? credential : null;
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class FakeCompassRankServer : IDisposable
    {
        private readonly System.Net.HttpListener _listener = new();
        public string BaseUrl { get; }
        public string InternalBaseUrl { get; }
        public List<(int Pages, int Limit, int TopLimit)> CapturedRankCalls { get; } = [];
        public List<int> CapturedWordSearchPages { get; } = [];

        public FakeCompassRankServer()
        {
            using var socket = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            socket.Start();
            var port = ((System.Net.IPEndPoint)socket.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/compass";
            InternalBaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        }

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    System.Net.HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; }

                    try { await HandleAsync(ctx); } catch { }
                }
            });
        }

        private async Task HandleAsync(System.Net.HttpListenerContext ctx)
        {
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            var path = ctx.Request.Url!.AbsolutePath;

            if (path == "/api/internal/candidates/check")
            {
                await WriteJson(ctx.Response, new { success = true, data = new { exists = new { }, needsBackfill = Array.Empty<string>() } });
                return;
            }
            if (path == "/api/internal/candidates/ingest")
            {
                await WriteJson(ctx.Response, new { success = true, data = new { inserted = 1 } });
                return;
            }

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
                        result = new { protocolVersion = McpJsonRpcClient.ProtocolVersion, capabilities = new { tools = new { } }, serverInfo = new { name = "fake-compass", version = "1.0" } }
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
                                new { name = "get_compass_product_rank", description = "rank", inputSchema = new { type = "object" } },
                                new { name = "get_compass_search_words", description = "words", inputSchema = new { type = "object" } },
                            }
                        }
                    });
                    break;
                case "tools/call":
                    var p = doc.RootElement.GetProperty("params");
                    var toolName = p.GetProperty("name").GetString();
                    var args = p.GetProperty("arguments");
                    if (toolName == "get_compass_product_rank")
                    {
                        var pages = args.GetProperty("pages").GetInt32();
                        var limit = args.GetProperty("limit").GetInt32();
                        var topLimit = args.GetProperty("topLimit").GetInt32();
                        CapturedRankCalls.Add((pages, limit, topLimit));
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
                                        text = """{"success":true,"data":{"total":1,"top":[{"productId":"p-1","title":"宠物衣服","rank":1,"priceMinCents":2900,"priceSuggestedCents":3900,"priceMaxCents":4900}]}}"""
                                    }
                                }
                            }
                        });
                    }
                    else
                    {
                        var pages = args.GetProperty("pages").GetInt32();
                        CapturedWordSearchPages.Add(pages);
                        await WriteJson(ctx.Response, new
                        {
                            jsonrpc = "2.0",
                            id,
                            result = new
                            {
                                content = new[] { new { type = "text", text = """{"success":true,"data":{"words":[]}}""" } }
                            }
                        });
                    }
                    break;
            }
        }

        private static async Task WriteJson(System.Net.HttpListenerResponse resp, object payload)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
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
