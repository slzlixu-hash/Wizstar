using System.Net;
using System.Text.Json;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier4_RealWorldWorkloadsTests
{
    private static readonly Dictionary<string, string?> ExternalHarnessEnv = new(StringComparer.Ordinal)
    {
        ["WIZSTAR_E2E_EXTERNAL_API"] = "1",
    };

    private static async Task<List<long>> SeedCandidatesAsync(
        WizstarApiClient client,
        string taskId,
        int count,
        string titlePrefix = "宠物保暖加绒卫衣",
        bool includeImage = true)
    {
        var items = Enumerable.Range(1, count).Select(i => new
        {
            productId = $"{taskId}_p_{i:D3}",
            title = $"{titlePrefix}_{i:D3}_{taskId}",
            imageUrl = includeImage ? $"https://img.example.com/{taskId}_{i}.jpg" : (string?)null,
            priceMinCents = 2500 + (i % 10) * 100,
            priceSuggestedCents = 3900 + (i % 10) * 100,
            priceMaxCents = 4900 + (i % 10) * 100,
            orders = 1000 - i * 3,
            rank = i,
        }).ToArray();

        var ingest = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "e2e-t4", items });
        Assert.True(ingest.IsOkEnvelope, $"Ingest failed: {ingest.RawBody}");

        var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit={Math.Max(50, count)}");
        Assert.True(list.IsOkEnvelope);
        return list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
    }

    [Fact]
    public async Task T4_S01_Compass200ItemPetApparel_SpillPaginationAndCandidatePoolIngest()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t4_s01_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var probe = new McpJsonRpcProbe(config.McpCompassUrl, timeout: TimeSpan.FromSeconds(120));
            await probe.InitializeAsync();
            await probe.SendInitializedNotificationAsync();
            var petCatId = await ResolveCompassCategoryIdAsync(probe, "宠物衣服", "宠物服饰", "宠物");
            object rankArgs = string.IsNullOrWhiteSpace(petCatId)
                ? new { rankType = "商品卡榜", limit = 200, pages = 20 }
                : new { rankType = "商品卡榜", categoryId = petCatId, limit = 200, pages = 20 };
            var compass = await probe.CallToolAsync("get_compass_product_rank", rankArgs);
            Assert.False(compass.IsError, compass.Text);
            var topArr = compass.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("top");
            Assert.True(topArr.GetArrayLength() >= 1);

            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ingest = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "mcp-douyin-compass", items = topArr });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var pool = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=50");
            Assert.True(pool.IsOkEnvelope, pool.RawBody);
            var rowsCount = pool.Envelope!.Data.GetProperty("rows").GetArrayLength();
            if (rowsCount == 0)
            {
                var dupCount = ingest.Envelope!.Data.GetProperty("duplicateCandidate").GetInt32()
                             + ingest.Envelope.Data.GetProperty("duplicateSku").GetInt32();
                Assert.True(dupCount >= 1, $"Expected inserted or deduplicated candidates: {ingest.RawBody}");
                var fallbackPool = await client.ListSelectionCandidatesAsync("limit=50");
                Assert.True(fallbackPool.IsOkEnvelope, fallbackPool.RawBody);
                rowsCount = fallbackPool.Envelope!.Data.GetProperty("rows").GetArrayLength();
            }
            Assert.True(rowsCount >= 1);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var probeH = new McpJsonRpcProbe(stack.Compass.BaseUrl);
        await probeH.InitializeAsync();
        await probeH.SendInitializedNotificationAsync();
        var compassH = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "商品卡榜", limit = 200, pages = 20 });
        Assert.False(compassH.IsError);
        var rawPayload = compassH.ToolEnvelopeJson!.Value.GetRawText();
        Assert.True(rawPayload.Length > 16000);

        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "get_compass_product_rank",
            rawPayload,
        });
        Assert.True(spill.IsOkEnvelope);
        Assert.True(spill.Envelope!.Data.GetProperty("spilled").GetBoolean());
        var refId = spill.Envelope.Data.GetProperty("resultRef").GetString()!;
        using (var doc = JsonDocument.Parse(spill.Envelope.Data.GetProperty("outputText").GetString()!))
        {
            ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
            Assert.Equal(200, doc.RootElement.GetProperty("totalItems").GetInt32());
        }

        var page1 = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            keyword = "宠物衣服",
            sortBy = "orders",
            sortDir = "desc",
            offset = 0,
            limit = 20,
            format = "json",
        });
        var qData = page1.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(qData, "json");
        Assert.Equal(200, qData.GetProperty("totalMatched").GetInt32());

        var topItems = compassH.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("top");
        var ingest1 = await clientH.InternalIngestCandidatesAsync(new { taskId, sourceServer = "mcp-douyin-compass", items = topItems });
        Assert.True(ingest1.IsOkEnvelope);
        Assert.Equal(200, ingest1.Envelope!.Data.GetProperty("inserted").GetInt32());

        // Idempotent duplicate ingest
        var ingest2 = await clientH.InternalIngestCandidatesAsync(new { taskId, sourceServer = "mcp-douyin-compass", items = topItems });
        Assert.True(ingest2.IsOkEnvelope);
        Assert.Equal(0, ingest2.Envelope!.Data.GetProperty("inserted").GetInt32());

        var mdPool = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
        {
            taskId,
            limit = 25,
            format = "markdown",
        });
        var poolData = mdPool.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateCandidatePoolPayload(poolData, "markdown");
        Assert.Equal(200, poolData.GetProperty("totalMatched").GetInt32());
    }

    [Fact]
    public async Task T4_S02_MultiTurnScoutSourcingAnalyst_AutomaticFoldingZeroOverflow()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var convId = $"t4-s02-{Guid.NewGuid():N}"[..20];
            foreach (var (agent, msg) in new[]
            {
                ("scout", "请列出宠物衣服候选池前5条摘要。"),
                ("sourcing", "请说明 1688 批量比价和毛利率评估关键指标。"),
                ("analyst", "请总结当前候选的侵权风险控制建议。"),
            })
            {
                var chat = await client.ChatAgentAsync(agent, new { message = msg, conversationId = convId });
                Assert.True(chat.IsOkEnvelope, $"Agent '{agent}' chat failed: {chat.RawBody}");
                ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            }
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var foldRun = await clientH.PostAsync<JsonElement>("/api/harness/agents/scout/multi-turn-fold-run", new
        {
            turns = 5,
            keepLastTurns = 2,
            includeErrorTurn = true,
        });
        Assert.True(foldRun.IsOkEnvelope);
        Assert.Equal(5, stack.Api.LlmRequests.Count);

        var lastToolMsgs = stack.Api.LlmRequests[^1].Messages
            .Where(m => m?["role"]?.GetValue<string>() == "tool")
            .ToList();
        Assert.Equal(4, lastToolMsgs.Count);
        Assert.StartsWith("[folded]", lastToolMsgs[0]!["content"]!.GetValue<string>());
        Assert.StartsWith("[folded-error]", lastToolMsgs[1]!["content"]!.GetValue<string>());
        Assert.DoesNotContain("[folded", lastToolMsgs[2]!["content"]!.GetValue<string>());
        Assert.DoesNotContain("[folded", lastToolMsgs[3]!["content"]!.GetValue<string>());

        var totalPayloadChars = stack.Api.LlmRequests[^1].Messages.ToJsonString().Length;
        Assert.True(totalPayloadChars < 16000, $"Expected folded context under 16k chars, got {totalPayloadChars}");
    }

    [Fact]
    public async Task T4_S03_Batch1688SourcingMargin_MapReduce10PerBatchAiReview_ShortlistPromote()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t4_s03_{Guid.NewGuid():N}"[..16];

        async Task RunTestAsync(WizstarApiClient client, bool isLive)
        {
            List<long> ids;
            if (isLive)
            {
                string[] liveTitles = ["宠物保暖加绒卫衣", "宠物防风保暖棉服", "宠物秋冬针织毛衣"];
                var liveItems = Enumerable.Range(1, 25).Select(i => new
                {
                    productId = $"{taskId}_p_{i:D3}",
                    title = $"【{taskId}_{i:D2}】{liveTitles[(i - 1) % liveTitles.Length]}",
                    imageUrl = (string?)null,
                    priceMinCents = 2500 + (i % 10) * 100,
                    priceSuggestedCents = 3900 + (i % 10) * 100,
                    priceMaxCents = 4900 + (i % 10) * 100,
                    orders = 1000 - i * 3,
                    rank = i,
                }).ToArray();
                var ingestLive = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "e2e-t4", items = liveItems });
                Assert.True(ingestLive.IsOkEnvelope, $"Ingest failed: {ingestLive.RawBody}");
                var listLive = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=50");
                Assert.True(listLive.IsOkEnvelope);
                ids = listLive.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
                Assert.Equal(25, ids.Count);
            }
            else
            {
                ids = await SeedCandidatesAsync(client, taskId, 25);
            }
            var batchSource = await client.BatchSourceAsync(new
            {
                candidateIds = ids,
                mode = isLive ? "keyword" : "auto",
                maxOffersPerCandidate = 2,
                targetMarginRate = 0.35,
                concurrency = isLive ? 1 : 2,
                delayMs = isLive ? 12000 : 0,
                format = "json",
            });
            Assert.True(batchSource.IsOkEnvelope, $"BatchSource failed: {batchSource.RawBody}");
            ContractValidators.ValidateBatchSourcingPayload(batchSource.Envelope!.Data, "json");
            var srcSummary = batchSource.Envelope.Data.GetProperty("summary");
            Assert.Equal(0, srcSummary.GetProperty("failedCount").GetInt32());
            Assert.True(
                srcSummary.GetProperty("sourcedFrom1688").GetInt32() + srcSummary.GetProperty("reusedExisting").GetInt32() >= 1,
                $"Expected sourcedFrom1688 + reusedExisting >= 1: {batchSource.RawBody}");

            var batchReview = await client.BatchAiReviewAsync(new { candidateIds = ids, batchSize = 10, format = "json" });
            Assert.True(batchReview.IsOkEnvelope, $"BatchAiReview failed: {batchReview.RawBody}");
            ContractValidators.ValidateBatchAiReviewPayload(batchReview.Envelope!.Data, "json");
            Assert.Equal(25, batchReview.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
            Assert.Equal(3, batchReview.Envelope.Data.GetProperty("summary").GetProperty("batchesTotal").GetInt32());

            var shortlist = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=30");
            var rows = shortlist.Envelope!.Data.GetProperty("rows").EnumerateArray().ToList();
            Assert.Equal(25, rows.Count);
            foreach (var row in rows)
            {
                ContractValidators.ValidateAiReviewRecord(row);
            }

            var passed = rows.Where(r => r.GetProperty("aiReviewStatus").GetString() == "passed").Take(2).ToList();
            List<JsonElement> toPromote;
            if (isLive)
            {
                toPromote = passed.Count >= 1
                    ? passed
                    : rows.Where(r => !string.Equals(r.GetProperty("aiReviewStatus").GetString(), "rejected", StringComparison.OrdinalIgnoreCase))
                        .Take(2)
                        .ToList();
                if (toPromote.Count == 0)
                {
                    toPromote = rows.Take(1).ToList();
                }
                Assert.True(toPromote.Count >= 1, "Expected at least 1 candidate to promote after batch AI review.");
            }
            else
            {
                Assert.Equal(2, passed.Count);
                toPromote = passed;
            }

            foreach (var cand in toPromote)
            {
                var cid = cand.GetProperty("id").GetInt64();
                var promoted = await client.PromoteSelectionCandidateAsync(cid);
                Assert.True(promoted.IsOkEnvelope, promoted.RawBody);
                ContractValidators.ValidatePromoteCandidateData(promoted.Envelope!.Data, cid);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(
                config,
                requireLiveChatMode: true,
                timeout: TimeSpan.FromMinutes(10));
            await RunTestAsync(client, isLive: true);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH, isLive: false);
    }

    [Fact]
    public async Task T4_S04_StudioMediaManagement_Collect1688MediaOrderCoverAndStream()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        async Task RunFlowAsync(WizstarApiClient client)
        {
            var ids = await SeedCandidatesAsync(client, $"t4_s04_{Guid.NewGuid():N}"[..16], 1, includeImage: false);
            var promoted = await client.PromoteSelectionCandidateAsync(ids[0]);
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope);

            var mediaRes = await client.GetStudioProjectMediaAsync(projectId);
            Assert.True(mediaRes.IsOkEnvelope, mediaRes.RawBody);
            var items = mediaRes.Envelope!.Data.GetProperty("media").EnumerateArray().ToList();
            Assert.True(items.Count >= 2);
            var secondId = items[1].GetProperty("id").GetInt64();

            // Reorder & set cover to second collected media
            var coverRes = await client.UpdateStudioMediaAsync(secondId, new { isCover = true, sortOrder = 0 });
            Assert.True(coverRes.IsOkEnvelope);
            Assert.True(coverRes.Envelope!.Data.GetProperty("isCover").GetBoolean());
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunFlowAsync(client);
            var uiRes = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "T4_S04_DesktopUi_StudioRegenAndPreview");
            E2ETestHelpers.AssertNodeTestPassed(uiRes, "T4_S04 DesktopUI live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunFlowAsync(clientH);

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var uiResH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "T4_S04_DesktopUi_StudioRegenAndPreview");
        E2ETestHelpers.AssertNodeTestPassed(uiResH, "T4_S04 DesktopUI harness");
    }

    [Fact]
    public async Task T4_S05_StoreOnboardingJianJuLiangPin_VerifyCdnUploadDraftCreationAndSync()
    {
        var config = E2ETestConfig.FromEnvironment();
        var creds = config.ParseApiKeyFile();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        async Task RunFlowAsync(WizstarApiClient client)
        {
            var shops = await client.ListShopsAsync("简居良品店");
            Assert.True(shops.IsOkEnvelope);
            ContractValidators.ValidateStoreListData(shops.Envelope!.Data, creds.AppSecret);
            Assert.Equal(ContractValidators.ComputeAppIdHint(creds.AppId), shops.Envelope.Data.GetProperty("rows")[0].GetProperty("appIdMasked").GetString());

            var verify = await client.VerifyShopAsync("wx_jjlp");
            Assert.True(verify.IsOkEnvelope);
            ContractValidators.ValidateStoreVerifyData(verify.Envelope!.Data, "wx_jjlp");

            var ids = await SeedCandidatesAsync(client, $"t4_s05_{Guid.NewGuid():N}"[..16], 1, includeImage: false);
            var promoted = await client.PromoteSelectionCandidateAsync(ids[0], new { shopId = "wx_jjlp" });
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
            await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });

            var draft = await client.CreateDraftListingAsync(new { projectId, shopId = "wx_jjlp", autoList = false, listing = 0 });
            Assert.True(draft.IsOkEnvelope, draft.RawBody);
            ContractValidators.ValidateDraftListingResultData(draft.Envelope!.Data, "wx_jjlp");
            var listingObj = draft.Envelope.Data.GetProperty("listing");
            var listingId = listingObj.GetProperty("id").GetInt64();
            var onlinePid = listingObj.GetProperty("onlineProductId").GetString()!;

            var sync = await client.SyncListingAsync(listingId);
            Assert.True(sync.IsOkEnvelope, sync.RawBody);
            ContractValidators.ValidateListingSyncResultData(sync.Envelope!.Data, onlinePid);
            Assert.True(sync.Envelope.Data.GetProperty("detail").GetProperty("hasDraft").GetBoolean());
            Assert.False(sync.Envelope.Data.GetProperty("detail").GetProperty("online").GetBoolean());
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunFlowAsync(client);
            var uiRes = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "T4_S05_DesktopUi_StoreVerifyAndDraftBox");
            E2ETestHelpers.AssertNodeTestPassed(uiRes, "T4_S05 DesktopUI live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunFlowAsync(clientH);

        Assert.True(stack.WeChatUpstream.UploadedImages.Count >= 1);
        Assert.Single(stack.WeChatUpstream.Products);
        Assert.False(stack.WeChatUpstream.Products.Values.Single().HasEverBeenListed);

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var uiResH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "T4_S05_DesktopUi_StoreVerifyAndDraftBox");
        E2ETestHelpers.AssertNodeTestPassed(uiResH, "T4_S05 DesktopUI harness");
    }

    [Fact]
    public async Task T4_S06_EndToEndDesktopUiWorkflow_StoresSourcingPromoteStudioListingAndStoreScope()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var uiRes = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "T4_S06_DesktopUi_FullOperatorJourney");
            E2ETestHelpers.AssertNodeTestPassed(uiRes, "T4_S06 DesktopUI live");

            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var shops = await client.ListShopsAsync("简居良品店");
            Assert.True(shops.IsOkEnvelope);
            var projects = await client.ListStudioProjectsAsync();
            Assert.True(projects.IsOkEnvelope);
            var listings = await client.ListListingsAsync("shopId=wx_jjlp");
            Assert.True(listings.IsOkEnvelope);
            return;
        }

        var creds = config.ParseApiKeyFile();
        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var ids = await SeedCandidatesAsync(clientH, $"t4_s06_{Guid.NewGuid():N}"[..16], 1);
        var promoted = await clientH.PromoteSelectionCandidateAsync(ids[0], new { shopId = "wx_jjlp" });
        var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
        await clientH.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var uiResH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "T4_S06_DesktopUi_FullOperatorJourney");
        E2ETestHelpers.AssertNodeTestPassed(uiResH, "T4_S06 DesktopUI harness");

        // Independent C# DB/API state confirmation after UI journey
        var shopsH = await clientH.ListShopsAsync("简居良品店");
        Assert.Equal(1, shopsH.Envelope!.Data.GetProperty("total").GetInt32());
        var projectsH = await clientH.ListStudioProjectsAsync();
        Assert.Single(projectsH.Envelope!.Data.GetProperty("rows").EnumerateArray());
        var listingsH = await clientH.ListListingsAsync("shopId=wx_jjlp");
        var listingRow = Assert.Single(listingsH.Envelope!.Data.GetProperty("rows").EnumerateArray());
        Assert.Equal("draft", listingRow.GetProperty("channelStatus").GetString());
        Assert.False(listingRow.GetProperty("listed").GetBoolean());
    }

    [Fact]
    public async Task T4_S07_FullTop200PetApparelToWeChatDraftBoxPipeline()
    {
        var config = E2ETestConfig.FromEnvironment();
        var creds = config.ParseApiKeyFile();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();
        var taskId = $"t4_s07_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(
                config,
                requireLiveChatMode: true,
                timeout: TimeSpan.FromMinutes(15));
            var verify = await client.VerifyShopAsync("wx_jjlp");
            Assert.True(verify.IsOkEnvelope, verify.RawBody);

            using var probeCompass = new McpJsonRpcProbe(config.McpCompassUrl, timeout: TimeSpan.FromSeconds(120));
            await probeCompass.InitializeAsync();
            await probeCompass.SendInitializedNotificationAsync();
            var petCatId = await ResolveCompassCategoryIdAsync(probeCompass, "宠物衣服", "宠物服饰", "宠物");
            object rankArgs = string.IsNullOrWhiteSpace(petCatId)
                ? new { rankType = "商品卡榜", limit = 200, pages = 20 }
                : new { rankType = "商品卡榜", categoryId = petCatId, limit = 200, pages = 20 };
            var compass = await probeCompass.CallToolAsync("get_compass_product_rank", rankArgs);
            Assert.False(compass.IsError, compass.Text);
            var topArr = compass.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("top");

            var ingestRes = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "mcp-douyin-compass", items = topArr });
            Assert.True(ingestRes.IsOkEnvelope, ingestRes.RawBody);
            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=200");
            Assert.True(list.IsOkEnvelope, list.RawBody);
            var candIds = list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
            if (candIds.Count == 0)
            {
                var dupCount = ingestRes.Envelope!.Data.GetProperty("duplicateCandidate").GetInt32()
                             + ingestRes.Envelope.Data.GetProperty("duplicateSku").GetInt32();
                Assert.True(dupCount >= 1, $"Expected inserted or deduplicated candidates: {ingestRes.RawBody}");
                var fallbackList = await client.ListSelectionCandidatesAsync("status=pending&limit=10");
                Assert.True(fallbackList.IsOkEnvelope, fallbackList.RawBody);
                candIds = fallbackList.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
            }
            Assert.True(candIds.Count >= 1);

            foreach (var chunk in candIds.Take(5).Chunk(25))
            {
                var batchSrcLive = await client.BatchSourceAsync(new
                {
                    candidateIds = chunk,
                    mode = "keyword",
                    maxOffersPerCandidate = 2,
                    targetMarginRate = 0.35,
                    concurrency = 1,
                    delayMs = 12000,
                    format = "json",
                });
                Assert.True(batchSrcLive.IsOkEnvelope, $"BatchSource chunk failed: {batchSrcLive.RawBody}");
                ContractValidators.ValidateBatchSourcingPayload(batchSrcLive.Envelope!.Data, "json");
                var chunkSummary = batchSrcLive.Envelope.Data.GetProperty("summary");
                Assert.Equal(0, chunkSummary.GetProperty("failedCount").GetInt32());
                Assert.True(
                    chunkSummary.GetProperty("sourcedFrom1688").GetInt32() + chunkSummary.GetProperty("reusedExisting").GetInt32() >= 1,
                    $"Expected sourcedFrom1688 + reusedExisting >= 1: {batchSrcLive.RawBody}");
            }

            var batchAiLive = await client.BatchAiReviewAsync(new { candidateIds = candIds, batchSize = 10, limit = 200, format = "json" });
            Assert.True(batchAiLive.IsOkEnvelope, $"BatchAiReview failed: {batchAiLive.RawBody}");

            var reviewedLive = (await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=200"))
                .Envelope!.Data.GetProperty("rows").EnumerateArray().ToList();
            var topSubset = reviewedLive
                .Where(r => string.Equals(r.GetProperty("aiReviewStatus").GetString(), "passed", StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .Select(r => r.GetProperty("id").GetInt64())
                .ToList();
            if (topSubset.Count == 0)
            {
                topSubset = reviewedLive
                    .Where(r => !string.Equals(r.GetProperty("aiReviewStatus").GetString(), "rejected", StringComparison.OrdinalIgnoreCase))
                    .Take(2)
                    .Select(r => r.GetProperty("id").GetInt64())
                    .ToList();
            }
            if (topSubset.Count == 0)
            {
                topSubset = candIds.Take(1).ToList();
            }

            foreach (var cid in topSubset)
            {
                var promoted = await client.PromoteSelectionCandidateAsync(cid, new { shopId = "wx_jjlp" });
                Assert.True(promoted.IsOkEnvelope, promoted.RawBody);
                var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
                var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
                Assert.True(collect.IsOkEnvelope, collect.RawBody);

                var draft = await client.CreateDraftListingAsync(new { projectId, shopId = "wx_jjlp", autoList = false, listing = 0 });
                Assert.True(draft.IsOkEnvelope, draft.RawBody);
                ContractValidators.ValidateDraftListingResultData(draft.Envelope!.Data, "wx_jjlp");
                var lid = draft.Envelope.Data.GetProperty("listing").GetProperty("id").GetInt64();
                var onlinePid = draft.Envelope.Data.GetProperty("listing").GetProperty("onlineProductId").GetString()!;
                var sync = await client.SyncListingAsync(lid);
                Assert.True(sync.IsOkEnvelope, sync.RawBody);
                ContractValidators.ValidateListingSyncResultData(sync.Envelope!.Data, onlinePid);
            }

            var liveUiRes = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "T4_S07_DesktopUi_Top200ToDraftVerification");
            E2ETestHelpers.AssertNodeTestPassed(liveUiRes, "T4_S07 DesktopUI live");
            return;
        }

        // Harness mode: full F1-F14 integrated pipeline
        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        // 1. F12: Verify 简居良品店
        var verifyH = await clientH.VerifyShopAsync("wx_jjlp");
        Assert.True(verifyH.IsOkEnvelope);
        ContractValidators.ValidateStoreVerifyData(verifyH.Envelope!.Data, "wx_jjlp");

        // 2. F8 + F1 + F2 + F3: Top 200 宠物衣服 Compass -> Spill (>16k) -> builtin.query_result
        using var compassProbe = new McpJsonRpcProbe(stack.Compass.BaseUrl);
        await compassProbe.InitializeAsync();
        await compassProbe.SendInitializedNotificationAsync();
        var compassRes = await compassProbe.CallToolAsync("get_compass_product_rank", new { rankType = "商品卡榜", limit = 200, pages = 20 });
        Assert.False(compassRes.IsError);
        var compassRaw = compassRes.ToolEnvelopeJson!.Value.GetRawText();
        Assert.True(compassRaw.Length > 16000);

        var spillRes = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "get_compass_product_rank",
            rawPayload = compassRaw,
        });
        Assert.True(spillRes.Envelope!.Data.GetProperty("spilled").GetBoolean());
        var refId = spillRes.Envelope.Data.GetProperty("resultRef").GetString()!;

        var queryRes = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            keyword = "宠物衣服",
            offset = 0,
            limit = 20,
            format = "markdown",
        });
        Assert.True(queryRes.IsOkEnvelope);
        ContractValidators.ValidateMarkdownTable(queryRes.Envelope!.Data.GetProperty("data").GetProperty("table").GetString()!, expectedMinColumns: 2, expectedMinDataRows: 20);

        // 3. F4: Ingest all 200 items & query CandidatePool
        var topItems = compassRes.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("top");
        var ingestH = await clientH.InternalIngestCandidatesAsync(new { taskId, sourceServer = "mcp-douyin-compass", items = topItems });
        Assert.True(ingestH.IsOkEnvelope);
        Assert.Equal(200, ingestH.Envelope!.Data.GetProperty("inserted").GetInt32());

        var poolQuery = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new { taskId, limit = 20, format = "tsv" });
        ContractValidators.ValidateCandidatePoolPayload(poolQuery.Envelope!.Data.GetProperty("data"), "tsv");

        var listAll = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=200");
        var allIds = listAll.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
        Assert.Equal(200, allIds.Count);

        // 4. F5 + F9: Batch 1688 sourcing & margin across 200 items
        var batchSrc = await clientH.BatchSourceAsync(new { candidateIds = allIds, maxOffersPerCandidate = 2, targetMarginRate = 0.35, format = "json" });
        Assert.True(batchSrc.IsOkEnvelope);
        ContractValidators.ValidateBatchSourcingPayload(batchSrc.Envelope!.Data, "json");
        Assert.Equal(200, batchSrc.Envelope.Data.GetProperty("items").GetArrayLength());

        // 5. F6 + F7: 10/batch (batchesTotal = 20) Map-Reduce AI review + AgentRunner multi-turn folding
        var batchReview = await clientH.BatchAiReviewAsync(new { candidateIds = allIds, batchSize = 10, format = "json" });
        Assert.True(batchReview.IsOkEnvelope);
        ContractValidators.ValidateBatchAiReviewPayload(batchReview.Envelope!.Data, "json");
        Assert.Equal(200, batchReview.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
        Assert.Equal(20, batchReview.Envelope.Data.GetProperty("summary").GetProperty("batchesTotal").GetInt32());

        var foldH = await clientH.PostAsync<JsonElement>("/api/harness/agents/analyst/multi-turn-fold-run", new { turns = 4, keepLastTurns = 2 });
        Assert.True(foldH.IsOkEnvelope);

        // 6. F9 + F11 + F13: Top-2 "passed" subset -> Promote -> collect-1688 -> WeChat draft + sync
        var reviewedRows = (await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=200"))
            .Envelope!.Data.GetProperty("rows").EnumerateArray().ToList();
        var top2Ids = reviewedRows
            .Where(r => r.GetProperty("aiReviewStatus").GetString() == "passed")
            .Take(2)
            .Select(r => r.GetProperty("id").GetInt64())
            .ToList();
        Assert.Equal(2, top2Ids.Count);

        var createdDraftProductIds = new List<string>();
        foreach (var cid in top2Ids)
        {
            var promoted = await clientH.PromoteSelectionCandidateAsync(cid, new { shopId = "wx_jjlp" });
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var collect = await clientH.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope);

            var draft = await clientH.CreateDraftListingAsync(new { projectId, shopId = "wx_jjlp", autoList = false, listing = 0 });
            Assert.True(draft.IsOkEnvelope);
            ContractValidators.ValidateDraftListingResultData(draft.Envelope!.Data, "wx_jjlp");
            var listingObj = draft.Envelope.Data.GetProperty("listing");
            var lid = listingObj.GetProperty("id").GetInt64();
            var onlinePid = listingObj.GetProperty("onlineProductId").GetString()!;
            createdDraftProductIds.Add(onlinePid);

            var sync = await clientH.SyncListingAsync(lid);
            Assert.True(sync.IsOkEnvelope);
            ContractValidators.ValidateListingSyncResultData(sync.Envelope!.Data, onlinePid);
            Assert.True(sync.Envelope.Data.GetProperty("detail").GetProperty("hasDraft").GetBoolean());
            Assert.False(sync.Envelope.Data.GetProperty("detail").GetProperty("online").GetBoolean());
        }

        Assert.Equal(2, stack.WeChatUpstream.Products.Count);
        foreach (var pid in createdDraftProductIds)
        {
            Assert.True(stack.WeChatUpstream.Products.TryGetValue(pid, out var wxProd));
            Assert.False(wxProd!.HasEverBeenListed);
            Assert.Equal(0, wxProd.Status);
        }

        // 7. F14: DesktopUI verification against live MockWizstarApiContractServer state
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var uiRes = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "T4_S07_DesktopUi_Top200ToDraftVerification");
        E2ETestHelpers.AssertNodeTestPassed(uiRes, "T4_S07 DesktopUI harness");
    }

    private static async Task<string?> ResolveCompassCategoryIdAsync(McpJsonRpcProbe probe, params string[] keywords)
    {
        try
        {
            var cats = await probe.CallToolAsync("get_compass_categories", new { });
            if (cats.IsError || cats.ToolEnvelopeJson is not { } env || !env.TryGetProperty("data", out var data))
            {
                return null;
            }
            foreach (var kw in keywords)
            {
                var found = FindCategoryIdRecursive(data, kw);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    return found;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? FindCategoryIdRecursive(JsonElement node, string keyword)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("name", out var nameEl) &&
                nameEl.ValueKind == JsonValueKind.String &&
                (nameEl.GetString()?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                if (node.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    return idEl.ToString();
                if (node.TryGetProperty("categoryId", out var cidEl) && cidEl.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    return cidEl.ToString();
            }
            foreach (var prop in node.EnumerateObject())
            {
                var found = FindCategoryIdRecursive(prop.Value, keyword);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                var found = FindCategoryIdRecursive(item, keyword);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        return null;
    }
}
