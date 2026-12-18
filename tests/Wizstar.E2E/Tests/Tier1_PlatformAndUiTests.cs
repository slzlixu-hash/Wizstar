using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier1_PlatformAndUiTests
{
    private static readonly Dictionary<string, string?> ExternalHarnessEnv = new(StringComparer.Ordinal)
    {
        ["WIZSTAR_E2E_EXTERNAL_API"] = "1",
    };

    private static string EnsureHarnessSeedKeyFile(E2ETestConfig config, out ApiKeyCredentials expectedCreds)
    {
        if (File.Exists(config.ApiKeyFilePath))
        {
            expectedCreds = config.ParseApiKeyFile();
            return config.ApiKeyFilePath;
        }

        throw new FileNotFoundException($"Required API key file not found at '{config.ApiKeyFilePath}'.");
    }

    private static async Task<long> SeedSingleCandidateAsync(WizstarApiClient client, string prefix)
    {
        var taskId = $"{prefix}_{Guid.NewGuid():N}"[..16];
        var ingest = await client.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e-m3-seed",
            items = new[]
            {
                new
                {
                    productId = $"{taskId}_item_001",
                    title = $"宠物冬季保暖加绒卫衣_{taskId}",
                    imageUrl = (string?)null,
                    priceMinCents = 2900,
                    priceSuggestedCents = 3900,
                    priceMaxCents = 4900,
                    orders = 320,
                    rank = 1,
                },
            },
        });
        Assert.True(ingest.IsOkEnvelope, $"Ingest failed ({ingest.StatusCode}): {ingest.RawBody}");

        var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
        Assert.True(list.IsOkEnvelope, $"ListSelectionCandidates failed: {list.RawBody}");
        return list.Envelope!.Data.GetProperty("rows")[0].GetProperty("id").GetInt64();
    }

    // ==================== F12: Store Management Backend & 微信 -> 简居良品店 ====================

    [Fact]
    public async Task F12_T1_01_SeededStore_JianJuLiangPin_IsPresentAndMasked()
    {
        var config = E2ETestConfig.FromEnvironment();
        var creds = config.ParseApiKeyFile();
        var expectedHint = ContractValidators.ComputeAppIdHint(creds.AppId);

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var res = await client.ListShopsAsync("简居良品店");
            Assert.True(res.IsOkEnvelope, $"ListShops failed ({res.StatusCode}): {res.RawBody}");
            ContractValidators.ValidateStoreListData(res.Envelope!.Data, creds.AppSecret);

            var rows = res.Envelope.Data.GetProperty("rows").EnumerateArray().ToList();
            var target = rows.FirstOrDefault(r => string.Equals(r.GetProperty("shopName").GetString(), creds.ShopName, StringComparison.Ordinal));
            Assert.NotEqual(JsonValueKind.Undefined, target.ValueKind);
            Assert.Equal("weixin_shop", target.GetProperty("rawPlatform").GetString());
            Assert.Equal(expectedHint, target.GetProperty("appIdMasked").GetString());
            Assert.True(target.GetProperty("hasAppSecret").GetBoolean());
            Assert.DoesNotContain(creds.AppSecret, res.RawBody, StringComparison.Ordinal);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var resH = await clientH.ListShopsAsync("简居良品店");
        Assert.True(resH.IsOkEnvelope, $"Harness ListShops failed: {resH.RawBody}");
        ContractValidators.ValidateStoreListData(resH.Envelope!.Data, creds.AppSecret);

        var rowH = resH.Envelope.Data.GetProperty("rows").EnumerateArray().First();
        Assert.Equal(creds.ShopName, rowH.GetProperty("shopName").GetString());
        Assert.Equal("weixin_shop", rowH.GetProperty("rawPlatform").GetString());
        Assert.Equal(expectedHint, rowH.GetProperty("appIdMasked").GetString());
        Assert.True(rowH.GetProperty("hasAppSecret").GetBoolean());
        Assert.DoesNotContain(creds.AppSecret, resH.RawBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F12_T1_02_StoreCrudLifecycle_CreateListUpdateDelete_RoundTrips()
    {
        var config = E2ETestConfig.FromEnvironment();
        var tempShopId = $"e2e_crud_{Guid.NewGuid():N}"[..18];
        var tempSecret = $"e2e_sec_{Guid.NewGuid():N}";

        async Task RunLifecycleAsync(WizstarApiClient client)
        {
            try
            {
                var created = await client.CreateShopAsync(new
                {
                    shopId = tempShopId,
                    shopName = "E2E测试店铺",
                    platform = "weixin_shop",
                    appId = "wx9988776655443322",
                    appSecret = tempSecret,
                    dailyListingLimit = 45,
                    dsrScore = 4.9,
                });
                Assert.True(created.IsOkEnvelope, $"CreateShop failed ({created.StatusCode}): {created.RawBody}");
                ContractValidators.ValidateStoreView(created.Envelope!.Data, tempSecret);
                Assert.Equal(tempShopId, created.Envelope.Data.GetProperty("shopId").GetString());
                Assert.Equal("wx99****3322", created.Envelope.Data.GetProperty("appIdMasked").GetString());

                var listed = await client.ListShopsAsync(tempShopId);
                Assert.True(listed.IsOkEnvelope);
                ContractValidators.ValidateStoreListData(listed.Envelope!.Data, tempSecret);
                Assert.Equal(1, listed.Envelope.Data.GetProperty("total").GetInt32());

                var updated = await client.UpdateShopAsync(tempShopId, new
                {
                    shopName = "E2E测试店铺已更新",
                    dailyListingLimit = 60,
                });
                Assert.True(updated.IsOkEnvelope, $"UpdateShop failed: {updated.RawBody}");
                ContractValidators.ValidateStoreView(updated.Envelope!.Data, tempSecret);
                Assert.Equal("E2E测试店铺已更新", updated.Envelope.Data.GetProperty("shopName").GetString());
                Assert.Equal(60, updated.Envelope.Data.GetProperty("dailyListingLimit").GetInt32());

                var deleted = await client.DeleteShopAsync(tempShopId);
                Assert.True(deleted.IsOkEnvelope, $"DeleteShop failed: {deleted.RawBody}");
                Assert.True(deleted.Envelope!.Data.GetProperty("deleted").GetBoolean());

                var afterDeleteUpdate = await client.UpdateShopAsync(tempShopId, new { shopName = "ghost" });
                Assert.Equal(HttpStatusCode.NotFound, afterDeleteUpdate.StatusCode);
            }
            finally
            {
                await client.DeleteShopAsync(tempShopId);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunLifecycleAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunLifecycleAsync(clientH);
    }

    [Fact]
    public async Task F12_T1_03_VerifyStore_ValidatesCredentialsViaWeChatMcpWithHeaderOnly()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var verify = await client.VerifyShopAsync("wx_jjlp");
            Assert.True(verify.IsOkEnvelope, $"Live VerifyShop failed ({verify.StatusCode}): {verify.RawBody}");
            ContractValidators.ValidateStoreVerifyData(verify.Envelope!.Data, "wx_jjlp");
            return;
        }

        var keyPath = EnsureHarnessSeedKeyFile(config, out var creds);
        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: keyPath);
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var verifyH = await clientH.VerifyShopAsync("wx_jjlp");
        Assert.True(verifyH.IsOkEnvelope, $"Harness VerifyShop failed ({verifyH.StatusCode}): {verifyH.RawBody}");
        ContractValidators.ValidateStoreVerifyData(verifyH.Envelope!.Data, "wx_jjlp");
        Assert.DoesNotContain(creds.AppSecret, verifyH.RawBody, StringComparison.Ordinal);

        // X-Shop-Credential must ONLY be sent on tools/call, NEVER on initialize or tools/list
        var calls = stack.WxShop.Calls;
        Assert.Contains(calls, c => c.RpcMethod == "initialize" && string.IsNullOrEmpty(c.ShopCredentialHeader));
        Assert.DoesNotContain(calls, c => c.RpcMethod == "tools/list" && !string.IsNullOrEmpty(c.ShopCredentialHeader));
        var toolCall = Assert.Single(calls, c => c.RpcMethod == "tools/call");
        Assert.False(string.IsNullOrWhiteSpace(toolCall.ShopCredentialHeader));
    }

    [Fact]
    public async Task F12_T1_04_UpdateStore_BlankAppSecretPreservesExistingEncryptedSecret()
    {
        var config = E2ETestConfig.FromEnvironment();
        var creds = config.ParseApiKeyFile();
        var tempShopId = $"e2e_keep_{Guid.NewGuid():N}"[..18];

        async Task RunTestAsync(WizstarApiClient client)
        {
            try
            {
                var created = await client.CreateShopAsync(new
                {
                    shopId = tempShopId,
                    shopName = "保留密钥测试店",
                    platform = "weixin_shop",
                    appId = creds.AppId,
                    appSecret = creds.AppSecret,
                });
                Assert.True(created.IsOkEnvelope);

                var updated = await client.UpdateShopAsync(tempShopId, new
                {
                    shopName = "保留密钥测试店V2",
                    appSecret = "",
                });
                Assert.True(updated.IsOkEnvelope);
                ContractValidators.ValidateStoreView(updated.Envelope!.Data, creds.AppSecret);
                Assert.True(updated.Envelope.Data.GetProperty("hasAppSecret").GetBoolean());

                var verify = await client.VerifyShopAsync(tempShopId);
                Assert.True(verify.IsOkEnvelope, $"Verify after blank secret update failed: {verify.RawBody}");
                ContractValidators.ValidateStoreVerifyData(verify.Envelope!.Data, tempShopId);
            }
            finally
            {
                await client.DeleteShopAsync(tempShopId);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task F12_T1_05_ListShops_KeywordFilterMatchesNameIdAndPlatform()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var matched = await client.ListShopsAsync("简居");
            Assert.True(matched.IsOkEnvelope);
            ContractValidators.ValidateStoreListData(matched.Envelope!.Data);
            Assert.True(matched.Envelope.Data.GetProperty("total").GetInt32() >= 1);

            var none = await client.ListShopsAsync("__nonexistent_store_xyz_999__");
            Assert.True(none.IsOkEnvelope);
            ContractValidators.ValidateStoreListData(none.Envelope!.Data);
            Assert.Equal(0, none.Envelope.Data.GetProperty("total").GetInt32());
            Assert.Equal(0, none.Envelope.Data.GetProperty("rows").GetArrayLength());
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
    public async Task F12_T1_06_VerifyStore_InvalidSecretMarksStoreExpiredAndReturns502()
    {
        var config = E2ETestConfig.FromEnvironment();
        var tempShopId = $"e2e_exp_{Guid.NewGuid():N}"[..18];
        var badAppId = "wx_invalid_test_appid_01";
        var badSecret = "wrong_secret_40125";

        async Task RunTestAsync(WizstarApiClient client)
        {
            try
            {
                var created = await client.CreateShopAsync(new
                {
                    shopId = tempShopId,
                    shopName = "失效密钥测试店",
                    platform = "weixin_shop",
                    appId = badAppId,
                    appSecret = badSecret,
                });
                Assert.True(created.IsOkEnvelope);

                var verify = await client.VerifyShopAsync(tempShopId);
                Assert.Equal(HttpStatusCode.BadGateway, verify.StatusCode);
                Assert.NotNull(verify.Envelope);
                Assert.False(verify.Envelope!.Success);
                Assert.Equal(43010, verify.Envelope.Error!.Code);

                var listed = await client.ListShopsAsync(tempShopId);
                Assert.True(listed.IsOkEnvelope);
                var row = listed.Envelope!.Data.GetProperty("rows")[0];
                Assert.Equal("expired", row.GetProperty("authStatus").GetString());
            }
            finally
            {
                await client.DeleteShopAsync(tempShopId);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        stack.WeChatUpstream.ConfigureAppSecret(badAppId, "expected_real_secret_only");
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    // ==================== F13: Studio & Listing Backend APIs + MCP/Agent Wiring ====================

    [Fact]
    public async Task F13_T1_01_McpServicesAndAgentPolicies_WireWeixinShop()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var servers = await client.ListMcpServersAsync();
            Assert.True(servers.IsOkEnvelope, $"ListMcpServers failed: {servers.RawBody}");
            var srvArr = servers.Envelope!.Data.EnumerateArray().ToList();
            Assert.DoesNotContain(srvArr, s => s.GetProperty("id").GetString() == "mcp-google-flow");
            var wx = srvArr.FirstOrDefault(s => s.GetProperty("id").GetString() == "mcp-weixin-shop");
            Assert.NotEqual(JsonValueKind.Undefined, wx.ValueKind);
            Assert.Equal("hmac", wx.GetProperty("authType").GetString());

            var creative = await client.GetAgentAsync("creative");
            Assert.True(creative.IsOkEnvelope);
            var creativeTools = creative.Envelope!.Data.GetProperty("allowedTools").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.DoesNotContain("mcp-google-flow.*", creativeTools);
            Assert.Contains("mcp-1688.get_offer", creativeTools);

            var publisher = await client.GetAgentAsync("publisher");
            Assert.True(publisher.IsOkEnvelope);
            var pubTools = publisher.Envelope!.Data.GetProperty("allowedTools").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("mcp-weixin-shop.*", pubTools);

            var pubSlices = await client.GetAgentMcpSlicesAsync("publisher");
            Assert.True(pubSlices.IsOkEnvelope);
            ContractValidators.ValidateAgentMcpSlicesData(pubSlices.Envelope!.Data, "publisher");
            var wxSliceTools = pubSlices.Envelope.Data.GetProperty("slices").GetProperty("mcp-weixin-shop").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(13, wxSliceTools.Count);
            Assert.Contains("shop.*", wxSliceTools);
            Assert.DoesNotContain(wxSliceTools, t => t != null && !string.Equals(t, "shop.*", StringComparison.Ordinal) && t.StartsWith("shop.", StringComparison.OrdinalIgnoreCase));

            var cmdSlices = await client.GetAgentMcpSlicesAsync("commander");
            Assert.True(cmdSlices.IsOkEnvelope);
            ContractValidators.ValidateAgentMcpSlicesData(cmdSlices.Envelope!.Data, "commander");
            foreach (var prop in cmdSlices.Envelope.Data.GetProperty("slices").EnumerateObject())
            {
                Assert.Equal(0, prop.Value.GetArrayLength());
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
    public async Task F13_T1_02_PromoteCandidate_CreatesSkuProjectAndMarksCandidatePromoted()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var cid = await SeedSingleCandidateAsync(client, "t1f13p");
            var promoted = await client.PromoteSelectionCandidateAsync(cid);
            Assert.True(promoted.IsOkEnvelope, $"Promote failed ({promoted.StatusCode}): {promoted.RawBody}");
            ContractValidators.ValidatePromoteCandidateData(promoted.Envelope!.Data, cid);
            var projectId = promoted.Envelope.Data.GetProperty("project").GetProperty("id").GetInt64();

            var projects = await client.ListStudioProjectsAsync();
            Assert.True(projects.IsOkEnvelope);
            var list = projects.Envelope!.Data.GetProperty("rows").EnumerateArray().ToList();
            var found = list.FirstOrDefault(p => p.GetProperty("id").GetInt64() == projectId);
            Assert.NotEqual(JsonValueKind.Undefined, found.ValueKind);
            ContractValidators.ValidateStudioProjectItem(found);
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
    public async Task F13_T1_03_StudioCollect1688_PersistsRawMediaAndVariants()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var cid = await SeedSingleCandidateAsync(client, "t1f13c");
            var promoted = await client.PromoteSelectionCandidateAsync(cid);
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope, $"Collect-1688 failed ({collect.StatusCode}): {collect.RawBody}");

            var mediaRes = await client.GetStudioProjectMediaAsync(projectId);
            Assert.True(mediaRes.IsOkEnvelope);
            var mediaArr = mediaRes.Envelope!.Data.GetProperty("media").EnumerateArray().ToList();
            Assert.True(mediaArr.Count >= 2);
            foreach (var item in mediaArr)
            {
                ContractValidators.ValidateStudioMediaItem(item);
                Assert.Equal("raw_1688", item.GetProperty("sourceType").GetString());
            }
            Assert.Equal(1, mediaArr.Count(m => m.GetProperty("isCover").GetBoolean()));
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
    public async Task F13_T1_05_StudioMediaUpdateAndDelete_SwitchesCoverAndReorders()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var cid = await SeedSingleCandidateAsync(client, "t1f13m");
            var promoted = await client.PromoteSelectionCandidateAsync(cid);
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope);

            var mediaRes = await client.GetStudioProjectMediaAsync(projectId);
            var items = mediaRes.Envelope!.Data.GetProperty("media").EnumerateArray().ToList();
            Assert.True(items.Count >= 2);
            var firstId = items[0].GetProperty("id").GetInt64();
            var secondId = items[1].GetProperty("id").GetInt64();

            var upd = await client.UpdateStudioMediaAsync(secondId, new { isCover = true, sortOrder = 0 });
            Assert.True(upd.IsOkEnvelope);
            ContractValidators.ValidateStudioMediaItem(upd.Envelope!.Data);
            Assert.True(upd.Envelope.Data.GetProperty("isCover").GetBoolean());

            var afterUpd = await client.GetStudioProjectMediaAsync(projectId);
            var covers = afterUpd.Envelope!.Data.GetProperty("media").EnumerateArray().Where(m => m.GetProperty("isCover").GetBoolean()).ToList();
            Assert.Single(covers);
            Assert.Equal(secondId, covers[0].GetProperty("id").GetInt64());

            var del = await client.DeleteStudioMediaAsync(firstId);
            Assert.True(del.IsOkEnvelope);

            var (fileStatus, _, _) = await client.DownloadStudioMediaFileAsync(firstId);
            Assert.Equal(HttpStatusCode.NotFound, fileStatus);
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
    public async Task F13_T1_06_ListingDraftAndSync_CreatesWeChatDraftInJianJuLiangPinAndQueriesBack()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var cid = await SeedSingleCandidateAsync(client, "t1f13l");
            var promoted = await client.PromoteSelectionCandidateAsync(cid);
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
            var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope);

            var draft = await client.CreateDraftListingAsync(new
            {
                projectId,
                shopId = "wx_jjlp",
                autoList = false,
                listing = 0,
            });
            Assert.True(draft.IsOkEnvelope, $"CreateDraftListing failed ({draft.StatusCode}): {draft.RawBody}");
            ContractValidators.ValidateDraftListingResultData(draft.Envelope!.Data, "wx_jjlp");
            var listingObj = draft.Envelope.Data.GetProperty("listing");
            var listingId = listingObj.GetProperty("id").GetInt64();
            var onlineProductId = listingObj.GetProperty("onlineProductId").GetString()!;

            var list = await client.ListListingsAsync("shopId=wx_jjlp");
            Assert.True(list.IsOkEnvelope);
            var rows = list.Envelope!.Data.GetProperty("rows").EnumerateArray().ToList();
            var found = rows.FirstOrDefault(r => r.GetProperty("id").GetInt64() == listingId);
            Assert.NotEqual(JsonValueKind.Undefined, found.ValueKind);
            ContractValidators.ValidateListingItem(found);

            var sync = await client.SyncListingAsync(listingId);
            Assert.True(sync.IsOkEnvelope, $"SyncListing failed ({sync.StatusCode}): {sync.RawBody}");
            ContractValidators.ValidateListingSyncResultData(sync.Envelope!.Data, onlineProductId);
            Assert.True(sync.Envelope.Data.GetProperty("detail").GetProperty("hasDraft").GetBoolean());
            Assert.False(sync.Envelope.Data.GetProperty("detail").GetProperty("online").GetBoolean());
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        var keyPath = EnsureHarnessSeedKeyFile(config, out var creds);
        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: keyPath);
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);

        Assert.Single(stack.WeChatUpstream.Products);
        var prod = stack.WeChatUpstream.Products.Values.Single();
        Assert.False(prod.HasEverBeenListed);
    }

    // ==================== F14: Synchronized DesktopUI ====================

    [Fact]
    public async Task F14_T1_01_ApiProxy_MethodPathSecurity_BearerAndLongTimeoutContracts()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_01");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T1_01 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_01");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T1_01 harness");
    }

    [Fact]
    public async Task F14_T1_02_DesktopUiShell_CspNavigationAndStoreScopeHydration()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();
        var indexHtml = File.ReadAllText(Path.Combine(E2ETestHelpers.ResolveDesktopUiDirectory(), "renderer", "index.html"));
        Assert.Contains("default-src 'self'", indexHtml);
        Assert.Contains("connect-src 'none'", indexHtml);

        if (config.IsLiveMode)
        {
            Assert.Contains("stores-ui.js", indexHtml);
            Assert.Contains("studio-ui.js", indexHtml);
            Assert.Contains("listing-ui.js", indexHtml);
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_02");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T1_02 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_02");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T1_02 harness");
    }

    [Fact]
    public async Task F14_T1_03_StoresView_CrudListMaskingAndVerifyLifecycle()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_03");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T1_03 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_03");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T1_03 harness");
    }

    [Fact]
    public async Task F14_T1_04_StudioView_PromoteCollect1688AndMediaPreview()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var cidLive = await SeedSingleCandidateAsync(client, "f14t104");
            var promotedLive = await client.PromoteSelectionCandidateAsync(cidLive);
            Assert.True(promotedLive.IsOkEnvelope, $"Live promote failed: {promotedLive.RawBody}");
            var projectIdLive = promotedLive.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
            var collectLive = await client.Collect1688ForProjectAsync(projectIdLive, new { offerId = "674199987929" });
            Assert.True(collectLive.IsOkEnvelope, $"Live collect-1688 failed: {collectLive.RawBody}");

            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_04");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T1_04 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var cid = await SeedSingleCandidateAsync(clientH, "f14t104");
        var promoted = await clientH.PromoteSelectionCandidateAsync(cid);
        var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_04");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T1_04 harness");

        var mediaRes = await clientH.GetStudioProjectMediaAsync(projectId);
        var collectedMedia = mediaRes.Envelope!.Data.GetProperty("media").EnumerateArray().First(m => m.GetProperty("sourceType").GetString() == "raw_1688");
        var (status, _, bytes) = await clientH.DownloadStudioMediaFileAsync(collectedMedia.GetProperty("id").GetInt64());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(bytes.Length > 0);
    }

    [Fact]
    public async Task F14_T1_05_ListingView_WeChatDraftDefaultSyncAndStoreSelection()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_05");
            E2ETestHelpers.AssertNodeTestPassed(res, "F14_T1_05 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var cid = await SeedSingleCandidateAsync(clientH, "f14t105");
        var promoted = await clientH.PromoteSelectionCandidateAsync(cid);
        var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
        await clientH.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_05");
        E2ETestHelpers.AssertNodeTestPassed(resH, "F14_T1_05 harness");

        var listings = await clientH.ListListingsAsync("shopId=wx_jjlp");
        Assert.True(listings.Envelope!.Data.GetProperty("rows").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task F14_T1_06_DesktopUiProductionReadiness_NoPlaceholderStubsOrStaticMockFallbacks()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();
        var desktopDir = E2ETestHelpers.ResolveDesktopUiDirectory();

        var mainJs = File.ReadAllText(Path.Combine(desktopDir, "electron", "main.js"));
        Assert.Contains("contextIsolation: true", mainJs);
        Assert.Contains("nodeIntegration: false", mainJs);
        Assert.Contains("sandbox: true", mainJs);

        if (config.IsLiveMode)
        {
            var rendererDir = Path.Combine(desktopDir, "renderer");
            var stubCaseSensitive = new Regex(
                @"(?<![A-Za-z0-9_-])(?:TODO|FIXME)\b|\b(?:[Mm]ock|[Ff]ake|[Dd]emo)(?:[A-Z_][A-Za-z0-9_]*|[0-9]+)?\b|\b(?:MOCK|FAKE|DEMO)(?:_[A-Z0-9_]+)?\b");
            var stubCaseInsensitive = new Regex(
                @"\brenderPlaceholder\b|placeholder-card|\bnot\s+implemented\b",
                RegexOptions.IgnoreCase);
            foreach (var f in new[] { "stores-ui.js", "studio-ui.js", "listing-ui.js" })
            {
                var p = Path.Combine(rendererDir, f);
                Assert.True(File.Exists(p), $"Production readiness failure: missing DesktopUI/renderer/{f}");
                var src = File.ReadAllText(p);
                Assert.False(stubCaseSensitive.IsMatch(src) || stubCaseInsensitive.IsMatch(src), $"Stub marker found in {f}");
            }
        }

        var res = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_06");
        E2ETestHelpers.AssertNodeTestPassed(res, "F14_T1_06");
    }
}
