using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class HarnessSelfTests
{
    [Fact]
    public void E2ETestConfig_FromEnvironment_ParsesDefaultsAndRedactsSecrets()
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["WIZSTAR_E2E_MODE"] = "harness",
            ["WIZSTAR_API_URL"] = "http://127.0.0.1:5399",
            ["WIZSTAR_API_TOKEN"] = "wz1.secretpayload.signature99",
            ["WIZSTAR_API_PASSWORD"] = "super-secret-pw",
            ["WIZSTAR_WXSHOP_HMAC_KEY_ID"] = "key-1",
            ["WIZSTAR_WXSHOP_HMAC_SECRET"] = "hmac-secret-value-999",
        };

        var cfg = E2ETestConfig.FromEnvironment(k => env.TryGetValue(k, out var v) ? v : null);

        Assert.True(cfg.IsHarnessMode);
        Assert.False(cfg.IsLiveMode);
        Assert.Equal("http://127.0.0.1:5399", cfg.WizstarApiUrl);
        Assert.Equal("http://127.0.0.1:5206", cfg.McpCompassUrl);
        Assert.Equal("http://127.0.0.1:5207", cfg.Mcp1688Url);
        Assert.Equal("http://127.0.0.1:5204", cfg.McpWxShopUrl);

        var described = cfg.ToString();
        Assert.DoesNotContain("wz1.secretpayload.signature99", described, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-pw", described, StringComparison.Ordinal);
        Assert.DoesNotContain("hmac-secret-value-999", described, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            E2ETestConfig.FromEnvironment(k => k == "WIZSTAR_E2E_MODE" ? "invalid" : null));
    }

    [Fact]
    public void E2ETestConfig_ParseApiKeyContent_AndRealApiKeyFile_RedactCredentials()
    {
        var parsedChinese = E2ETestConfig.ParseApiKeyContent(
            "\uFEFF店铺名称\uFF1A测试旗舰店\nAppID\uFF1Awx1234567890abcdef\nAppSecret\uFF1Asecret1234567890abcdef1234567890");
        Assert.Equal("测试旗舰店", parsedChinese.ShopName);
        Assert.Equal("wx1234567890abcdef", parsedChinese.AppId);
        Assert.Equal("secret1234567890abcdef1234567890", parsedChinese.AppSecret);
        Assert.DoesNotContain("wx1234567890abcdef", parsedChinese.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret1234567890abcdef1234567890", parsedChinese.Describe(), StringComparison.Ordinal);

        var parsedAscii = E2ETestConfig.ParseApiKeyContent(
            "店铺名称:AsciiShop\nAppID=wx9988776655\nAppSecret=sec_aaabbbccc");
        Assert.Equal("AsciiShop", parsedAscii.ShopName);
        Assert.Equal("wx9988776655", parsedAscii.AppId);
        Assert.Equal("sec_aaabbbccc", parsedAscii.AppSecret);

        Assert.Throws<FormatException>(() => E2ETestConfig.ParseApiKeyContent("店铺名称：只有名称"));

        // Short secrets (<= 8 chars) must be fully redacted to "***" without leaking characters
        Assert.Equal("(unset)", ApiKeyCredentials.Redact(null));
        Assert.Equal("(unset)", ApiKeyCredentials.Redact("   "));
        Assert.Equal("***", ApiKeyCredentials.Redact("a"));
        Assert.Equal("***", ApiKeyCredentials.Redact("s1234"));
        Assert.Equal("***", ApiKeyCredentials.Redact("12345678"));
        Assert.Equal("12***89", ApiKeyCredentials.Redact("123456789"));

        var cfg = E2ETestConfig.FromEnvironment(_ => null);
        if (File.Exists(cfg.ApiKeyFilePath))
        {
            var realCreds = cfg.ParseApiKeyFile();
            Assert.False(string.IsNullOrWhiteSpace(realCreds.ShopName));
            Assert.False(string.IsNullOrWhiteSpace(realCreds.AppId));
            Assert.False(string.IsNullOrWhiteSpace(realCreds.AppSecret));
            var safeDesc = realCreds.ToString();
            Assert.DoesNotContain(realCreds.AppId, safeDesc, StringComparison.Ordinal);
            Assert.DoesNotContain(realCreds.AppSecret, safeDesc, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task WizstarApiClient_HandlesHealthLoginBearerAndBusinessEndpoints()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();

        app.MapGet("/api/health", () => Results.Ok(new
        {
            success = true,
            data = new { status = "ok", agents = 8 },
            error = (object?)null,
            traceId = "tr_health",
        }));

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var user = doc.RootElement.GetProperty("username").GetString();
            var pass = doc.RootElement.GetProperty("password").GetString();
            if (user != "admin" || pass != "admin123")
            {
                return Results.Json(new
                {
                    success = false,
                    data = (object?)null,
                    error = new { code = 41001, message = "Invalid credentials", traceId = "tr_login_fail" },
                    traceId = "tr_login_fail",
                }, statusCode: 401);
            }

            return Results.Ok(new
            {
                success = true,
                data = new
                {
                    token = "wz1.testtoken.sig",
                    expiresAt = "2026-12-01T00:00:00Z",
                    user = new { id = "u1", username = "admin", displayName = "管理员", role = "admin", avatar = (string?)null },
                },
                error = (object?)null,
                traceId = "tr_login_ok",
            });
        });

        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? string.Empty;
            if (path.StartsWith("/api/", StringComparison.Ordinal) &&
                path is not ("/api/health" or "/api/auth/login"))
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                if (auth != "Bearer wz1.testtoken.sig")
                {
                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        success = false,
                        data = (object?)null,
                        error = new { code = 41001, message = "Unauthorized", traceId = "tr_401" },
                        traceId = "tr_401",
                    });
                    return;
                }
            }
            await next();
        });

        app.MapGet("/api/business/shops", () => Results.Ok(new
        {
            success = true,
            data = new[] { new { shopId = "shop_1", shopName = "简居良品店", platform = "weixin_shop" } },
            error = (object?)null,
            traceId = "tr_shops",
        }));

        app.MapPost("/api/business/listings/draft", () => Results.Ok(new
        {
            success = true,
            data = new { listingId = 42, onlineProductId = "1000000001", channelStatus = "draft" },
            error = (object?)null,
            traceId = "tr_draft",
        }));

        app.MapGet("/api/business/studio/media/{mediaId:long}/file", (long mediaId) =>
            Results.Bytes(Encoding.UTF8.GetBytes($"MOCKIMG:{mediaId}"), "image/jpeg"));

        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var url = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();

        using var client = new WizstarApiClient(url);

        var health = await client.CheckHealthAsync();
        Assert.True(health.IsOkEnvelope);
        Assert.Equal("ok", health.Envelope!.Data.GetProperty("status").GetString());

        // Unauthenticated call returns 401 ApiEnvelope
        var unauth = await client.ListShopsAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        Assert.NotNull(unauth.Envelope);
        Assert.False(unauth.Envelope!.Success);
        Assert.Equal(41001, unauth.Envelope.Error!.Code);

        // Login stores token automatically
        var login = await client.LoginAsync("admin", "admin123");
        Assert.True(login.IsOkEnvelope);
        Assert.True(client.HasBearerToken);
        Assert.Equal("wz1.testtoken.sig", login.Envelope!.Data!.Token);

        var shops = await client.ListShopsAsync();
        Assert.True(shops.IsOkEnvelope);
        Assert.Equal("简居良品店", shops.Envelope!.Data[0].GetProperty("shopName").GetString());

        var draft = await client.CreateDraftListingAsync(new { projectId = 1, shopId = "shop_1" });
        Assert.True(draft.IsOkEnvelope);
        Assert.Equal("draft", draft.Envelope!.Data.GetProperty("channelStatus").GetString());

        var mediaFile = await client.DownloadStudioMediaFileAsync(7);
        Assert.Equal(HttpStatusCode.OK, mediaFile.StatusCode);
        Assert.Equal("image/jpeg", mediaFile.ContentType);
        Assert.Equal("MOCKIMG:7", Encoding.UTF8.GetString(mediaFile.Body));
    }

    [Fact]
    public async Task McpJsonRpcProbe_AndMockMcpContractServer_VerifyHandshakeHmacReplaySessionAndSse()
    {
        const string keyId = "wizstar-e2e";
        const string secret = "test-hmac-secret-123";

        await using var mcpServer = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            RequireSessionId = true,
            HmacKeyId = keyId,
            HmacSecret = secret,
            LoopbackBypass = false,
            RequireShopCredential = true,
            UseStringErrorCodes = true,
            EmitSseResponse = true,
        });

        using var probe = new McpJsonRpcProbe(
            mcpServer.BaseUrl,
            hmacKeyId: keyId,
            hmacSecret: secret,
            shopCredential: new ShopCredentialInfo("wx_app_001", "wx_sec_001", "shop_001"));

        var (healthStatus, _, healthJson) = await probe.CheckHealthzAsync();
        Assert.Equal(HttpStatusCode.OK, healthStatus);
        Assert.Equal("ok", healthJson!.Value.GetProperty("status").GetString());

        // Missing session on tools/list -> -32002
        var preInitList = await probe.ListToolsAsync();
        Assert.NotNull(preInitList.Rpc.Error);
        Assert.Equal(-32002, preInitList.Rpc.Error!.Value.GetProperty("code").GetInt32());

        // Proper Streamable HTTP handshake + SSE response parsing
        var initResp = await probe.InitializeAsync();
        Assert.True(initResp.IsRpcSuccess);
        Assert.False(string.IsNullOrWhiteSpace(probe.SessionId));

        var notifResp = await probe.SendInitializedNotificationAsync();
        Assert.Equal(HttpStatusCode.Accepted, notifResp.StatusCode);

        var (listResp, tools) = await probe.ListToolsAsync();
        Assert.True(listResp.IsRpcSuccess);
        Assert.Contains(tools, t => t.Name == "save_product_draft" && t.XRisk == "write");

        // Call write tool with X-Shop-Credential
        var draftCall = await probe.CallToolAsync("save_product_draft", new { title = "宠物保暖卫衣" });
        Assert.False(draftCall.IsError);
        Assert.NotNull(draftCall.ToolEnvelopeJson);
        ContractValidators.ValidateToolEnvelope(draftCall.ToolEnvelopeJson!.Value, expectSuccess: true);
        Assert.Equal("wx_app_001", draftCall.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("appId").GetString());
        Assert.Equal(0, draftCall.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("listing").GetInt32());

        // Error envelope with string error code
        var errCall = await probe.CallToolAsync("fail_validation");
        Assert.True(errCall.IsError);
        Assert.NotNull(errCall.ToolEnvelopeJson);
        ContractValidators.ValidateToolEnvelope(errCall.ToolEnvelopeJson!.Value, expectSuccess: false, allowStringErrorCode: true);
        Assert.Equal("40001", errCall.ToolEnvelopeJson.Value.GetProperty("error").GetProperty("code").GetString());

        // Negative: missing X-Shop-Credential on tools/call -> 400
        var noCredBody = """{"jsonrpc":"2.0","id":70,"method":"tools/call","params":{"name":"echo_tool","arguments":{}}}""";
        var noCredResp = await probe.SendRawRpcAsync(noCredBody, expectedId: 70, customShopCredentialHeader: string.Empty);
        Assert.Equal(HttpStatusCode.BadRequest, noCredResp.StatusCode);

        // Negative: invalid HMAC signature -> 401
        var listBody = """{"jsonrpc":"2.0","id":71,"method":"tools/list","params":{}}""";
        var badSig = await probe.SendRawRpcAsync(listBody, expectedId: 71, customAuthorizationHeader: "MCP-HMAC keyId=wizstar-e2e,ts=1700000000,nonce=n1,sig=bad");
        Assert.Equal(HttpStatusCode.Unauthorized, badSig.StatusCode);

        // Negative: nonce replay -> first succeeds, second rejected with 401
        var rawBytes = Encoding.UTF8.GetBytes(listBody);
        var fixedAuth = McpJsonRpcProbe.BuildHmacAuthorizationHeader("POST", "/mcp", rawBytes, keyId, secret, nonce: "replay-nonce-1");
        var first = await probe.SendRawRpcAsync(listBody, expectedId: 72, customAuthorizationHeader: fixedAuth);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var replay = await probe.SendRawRpcAsync(listBody, expectedId: 72, customAuthorizationHeader: fixedAuth);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public async Task MockWeChatUpstreamServer_SupportsFullDraftLifecycleMediaUploadsAndMetadata()
    {
        await using var wx = await MockWeChatUpstreamServer.StartAsync();
        wx.ConfigureAppSecret("wx_shop_1", "sec_shop_1");

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(wx.BaseUrl + "/"),
        };

        // 1. Invalid secret -> 40125
        var badTokResp = await http.PostAsync(
            "/cgi-bin/stable_token",
            new StringContent("""{"grant_type":"client_credential","appid":"wx_shop_1","secret":"wrong"}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await badTokResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(40125, doc.RootElement.GetProperty("errcode").GetInt32());
        }

        // 2. Valid token
        var tokResp = await http.PostAsync(
            "/cgi-bin/stable_token",
            new StringContent("""{"grant_type":"client_credential","appid":"wx_shop_1","secret":"sec_shop_1"}""", Encoding.UTF8, "application/json"));
        string accessToken;
        using (var doc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync()))
        {
            accessToken = doc.RootElement.GetProperty("access_token").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(accessToken));
        }

        // 3. Multipart image upload (upload_type=0) & URL upload (upload_type=1)
        using var multipart = new MultipartFormDataContent();
        var imgBytes = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);
        imgBytes.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        multipart.Add(imgBytes, "media", "pet_coat.jpg");
        var up0 = await http.PostAsync($"/shop/ec/basics/img/upload?access_token={accessToken}&upload_type=0&resp_type=1", multipart);
        using (var doc = JsonDocument.Parse(await up0.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            Assert.StartsWith("https://mmecimage.cn/p/wx_shop_1/", doc.RootElement.GetProperty("pic_file").GetProperty("img_url").GetString(), StringComparison.Ordinal);
        }

        var up1 = await http.PostAsync(
            $"/shop/ec/basics/img/upload?access_token={accessToken}&upload_type=1&resp_type=1",
            new StringContent("""{"img_url":"https://example.com/detail.jpg"}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await up1.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
        }
        Assert.Equal(2, wx.UploadedImages.Count);

        // 4. Category classify, freight, address, brand recommend
        var clsResp = await http.PostAsync(
            $"/channels/ec/product/category/classify?access_token={accessToken}",
            new StringContent("""{"req_type":1,"title":"宠物冬装加绒卫衣","head_imgs":["https://mmecimage.cn/p/wx_shop_1/mock_1.jpg"]}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await clsResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("381003", doc.RootElement.GetProperty("categories")[0].GetProperty("cats")[0].GetProperty("cat_info").GetProperty("cat_id").GetString());
        }

        var freightResp = await http.PostAsync(
            $"/channels/ec/merchant/getfreighttemplatelist?access_token={accessToken}",
            new StringContent("""{"offset":0,"limit":20}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await freightResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("freight_tpl_default_01", doc.RootElement.GetProperty("template_id_list")[0].GetString());
        }

        // 5. Add draft (listing=0) -> verify get(data_type=2) has edit_product, list/get excludes never-listed draft
        var addResp = await http.PostAsync(
            $"/channels/ec/product/add?access_token={accessToken}",
            new StringContent("""{"title":"宠物冬装卫衣","listing":0,"head_imgs":["https://mmecimage.cn/p/wx_shop_1/mock_1.jpg"]}""", Encoding.UTF8, "application/json"));
        string productId;
        using (var doc = JsonDocument.Parse(await addResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            productId = doc.RootElement.GetProperty("data").GetProperty("product_id").GetString()!;
        }

        var getDraftResp = await http.PostAsync(
            $"/channels/ec/product/get?access_token={accessToken}",
            new StringContent($$"""{"product_id":"{{productId}}","data_type":2}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await getDraftResp.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.TryGetProperty("product", out _));
            Assert.Equal("宠物冬装卫衣", doc.RootElement.GetProperty("edit_product").GetProperty("title").GetString());
        }

        var listDraftsResp = await http.PostAsync(
            $"/channels/ec/product/list/get?access_token={accessToken}",
            new StringContent("""{"page_size":30}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await listDraftsResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("total_num").GetInt32());
        }

        // 6. Listing -> now appears in list/get & data_type=1
        await http.PostAsync(
            $"/channels/ec/product/listing?access_token={accessToken}",
            new StringContent($$"""{"product_id":"{{productId}}"}""", Encoding.UTF8, "application/json"));
        var listOnlineResp = await http.PostAsync(
            $"/channels/ec/product/list/get?access_token={accessToken}",
            new StringContent("""{"status":5,"page_size":30}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await listOnlineResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("total_num").GetInt32());
        }

        // 7. ForceErrorOnce & InvalidateAllTokens
        wx.ForceErrorOnce("/channels/ec/merchant/address/list", 45011, "rate limit");
        var forcedErr = await http.PostAsync(
            $"/channels/ec/merchant/address/list?access_token={accessToken}",
            new StringContent("""{"offset":0,"limit":20}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await forcedErr.Content.ReadAsStringAsync()))
        {
            Assert.Equal(45011, doc.RootElement.GetProperty("errcode").GetInt32());
        }

        wx.InvalidateAllTokens();
        var expiredCall = await http.PostAsync(
            $"/channels/ec/merchant/address/list?access_token={accessToken}",
            new StringContent("""{"offset":0,"limit":20}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await expiredCall.Content.ReadAsStringAsync()))
        {
            Assert.Equal(40001, doc.RootElement.GetProperty("errcode").GetInt32());
        }

        wx.Reset();
        Assert.Empty(wx.Products);
        Assert.Empty(wx.Calls);
    }

    [Fact]
    public void ContractValidators_VerifyEnvelopesSpillTablesAiReviewAndExactGrossMarginInvariants()
    {
        // 1. Spill envelope & array-boundary truncation
        using (var spillDoc = JsonDocument.Parse("""
        {
          "resultRef": "res_abc123",
          "totalChars": 48500,
          "totalItems": 200,
          "truncatedAtArrayBoundary": true,
          "ttlSeconds": 1800,
          "summary": { "count": 200 },
          "preview": [{"id": 1}, {"id": 2}]
        }
        """))
        {
            ContractValidators.ValidateSpillEnvelope(spillDoc.RootElement, 16000);
        }

        ContractValidators.ValidateArrayBoundaryTruncation("[{\"id\":1},{\"id\":2}]", 500);
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateArrayBoundaryTruncation("[{\"id\":1},{\"id\":", 500));

        // 2. Markdown & TSV projections
        const string md = "| Id | Title | Margin |\n| --- | --- | --- |\n| 1 | 宠物卫衣 | 0.4125 |\n| 2 | 宠物雨衣 | 0.3650 |";
        ContractValidators.ValidateMarkdownTable(md, expectedMinColumns: 3, expectedMinDataRows: 2, maxChars: 500);
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateMarkdownTable("| A | B |\n| --- |\n| 1 | 2 |", 2, 1));

        const string tsv = "Id\tTitle\tMargin\n1\t宠物卫衣\t0.4125\n2\t宠物雨衣\t0.3650";
        ContractValidators.ValidateTsvTable(tsv, expectedMinColumns: 3, expectedMinDataRows: 2, maxChars: 500);
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateTsvTable("Id\tTitle\n1", 2, 1));

        // 3. AI review record
        using (var aiDoc = JsonDocument.Parse("""
        {
          "aiReviewStatus": "completed",
          "infringeRiskLevel": "low",
          "infringeReason": "无明显品牌商标露出",
          "sellingPointsJson": "[\"加绒保暖\",\"防风袖口\"]",
          "aiSummary": "适合冬季宠物穿着",
          "aiReviewedAt": "2026-11-28T14:00:00Z"
        }
        """))
        {
            ContractValidators.ValidateAiReviewRecord(aiDoc.RootElement);
        }

        // 4. Gross-margin formula (banker's rounding + Floor max purchase)
        // Market prices: [3990, 4001] -> even count avg = 3995.5 -> ToEven = 3996
        // AppliedRetail = 3996
        // PlatformFee = Round(3996 * 0.05 = 199.8) = 200
        // ReturnLoss = Round(3996 * 0.08 = 319.68) = 320
        // AdCost = Round(3996 * 0.12 = 479.52) = 480
        // Supplier = (1000 unit, 200 ship), Fulfillment = 350 -> TotalCost = 1000+200+350+200+320+480 = 2550
        // GrossProfit = 3996 - 2550 = 1446; Margin = Round(1446/3996, 4) = 0.3619
        // MaxPurchase = Floor(3996 * 0.40 = 1598.4) - 350 - 200 = 1048
        var expected = ContractValidators.ComputeExpectedMargin(
            [3990, 4001],
            candidateSuggestedCents: 3500,
            selectedSupplier: new SupplierQuoteSpec(1000, 200));

        Assert.Equal(3996, expected.AppliedRetailCents);
        Assert.Equal(2550, expected.TotalCostCents);
        Assert.Equal(1446, expected.GrossProfitCents);
        Assert.Equal(0.3619, expected.GrossMarginRate);
        Assert.Equal(1048, expected.MaxAcceptablePurchaseCents);
        Assert.True(expected.MeetsTargetMargin);

        var actualJson = JsonSerializer.SerializeToElement(expected, WizstarApiClient.WireJsonOptions);
        ContractValidators.ValidateGrossMarginInvariant(
            actualJson,
            [3990, 4001],
            3500,
            new SupplierQuoteSpec(1000, 200));

        // 1-cent mismatch fails invariant
        using var offByOne = JsonDocument.Parse($$"""
        {
          "appliedRetailCents": 3996,
          "totalCostCents": 2551,
          "grossProfitCents": 1445,
          "grossMarginRate": 0.3616,
          "maxAcceptablePurchaseCents": 1048,
          "meetsTargetMargin": true
        }
        """);
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateGrossMarginInvariant(
                offByOne.RootElement,
                [3990, 4001],
                3500,
                new SupplierQuoteSpec(1000, 200)));
    }

    [Fact]
    public async Task NodeTestBridge_ExecutesNodeTestsSuccessfully()
    {
        var nodeDir = ResolveNodeTestDirectory();
        Assert.True(Directory.Exists(nodeDir), $"Node test directory not found: {nodeDir}");

        var cfg = E2ETestConfig.ForHarness("http://127.0.0.1:5301");
        var result = await NodeTestBridge.RunAsync(
            nodeDir,
            ["desktop-ui-harness.test.mjs", "mcp-wire-contract.test.mjs"],
            cfg);

        Assert.True(
            result.ExitCode == 0,
            $"node --test failed with exit code {result.ExitCode}.\nSTDOUT:\n{result.StdOut}\nSTDERR:\n{result.StdErr}");
    }

    [Fact]
    public void ContractValidators_HandlesTextSpillsAndStrictMarkdownSeparators()
    {
        // Text/single-object spill with truncatedAtArrayBoundary=false and string preview
        using (var textSpillDoc = JsonDocument.Parse("""
        {
          "resultRef": "res_text_001",
          "totalChars": 24500,
          "totalItems": 0,
          "truncatedAtArrayBoundary": false,
          "ttlSeconds": 1800,
          "summary": { "toolName": "compass_extract" },
          "preview": "宠物保暖卫衣详细文本预览..."
        }
        """))
        {
            ContractValidators.ValidateSpillEnvelope(textSpillDoc.RootElement, 16000);
        }

        // Invalid combinations for preview vs truncatedAtArrayBoundary
        string[] invalidSpills =
        [
            """{"resultRef":"res_1","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":""}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":null}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":{}}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":123}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":true}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":[1,2]}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":5,"truncatedAtArrayBoundary":true,"ttlSeconds":60,"summary":{},"preview":"string-not-allowed"}""",
            """{"resultRef":"res_1","totalChars":20000,"totalItems":5,"truncatedAtArrayBoundary":true,"ttlSeconds":60,"summary":{},"preview":false}""",
        ];

        foreach (var raw in invalidSpills)
        {
            using var doc = JsonDocument.Parse(raw);
            Assert.Throws<ContractValidationException>(() =>
                ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000));
        }

        // Strict Markdown separator validation
        ContractValidators.ValidateMarkdownTable(
            "| Col1 | Col2 | Col3 | Col4 |\n| :--- | :---: | ---: | - |\n| a | b | c | d |",
            expectedMinColumns: 4,
            expectedMinDataRows: 1);

        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateMarkdownTable("| A | B |\n| -foo- | -bar- |\n| 1 | 2 |", 2, 1));
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateMarkdownTable("| A | B |\n| ::: | --:-- |\n| 1 | 2 |", 2, 1));
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateMarkdownTable("| A | B |\n|  | --- |\n| 1 | 2 |", 2, 1));
    }

    [Fact]
    public void McpJsonRpcProbe_ParseRpcPayload_DoesNotLetNotificationOverwriteMatchedResponse()
    {
        const string sseWithTrailingNotification =
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"pct\":25}}\n\n" +
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"wrong\":true}}\n\n" +
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"matched\":true}}\n\n" +
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"pct\":100}}\n\n" +
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"note\":\"idless-frame\"}\n\n";

        var parsed = McpJsonRpcProbe.ParseRpcPayload(sseWithTrailingNotification, "text/event-stream; charset=utf-8", expectedId: 1);
        Assert.NotNull(parsed);
        Assert.Equal(1, parsed!.Value.GetProperty("id").GetInt32());
        Assert.True(parsed.Value.GetProperty("result").GetProperty("matched").GetBoolean());

        const string notificationOnly =
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"pct\":100}}\n\n";
        Assert.Null(McpJsonRpcProbe.ParseRpcPayload(notificationOnly, "text/event-stream", expectedId: 1));
    }

    [Fact]
    public async Task MockMcpContractServer_EnforcesAcceptParamsValidationAndDeleteSessionTeardown()
    {
        await using var mcpServer = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            RequireSessionId = true,
            EmitSseResponse = false,
        });

        using var rawHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(mcpServer.BaseUrl + "/"),
        };

        // 1. Missing Accept: text/event-stream -> 406 NotAcceptable JSON-RPC -32000
        using (var missingSseReq = new HttpRequestMessage(HttpMethod.Post, "mcp"))
        {
            missingSseReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            missingSseReq.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", Encoding.UTF8, "application/json");
            using var resp = await rawHttp.SendAsync(missingSseReq);
            Assert.Equal(HttpStatusCode.NotAcceptable, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(-32000, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // 2. Missing Accept: application/json -> 406 NotAcceptable JSON-RPC -32000
        using (var missingJsonReq = new HttpRequestMessage(HttpMethod.Post, "mcp"))
        {
            missingJsonReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            missingJsonReq.Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"initialize","params":{}}""", Encoding.UTF8, "application/json");
            using var resp = await rawHttp.SendAsync(missingJsonReq);
            Assert.Equal(HttpStatusCode.NotAcceptable, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(-32000, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }

        // 3. Valid handshake + invalid tools/call params -> 400 / -32602 (never 500)
        using var probe = new McpJsonRpcProbe(mcpServer.BaseUrl);
        var initResp = await probe.InitializeAsync();
        Assert.True(initResp.IsRpcSuccess);
        var activeSid = probe.SessionId!;

        string[] invalidToolCallBodies =
        [
            """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":123,"arguments":{}}}""",
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"echo_tool","arguments":"not-an-object"}}""",
            """{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"echo_tool","arguments":[1,2]}}""",
            """{"jsonrpc":"2.0","id":13,"method":"tools/call","params":"not-an-object"}""",
        ];

        foreach (var body in invalidToolCallBodies)
        {
            var resp = await probe.SendRawRpcAsync(body);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.NotNull(resp.Error);
            Assert.Equal(-32602, resp.Error!.Value.GetProperty("code").GetInt32());
        }

        // 4. DELETE /mcp session teardown invalidates the session for subsequent calls
        var (delStatus, _) = await probe.DeleteSessionAsync();
        Assert.Equal(HttpStatusCode.OK, delStatus);
        Assert.Null(probe.SessionId);

        var postDeleteResp = await probe.SendRawRpcAsync(
            """{"jsonrpc":"2.0","id":20,"method":"tools/list","params":{}}""",
            expectedId: 20,
            customSessionId: activeSid);
        Assert.Equal(HttpStatusCode.BadRequest, postDeleteResp.StatusCode);
        Assert.NotNull(postDeleteResp.Error);
        Assert.Equal(-32002, postDeleteResp.Error!.Value.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task MockWeChatUpstreamServer_HandlesInvalidJsonStatus0ImgMismatchBrandListAnd4StepVideoUpload()
    {
        await using var wx = await MockWeChatUpstreamServer.StartAsync();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(wx.BaseUrl + "/"),
        };

        // 1. Malformed JSON -> HTTP 400 with errcode 40097
        var badJsonResp = await http.PostAsync(
            "/cgi-bin/stable_token",
            new StringContent("{bad_json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badJsonResp.StatusCode);
        using (var doc = JsonDocument.Parse(await badJsonResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(40097, doc.RootElement.GetProperty("errcode").GetInt32());
            Assert.Equal("invalid json", doc.RootElement.GetProperty("errmsg").GetString());
        }

        // Acquire valid token
        var tokResp = await http.PostAsync(
            "/cgi-bin/stable_token",
            new StringContent("""{"grant_type":"client_credential","appid":"wx_v2","secret":"sec_v2"}""", Encoding.UTF8, "application/json"));
        string accessToken;
        using (var doc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync()))
        {
            accessToken = doc.RootElement.GetProperty("access_token").GetString()!;
        }

        // 2. status=0 in list/get returns all listed/delisted products, excluding never-listed drafts
        await http.PostAsync(
            $"/channels/ec/product/add?access_token={accessToken}",
            new StringContent("""{"title":"Draft Never Listed","listing":0}""", Encoding.UTF8, "application/json"));
        await http.PostAsync(
            $"/channels/ec/product/add?access_token={accessToken}",
            new StringContent("""{"title":"Online Item","listing":1}""", Encoding.UTF8, "application/json"));
        var addDelistResp = await http.PostAsync(
            $"/channels/ec/product/add?access_token={accessToken}",
            new StringContent("""{"title":"Delisted Item","listing":1}""", Encoding.UTF8, "application/json"));
        string delistPid;
        using (var doc = JsonDocument.Parse(await addDelistResp.Content.ReadAsStringAsync()))
        {
            delistPid = doc.RootElement.GetProperty("data").GetProperty("product_id").GetString()!;
        }
        await http.PostAsync(
            $"/channels/ec/product/delisting?access_token={accessToken}",
            new StringContent($$"""{"product_id":"{{delistPid}}"}""", Encoding.UTF8, "application/json"));

        var listStatus0 = await http.PostAsync(
            $"/channels/ec/product/list/get?access_token={accessToken}",
            new StringContent("""{"status":0,"page_size":30}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await listStatus0.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("total_num").GetInt32());
        }

        // 3. img/upload and img/uploadv2 upload_type vs Content-Type consistency
        foreach (var endpoint in new[] { "/shop/ec/basics/img/upload", "/shop/ec/basics/img/uploadv2" })
        {
            using var mismatchMultipart = new MultipartFormDataContent();
            mismatchMultipart.Add(new ByteArrayContent([0xFF, 0xD8, 0xFF]), "media", "bad.jpg");
            var type1Multipart = await http.PostAsync($"{endpoint}?access_token={accessToken}&upload_type=1", mismatchMultipart);
            Assert.Equal(HttpStatusCode.BadRequest, type1Multipart.StatusCode);
            using (var doc = JsonDocument.Parse(await type1Multipart.Content.ReadAsStringAsync()))
            {
                Assert.NotEqual(0, doc.RootElement.GetProperty("errcode").GetInt32());
            }

            var type0Json = await http.PostAsync(
                $"{endpoint}?access_token={accessToken}&upload_type=0",
                new StringContent("""{"img_url":"https://example.com/a.jpg"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, type0Json.StatusCode);
            using (var doc = JsonDocument.Parse(await type0Json.Content.ReadAsStringAsync()))
            {
                Assert.NotEqual(0, doc.RootElement.GetProperty("errcode").GetInt32());
            }
        }

        // 4. POST /channels/ec/brand/list/get
        var brandListResp = await http.PostAsync(
            $"/channels/ec/brand/list/get?access_token={accessToken}",
            new StringContent("""{"page_size":10}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, brandListResp.StatusCode);
        using (var doc = JsonDocument.Parse(await brandListResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            Assert.Equal("2100000000", doc.RootElement.GetProperty("brands")[0].GetProperty("brand_id").GetString());
        }

        // 5. 4-step chunked video upload: initupload -> uploadpart (x2) -> getplayinfo (10020347) -> finishupload -> getplayinfo (url)
        var chunk1 = Encoding.UTF8.GetBytes("VIDEO-CHUNK-1-DATA");
        var chunk2 = Encoding.UTF8.GetBytes("VIDEO-CHUNK-2-DATA");
        var initVidResp = await http.PostAsync(
            $"/shop/ec/basics/video/initupload?access_token={accessToken}",
            new StringContent($$"""{"file_type":"mp4","file_size":{{chunk1.Length + chunk2.Length}}}""", Encoding.UTF8, "application/json"));
        string videoKey;
        using (var doc = JsonDocument.Parse(await initVidResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            videoKey = doc.RootElement.GetProperty("data").GetProperty("video_upload_key").GetString()!;
        }

        // Part 1 via multipart/form-data
        using var part1Form = new MultipartFormDataContent();
        part1Form.Add(new ByteArrayContent(chunk1), "media", "part1.mp4");
        var part1Resp = await http.PostAsync($"/shop/ec/basics/video/uploadpart?access_token={accessToken}&video_upload_key={videoKey}&partnum=1", part1Form);
        string sha1;
        using (var doc = JsonDocument.Parse(await part1Resp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            sha1 = doc.RootElement.GetProperty("data").GetProperty("part_sha").GetString()!;
            Assert.Equal(Convert.ToHexString(SHA256.HashData(chunk1)).ToLowerInvariant(), sha1);
        }

        // Part 2 via raw binary body
        var part2Resp = await http.PostAsync(
            $"/shop/ec/basics/video/uploadpart?access_token={accessToken}&video_upload_key={videoKey}&partnum=2",
            new ByteArrayContent(chunk2));
        string sha2;
        using (var doc = JsonDocument.Parse(await part2Resp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            sha2 = doc.RootElement.GetProperty("data").GetProperty("part_sha").GetString()!;
            Assert.Equal(Convert.ToHexString(SHA256.HashData(chunk2)).ToLowerInvariant(), sha2);
        }

        // getplayinfo before finishupload -> 10020347
        var preFinishPlay = await http.GetAsync($"/shop/ec/basics/video/getplayinfo?access_token={accessToken}&video_upload_key={videoKey}");
        using (var doc = JsonDocument.Parse(await preFinishPlay.Content.ReadAsStringAsync()))
        {
            Assert.Equal(10020347, doc.RootElement.GetProperty("errcode").GetInt32());
        }

        // finishupload -> 0
        var finishResp = await http.PostAsync(
            $"/shop/ec/basics/video/finishupload?access_token={accessToken}",
            new StringContent($$"""{"video_upload_key":"{{videoKey}}","finish_parts":[{"partnum":1,"part_sha":"{{sha1}}"},{"partnum":2,"part_sha":"{{sha2}}"}]}""", Encoding.UTF8, "application/json"));
        using (var doc = JsonDocument.Parse(await finishResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
        }

        // getplayinfo after finishupload -> 0 + url
        var postFinishPlay = await http.GetAsync($"/shop/ec/basics/video/getplayinfo?access_token={accessToken}&video_upload_key={videoKey}");
        using (var doc = JsonDocument.Parse(await postFinishPlay.Content.ReadAsStringAsync()))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("errcode").GetInt32());
            var url = doc.RootElement.GetProperty("data").GetProperty("url").GetString();
            Assert.StartsWith("https://mmecvideo.cn/v/", url, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ContractValidators_EnforceEscapedBackslashesTightenedInvariantsAndRealMcpShapes()
    {
        // 1. SplitPipeCells: escaped backslash before column delimiter (`\\|`) and escaped pipe (`\|`)
        const string escapedBackslashTable = "| A | B |\n| --- | --- |\n| a\\\\| ok |\n| x\\|y | z\\\\|";
        ContractValidators.ValidateMarkdownTable(escapedBackslashTable, expectedMinColumns: 2, expectedMinDataRows: 2);

        // 2. ValidateQueryResultPayload rejects garbage items[] & totalMatched > totalItems
        using (var badQr1 = JsonDocument.Parse("""{"resultRef":"res_1","totalItems":5,"totalMatched":999,"offset":0,"limit":10,"hasMore":false,"format":"json","items":[]}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateQueryResultPayload(badQr1.RootElement, "json"));
        }
        using (var badQr2 = JsonDocument.Parse("""{"resultRef":"res_1","totalItems":5,"totalMatched":2,"offset":0,"limit":10,"hasMore":false,"format":"json","items":[123,"garbage"]}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateQueryResultPayload(badQr2.RootElement, "json"));
        }

        // 3. ValidateCandidatePoolPayload rejects empty items[{}] & inconsistent counts
        using (var badCp1 = JsonDocument.Parse("""{"totalMatched":1,"offset":0,"limit":10,"hasMore":false,"format":"json","summary":{"withSupplierCount":0,"meetsMarginCount":0,"avgMarginRate":0,"statusCounts":{}},"items":[{}]}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateCandidatePoolPayload(badCp1.RootElement, "json"));
        }
        using (var badCp2 = JsonDocument.Parse("""{"totalMatched":1,"offset":0,"limit":10,"hasMore":false,"format":"json","summary":{"withSupplierCount":5,"meetsMarginCount":0,"avgMarginRate":0,"statusCounts":{}},"items":[{"id":1,"taskId":"t","title":"x","status":"pending","bestRank":1}]}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateCandidatePoolPayload(badCp2.RootElement, "json"));
        }

        // 4. ValidateBatchSourcingPayload rejects empty items[{}] & sum mismatch
        using (var badBs = JsonDocument.Parse("""{"format":"json","summary":{"totalProcessed":1,"sourcedFrom1688":1,"reusedExisting":0,"failedCount":0,"meetsTargetCount":0,"errors":[]},"items":[{}]}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateBatchSourcingPayload(badBs.RootElement, "json"));
        }

        // 5. ValidateBatchAiReviewPayload accepts real nested summary and rejects broken counts
        using (var realAiJson = JsonDocument.Parse("""
        {
          "format": "json",
          "summary": {
            "totalProcessed": 1,
            "reviewedCount": 1,
            "passedCount": 1,
            "flaggedCount": 0,
            "rejectedCount": 0,
            "failedCount": 0,
            "batchesTotal": 1,
            "batchesSucceeded": 1,
            "batchesFailed": 0,
            "offline": false,
            "errors": []
          },
          "items": [
            {
              "candidateId": 101,
              "title": "宠物卫衣",
              "aiReviewStatus": "passed",
              "infringeRiskLevel": "low",
              "infringeReason": "无商标风险",
              "sellingPoints": ["加绒保暖"],
              "aiSummary": "推荐"
            }
          ]
        }
        """))
        {
            ContractValidators.ValidateBatchAiReviewPayload(realAiJson.RootElement, "json");
        }
        using (var badAiSum = JsonDocument.Parse("""
        {
          "format": "markdown",
          "summary": {
            "totalProcessed": 1,
            "reviewedCount": 1,
            "passedCount": 1,
            "flaggedCount": 0,
            "rejectedCount": 0,
            "failedCount": 1,
            "batchesTotal": 1,
            "batchesSucceeded": 1,
            "batchesFailed": 0,
            "offline": false,
            "errors": []
          },
          "table": "| CandidateId | Title | AiReviewStatus | InfringeRiskLevel | SellingPoints | AiSummary |\n| --- | --- | --- | --- | --- | --- |\n| 1 | t | passed | low | a | b |"
        }
        """))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateBatchAiReviewPayload(badAiSum.RootElement, "markdown"));
        }

        // 6. ValidateAgentRunResult rejects completed + empty output
        using (var badAgent = JsonDocument.Parse("""{"agentKey":"scout","conversationId":"c1","mode":"live","status":"completed","output":"","trace":[],"pendingApprovalIds":[],"assembledTools":4,"elapsedMs":10}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateAgentRunResult(badAgent.RootElement));
        }

        // 7. ValidateAiReviewRecord rejects "pending"
        using (var pendingAi = JsonDocument.Parse("""{"aiReviewStatus":"pending","infringeRiskLevel":"none","infringeReason":"","sellingPointsJson":"[]","aiSummary":"","aiReviewedAt":"2026-11-28T15:00:00Z"}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateAiReviewRecord(pendingAi.RootElement));
        }

        // 8. ValidateOffer1688DetailData accepts moq: null and rejects moq: 0 / -1
        static string BuildOfferJson(string moqToken) => $$"""
        {
          "offerId": "674199987929",
          "title": "宠物卫衣",
          "mainImages": [],
          "detailImages": [],
          "description": "",
          "videoUrl": null,
          "moq": {{moqToken}},
          "freight": null,
          "location": { "province": "浙江", "city": "金华" },
          "supplier": { "name": "工厂", "shopUrl": "https://example.com", "tags": [] },
          "sku": {},
          "skus": []
        }
        """;
        using (var nullMoq = JsonDocument.Parse(BuildOfferJson("null")))
        {
            ContractValidators.ValidateOffer1688DetailData(nullMoq.RootElement);
        }
        foreach (var badMoq in new[] { "0", "-1" })
        {
            using var doc = JsonDocument.Parse(BuildOfferJson(badMoq));
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateOffer1688DetailData(doc.RootElement));
        }

        // 9. ValidateStoreView rejects unmasked appIdMasked lacking '****'
        using (var unmaskedStore = JsonDocument.Parse("""{"shopId":"wx_bad","shopName":"Bad","platform":"weixin_shop","authStatus":"valid","appIdMasked":"wx1234567890abcdef","hasAppSecret":true,"dailyListingLimit":50,"dsrScore":5.0}"""))
        {
            Assert.Throws<ContractValidationException>(() => ContractValidators.ValidateStoreView(unmaskedStore.RootElement));
        }
    }

    [Fact]
    public async Task AssertNodeTestPassed_RejectsZeroMatchTestNamePatternAndEmptyTapPlan()
    {
        var nodeDir = ResolveNodeTestDirectory();
        var cfg = E2ETestConfig.ForHarness("http://127.0.0.1:5301");
        var zeroMatch = await NodeTestBridge.RunAsync(
            nodeDir,
            ["desktop-ui-e2e.test.mjs"],
            cfg,
            extraEnv: null,
            timeout: null,
            testNamePattern: "__NON_EXISTENT_PATTERN_9999__");

        Assert.Equal(0, zeroMatch.ExitCode);
        var zeroEx = Record.Exception(() =>
            E2ETestHelpers.AssertNodeTestPassed(zeroMatch, "zero-match regression"));
        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(zeroEx);

        var syntheticEmpty = new NodeTestRunResult(
            0,
            "TAP version 13\n1..0\n# Subtest: foo.test.mjs\nok 1 - foo.test.mjs\n1..1\n# tests 1\n# pass 1\n# fail 0\n# skipped 0\n",
            string.Empty,
            TimeSpan.Zero);
        var emptyEx = Record.Exception(() =>
            E2ETestHelpers.AssertNodeTestPassed(syntheticEmpty, "synthetic 1..0"));
        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(emptyEx);

        var syntheticValid = new NodeTestRunResult(
            0,
            "TAP version 13\n# Subtest: F14_T1_01: real test\nok 1 - F14_T1_01: real test\n1..1\n# tests 1\n# pass 1\n# fail 0\n# skipped 0\n",
            string.Empty,
            TimeSpan.Zero);
        E2ETestHelpers.AssertNodeTestPassed(syntheticValid, "synthetic valid");
    }

    private static string ResolveNodeTestDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var csproj = Path.Combine(dir.FullName, "Wizstar.E2E.csproj");
            var nodeDir = Path.Combine(dir.FullName, "node");
            if (File.Exists(csproj) && Directory.Exists(nodeDir))
            {
                return nodeDir;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate Wizstar.E2E.csproj + node/ walking up from '{AppContext.BaseDirectory}'.");
    }
}
