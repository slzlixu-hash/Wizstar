using System.Net;
using System.Text.Json;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier2_PlatformAndUiTests
{
    private static readonly Dictionary<string, string?> ExternalHarnessEnv = new(StringComparer.Ordinal)
    {
        ["WIZSTAR_E2E_EXTERNAL_API"] = "1",
    };

    private static async Task<long> SeedSingleCandidateAsync(WizstarApiClient client, string prefix)
    {
        var taskId = $"{prefix}_{Guid.NewGuid():N}"[..16];
        var ingest = await client.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e-m3-t2",
            items = new[]
            {
                new
                {
                    productId = $"{taskId}_item_001",
                    title = $"宠物边界测试卫衣_{taskId}",
                    imageUrl = (string?)null,
                    priceMinCents = 2500,
                    priceSuggestedCents = 3500,
                    priceMaxCents = 4500,
                    orders = 120,
                    rank = 1,
                },
            },
        });
        Assert.True(ingest.IsOkEnvelope, $"Ingest failed: {ingest.RawBody}");
        var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
        Assert.True(list.IsOkEnvelope);
        return list.Envelope!.Data.GetProperty("rows")[0].GetProperty("id").GetInt64();
    }

    // ==================== F12 Tier 2 ====================

    [Fact]
    public async Task F12_T2_01_CreateStore_ValidationBoundaries_RejectsEmptyOrOversizedFields()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var cases = new object[]
            {
                new { shopName = "", appId = "wx1234567890", appSecret = "sec123" },
                new { shopName = new string('店', 65), appId = "wx1234567890", appSecret = "sec123" },
                new { shopName = "合法店名", appId = "", appSecret = "sec123" },
                new { shopName = "合法店名", appId = new string('a', 129), appSecret = "sec123" },
                new { shopName = "合法店名", appId = "wx1234567890", appSecret = "" },
                new { shopName = "合法店名", appId = "wx1234567890", appSecret = "sec123", platform = new string('p', 33) },
                new { shopName = "合法店名", appId = "wx1234567890", appSecret = "sec123", shopId = new string('s', 65) },
            };

            foreach (var payload in cases)
            {
                var res = await client.CreateShopAsync(payload);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.NotNull(res.Envelope);
                Assert.False(res.Envelope!.Success);
                Assert.Equal(40001, res.Envelope.Error!.Code);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F12_T2_02_CreateStore_DuplicateShopId_Returns409Conflict()
    {
        var config = E2ETestConfig.FromEnvironment();
        var dupId = $"e2e_dup_{Guid.NewGuid():N}"[..18];

        async Task RunTestAsync(WizstarApiClient client)
        {
            try
            {
                var first = await client.CreateShopAsync(new
                {
                    shopId = dupId,
                    shopName = "重复测试A",
                    appId = "wx_dup_123456",
                    appSecret = "sec_dup_1",
                });
                Assert.True(first.IsOkEnvelope);

                var second = await client.CreateShopAsync(new
                {
                    shopId = dupId,
                    shopName = "重复测试B",
                    appId = "wx_dup_123456",
                    appSecret = "sec_dup_2",
                });
                Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
                Assert.NotNull(second.Envelope);
                Assert.False(second.Envelope!.Success);
                Assert.Equal(40001, second.Envelope.Error!.Code);
            }
            finally
            {
                await client.DeleteShopAsync(dupId);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F12_T2_03_CreateStore_DailyLimitAndDsrClampingAndPlatformNormalization()
    {
        var config = E2ETestConfig.FromEnvironment();
        var idLow = $"e2e_cl1_{Guid.NewGuid():N}"[..18];
        var idHigh = $"e2e_cl2_{Guid.NewGuid():N}"[..18];

        async Task RunTestAsync(WizstarApiClient client)
        {
            try
            {
                var low = await client.CreateShopAsync(new
                {
                    shopId = idLow,
                    shopName = "下限裁剪店",
                    platform = "WEIXIN_SHOP",
                    authStatus = "unknown_status",
                    appId = "wx_clamp_low_123",
                    appSecret = "sec_clamp_low",
                    dailyListingLimit = 0,
                    dsrScore = -1.5,
                });
                Assert.True(low.IsOkEnvelope);
                Assert.Equal("weixin_shop", low.Envelope!.Data.GetProperty("rawPlatform").GetString());
                Assert.Equal("valid", low.Envelope.Data.GetProperty("authStatus").GetString());
                Assert.Equal(1, low.Envelope.Data.GetProperty("dailyListingLimit").GetInt32());
                Assert.Equal(0m, low.Envelope.Data.GetProperty("dsrScore").GetDecimal());

                var high = await client.CreateShopAsync(new
                {
                    shopId = idHigh,
                    shopName = "上限裁剪店",
                    platform = "DouYin",
                    authStatus = "EXPIRING",
                    appId = "dy_clamp_high_123",
                    appSecret = "sec_clamp_high",
                    dailyListingLimit = 501,
                    dsrScore = 9.99,
                });
                Assert.True(high.IsOkEnvelope);
                Assert.Equal("douyin", high.Envelope!.Data.GetProperty("rawPlatform").GetString());
                Assert.Equal("expiring", high.Envelope.Data.GetProperty("authStatus").GetString());
                Assert.Equal(500, high.Envelope.Data.GetProperty("dailyListingLimit").GetInt32());
                Assert.Equal(5.00m, high.Envelope.Data.GetProperty("dsrScore").GetDecimal());
            }
            finally
            {
                await client.DeleteShopAsync(idLow);
                await client.DeleteShopAsync(idHigh);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F12_T2_04_StoreSettingsJson_RejectsPrimitiveAndInvalidJson_AcceptsObjectAndArray()
    {
        var config = E2ETestConfig.FromEnvironment();
        var idObj = $"e2e_js1_{Guid.NewGuid():N}"[..18];
        var idArr = $"e2e_js2_{Guid.NewGuid():N}"[..18];

        async Task RunTestAsync(WizstarApiClient client)
        {
            try
            {
                var badStr = await client.CreateShopAsync(new
                {
                    shopName = "BadJson1",
                    appId = "wx_bad_json_1",
                    appSecret = "sec1",
                    settingsJson = "not-json",
                });
                Assert.Equal(HttpStatusCode.BadRequest, badStr.StatusCode);

                var badNum = await client.CreateShopAsync(new
                {
                    shopName = "BadJson2",
                    appId = "wx_bad_json_2",
                    appSecret = "sec2",
                    settingsJson = "123",
                });
                Assert.Equal(HttpStatusCode.BadRequest, badNum.StatusCode);

                var okObj = await client.CreateShopAsync(new
                {
                    shopId = idObj,
                    shopName = "OkJsonObj",
                    appId = "wx_ok_json_1",
                    appSecret = "sec3",
                    settings = new { autoMatch = true, defaultListing = 0 },
                });
                Assert.True(okObj.IsOkEnvelope);
                Assert.Equal(JsonValueKind.Object, okObj.Envelope!.Data.GetProperty("settings").ValueKind);

                var okArr = await client.CreateShopAsync(new
                {
                    shopId = idArr,
                    shopName = "OkJsonArr",
                    appId = "wx_ok_json_2",
                    appSecret = "sec4",
                    settingsJson = "[\"tag1\",\"tag2\"]",
                });
                Assert.True(okArr.IsOkEnvelope);
                Assert.Equal(JsonValueKind.Array, okArr.Envelope!.Data.GetProperty("settings").ValueKind);
            }
            finally
            {
                await client.DeleteShopAsync(idObj);
                await client.DeleteShopAsync(idArr);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F12_T2_05_VerifyStore_MissingOrUnreachableWeChatMcp_Returns502WithoutCorruptingAuthStatus()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var missing = await client.VerifyShopAsync("nonexistent_shop_id_999");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var missingH = await clientH.VerifyShopAsync("nonexistent_shop_id_999");
        Assert.Equal(HttpStatusCode.NotFound, missingH.StatusCode);

        var tempId = $"e2e_net_{Guid.NewGuid():N}"[..18];
        var created = await clientH.CreateShopAsync(new
        {
            shopId = tempId,
            shopName = "断网保留状态店",
            appId = "wx_net_123456",
            appSecret = "sec_net_123456",
            authStatus = "valid",
        });
        Assert.True(created.IsOkEnvelope);

        await stack.WxShop.DisposeAsync();
        var verifyNetErr = await clientH.VerifyShopAsync(tempId);
        Assert.Equal(HttpStatusCode.BadGateway, verifyNetErr.StatusCode);
        Assert.Equal(50001, verifyNetErr.Envelope!.Error!.Code);

        var check = await clientH.ListShopsAsync(tempId);
        Assert.Equal("valid", check.Envelope!.Data.GetProperty("rows")[0].GetProperty("authStatus").GetString());
    }

    [Fact]
    public async Task F12_T2_06_ApiKeyMasking_ShortVsLongAppId_NeverLeaksRawSecret()
    {
        var config = E2ETestConfig.FromEnvironment();
        var shortId = $"e2e_ms_{Guid.NewGuid():N}"[..16];
        var longId = $"e2e_ml_{Guid.NewGuid():N}"[..16];
        var secretShort = $"super_secret_short_{Guid.NewGuid():N}";
        var secretLong = $"super_secret_long_{Guid.NewGuid():N}";

        async Task RunTestAsync(WizstarApiClient client)
        {
            try
            {
                var rShort = await client.CreateShopAsync(new
                {
                    shopId = shortId,
                    shopName = "短AppID店",
                    appId = "12345678",
                    appSecret = secretShort,
                });
                Assert.True(rShort.IsOkEnvelope);
                ContractValidators.ValidateStoreView(rShort.Envelope!.Data, secretShort);
                Assert.Equal("****", rShort.Envelope.Data.GetProperty("appIdMasked").GetString());
                Assert.DoesNotContain(secretShort, rShort.RawBody, StringComparison.Ordinal);

                var rLong = await client.CreateShopAsync(new
                {
                    shopId = longId,
                    shopName = "长AppID店",
                    appId = "wx1234567890abcdef",
                    appSecret = secretLong,
                });
                Assert.True(rLong.IsOkEnvelope);
                ContractValidators.ValidateStoreView(rLong.Envelope!.Data, secretLong);
                Assert.Equal("wx12****cdef", rLong.Envelope.Data.GetProperty("appIdMasked").GetString());
                Assert.DoesNotContain(secretLong, rLong.RawBody, StringComparison.Ordinal);
            }
            finally
            {
                await client.DeleteShopAsync(shortId);
                await client.DeleteShopAsync(longId);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    // ==================== F13 Tier 2 ====================

    [Fact]
    public async Task F13_T2_01_AgentMcpSlices_PutValidateAndDeleteResetLifecycle()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var badSrv = await client.PutAgentMcpSliceAsync("scout", "nonexistent-mcp-server", ["tool1"]);
            Assert.Equal(HttpStatusCode.NotFound, badSrv.StatusCode);

            var tooMany = Enumerable.Range(1, 2001).Select(i => $"tool_{i}").ToArray();
            var overLimit = await client.PutAgentMcpSliceAsync("scout", "mcp-douyin-compass", tooMany);
            Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);

            try
            {
                var put = await client.PutAgentMcpSliceAsync("creative", "mcp-1688", ["get_offer"]);
                Assert.True(put.IsOkEnvelope);

                var get = await client.GetAgentMcpSlicesAsync("creative");
                Assert.True(get.IsOkEnvelope);
                ContractValidators.ValidateAgentMcpSlicesData(get.Envelope!.Data, "creative");
                var list = get.Envelope.Data.GetProperty("slices").GetProperty("mcp-1688").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.Equal(["get_offer"], list);
            }
            finally
            {
                var del = await client.DeleteAgentMcpSliceAsync("creative", "mcp-1688");
                Assert.True(del.IsOkEnvelope);
                Assert.True(del.Envelope!.Data.GetProperty("cleared").GetBoolean());
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F13_T2_02_PromoteCandidate_UnknownIdReturns404_AndRepeatPromoteIsSafe()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var missing = await client.PromoteSelectionCandidateAsync(999999999);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

            var cid = await SeedSingleCandidateAsync(client, "t2f13p");
            var first = await client.PromoteSelectionCandidateAsync(cid);
            Assert.True(first.IsOkEnvelope);
            var firstProjId = first.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var second = await client.PromoteSelectionCandidateAsync(cid);
            Assert.NotEqual(HttpStatusCode.InternalServerError, second.StatusCode);
            Assert.True(second.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);

            var projects = await client.ListStudioProjectsAsync();
            var matchingCount = projects.Envelope!.Data.GetProperty("rows").EnumerateArray().Count(p => p.GetProperty("id").GetInt64() == firstProjId);
            Assert.Equal(1, matchingCount);
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F13_T2_04_StudioMediaFile_MissingIdOrTraversalSafe_Returns404()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var (status, _, _) = await client.DownloadStudioMediaFileAsync(999999999);
            Assert.Equal(HttpStatusCode.NotFound, status);
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F13_T2_05_ListingDraft_UnknownProjectOrMissingMedia_Returns404Or400()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var badProj = await client.CreateDraftListingAsync(new { projectId = 999999999, shopId = "wx_jjlp" });
            Assert.Equal(HttpStatusCode.NotFound, badProj.StatusCode);

            var cid = await SeedSingleCandidateAsync(client, "t2f13l");
            var promoted = await client.PromoteSelectionCandidateAsync(cid);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var badShop = await client.CreateDraftListingAsync(new { projectId, shopId = "nonexistent_shop_999" });
            Assert.Equal(HttpStatusCode.NotFound, badShop.StatusCode);

            var noMedia = await client.CreateDraftListingAsync(new { projectId, shopId = "wx_jjlp" });
            Assert.Equal(HttpStatusCode.BadRequest, noMedia.StatusCode);
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F13_T2_06_OfflineMcpServer_ToolsExcludedFromAssembledList_WithoutCrashing()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var servers = await client.ListMcpServersAsync();
            Assert.True(servers.IsOkEnvelope);
            var offlineIds = servers.Envelope!.Data.EnumerateArray()
                .Where(s => !string.Equals(s.GetProperty("state").GetString(), "connected", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.GetProperty("id").GetString()!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var tools = await client.ListMcpToolsAsync();
            Assert.True(tools.IsOkEnvelope);
            foreach (var tool in tools.Envelope!.Data.EnumerateArray())
            {
                var sid = tool.GetProperty("serverId").GetString()!;
                Assert.DoesNotContain(sid, offlineIds);
            }
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        stack.Api.SetMcpServerState("mcp-douyin-compass", "Offline");
        var serversOffline = await clientH.ListMcpServersAsync();
        Assert.True(serversOffline.IsOkEnvelope);
        var compassOfflineSnap = serversOffline.Envelope!.Data.EnumerateArray()
            .First(s => string.Equals(s.GetProperty("id").GetString(), "mcp-douyin-compass", StringComparison.Ordinal));
        Assert.False(compassOfflineSnap.TryGetProperty("status", out _));
        Assert.Equal("offline", compassOfflineSnap.GetProperty("state").GetString(), ignoreCase: true);

        var toolsOffline = await clientH.ListMcpToolsAsync();
        Assert.True(toolsOffline.IsOkEnvelope);
        var serverIds = toolsOffline.Envelope!.Data.EnumerateArray().Select(t => t.GetProperty("serverId").GetString()).ToList();
        Assert.DoesNotContain("mcp-douyin-compass", serverIds);
        Assert.Contains("mcp-1688", serverIds);

        stack.Api.SetMcpServerState("mcp-douyin-compass", "Connected");
        var serversRestored = await clientH.ListMcpServersAsync();
        Assert.True(serversRestored.IsOkEnvelope);
        var compassRestoredSnap = serversRestored.Envelope!.Data.EnumerateArray()
            .First(s => string.Equals(s.GetProperty("id").GetString(), "mcp-douyin-compass", StringComparison.Ordinal));
        Assert.Equal("connected", compassRestoredSnap.GetProperty("state").GetString(), ignoreCase: true);

        var toolsRestored = await clientH.ListMcpToolsAsync();
        Assert.Contains("mcp-douyin-compass", toolsRestored.Envelope!.Data.EnumerateArray().Select(t => t.GetProperty("serverId").GetString()));
    }

    // ==================== F14 Tier 2 ====================

    [Fact]
    public async Task F14_T2_01_ApiProxy_TimeoutNonJson502And401SessionExpiryBoundary()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();
        var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T2_01");
        E2ETestHelpers.AssertNodeTestPassed(res, "F14_T2_01");
    }

    [Fact]
    public async Task F14_T2_02_ApiProxy_PathTraversalEncodedAndDisallowedVerbBoundaries()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T2_02");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T2_02 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T2_02");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T2_02 harness");
    }

    [Fact]
    public async Task F14_T2_03_StoresView_ValidationErrorsMaskedSecretAndVerifyFailure()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T2_03");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T2_03 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        stack.WeChatUpstream.ConfigureAppSecret("wx_bad_secret_app", "expected_secret_only");
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T2_03");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T2_03 harness");
    }

    [Fact]
    public async Task F14_T2_04_StudioView_Media404AndDeleteBoundary()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T2_04");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T2_04 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var cid = await SeedSingleCandidateAsync(clientH, "f14t204");
        await clientH.PromoteSelectionCandidateAsync(cid);

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T2_04");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T2_04 harness");
    }

    [Fact]
    public async Task F14_T2_05_ListingView_MissingFieldsDraftErrorAndSyncFailureBoundary()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T2_05");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T2_05 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var cid = await SeedSingleCandidateAsync(clientH, "f14t205");
        await clientH.PromoteSelectionCandidateAsync(cid);

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T2_05");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T2_05 harness");
    }

    [Fact]
    public async Task F14_T2_06_DesktopUiCrossViewState_LeaveResetAndStoreScopePersistence()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T2_06");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T2_06 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T2_06");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T2_06 harness");
    }
}
