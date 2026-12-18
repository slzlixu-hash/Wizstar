using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SqlSugar;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Services;
using Wizstar.Contracts;
using Wizstar.Data;
using Wizstar.Data.Entities.Business;
using Wizstar.Data.Llm;
using Wizstar.Mcp;

namespace Wizstar.Tests;

public class M31DbAndStoreTests : IDisposable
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

    private string NewTempPath(string prefix, string ext)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}{ext}");
        _tempFiles.Add(path);
        return path;
    }

    private SqlSugarScope CreateSqliteWithAllRegisteredEntities()
    {
        var dbPath = NewTempPath("wizstar-m31-db", ".db");
        var db = new SqlSugarScope(new ConnectionConfig
        {
            ConnectionString = $"DataSource={dbPath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (prop, col) =>
                {
                    if (col.IsPrimarykey && col.IsIdentity && prop.PropertyType == typeof(long))
                    {
                        col.DataType = "INTEGER";
                    }
                }
            }
        });

        db.CodeFirst.InitTables(DbInitializer.RegisteredEntityTypes.ToArray());
        return db;
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?>? values = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values ?? new Dictionary<string, string?>())
            .Build();

    private static async Task<(int StatusCode, JsonDocument Body)> ExecuteResultAsync(IResult result)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(opt =>
            {
                opt.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                opt.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            })
            .BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };

        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        return (ctx.Response.StatusCode, doc);
    }

    [Fact]
    public void DbInitializer_RegistersAllTenBusinessEntities_AndRoundTripsJsonWithoutDoubleQuoting()
    {
        var registered = DbInitializer.RegisteredEntityTypes;
        Assert.Contains(typeof(StoreInstance), registered);
        Assert.Contains(typeof(StoreDailyQuota), registered);
        Assert.Contains(typeof(SkuSourcing), registered);
        Assert.Contains(typeof(SkuMedia), registered);
        Assert.Contains(typeof(SkuVariant), registered);
        Assert.Contains(typeof(SkuChannelListing), registered);
        Assert.Contains(typeof(SkuPipelineAudit), registered);
        Assert.Contains(typeof(SelectionBatch), registered);
        Assert.Contains(typeof(McpServerBinding), registered);
        Assert.Contains(typeof(McpCallAudit), registered);

        using var db = CreateSqliteWithAllRegisteredEntities();
        var now = DateTime.Now;

        var store = new StoreInstance
        {
            ShopId = "wx_unit_1",
            ShopName = "测试门店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wx_test_app_001",
            AppSecretCipher = ApiKeyProtector.Protect("unit-secret-val", "unit-master"),
            DailyListingLimit = 30,
            DsrScore = 4.85m,
            SettingsJson = """{"markup":1.5,"freightTemplateId":"ft_01"}""",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Insertable(store).ExecuteCommand();

        var loadedStore = db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_unit_1");
        Assert.NotNull(loadedStore);
        Assert.Equal("""{"markup":1.5,"freightTemplateId":"ft_01"}""", loadedStore.SettingsJson);
        using var settingsDoc = JsonDocument.Parse(loadedStore.SettingsJson);
        Assert.Equal(JsonValueKind.Object, settingsDoc.RootElement.ValueKind);
        Assert.Equal(1.5, settingsDoc.RootElement.GetProperty("markup").GetDouble());

        var candidate = new SelectionCandidate
        {
            TaskId = "T-20261129-01",
            SourceServer = "mcp-douyin-compass",
            ProductId = "p-1001",
            Title = "宠物保暖棉服",
            TitleNorm = "宠物保暖棉服",
            PriceMinCents = 1990,
            PriceSuggestedCents = 2990,
            PriceMaxCents = 3990,
            BestRank = 1,
            HitCount = 3,
            Status = "pending",
            AiReviewStatus = "passed",
            InfringeRiskLevel = "low",
            InfringeReason = "无明显品牌商标风险",
            SellingPointsJson = """["防风保暖","亲肤内里"]""",
            AiSummary = "高需求秋冬宠物服装，侵权风险低",
            AiReviewedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var candidateId = db.Insertable(candidate).ExecuteReturnBigIdentity();
        var loadedCandidate = db.Queryable<SelectionCandidate>().InSingle(candidateId);
        Assert.Equal("passed", loadedCandidate.AiReviewStatus);
        Assert.Equal("low", loadedCandidate.InfringeRiskLevel);
        Assert.Equal("高需求秋冬宠物服装，侵权风险低", loadedCandidate.AiSummary);
    }

    [Fact]
    public async Task GetCandidateDetailAsync_SurfacesAllSixAiReviewFieldsAndSellingPoints()
    {
        using var db = CreateSqliteWithAllRegisteredEntities();
        var now = DateTime.Now;
        var candidateId = db.Insertable(new SelectionCandidate
        {
            TaskId = "T-20261129-02",
            SourceServer = "mcp-douyin-compass",
            ProductId = "p-2002",
            Title = "宠物反光牵引胸背带",
            TitleNorm = "宠物反光牵引胸背带",
            PriceMinCents = 1500,
            PriceSuggestedCents = 2500,
            PriceMaxCents = 3500,
            BestRank = 2,
            HitCount = 2,
            Status = "shortlisted",
            AiReviewStatus = "flagged",
            InfringeRiskLevel = "medium",
            InfringeReason = "注意避免近似专利外观描述",
            SellingPointsJson = """["夜间反光","透气网面","防爆冲"]""",
            AiSummary = "卖点明确，需核查外观图",
            AiReviewedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteReturnBigIdentity();

        var result = await SourcingWorkbenchEndpoints.GetCandidateDetailAsync(
            candidateId, db, new DefaultHttpContext(), CancellationToken.None);

        var (status, doc) = await ExecuteResultAsync(result);
        Assert.Equal(200, status);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());

        var cand = doc.RootElement.GetProperty("data").GetProperty("candidate");
        Assert.Equal("flagged", cand.GetProperty("aiReviewStatus").GetString());
        Assert.Equal("medium", cand.GetProperty("infringeRiskLevel").GetString());
        Assert.Equal("注意避免近似专利外观描述", cand.GetProperty("infringeReason").GetString());
        Assert.Equal("[\"夜间反光\",\"透气网面\",\"防爆冲\"]", cand.GetProperty("sellingPointsJson").GetString());
        Assert.Equal("卖点明确，需核查外观图", cand.GetProperty("aiSummary").GetString());
        Assert.Equal(JsonValueKind.String, cand.GetProperty("aiReviewedAt").ValueKind);

        var points = cand.GetProperty("sellingPoints").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(["夜间反光", "透气网面", "防爆冲"], points);
    }

    [Fact]
    public void ApiKeyProtector_And_StoreCredentialResolver_RoundTripAndEncodeBase64Url()
    {
        const string masterKey = "unit-test-master-key";
        const string plainSecret = "unit_secret_32chars_abcdef123456";

        var cipher = ApiKeyProtector.Protect(plainSecret, masterKey);
        Assert.Equal(plainSecret, ApiKeyProtector.Unprotect(cipher, masterKey));
        Assert.Null(ApiKeyProtector.Unprotect(cipher, "wrong-master-key"));
        Assert.Equal("wx_t****5678", ApiKeyProtector.Hint("wx_test_12345678"));
        Assert.Equal("****", ApiKeyProtector.Hint("short"));

        using var db = CreateSqliteWithAllRegisteredEntities();
        var resolver = new StoreCredentialResolver(
            db,
            BuildConfig(new Dictionary<string, string?> { ["Security:MasterKey"] = masterKey }),
            LoggerFactoryHolder.Create<StoreCredentialResolver>());

        var now = DateTime.Now;
        db.Insertable(new StoreInstance
        {
            ShopId = "wx_other",
            ShopName = "其他店铺",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wx_other_1234",
            AppSecretCipher = resolver.EncryptAppSecret("other_secret"),
            DailyListingLimit = 30,
            DsrScore = 4.80m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommand();

        db.Insertable(new StoreInstance
        {
            ShopId = "wx_jjlp",
            ShopName = "简居良品店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wx_jjlp_123456",
            AppSecretCipher = resolver.EncryptAppSecret(plainSecret),
            DailyListingLimit = 30,
            DsrScore = 4.80m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommand();

        var defaultStore = resolver.ResolveStore();
        Assert.NotNull(defaultStore);
        Assert.Equal("简居良品店", defaultStore!.ShopName);

        var args = JsonSerializer.SerializeToElement(new { page = 1 });
        var ctx = new Wizstar.Agents.Tools.ToolContext("publisher", "t-1", "c-1", false);
        Assert.Null(resolver.TryResolveShopCredential("mcp-1688", args, ctx));

        var encoded = resolver.TryResolveShopCredential("mcp-weixin-shop", args, ctx);
        Assert.False(string.IsNullOrWhiteSpace(encoded));

        var decodedJson = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(encoded!));
        using var payload = JsonDocument.Parse(decodedJson);
        Assert.Equal("wx_jjlp_123456", payload.RootElement.GetProperty("appId").GetString());
        Assert.Equal(plainSecret, payload.RootElement.GetProperty("appSecret").GetString());
        Assert.Equal("wx_jjlp", payload.RootElement.GetProperty("shopId").GetString());

        // 指定 shopId 时切换到对应店铺
        var overrideArgs = JsonSerializer.SerializeToElement(new { shopId = "wx_other" });
        var otherEncoded = resolver.TryResolveShopCredential("mcp-weixin-shop", overrideArgs, ctx);
        var otherJson = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(otherEncoded!));
        Assert.Contains("wx_other_1234", otherJson);
        Assert.Contains("other_secret", otherJson);
    }

    [Fact]
    public void EnsureSeedFromFile_IsIdempotent_AndPreservesExistingUserEdits()
    {
        var seedFile = NewTempPath("apikey-seed", ".txt");
        File.WriteAllText(seedFile, "店铺名称：简居良品店\nAppID：wx_dummy_seed_001\nAppSecret：dummy_seed_secret_987654321\n", Encoding.UTF8);

        using var db = CreateSqliteWithAllRegisteredEntities();
        var resolver = new StoreCredentialResolver(
            db,
            BuildConfig(new Dictionary<string, string?>
            {
                ["Security:MasterKey"] = "seed-test-key",
                ["StoreSeed:ApiKeyFilePath"] = seedFile,
            }),
            LoggerFactoryHolder.Create<StoreCredentialResolver>());

        Assert.True(resolver.EnsureSeedFromFile());
        var first = db.Queryable<StoreInstance>().First(s => s.ShopName == "简居良品店");
        Assert.NotNull(first);
        Assert.Equal("wx_jjlp", first.ShopId);
        Assert.Equal("weixin_shop", first.Platform);
        Assert.Equal("valid", first.AuthStatus);
        Assert.Equal("wx_dummy_seed_001", first.AppId);
        Assert.Equal("dummy_seed_secret_987654321", resolver.DecryptAppSecret(first));

        // 模拟用户修改每日上限后再次启动：不得重复建行或覆盖用户修改
        db.Updateable<StoreInstance>()
            .SetColumns(s => s.DailyListingLimit == 88)
            .Where(s => s.Id == first.Id)
            .ExecuteCommand();

        Assert.False(resolver.EnsureSeedFromFile());
        var all = db.Queryable<StoreInstance>().ToList();
        Assert.Single(all);
        Assert.Equal(88, all[0].DailyListingLimit);
    }

    [Fact]
    public async Task StoreEndpoints_CrudAndVerify_WorkEndToEnd_WithoutExposingSecrets()
    {
        using var fakeServer = new FakeMcpServer();
        fakeServer.Start();
        fakeServer.CustomToolCallResponseJson = """{"success":true,"data":{"items":[],"total":7,"page":1,"pageSize":1},"traceId":"v-1","replayed":false}""";

        var mcpConfigPath = NewTempPath("mcp-services-store", ".json");
        File.WriteAllText(mcpConfigPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-weixin-shop"] = new
                {
                    name = "微信小店测试",
                    transport = "http",
                    autoStart = true,
                    authType = "none",
                    url = fakeServer.BaseUrl,
                }
            }
        }));

        using var db = CreateSqliteWithAllRegisteredEntities();
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Security:MasterKey"] = "crud-test-key",
            ["Mcp:ConfigPath"] = mcpConfigPath,
        });
        var resolver = new StoreCredentialResolver(db, config, LoggerFactoryHolder.Create<StoreCredentialResolver>());
        var httpFactory = new SimpleHttpClientFactory();
        var catalog = new McpCatalog(config, httpFactory, LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        var mcpTools = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>(), resolver);

        // 1. Create
        var createRes = await StoreEndpoints.CreateShopAsync(
            new UpsertStoreRequest(
                "wx_crud_1",
                "简居测试店",
                "weixin_shop",
                "wx_app_1234567890",
                "super_secret_do_not_leak",
                "env-01",
                50,
                4.90m,
                JsonSerializer.SerializeToElement(new { markup = 1.6 })),
            db, resolver, new DefaultHttpContext());
        var (createStatus, createDoc) = await ExecuteResultAsync(createRes);
        Assert.Equal(200, createStatus);
        var createJson = createDoc.RootElement.GetRawText();
        Assert.DoesNotContain("super_secret_do_not_leak", createJson);
        Assert.DoesNotContain("appSecretCipher", createJson, StringComparison.OrdinalIgnoreCase);

        // 2. List (preserves legacy + M3 fields, masks AppId)
        var listRes = await StoreEndpoints.ListShopsAsync(db, new DefaultHttpContext());
        var (listStatus, listDoc) = await ExecuteResultAsync(listRes);
        Assert.Equal(200, listStatus);
        var listJson = listDoc.RootElement.GetRawText();
        Assert.DoesNotContain("super_secret_do_not_leak", listJson);
        var row = listDoc.RootElement.GetProperty("data").GetProperty("rows")[0];
        Assert.Equal("wx_crud_1", row.GetProperty("id").GetString());
        Assert.Equal("wx_crud_1", row.GetProperty("shopId").GetString());
        Assert.Equal("简居测试店", row.GetProperty("name").GetString());
        Assert.Equal("微信小店", row.GetProperty("platform").GetString());
        Assert.Equal("weixin_shop", row.GetProperty("rawPlatform").GetString());
        Assert.Equal("wx_a****7890", row.GetProperty("appIdMasked").GetString());
        Assert.True(row.GetProperty("hasAppSecret").GetBoolean());
        Assert.Equal(1.6, row.GetProperty("settings").GetProperty("markup").GetDouble());

        // 3. Update without appSecret preserves existing encrypted cipher
        var updateRes = await StoreEndpoints.UpdateShopAsync(
            "wx_crud_1",
            new UpsertStoreRequest(null, "简居测试店-改", null, null, null, null, 80, null, null),
            db, resolver, new DefaultHttpContext());
        var (updateStatus, _) = await ExecuteResultAsync(updateRes);
        Assert.Equal(200, updateStatus);
        var updatedStore = db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_crud_1");
        Assert.Equal("简居测试店-改", updatedStore.ShopName);
        Assert.Equal(80, updatedStore.DailyListingLimit);
        Assert.Equal("super_secret_do_not_leak", resolver.DecryptAppSecret(updatedStore));

        // 4. Verify (success) -> sends X-Shop-Credential on tools/call, updates LastSyncAt & AuthStatus=valid
        var verifyRes = await StoreEndpoints.VerifyShopAsync(
            "wx_crud_1", db, resolver, catalog, reconciler, mcpTools, new DefaultHttpContext());
        var (verifyStatus, verifyDoc) = await ExecuteResultAsync(verifyRes);
        Assert.Equal(200, verifyStatus);
        Assert.True(verifyDoc.RootElement.GetProperty("data").GetProperty("verified").GetBoolean());
        Assert.Equal(7, verifyDoc.RootElement.GetProperty("data").GetProperty("totalOnlineProducts").GetInt32());

        var toolCallCap = fakeServer.CapturedShopCredentials.Last(x => x.EndpointOrMethod == "tools/call");
        Assert.False(string.IsNullOrWhiteSpace(toolCallCap.ShopCredential));
        var decodedCred = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(toolCallCap.ShopCredential!));
        Assert.Contains("super_secret_do_not_leak", decodedCred);
        Assert.DoesNotContain("super_secret_do_not_leak", fakeServer.LastToolCallArgumentsJson ?? string.Empty);

        var verifiedStore = db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_crud_1");
        Assert.Equal("valid", verifiedStore.AuthStatus);
        Assert.NotNull(verifiedStore.LastSyncAt);

        // 5. Verify (WeChat 40013 credential error) -> updates AuthStatus=expired and returns 502
        fakeServer.CustomToolCallErrorJson = """{"success":false,"error":{"code":"43011","message":"AppID / AppSecret 不合法","hint":"请核对密钥","details":{"errcode":40013,"errmsg":"invalid appid"}}}""";
        var failVerifyRes = await StoreEndpoints.VerifyShopAsync(
            "wx_crud_1", db, resolver, catalog, reconciler, mcpTools, new DefaultHttpContext());
        var (failStatus, failDoc) = await ExecuteResultAsync(failVerifyRes);
        Assert.Equal(502, failStatus);
        Assert.False(failDoc.RootElement.GetProperty("success").GetBoolean());
        var expiredStore = db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_crud_1");
        Assert.Equal("expired", expiredStore.AuthStatus);

        // 6. Delete
        var delRes = await StoreEndpoints.DeleteShopAsync("wx_crud_1", db, new DefaultHttpContext());
        var (delStatus, _) = await ExecuteResultAsync(delRes);
        Assert.Equal(200, delStatus);
        Assert.Null(db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_crud_1"));
    }

    [Fact]
    public async Task VerifyShopAsync_DoesNotThrowOrFlipExpired_OnNumericJsonRpcErrorsAndMcpBadSignature41001()
    {
        using var fakeServer = new FakeMcpServer();
        fakeServer.Start();

        var mcpConfigPath = NewTempPath("mcp-services-hmac401", ".json");
        File.WriteAllText(mcpConfigPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["mcp-weixin-shop"] = new
                {
                    name = "微信小店测试",
                    transport = "http",
                    autoStart = true,
                    authType = "none",
                    url = fakeServer.BaseUrl,
                }
            }
        }));

        using var db = CreateSqliteWithAllRegisteredEntities();
        var config = BuildConfig(new Dictionary<string, string?>
        {
            ["Security:MasterKey"] = "hmac401-test-key",
            ["Mcp:ConfigPath"] = mcpConfigPath,
        });
        var resolver = new StoreCredentialResolver(db, config, LoggerFactoryHolder.Create<StoreCredentialResolver>());
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        var reconciler = new McpReconciler(catalog, LoggerFactoryHolder.Create<McpReconciler>());
        var mcpTools = new McpToolProvider(catalog, LoggerFactoryHolder.Create<McpToolProvider>(), resolver);

        var now = DateTime.Now;
        db.Insertable(new StoreInstance
        {
            ShopId = "wx_hmac_test",
            ShopName = "验签测试店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wx_app_hmac_1234",
            AppSecretCipher = resolver.EncryptAppSecret("secret_hmac_val"),
            DailyListingLimit = 30,
            DsrScore = 4.80m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommand();

        // 1. HTTP 401 with exact mcp-weixin-shop HMAC BAD_SIGNATURE payload (numeric error.code = -32001 & contractCode = "41001")
        fakeServer.CustomToolCallHttpStatusCode = 401;
        fakeServer.CustomToolCallRawHttpBody =
            """{"jsonrpc":"2.0","id":null,"error":{"code":-32001,"message":"[41001] 签名不匹配","data":{"contractCode":"41001","retryable":false,"hint":"check hmac"}}}""";

        var res401 = await StoreEndpoints.VerifyShopAsync(
            "wx_hmac_test", db, resolver, catalog, reconciler, mcpTools, new DefaultHttpContext());
        var (status401, doc401) = await ExecuteResultAsync(res401);
        Assert.Equal(502, status401);
        Assert.False(doc401.RootElement.GetProperty("success").GetBoolean());
        var msg401 = doc401.RootElement.GetProperty("error").GetProperty("message").GetString();
        Assert.Contains("[41001] 签名不匹配", msg401);
        Assert.Contains("check hmac", msg401);
        Assert.Equal("valid", db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_hmac_test").AuthStatus);

        // 2. HTTP 400 with numeric JSON-RPC -32602 & "appId" in message -> no crash, preserves "valid"
        fakeServer.CustomToolCallHttpStatusCode = 400;
        fakeServer.CustomToolCallRawHttpBody =
            """{"jsonrpc":"2.0","id":null,"error":{"code":-32602,"message":"X-Shop-Credential 缺少 appId"}}""";

        var res400 = await StoreEndpoints.VerifyShopAsync(
            "wx_hmac_test", db, resolver, catalog, reconciler, mcpTools, new DefaultHttpContext());
        var (status400, _) = await ExecuteResultAsync(res400);
        Assert.Equal(502, status400);
        Assert.Equal("valid", db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_hmac_test").AuthStatus);

        // 3. Truncated HTTP 401 HMAC payload (>200 chars -> JsonException fallback) -> still preserves "valid"
        fakeServer.CustomToolCallHttpStatusCode = 401;
        fakeServer.CustomToolCallRawHttpBody =
            """{"jsonrpc":"2.0","id":null,"error":{"code":-32001,"message":"[41001] 签名不匹配","data":{"contractCode":"41001","retryable":false,"hint":"long-hint-padding-"""
            + new string('x', 150)
            + "\"}}}";

        var resTruncated = await StoreEndpoints.VerifyShopAsync(
            "wx_hmac_test", db, resolver, catalog, reconciler, mcpTools, new DefaultHttpContext());
        var (statusTruncated, _) = await ExecuteResultAsync(resTruncated);
        Assert.Equal(502, statusTruncated);
        Assert.Equal("valid", db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_hmac_test").AuthStatus);

        // 4. Genuine WeChat errcode 41001 wrapped under error.code = "43011" -> DOES flip AuthStatus to "expired"
        fakeServer.CustomToolCallHttpStatusCode = null;
        fakeServer.CustomToolCallRawHttpBody = null;
        fakeServer.CustomToolCallErrorJson =
            """{"success":false,"error":{"code":"43011","message":"access_token 无效或已过期","hint":"检查 AppSecret","details":{"errcode":41001,"errmsg":"invalid credential"}}}""";

        var resWx41001 = await StoreEndpoints.VerifyShopAsync(
            "wx_hmac_test", db, resolver, catalog, reconciler, mcpTools, new DefaultHttpContext());
        var (statusWx41001, _) = await ExecuteResultAsync(resWx41001);
        Assert.Equal(502, statusWx41001);
        Assert.Equal("expired", db.Queryable<StoreInstance>().First(s => s.ShopId == "wx_hmac_test").AuthStatus);
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
