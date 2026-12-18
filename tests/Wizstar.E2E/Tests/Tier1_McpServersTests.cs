using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier1_McpServersTests
{
    private static readonly string[] ExpectedCompassRankProps = ["rankType", "pages", "limit", "topLimit", "filters", "categoryId"];
    private static readonly string[] RequiredCompassRankProps = ["rankType"];
    private static readonly string[] Required1688GetOfferProps = ["offerId"];
    private static readonly string[] ExpectedWxDraftProps = ["operationId", "headVideos", "extraService", "brandId", "autoMatch"];
    private static readonly string[] RequiredWxDraftProps = ["operationId"];
    private static readonly string[] PublishRequiredProps = ["operationId"];
    private static readonly string[] PublishExpectedProps = ["operationId", "autoList"];
    private static readonly string[] CompassWordsPet = ["宠物衣服"];
    private static readonly string[] OfferIdsTwo = ["100001", "100002"];
    private static readonly string[] OfferIdsThree = ["100001", "100002", "100003"];
    private static readonly string[] MockHeadVideos = ["https://mmecvideo.cn/v/test.mp4"];
    private static readonly Dictionary<string, string> IncludeGenericHeader = new(StringComparer.Ordinal) { ["x-mcp-include-generic"] = "1" };

    private static async Task<McpJsonRpcProbe> CreateLiveProbeAsync(
        string baseUrl,
        bool initialize = true,
        string? hmacKeyId = null,
        string? hmacSecret = null,
        ShopCredentialInfo? shopCredential = null)
    {
        var probe = new McpJsonRpcProbe(baseUrl, hmacKeyId, hmacSecret, shopCredential, TimeSpan.FromSeconds(120));
        var (status, _, _) = await probe.CheckHealthzAsync();
        Assert.Equal(HttpStatusCode.OK, status);
        if (initialize)
        {
            var init = await probe.InitializeAsync();
            Assert.True(init.IsRpcSuccess, $"initialize failed on {baseUrl}: {init.RawBody}");
            await probe.SendInitializedNotificationAsync();
        }
        return probe;
    }

    private static async Task<string> UploadLiveWxShopTinyPngAsync(McpJsonRpcProbe probe)
    {
        var tempDir = E2ETestHelpers.CreateWxShopTempUploadDirectory();
        try
        {
            var pngPath = Path.Combine(tempDir, "pet.png");
            await File.WriteAllBytesAsync(pngPath, E2ETestHelpers.CreateSolidPngBytes(800, 800));
            var opId = $"op-e2e-img-{Guid.NewGuid():N}"[..24];
            var up = await probe.CallToolAsync("upload_media", new { operationId = opId, source = pngPath, mediaType = "image" });
            Assert.False(up.IsError, up.Text);
            var data = up.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.True(data.GetProperty("uploaded").GetBoolean());
            var url = data.GetProperty("url").GetString()!;
            Assert.StartsWith("https://mmecimage.cn/p/", url, StringComparison.Ordinal);
            return url;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static JsonObject BuildObjectSchema(string[] properties, string[]? required = null)
    {
        var props = new JsonObject();
        foreach (var p in properties)
        {
            props[p] = new JsonObject { ["type"] = "string" };
        }
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
        };
        if (required is not null)
        {
            schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        }
        return schema;
    }

    private static async Task<(MockWeChatUpstreamServer Wx, MockMcpContractServer Mcp)> StartWxUpstreamAndMcpAsync(
        string? hmacKeyId = null,
        string? hmacSecret = null,
        bool loopbackBypass = true,
        bool requireCred = true)
    {
        var wx = await MockWeChatUpstreamServer.StartAsync();
        var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            ServerName = "mcp-weixin-shop",
            RequireSessionId = false,
            HmacKeyId = hmacKeyId,
            HmacSecret = hmacSecret,
            LoopbackBypass = loopbackBypass,
            RequireShopCredential = requireCred,
            UseStringErrorCodes = true,
        });
        mcp.ClearTools();

        async Task<string> AcquireTokenAsync(HttpClient http, ShopCredentialInfo cred)
        {
            var tokResp = await http.PostAsync(
                "/cgi-bin/stable_token",
                new StringContent(JsonSerializer.Serialize(new
                {
                    grant_type = "client_credential",
                    appid = cred.AppId,
                    secret = cred.AppSecret ?? "mock_secret",
                }), Encoding.UTF8, "application/json"));
            using var doc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("access_token").GetString()!;
        }

        mcp.RegisterTool(new MockMcpToolDefinition("meta.health", "Health", "read", (_, _) => Task.FromResult(new JsonObject { ["status"] = "ok" })));
        mcp.RegisterTool(new MockMcpToolDefinition("meta.describe", "Describe", "read", (_, _) => Task.FromResult(new JsonObject { ["tools"] = 12 })));
        mcp.RegisterTool(new MockMcpToolDefinition("meta.list_operations", "Ledger", "read", (_, cred) => Task.FromResult(new JsonObject
        {
            ["shopAppId"] = cred?.AppId,
            ["operations"] = new JsonArray(),
        })));
        mcp.RegisterTool(new MockMcpToolDefinition("get_publish_status", "Publish status", "read", (_, _) => Task.FromResult(new JsonObject { ["status"] = 0 })));
        mcp.RegisterTool(new MockMcpToolDefinition("unpublish_product", "Delist", "write", (_, _) => Task.FromResult(new JsonObject { ["ok"] = true })));
        mcp.RegisterTool(new MockMcpToolDefinition("update_price_stock", "Price/stock", "write", (_, _) => Task.FromResult(new JsonObject { ["ok"] = true })));

        mcp.RegisterTool(new MockMcpToolDefinition(
            "upload_media",
            "Upload media to WeChat CDN",
            "write",
            async (args, cred) =>
            {
                var source = args["source"]?.GetValue<string>() ?? string.Empty;
                var mediaType = args["mediaType"]?.GetValue<string>() ?? "image";
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
                var tok = await AcquireTokenAsync(http, cred!);

                if (mediaType == "video")
                {
                    var bytes = File.Exists(source) ? await File.ReadAllBytesAsync(source) : Encoding.UTF8.GetBytes("VIDEO");
                    var initRes = await http.PostAsync($"/shop/ec/basics/video/initupload?access_token={tok}", new StringContent($$"""{"file_type":"mp4","file_size":{{bytes.Length}}}""", Encoding.UTF8, "application/json"));
                    using var initDoc = JsonDocument.Parse(await initRes.Content.ReadAsStringAsync());
                    var key = initDoc.RootElement.GetProperty("data").GetProperty("video_upload_key").GetString()!;

                    using var partForm = new MultipartFormDataContent();
                    partForm.Add(new ByteArrayContent(bytes), "media", "video.mp4");
                    await http.PostAsync($"/shop/ec/basics/video/uploadpart?access_token={tok}&video_upload_key={key}&partnum=1", partForm);
                    await http.PostAsync($"/shop/ec/basics/video/finishupload?access_token={tok}", new StringContent($$"""{"video_upload_key":"{{key}}"}""", Encoding.UTF8, "application/json"));
                    var playRes = await http.GetAsync($"/shop/ec/basics/video/getplayinfo?access_token={tok}&video_upload_key={key}");
                    using var playDoc = JsonDocument.Parse(await playRes.Content.ReadAsStringAsync());
                    var url = playDoc.RootElement.GetProperty("data").GetProperty("url").GetString()!;
                    return new JsonObject { ["url"] = url, ["uploaded"] = true, ["mode"] = "chunked_video" };
                }

                var imgBytes = File.Exists(source) ? await File.ReadAllBytesAsync(source) : E2ETestHelpers.CreateTinyPngBytes();
                using var form = new MultipartFormDataContent();
                var content = new ByteArrayContent(imgBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(content, "media", "upload.png");
                var upRes = await http.PostAsync($"/shop/ec/basics/img/upload?access_token={tok}&upload_type=0&resp_type=1", form);
                using var upDoc = JsonDocument.Parse(await upRes.Content.ReadAsStringAsync());
                var imgUrl = upDoc.RootElement.GetProperty("pic_file").GetProperty("img_url").GetString()!;
                return new JsonObject { ["url"] = imgUrl, ["uploaded"] = true, ["mode"] = "local_multipart" };
            }));

        async Task<JsonObject> SaveOrPublishAsync(JsonObject args, ShopCredentialInfo cred, bool isPublish)
        {
            var autoList = isPublish && (args["autoList"]?.GetValue<bool?>() ?? false);
            var listingVal = autoList ? 1 : 0;
            var autoMatch = args["autoMatch"]?.GetValue<bool?>() ?? true;
            var title = args["title"]?.GetValue<string>() ?? "宠物冬装卫衣";
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
            var tok = await AcquireTokenAsync(http, cred);

            var autoMatched = new JsonObject();
            if (autoMatch)
            {
                await http.PostAsync($"/channels/ec/product/category/classify?access_token={tok}", new StringContent($$"""{"req_type":1,"title":"{{title}}"}""", Encoding.UTF8, "application/json"));
                await http.PostAsync($"/shop/ec/category/detail?access_token={tok}", new StringContent("""{"category_id":381003}""", Encoding.UTF8, "application/json"));
                await http.PostAsync($"/channels/ec/product/categoryprecheck?access_token={tok}", new StringContent("""{"cats":[{"cat_id":"381003"}]}""", Encoding.UTF8, "application/json"));
                await http.PostAsync($"/channels/ec/merchant/getfreighttemplatelist?access_token={tok}", new StringContent("""{"offset":0,"limit":20}""", Encoding.UTF8, "application/json"));
                await http.PostAsync($"/channels/ec/merchant/getfreighttemplatedetail?access_token={tok}", new StringContent("""{"template_id":"freight_tpl_default_01"}""", Encoding.UTF8, "application/json"));
                await http.PostAsync($"/channels/ec/merchant/address/list?access_token={tok}", new StringContent("""{"offset":0,"limit":20}""", Encoding.UTF8, "application/json"));
                autoMatched["catId"] = "381003";
                autoMatched["freightTemplateId"] = "freight_tpl_default_01";
                autoMatched["addressId"] = "addr_default_01";
            }

            var addBody = new JsonObject
            {
                ["title"] = title,
                ["listing"] = listingVal,
                ["brand_id"] = args["brandId"]?.DeepClone() ?? JsonValue.Create("2100000000"),
                ["extra_service"] = new JsonObject { ["seven_day_return"] = 1, ["freight_insurance"] = 0 },
                ["head_imgs"] = args["headImgs"]?.DeepClone() ?? new JsonArray { "https://mmecimage.cn/p/mock.jpg" },
                ["head_videos"] = args["headVideos"]?.DeepClone() ?? new JsonArray { new JsonObject { ["video_url"] = "https://mmecvideo.cn/v/mock.mp4" } },
            };
            var addRes = await http.PostAsync($"/channels/ec/product/add?access_token={tok}", new StringContent(addBody.ToJsonString(), Encoding.UTF8, "application/json"));
            using var addDoc = JsonDocument.Parse(await addRes.Content.ReadAsStringAsync());
            var productId = addDoc.RootElement.GetProperty("data").GetProperty("product_id").GetString()!;

            var res = new JsonObject
            {
                ["productId"] = productId,
                ["action"] = "created",
                ["listed"] = listingVal == 1,
                ["draft"] = listingVal == 0,
                ["autoMatched"] = autoMatched,
                ["warnings"] = new JsonArray(),
            };
            if (isPublish)
            {
                res["autoList"] = autoList;
            }
            return res;
        }

        mcp.RegisterTool(new MockMcpToolDefinition(
            "save_product_draft",
            "Saves product to WeChat draft box (listing=0)",
            "write",
            (args, cred) => SaveOrPublishAsync(args, cred!, isPublish: false),
            BuildObjectSchema(ExpectedWxDraftProps, RequiredWxDraftProps)));

        mcp.RegisterTool(new MockMcpToolDefinition(
            "publish_product",
            "Creates/publishes product (autoList default false)",
            "irreversible",
            (args, cred) => SaveOrPublishAsync(args, cred!, isPublish: true),
            BuildObjectSchema(PublishExpectedProps, PublishRequiredProps)));

        mcp.RegisterTool(new MockMcpToolDefinition(
            "get_product_detail",
            "Gets product detail",
            "read",
            async (args, cred) =>
            {
                var productId = args["productId"]?.GetValue<string>() ?? string.Empty;
                var dataType = args["dataType"]?.GetValue<int?>() ?? 3;
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
                var tok = await AcquireTokenAsync(http, cred!);
                var res = await http.PostAsync($"/channels/ec/product/get?access_token={tok}", new StringContent($$"""{"product_id":"{{productId}}","data_type":{{dataType}}}""", Encoding.UTF8, "application/json"));
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var hasOnline = doc.RootElement.TryGetProperty("product", out _);
                var hasDraft = doc.RootElement.TryGetProperty("edit_product", out var editEl);
                var title = hasDraft ? editEl.GetProperty("title").GetString()! : "unknown";
                return new JsonObject
                {
                    ["productId"] = productId,
                    ["title"] = title,
                    ["headImgs"] = new JsonArray { "https://mmecimage.cn/p/mock.jpg" },
                    ["skus"] = new JsonArray(),
                    ["online"] = hasOnline,
                    ["hasDraft"] = hasDraft,
                };
            }));

        mcp.RegisterTool(new MockMcpToolDefinition(
            "list_drafts",
            "Lists drafts",
            "read",
            (args, _) =>
            {
                var drafts = wx.Products.Values
                    .Where(p => !p.HasEverBeenListed)
                    .Select(p => (JsonNode)new JsonObject
                    {
                        ["productId"] = p.ProductId,
                        ["title"] = p.DraftPayload["title"]?.DeepClone(),
                        ["online"] = false,
                        ["hasDraft"] = true,
                    }).ToArray();
                return Task.FromResult(new JsonObject { ["items"] = new JsonArray(drafts), ["total"] = drafts.Length });
            }));

        mcp.RegisterTool(new MockMcpToolDefinition(
            "search_products",
            "Searches WeChat Shop products",
            "read",
            async (args, cred) =>
            {
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
                var tok = await AcquireTokenAsync(http, cred!);
                var listRes = await http.PostAsync($"/channels/ec/product/list/get?access_token={tok}", new StringContent("""{"page_size":30}""", Encoding.UTF8, "application/json"));
                using var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
                var total = listDoc.RootElement.GetProperty("total_num").GetInt32();
                return new JsonObject { ["items"] = new JsonArray(), ["total"] = total };
            }));

        mcp.RegisterTool(new MockMcpToolDefinition(
            "shop.product.addproduct",
            "Generic WeChat addproduct",
            "write",
            (_, _) => Task.FromResult(new JsonObject()),
            Tier: "generic"));

        return (wx, mcp);
    }

    // ── F8: mcp-douyin-compass (6 tests) ──────────────────────────────────────

    [Fact]
    public async Task F8_T1_01_HealthAndDescribe_ExposeCompassMetadataAndTop200Limits()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var h = await probe.CallToolAsync("meta.health");
            Assert.False(h.IsError);
            ContractValidators.ValidateToolEnvelope(h.ToolEnvelopeJson!.Value, expectSuccess: true);

            var desc = await probe.CallToolAsync("meta.describe");
            Assert.False(desc.IsError);
            var limits = desc.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("limits");
            Assert.Equal(20, limits.GetProperty("maxProductRankPages").GetInt32());
            Assert.Equal(200, limits.GetProperty("defaultTopLimit").GetInt32());
            Assert.True(limits.GetProperty("maxTopLimit").GetInt32() >= 200);
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { ServerName = "mcp-douyin-compass", RequireSessionId = true });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("meta.health", "Health", "read", (_, _) => Task.FromResult(new JsonObject { ["status"] = "ok", ["toolCount"] = 7 })));
        mcp.RegisterTool(new MockMcpToolDefinition("meta.describe", "Describe", "read", (_, _) => Task.FromResult(new JsonObject
        {
            ["limits"] = new JsonObject { ["maxProductRankPages"] = 20, ["defaultTopLimit"] = 200, ["maxTopLimit"] = 1000 },
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        Assert.Equal(HttpStatusCode.OK, (await probeH.CheckHealthzAsync()).StatusCode);
        var init = await probeH.InitializeAsync();
        Assert.True(init.IsRpcSuccess);
        Assert.False(string.IsNullOrWhiteSpace(probeH.SessionId));
        Assert.Equal(HttpStatusCode.Accepted, (await probeH.SendInitializedNotificationAsync()).StatusCode);

        var descH = await probeH.CallToolAsync("meta.describe");
        ContractValidators.ValidateToolEnvelope(descH.ToolEnvelopeJson!.Value, expectSuccess: true);
        var limitsH = descH.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("limits");
        Assert.Equal(20, limitsH.GetProperty("maxProductRankPages").GetInt32());
        Assert.Equal(200, limitsH.GetProperty("defaultTopLimit").GetInt32());
        Assert.True(limitsH.GetProperty("maxTopLimit").GetInt32() >= 200);
    }

    [Fact]
    public async Task F8_T1_02_ToolsList_ExposesCompassToolsAsReadRiskWithRankSchema()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var (rpc, tools) = await probe.ListToolsAsync();
            Assert.True(rpc.IsRpcSuccess);
            Assert.All(tools, t => Assert.Equal("read", t.XRisk));
            var rankTool = tools.Single(t => t.Name == "get_compass_product_rank");
            ContractValidators.ValidateMcpToolDescriptor(rankTool, "read", RequiredCompassRankProps, ExpectedCompassRankProps);
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { ServerName = "mcp-douyin-compass" });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (_, _) => Task.FromResult(new JsonObject()), BuildObjectSchema(ExpectedCompassRankProps, RequiredCompassRankProps)));
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_categories", "Cats", "read", (_, _) => Task.FromResult(new JsonObject())));
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_search_words", "Words", "read", (_, _) => Task.FromResult(new JsonObject())));
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_word_products", "WordProds", "read", (_, _) => Task.FromResult(new JsonObject())));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        var (_, toolsH) = await probeH.ListToolsAsync();
        Assert.Equal(4, toolsH.Count);
        var rankToolH = toolsH.Single(t => t.Name == "get_compass_product_rank");
        ContractValidators.ValidateMcpToolDescriptor(rankToolH, "read", RequiredCompassRankProps, ExpectedCompassRankProps);
    }

    [Fact]
    public async Task F8_T1_03_GetCompassProductRank_ExtractsUpTo200ItemsAcrossPages()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var health = await probe.CallToolAsync("meta.health");
            Assert.True(health.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("probe").GetProperty("connected").GetBoolean(), "Compass extension probe must be connected in live mode.");

            var rank = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "商品卡榜", pages = 20, limit = 200 });
            Assert.False(rank.IsError, rank.Text);
            ContractValidators.ValidateToolEnvelope(rank.ToolEnvelopeJson!.Value, expectSuccess: true);
            ContractValidators.ValidateCompassProductRankData(rank.ToolEnvelopeJson.Value.GetProperty("data"), 200, requireNonEmptyTop: true);
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { ServerName = "mcp-douyin-compass" });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (args, _) =>
        {
            var limit = args["limit"]?.GetValue<int?>() ?? 200;
            var all = Enumerable.Range(1, 200).Select(i => (JsonNode)new JsonObject
            {
                ["rank"] = i,
                ["productId"] = $"dy_{i:D4}",
                ["title"] = $"宠物衣服_{i}",
                ["priceMinCents"] = 2900 + i,
            }).Take(limit).ToArray();
            return Task.FromResult(new JsonObject
            {
                ["total"] = 200,
                ["topLimit"] = limit,
                ["truncated"] = false,
                ["rankType"] = args["rankType"]?.GetValue<string>() ?? "商品卡榜",
                ["capturedRows"] = 200,
                ["top"] = new JsonArray(all),
            });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        var res = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "商品卡榜", pages = 20, limit = 200 });
        ContractValidators.ValidateToolEnvelope(res.ToolEnvelopeJson!.Value, expectSuccess: true);
        var data = res.ToolEnvelopeJson.Value.GetProperty("data");
        ContractValidators.ValidateCompassProductRankData(data, 200, requireNonEmptyTop: true);
        Assert.Equal(200, data.GetProperty("top").GetArrayLength());
    }

    [Fact]
    public async Task F8_T1_04_GetCompassProductRank_SupportsTopLimitAliasAndPrecedence()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var r1 = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = 2, topLimit = 5 });
            Assert.False(r1.IsError, r1.Text);
            ContractValidators.ValidateCompassProductRankData(r1.ToolEnvelopeJson!.Value.GetProperty("data"), 5, requireNonEmptyTop: true);

            var r2 = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = 2, limit = 3, topLimit = 10 });
            Assert.False(r2.IsError, r2.Text);
            Assert.Equal(3, r2.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("topLimit").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (args, _) =>
        {
            var effLimit = args["limit"]?.GetValue<int?>() ?? args["topLimit"]?.GetValue<int?>() ?? 200;
            var all = Enumerable.Range(1, 60).Select(i => (JsonNode)new JsonObject
            {
                ["rank"] = i,
                ["productId"] = $"dy_{i:D4}",
                ["title"] = $"宠物衣_{i}",
                ["priceMinCents"] = 2500,
            }).Take(effLimit).ToArray();
            return Task.FromResult(new JsonObject
            {
                ["total"] = 60,
                ["topLimit"] = effLimit,
                ["truncated"] = 60 > effLimit,
                ["rankType"] = "总榜",
                ["capturedRows"] = 60,
                ["top"] = new JsonArray(all),
            });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        var r1H = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = 3, topLimit = 50 });
        Assert.Equal(50, r1H.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("top").GetArrayLength());
        Assert.True(r1H.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("truncated").GetBoolean());

        var r2H = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = 3, limit = 20, topLimit = 50 });
        Assert.Equal(20, r2H.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("top").GetArrayLength());
        Assert.Equal(20, r2H.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("topLimit").GetInt32());
    }

    [Fact]
    public async Task F8_T1_05_GetCompassSearchWordsAndWordProducts_RespectLimitAndPagination()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var sw = await probe.CallToolAsync("get_compass_search_words", new { pages = 1, limit = 5 });
            Assert.False(sw.IsError, sw.Text);
            Assert.Equal("search_words", sw.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("kind").GetString());

            var wp = await probe.CallToolAsync("get_compass_word_products", new { words = CompassWordsPet, pages = 1, limit = 5 });
            Assert.False(wp.IsError, wp.Text);
            Assert.Equal("word_products", wp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("kind").GetString());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_search_words", "SW", "read", (args, _) =>
        {
            var lim = args["limit"]?.GetValue<int?>() ?? 200;
            return Task.FromResult(new JsonObject
            {
                ["kind"] = "search_words",
                ["total"] = 10,
                ["topLimit"] = lim,
                ["capturedRows"] = 10,
                ["top"] = new JsonArray(Enumerable.Range(1, Math.Min(10, lim)).Select(i => (JsonNode)new JsonObject { ["word"] = $"词_{i}" }).ToArray()),
            });
        }));
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_word_products", "WP", "read", (args, _) => Task.FromResult(new JsonObject
        {
            ["kind"] = "word_products",
            ["total"] = 5,
            ["capturedRows"] = 5,
            ["perWord"] = new JsonArray { new JsonObject { ["word"] = "宠物衣服", ["count"] = 5 } },
            ["top"] = new JsonArray(),
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        var swH = await probeH.CallToolAsync("get_compass_search_words", new { pages = 1, limit = 5 });
        Assert.Equal("search_words", swH.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("kind").GetString());
        Assert.Equal(5, swH.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("top").GetArrayLength());

        var wpH = await probeH.CallToolAsync("get_compass_word_products", new { words = CompassWordsPet, pages = 1, limit = 5 });
        Assert.Equal("word_products", wpH.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("kind").GetString());
        Assert.Equal(1, wpH.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("perWord").GetArrayLength());
    }

    [Fact]
    public async Task F8_T1_06_GetCompassCategoriesAndMetaOperations_ReturnStructuredCatalog()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var cats = await probe.CallToolAsync("get_compass_categories");
            Assert.False(cats.IsError, cats.Text);
            Assert.True(cats.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("total").GetInt32() > 0);

            var ops = await probe.CallToolAsync("meta.list_operations");
            Assert.False(ops.IsError, ops.Text);
            Assert.Equal(JsonValueKind.Array, ops.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("operations").ValueKind);
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_categories", "Cats", "read", (_, _) => Task.FromResult(new JsonObject
        {
            ["total"] = 1,
            ["items"] = new JsonArray { new JsonObject { ["id"] = "20001", ["name"] = "宠物服饰", ["depth"] = 1 } },
        })));
        mcp.RegisterTool(new MockMcpToolDefinition("meta.list_operations", "Ops", "read", (_, _) => Task.FromResult(new JsonObject
        {
            ["operations"] = new JsonArray(),
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        var catsH = await probeH.CallToolAsync("get_compass_categories");
        ContractValidators.ValidateToolEnvelope(catsH.ToolEnvelopeJson!.Value, expectSuccess: true);
        Assert.Equal("20001", catsH.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("items")[0].GetProperty("id").GetString());
        var opsH = await probeH.CallToolAsync("meta.list_operations");
        ContractValidators.ValidateToolEnvelope(opsH.ToolEnvelopeJson!.Value, expectSuccess: true);
    }

    // ── F9: mcp-1688 (6 tests) ────────────────────────────────────────────────

    [Fact]
    public async Task F9_T1_01_HealthDescribeAndToolsList_RespectTierHidingAndXRisk()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var (_, defaultTools) = await probe.ListToolsAsync();
            Assert.True(defaultTools.Count <= 10);
            Assert.DoesNotContain(defaultTools, t => t.Name.StartsWith("1688.", StringComparison.Ordinal));
            Assert.Equal("read", defaultTools.Single(t => t.Name == "get_offer").XRisk);
            Assert.Equal("write", defaultTools.Single(t => t.Name == "save_sourcing_draft").XRisk);
            Assert.Equal("irreversible", defaultTools.Single(t => t.Name == "publish_sourcing_order").XRisk);

            var (_, allTools) = await probe.ListToolsAsync(IncludeGenericHeader);
            Assert.Contains(allTools, t => t.Name == "1688.offer.detail");
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { ServerName = "mcp-1688", RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("search_products", "Search", "read", (_, _) => Task.FromResult(new JsonObject())));
        mcp.RegisterTool(new MockMcpToolDefinition("get_offer", "Offer", "read", (_, _) => Task.FromResult(new JsonObject()), BuildObjectSchema(Required1688GetOfferProps, Required1688GetOfferProps)));
        mcp.RegisterTool(new MockMcpToolDefinition("save_sourcing_draft", "Draft", "write", (_, _) => Task.FromResult(new JsonObject())));
        mcp.RegisterTool(new MockMcpToolDefinition("publish_sourcing_order", "Order", "irreversible", (_, _) => Task.FromResult(new JsonObject())));
        mcp.RegisterTool(new MockMcpToolDefinition("1688.offer.detail", "Generic offer", "read", (_, _) => Task.FromResult(new JsonObject()), Tier: "generic"));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var (_, defH) = await probeH.ListToolsAsync();
        Assert.Equal(4, defH.Count);
        Assert.DoesNotContain(defH, t => t.Name.StartsWith("1688.", StringComparison.Ordinal));

        var (_, genH) = await probeH.ListToolsAsync(IncludeGenericHeader);
        Assert.Contains(genH, t => t.Name == "1688.offer.detail");
    }

    [Fact]
    public async Task F9_T1_02_GetOffer_ReturnsFullMediaFreightLocationSupplierAndSkus()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var search = await probe.CallToolAsync("search_products", new { query = "宠物衣服", max = 1 });
            Assert.False(search.IsError, search.Text);
            var offerId = search.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("offers")[0].GetProperty("offerId").GetString()!;

            var detail = await probe.CallToolAsync("get_offer", new { offerId });
            Assert.False(detail.IsError, detail.Text);
            ContractValidators.ValidateToolEnvelope(detail.ToolEnvelopeJson!.Value, expectSuccess: true);
            var detailData = detail.ToolEnvelopeJson.Value.GetProperty("data");
            ContractValidators.ValidateOffer1688DetailData(detailData);
            Assert.True(detailData.GetProperty("mainImages").GetArrayLength() > 0, $"Expected non-empty mainImages: {detail.Text}");
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_offer", "Get offer", "read", (args, _) => Task.FromResult(new JsonObject
        {
            ["offerId"] = args["offerId"]?.GetValue<string>() ?? "674199987929",
            ["url"] = "https://detail.1688.com/offer/674199987929.html",
            ["title"] = "秋冬加绒宠物卫衣厂家直供",
            ["price"] = new JsonObject { ["text"] = "¥9.50", ["min"] = 9.5, ["max"] = 12.5 },
            ["mainImages"] = new JsonArray { "https://cbu01.alicdn.com/img/m1.jpg" },
            ["detailImages"] = new JsonArray { "https://cbu01.alicdn.com/img/d1.jpg" },
            ["description"] = "加厚珊瑚绒",
            ["videoUrl"] = "https://cloud.video.taobao.com/play/v1.mp4",
            ["moq"] = 2,
            ["freight"] = new JsonObject { ["freeShipping"] = false, ["shippingFeeCents"] = 500 },
            ["location"] = new JsonObject { ["province"] = "浙江", ["city"] = "金华" },
            ["supplier"] = new JsonObject { ["name"] = "义乌宠衣厂", ["shopUrl"] = "https://shop.1688.com", ["years"] = 5, ["verified"] = true, ["tags"] = new JsonArray { "实力商家" } },
            ["sku"] = new JsonObject { ["skuCount"] = 1 },
            ["skus"] = new JsonArray
            {
                new JsonObject { ["skuId"] = "s1", ["specText"] = "红色 M码", ["price"] = 9.5, ["stock"] = 500, ["imageUrl"] = "https://cbu01.alicdn.com/img/s1.jpg" },
            },
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var res = await probeH.CallToolAsync("get_offer", new { offerId = "674199987929" });
        ContractValidators.ValidateToolEnvelope(res.ToolEnvelopeJson!.Value, expectSuccess: true);
        var detailDataH = res.ToolEnvelopeJson.Value.GetProperty("data");
        ContractValidators.ValidateOffer1688DetailData(detailDataH);
        Assert.True(detailDataH.GetProperty("mainImages").GetArrayLength() > 0);
    }

    [Fact]
    public async Task F9_T1_03_SearchProducts_SupportsKeywordMaxAndSort()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var res = await probe.CallToolAsync("search_products", new { query = "宠物衣服", max = 3, sort = "price-asc" });
            Assert.False(res.IsError, res.Text);
            var data = res.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.Equal("price-asc", data.GetProperty("sort").GetString());
            Assert.InRange(data.GetProperty("offers").GetArrayLength(), 1, 3);
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("search_products", "Search", "read", (args, _) =>
        {
            var max = args["max"]?.GetValue<int?>() ?? 10;
            var offers = new[]
            {
                new JsonObject { ["offerId"] = "100001", ["title"] = "A", ["price"] = new JsonObject { ["min"] = 9.5 } },
                new JsonObject { ["offerId"] = "100002", ["title"] = "B", ["price"] = new JsonObject { ["min"] = 12.0 } },
                new JsonObject { ["offerId"] = "100003", ["title"] = "C", ["price"] = new JsonObject { ["min"] = 15.0 } },
            }.Take(max).Select(x => (JsonNode)x).ToArray();
            return Task.FromResult(new JsonObject { ["query"] = args["query"]?.DeepClone(), ["sort"] = "price-asc", ["total"] = offers.Length, ["offers"] = new JsonArray(offers) });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var resH = await probeH.CallToolAsync("search_products", new { query = "宠物衣服", max = 2, sort = "price-asc" });
        var offersH = resH.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("offers");
        Assert.Equal(2, offersH.GetArrayLength());
        Assert.True(offersH[0].GetProperty("price").GetProperty("min").GetDouble() <= offersH[1].GetProperty("price").GetProperty("min").GetDouble());
    }

    [Fact]
    public async Task F9_T1_04_SearchByImage_AcceptsHttpUrlAndReturnsOffers()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var sp = await probe.CallToolAsync("search_products", new { query = "宠物衣服", max = 1 });
            Assert.False(sp.IsError, sp.Text);
            var firstOffer = sp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("offers")[0];
            var img = firstOffer.TryGetProperty("image", out var imgProp) && imgProp.ValueKind == JsonValueKind.String
                ? imgProp.GetString()!
                : firstOffer.GetProperty("imageUrl").GetString()!;
            var res = await probe.CallToolAsync("search_by_image", new { image = img, max = 3 });
            Assert.False(res.IsError, res.Text);
            ContractValidators.ValidateToolEnvelope(res.ToolEnvelopeJson!.Value, expectSuccess: true);
            var data = res.ToolEnvelopeJson.Value.GetProperty("data");
            var imageId = data.TryGetProperty("imageId", out var imageIdEl) && imageIdEl.ValueKind == JsonValueKind.String
                ? imageIdEl.GetString()
                : null;
            Assert.False(string.IsNullOrWhiteSpace(imageId), $"Expected non-empty imageId: {res.Text}");
            Assert.True(data.TryGetProperty("offers", out var offers) && offers.ValueKind == JsonValueKind.Array && offers.GetArrayLength() > 0,
                $"Expected offers.length > 0: {res.Text}");
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("search_by_image", "Image search", "read", (args, _) => Task.FromResult(new JsonObject
        {
            ["image"] = args["image"]?.DeepClone(),
            ["imageId"] = "img_1688_001",
            ["resultUrl"] = "https://s.1688.com/imgsearch/001",
            ["total"] = 1,
            ["offers"] = new JsonArray { new JsonObject { ["offerId"] = "674199987929", ["title"] = "同款卫衣" } },
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var resH = await probeH.CallToolAsync("search_by_image", new { image = "https://img.example.com/pet.jpg", max = 3 });
        ContractValidators.ValidateToolEnvelope(resH.ToolEnvelopeJson!.Value, expectSuccess: true);
        var dataH = resH.ToolEnvelopeJson.Value.GetProperty("data");
        Assert.Equal("img_1688_001", dataH.GetProperty("imageId").GetString());
        Assert.True(dataH.GetProperty("offers").GetArrayLength() > 0);
    }

    [Fact]
    public async Task F9_T1_05_CompareAndFilterSuppliers_ReturnRecommendationsAndStats()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var sp = await probe.CallToolAsync("search_products", new { query = "宠物衣服", max = 2 });
            Assert.False(sp.IsError, sp.Text);
            var ids = sp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("offers").EnumerateArray().Select(o => o.GetProperty("offerId").GetString()!).ToArray();
            var cmp = await probe.CallToolAsync("compare_suppliers", new { offerIds = ids });
            Assert.False(cmp.IsError, cmp.Text);
            var cmpData = cmp.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.True(cmpData.TryGetProperty("cheapestOfferId", out var cheapestEl));
            Assert.False(string.IsNullOrWhiteSpace(cheapestEl.GetString()), $"Expected non-empty cheapestOfferId: {cmp.Text}");

            var flt = await probe.CallToolAsync("filter_suppliers", new { preset = "default_price", offerIds = ids });
            Assert.False(flt.IsError, flt.Text);
            var fltData = flt.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.True(fltData.TryGetProperty("stats", out var statsEl));
            Assert.True(statsEl.GetProperty("candidates").GetInt32() >= 1, $"Expected candidates >= 1: {flt.Text}");
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("compare_suppliers", "Compare", "read", (_, _) => Task.FromResult(new JsonObject
        {
            ["total"] = 2,
            ["cheapestOfferId"] = "100001",
            ["bestSellingOfferId"] = "100002",
            ["rows"] = new JsonArray(),
        })));
        mcp.RegisterTool(new MockMcpToolDefinition("filter_suppliers", "Filter", "read", (_, _) => Task.FromResult(new JsonObject
        {
            ["stats"] = new JsonObject { ["candidates"] = 3, ["matched"] = 2, ["rejected"] = 1 },
            ["matched"] = new JsonArray { "100001", "100002" },
            ["rejected"] = new JsonArray { new JsonObject { ["offerId"] = "100003", ["reasons"] = new JsonArray { "moq_too_high" } } },
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var cmpH = await probeH.CallToolAsync("compare_suppliers", new { offerIds = OfferIdsTwo });
        Assert.Equal("100001", cmpH.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("cheapestOfferId").GetString());
        var fltH = await probeH.CallToolAsync("filter_suppliers", new { preset = "default_price", offerIds = OfferIdsThree });
        Assert.Equal(2, fltH.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("stats").GetProperty("matched").GetInt32());
    }

    [Fact]
    public async Task F9_T1_06_SaveSourcingDraft_WithShopCredentialAndOperationId_IsIdempotent()
    {
        var config = E2ETestConfig.FromEnvironment();
        var opId = $"op-e2e-1688-{Guid.NewGuid():N}"[..24];
        var cred = new ShopCredentialInfo("1688_shop_e2e", ShopId: "shop_e2e");

        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false, shopCredential: cred);
            var r1 = await probe.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 10 });
            Assert.False(r1.IsError, r1.Text);
            Assert.False(r1.ToolEnvelopeJson!.Value.GetProperty("replayed").GetBoolean());

            var r2 = await probe.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 10 });
            Assert.False(r2.IsError, r2.Text);
            Assert.True(r2.ToolEnvelopeJson!.Value.GetProperty("replayed").GetBoolean());
            return;
        }

        var ledger = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, RequireShopCredential = true });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("save_sourcing_draft", "Draft", "write", (args, c) =>
        {
            var k = $"{c!.AppId}:{args["operationId"]!.GetValue<string>()}";
            if (ledger.TryGetValue(k, out var existing))
            {
                var replay = (JsonObject)existing.DeepClone();
                replay["__replayed"] = true;
                return Task.FromResult(replay);
            }
            var created = new JsonObject { ["draftId"] = "draft_001", ["offerId"] = args["offerId"]?.DeepClone(), ["shopKey"] = c.AppId };
            ledger[k] = created;
            return Task.FromResult((JsonObject)created.DeepClone());
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: cred);
        var r1H = await probeH.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 10 });
        Assert.False(r1H.ToolEnvelopeJson!.Value.GetProperty("replayed").GetBoolean());
        var r2H = await probeH.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 10 });
        Assert.True(r2H.ToolEnvelopeJson!.Value.GetProperty("replayed").GetBoolean());
        Assert.Equal("draft_001", r2H.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("draftId").GetString());
    }

    // ── F11: mcp-weixin-shop (6 tests) ────────────────────────────────────────

    [Fact]
    public async Task F11_T1_01_HealthDescribeAndToolsList_ExposeSemanticToolsDefaultHidingGeneric()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config);
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: true, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var (_, defTools) = await probe.ListToolsAsync();
            Assert.Equal(12, defTools.Count);
            Assert.DoesNotContain(defTools, t => t.Name.StartsWith("shop.", StringComparison.Ordinal));
            Assert.Equal("write", defTools.Single(t => t.Name == "save_product_draft").XRisk);
            Assert.Equal("irreversible", defTools.Single(t => t.Name == "publish_product").XRisk);

            var (_, allTools) = await probe.ListToolsAsync(IncludeGenericHeader);
            Assert.Contains(allTools, t => t.Name.StartsWith("shop.", StringComparison.Ordinal));
            return;
        }

        var (wx, mcp) = await StartWxUpstreamAndMcpAsync();
        await using (wx)
        await using (mcp)
        {
            using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
            var (_, defToolsH) = await probeH.ListToolsAsync();
            Assert.Equal(12, defToolsH.Count);
            Assert.DoesNotContain(defToolsH, t => t.Name.StartsWith("shop.", StringComparison.Ordinal));
            var saveTool = defToolsH.Single(t => t.Name == "save_product_draft");
            ContractValidators.ValidateMcpToolDescriptor(saveTool, "write", RequiredWxDraftProps, ExpectedWxDraftProps);

            var (_, genToolsH) = await probeH.ListToolsAsync(IncludeGenericHeader);
            Assert.Contains(genToolsH, t => t.Name == "shop.product.addproduct");
        }
    }

    [Fact]
    public async Task F11_T1_02_UploadMedia_LocalMultipartImageAndChunkedVideo_ReturnCdnUrls()
    {
        var config = E2ETestConfig.FromEnvironment();
        var tempDir = config.IsLiveMode
            ? E2ETestHelpers.CreateWxShopTempUploadDirectory()
            : Path.Combine(Path.GetTempPath(), $"wizstar_e2e_f11_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pngPath = Path.Combine(tempDir, "pet.png");
            await File.WriteAllBytesAsync(pngPath, E2ETestHelpers.CreateTinyPngBytes());

            if (config.IsLiveMode)
            {
                var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                    ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
                using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
                var opId = $"op-e2e-up-{Guid.NewGuid():N}"[..24];
                var up = await probe.CallToolAsync("upload_media", new { operationId = opId, source = pngPath, mediaType = "image" });
                Assert.False(up.IsError, up.Text);
                var data = up.ToolEnvelopeJson!.Value.GetProperty("data");
                Assert.True(data.GetProperty("uploaded").GetBoolean());
                Assert.StartsWith("https://mmecimage.cn/p/", data.GetProperty("url").GetString()!, StringComparison.Ordinal);
                return;
            }

            var vidPath = Path.Combine(tempDir, "pet.mp4");
            await File.WriteAllBytesAsync(vidPath, "FAKE-MP4-BYTES-001"u8.ToArray());

            var (wx, mcp) = await StartWxUpstreamAndMcpAsync();
            await using (wx)
            await using (mcp)
            {
                using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("wx_test_app", "wx_test_sec"));
                var imgUp = await probeH.CallToolAsync("upload_media", new { operationId = "op_img_1", source = pngPath, mediaType = "image" });
                Assert.False(imgUp.IsError);
                Assert.StartsWith("https://mmecimage.cn/p/", imgUp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("url").GetString()!, StringComparison.Ordinal);
                Assert.Single(wx.UploadedImages);

                var vidUp = await probeH.CallToolAsync("upload_media", new { operationId = "op_vid_1", source = vidPath, mediaType = "video" });
                Assert.False(vidUp.IsError);
                Assert.StartsWith("https://mmecvideo.cn/", vidUp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("url").GetString()!, StringComparison.Ordinal);
                Assert.Single(wx.UploadedVideos);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task F11_T1_03_SaveProductDraft_ForcesListing0WithHeadVideosExtraServiceBrandIdAutoMatch()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var cdnUrl = await UploadLiveWxShopTinyPngAsync(probe);
            var res = await probe.CallToolAsync("save_product_draft", new
            {
                operationId = $"op-e2e-draft-{Guid.NewGuid():N}"[..24],
                title = $"E2E测试宠物冬装卫衣_{Guid.NewGuid():N}"[..20],
                headImgs = new[] { cdnUrl, cdnUrl, cdnUrl },
                skus = new[] { new { salePrice = 3990, stock = 10 } },
                autoMatch = true,
            });
            Assert.False(res.IsError, res.Text);
            ContractValidators.ValidateWeChatDraftSaveData(res.ToolEnvelopeJson!.Value.GetProperty("data"), expectListed: false);
            return;
        }

        var (wx, mcp) = await StartWxUpstreamAndMcpAsync();
        await using (wx)
        await using (mcp)
        {
            using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("wx_test_app", "wx_test_sec"));
            var resH = await probeH.CallToolAsync("save_product_draft", new
            {
                operationId = "op_draft_01",
                title = "宠物加绒卫衣",
                autoMatch = true,
                headVideos = MockHeadVideos,
            });
            Assert.False(resH.IsError);
            var data = resH.ToolEnvelopeJson!.Value.GetProperty("data");
            ContractValidators.ValidateWeChatDraftSaveData(data, expectListed: false);
            var pid = data.GetProperty("productId").GetString()!;
            Assert.False(wx.Products[pid].HasEverBeenListed);
            Assert.Equal("2100000000", wx.Products[pid].DraftPayload["brand_id"]!.GetValue<string>());
            Assert.Equal(1, wx.Products[pid].DraftPayload["extra_service"]!["seven_day_return"]!.GetValue<int>());
            Assert.Contains(wx.Calls, c => c.Path == "/channels/ec/merchant/getfreighttemplatedetail");
        }
    }

    [Fact]
    public async Task F11_T1_04_PublishProduct_DefaultsAutoListFalseToDraftBox()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var cdnUrl = await UploadLiveWxShopTinyPngAsync(probe);
            var res = await probe.CallToolAsync("publish_product", new
            {
                operationId = $"op-e2e-pub0-{Guid.NewGuid():N}"[..24],
                title = $"E2E默认草稿箱_{Guid.NewGuid():N}"[..18],
                headImgs = new[] { cdnUrl, cdnUrl, cdnUrl },
                skus = new[] { new { salePrice = 3990, stock = 10 } },
                autoMatch = true,
            });
            Assert.False(res.IsError, res.Text);
            var data = res.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.False(data.GetProperty("autoList").GetBoolean());
            ContractValidators.ValidateWeChatDraftSaveData(data, expectListed: false);
            return;
        }

        var (wx, mcp) = await StartWxUpstreamAndMcpAsync();
        await using (wx)
        await using (mcp)
        {
            using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("wx_test_app", "wx_test_sec"));
            var resH = await probeH.CallToolAsync("publish_product", new { operationId = "op_pub_default", title = "默认草稿箱测试" });
            var data = resH.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.False(data.GetProperty("autoList").GetBoolean());
            ContractValidators.ValidateWeChatDraftSaveData(data, expectListed: false);
            var pid = data.GetProperty("productId").GetString()!;
            Assert.False(wx.Products[pid].HasEverBeenListed);
            Assert.Equal(0, wx.Products[pid].Status);
        }
    }

    [Fact]
    public async Task F11_T1_05_QueryBackCreatedDraft_ViaGetProductDetailListDraftsAndSearchProducts()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var cdnUrl = await UploadLiveWxShopTinyPngAsync(probe);
            var created = await probe.CallToolAsync("save_product_draft", new
            {
                operationId = $"op-e2e-qb-{Guid.NewGuid():N}"[..24],
                title = $"E2E回查草稿_{Guid.NewGuid():N}"[..16],
                headImgs = new[] { cdnUrl, cdnUrl, cdnUrl },
                skus = new[] { new { salePrice = 3990, stock = 10 } },
                autoMatch = true,
            });
            Assert.False(created.IsError, created.Text);
            var pid = created.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("productId").GetString()!;

            var d2 = await probe.CallToolAsync("get_product_detail", new { productId = pid, dataType = 2 });
            Assert.False(d2.IsError, d2.Text);
            ContractValidators.ValidateWeChatProductDetailData(d2.ToolEnvelopeJson!.Value.GetProperty("data"), expectHasDraft: true);

            var drafts = await probe.CallToolAsync("list_drafts", new { productIds = new[] { pid }, onlyUnlisted = true });
            Assert.False(drafts.IsError, drafts.Text);
            return;
        }

        var (wx, mcp) = await StartWxUpstreamAndMcpAsync();
        await using (wx)
        await using (mcp)
        {
            using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("wx_test_app", "wx_test_sec"));
            var created = await probeH.CallToolAsync("save_product_draft", new { operationId = "op_qb_1", title = "回查宠物棉服" });
            var pid = created.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("productId").GetString()!;

            var d2 = await probeH.CallToolAsync("get_product_detail", new { productId = pid, dataType = 2 });
            ContractValidators.ValidateWeChatProductDetailData(d2.ToolEnvelopeJson!.Value.GetProperty("data"), expectHasDraft: true);
            Assert.False(d2.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("online").GetBoolean());

            var d3 = await probeH.CallToolAsync("get_product_detail", new { productId = pid, dataType = 3 });
            ContractValidators.ValidateWeChatProductDetailData(d3.ToolEnvelopeJson!.Value.GetProperty("data"), expectHasDraft: true);

            var ld = await probeH.CallToolAsync("list_drafts", new { productIds = new[] { pid }, onlyUnlisted = true });
            Assert.Equal(1, ld.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("total").GetInt32());

            var sp = await probeH.CallToolAsync("search_products", new { status = 0, dataType = 2 });
            Assert.Equal(0, sp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("total").GetInt32());
        }
    }

    [Fact]
    public async Task F11_T1_06_HmacSigningAndMultiTenantShopCredential_IsolateTenants()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config);
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var ops = await probe.CallToolAsync("meta.list_operations");
            Assert.False(ops.IsError, ops.Text);
            ContractValidators.ValidateToolEnvelope(ops.ToolEnvelopeJson!.Value, expectSuccess: true);
            if (cred is not null && !string.IsNullOrEmpty(cred.AppSecret))
            {
                Assert.DoesNotContain(cred.AppSecret, ops.Text, StringComparison.Ordinal);
            }
            return;
        }

        const string keyId = "wx-e2e-key";
        const string secret = "wx-e2e-secret-999";
        var (wx, mcp) = await StartWxUpstreamAndMcpAsync(keyId, secret, loopbackBypass: false, requireCred: true);
        await using (wx)
        await using (mcp)
        {
            using var probeA = new McpJsonRpcProbe(mcp.BaseUrl, keyId, secret, new ShopCredentialInfo("wx_shop_a", "sec_a"));
            using var probeB = new McpJsonRpcProbe(mcp.BaseUrl, keyId, secret, new ShopCredentialInfo("wx_shop_b", "sec_b"));

            var resA = await probeA.CallToolAsync("meta.list_operations");
            var resB = await probeB.CallToolAsync("meta.list_operations");
            Assert.Equal("wx_shop_a", resA.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("shopAppId").GetString());
            Assert.Equal("wx_shop_b", resB.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("shopAppId").GetString());
            Assert.NotEqual(mcp.Calls[0].ShopCredentialHeader, mcp.Calls[1].ShopCredentialHeader);
        }
    }
}
