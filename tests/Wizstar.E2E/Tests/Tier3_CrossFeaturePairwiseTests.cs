using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier3_CrossFeaturePairwiseTests
{
    private static readonly Dictionary<string, string?> ExternalHarnessEnv = new(StringComparer.Ordinal)
    {
        ["WIZSTAR_E2E_EXTERNAL_API"] = "1",
    };

    private static async Task<List<long>> SeedCandidatesAsync(
        WizstarApiClient client,
        string taskId,
        int count,
        string titlePrefix = "宠物加绒卫衣",
        bool includeImage = true)
    {
        var items = Enumerable.Range(1, count).Select(i => new
        {
            productId = $"{taskId}_p_{i:D3}",
            title = $"{titlePrefix}_{i:D3}_{Guid.NewGuid():N}"[..24],
            imageUrl = includeImage ? $"https://img.example.com/{taskId}_{i}.jpg" : (string?)null,
            priceMinCents = 2500 + (i * 50),
            priceSuggestedCents = 3800 + (i * 50),
            priceMaxCents = 4800 + (i * 50),
            orders = 1000 - i * 4,
            rank = i,
        }).ToArray();

        var ingest = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "e2e-t3", items });
        Assert.True(ingest.IsOkEnvelope, $"Ingest failed: {ingest.RawBody}");

        var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit={Math.Max(50, count)}");
        Assert.True(list.IsOkEnvelope);
        return list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
    }

    [Fact]
    public async Task T3_P01_F1_F2_SpillAndQueryResultPaginationSortFilter()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请调用 get_compass_product_rank 获取宠物衣服热销榜前200，并用 builtin.query_result 分页筛选前5条。",
                conversationId = $"t3-p01-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var items = Enumerable.Range(1, 200).Select(i => new
        {
            rank = i,
            productId = $"p_{i:D4}",
            title = i % 2 == 0 ? $"宠物保暖加绒卫衣_{i:D3}_{new string('x', 45)}" : $"宠物雨衣_{i:D3}_{new string('x', 45)}",
            priceCents = 2000 + i * 25,
        }).ToArray();
        var raw = JsonSerializer.Serialize(new { top = items }, WizstarApiClient.WireJsonOptions);

        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "get_compass_product_rank",
            rawPayload = raw,
        });
        Assert.True(spill.IsOkEnvelope);
        Assert.True(spill.Envelope!.Data.GetProperty("spilled").GetBoolean());
        var refId = spill.Envelope.Data.GetProperty("resultRef").GetString()!;
        using (var envDoc = JsonDocument.Parse(spill.Envelope.Data.GetProperty("outputText").GetString()!))
        {
            ContractValidators.ValidateSpillEnvelope(envDoc.RootElement, 16000);
        }

        var page1 = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            keyword = "加绒卫衣",
            filter = "priceCents>=3000",
            sortBy = "priceCents",
            sortDir = "desc",
            offset = 0,
            limit = 10,
            format = "json",
        });
        Assert.True(page1.IsOkEnvelope);
        var qData = page1.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(qData, "json");
        Assert.Equal(0, qData.GetProperty("offset").GetInt32());
        Assert.Equal(10, qData.GetProperty("limit").GetInt32());
        Assert.True(qData.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task T3_P02_F1_F3_CustomThresholdAndArrayBoundaryTruncation()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var settings = await client.GetLlmSettingsAsync();
            Assert.True(settings.IsOkEnvelope);
            var maxChars = settings.Envelope!.Data.GetProperty("maxResultChars").GetInt32();
            Assert.True(maxChars is >= 2000 and <= 128000);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(maxResultChars: 4000);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var items = Enumerable.Range(1, 60).Select(i => new { id = i, name = $"宠物服饰_{i:D2}_{new string('Z', 80)}" }).ToArray();
        var raw = JsonSerializer.Serialize(new { items }, WizstarApiClient.WireJsonOptions);

        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "custom_budget_probe",
            rawPayload = raw,
            maxResultChars = 4000,
        });
        Assert.True(spill.IsOkEnvelope);
        var outText = spill.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 4000);
        using var envDoc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(envDoc.RootElement, 4000);
    }

    [Fact]
    public async Task T3_P03_F2_F7_QueryResultCompactMarkdownAndTsvProjection()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请使用 builtin.query_result 的 markdown 格式输出候选概览。",
                conversationId = $"t3-p03-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var items = Enumerable.Range(1, 80).Select(i => new
        {
            rank = i,
            title = $"宠物服饰|款式_{i:D2}",
            priceCents = 3000 + i * 10,
        }).ToArray();
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "projection_probe",
            rawPayload = JsonSerializer.Serialize(new { items }, WizstarApiClient.WireJsonOptions),
            maxResultChars = 2000,
        });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var mdRes = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { @ref = refId, format = "markdown", limit = 10 });
        var mdText = mdRes.Envelope!.Data.GetProperty("data").GetProperty("table").GetString()!;
        ContractValidators.ValidateMarkdownTable(mdText, expectedMinColumns: 2, expectedMinDataRows: 10);

        var tsvRes = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { @ref = refId, format = "tsv", limit = 10 });
        var tsvText = tsvRes.Envelope!.Data.GetProperty("data").GetProperty("table").GetString()!;
        ContractValidators.ValidateTsvTable(tsvText, expectedMinColumns: 2, expectedMinDataRows: 10);
    }

    [Fact]
    public async Task T3_P04_F3_F8_CompassTop200Exceeds16kThresholdAndSpills()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = new McpJsonRpcProbe(config.McpCompassUrl, timeout: TimeSpan.FromSeconds(120));
            await probe.InitializeAsync();
            await probe.SendInitializedNotificationAsync();
            var petCatId = await ResolveCompassCategoryIdAsync(probe, "宠物衣服", "宠物服饰", "宠物");
            object rankArgs = string.IsNullOrWhiteSpace(petCatId)
                ? new { rankType = "商品卡榜", limit = 200, pages = 20 }
                : new { rankType = "商品卡榜", categoryId = petCatId, limit = 200, pages = 20 };
            var call = await probe.CallToolAsync("get_compass_product_rank", rankArgs);
            Assert.False(call.IsError, call.Text);
            var envJson = call.ToolEnvelopeJson!.Value;
            ContractValidators.ValidateCompassProductRankData(envJson.GetProperty("data"), maxTopLimit: 200, requireNonEmptyTop: true);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var probeH = new McpJsonRpcProbe(stack.Compass.BaseUrl);
        await probeH.InitializeAsync();
        await probeH.SendInitializedNotificationAsync();
        var callH = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "商品卡榜", limit = 200, pages = 20 });
        Assert.False(callH.IsError);
        var rawCompass = callH.ToolEnvelopeJson!.Value.GetRawText();
        Assert.True(rawCompass.Length > 16000);

        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "get_compass_product_rank",
            rawPayload = rawCompass,
        });
        Assert.True(spill.IsOkEnvelope);
        Assert.True(spill.Envelope!.Data.GetProperty("spilled").GetBoolean());
        using var envDoc = JsonDocument.Parse(spill.Envelope.Data.GetProperty("outputText").GetString()!);
        ContractValidators.ValidateSpillEnvelope(envDoc.RootElement, 16000);
        Assert.Equal(200, envDoc.RootElement.GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task T3_P05_F4_F8_CompassTop200IngestToCandidatePoolQuery()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t3_p05_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 10, "宠物毛衣");
            Assert.Equal(10, ids.Count);
            var q = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&keyword={Uri.EscapeDataString("宠物毛衣")}");
            Assert.True(q.IsOkEnvelope);
            Assert.Equal(10, q.Envelope!.Data.GetProperty("rows").GetArrayLength());
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var probeH = new McpJsonRpcProbe(stack.Compass.BaseUrl);
        await probeH.InitializeAsync();
        await probeH.SendInitializedNotificationAsync();
        var callH = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "商品卡榜", limit = 200, pages = 20 });
        var topItems = callH.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("top").EnumerateArray().ToList();
        Assert.Equal(200, topItems.Count);

        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var ingest = await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "mcp-douyin-compass",
            items = topItems,
        });
        Assert.True(ingest.IsOkEnvelope);
        Assert.Equal(200, ingest.Envelope!.Data.GetProperty("inserted").GetInt32());

        var pool = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
        {
            taskId,
            keyword = "宠物衣服",
            limit = 20,
            format = "markdown",
        });
        Assert.True(pool.IsOkEnvelope);
        var poolData = pool.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateCandidatePoolPayload(poolData, "markdown");
        Assert.Equal(200, poolData.GetProperty("totalMatched").GetInt32());
    }

    [Fact]
    public async Task T3_P06_F4_F5_CandidatePoolToBatch1688SourceAndMargin()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t3_p06_{Guid.NewGuid():N}"[..16];

        async Task RunTestAsync(WizstarApiClient client, bool validateExactPricing)
        {
            List<long> ids;
            if (config.IsLiveMode)
            {
                var liveItems = Enumerable.Range(1, 3).Select(i => new
                {
                    productId = $"{taskId}_p_{i:D3}",
                    title = $"【{taskId}_{i:D2}】宠物加绒卫衣",
                    imageUrl = (string?)null,
                    priceMinCents = 2500 + (i * 50),
                    priceSuggestedCents = 3800 + (i * 50),
                    priceMaxCents = 4800 + (i * 50),
                    orders = 1000 - i * 4,
                    rank = i,
                }).ToArray();
                var ingestLive = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "e2e-t3", items = liveItems });
                Assert.True(ingestLive.IsOkEnvelope, $"Ingest failed: {ingestLive.RawBody}");
                var listLive = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=50");
                Assert.True(listLive.IsOkEnvelope);
                ids = listLive.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
            }
            else
            {
                ids = await SeedCandidatesAsync(client, taskId, 3);
            }
            var batch = await client.BatchSourceAsync(new
            {
                candidateIds = ids,
                mode = config.IsLiveMode ? "keyword" : "auto",
                concurrency = config.IsLiveMode ? 1 : 2,
                delayMs = config.IsLiveMode ? 6000 : 0,
                maxOffersPerCandidate = 2,
                targetMarginRate = 0.35,
                format = "json",
            });
            Assert.True(batch.IsOkEnvelope, $"BatchSource failed: {batch.RawBody}");
            ContractValidators.ValidateBatchSourcingPayload(batch.Envelope!.Data, "json");
            var batchSummary = batch.Envelope.Data.GetProperty("summary");
            Assert.Equal(0, batchSummary.GetProperty("failedCount").GetInt32());
            Assert.True(
                batchSummary.GetProperty("sourcedFrom1688").GetInt32() + batchSummary.GetProperty("reusedExisting").GetInt32() >= 1,
                $"Expected sourcedFrom1688 + reusedExisting >= 1: {batch.RawBody}");

            if (validateExactPricing)
            {
                var firstRow = batch.Envelope.Data.GetProperty("items")[0];
                var detail = await client.GetSelectionCandidateDetailAsync(firstRow.GetProperty("candidateId").GetInt64());
                Assert.True(detail.IsOkEnvelope);
                var retailCents = firstRow.GetProperty("appliedRetailCents").GetInt32();
                ContractValidators.ValidateGrossMarginInvariant(
                    detail.Envelope!.Data.GetProperty("pricingAnalysis"),
                    [],
                    retailCents,
                    new SupplierQuoteSpec(950, 150));
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client, validateExactPricing: false);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH, validateExactPricing: true);
    }

    [Fact]
    public async Task T3_P07_F5_F6_BatchSourcingMarginToMapReduceBatchAiReview()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t3_p07_{Guid.NewGuid():N}"[..16];

        async Task RunTestAsync(WizstarApiClient client)
        {
            List<long> ids;
            if (config.IsLiveMode)
            {
                string[] liveTitles = ["宠物保暖加绒卫衣", "宠物防风保暖棉服", "宠物秋冬针织毛衣"];
                var liveItems = Enumerable.Range(1, 12).Select(i => new
                {
                    productId = $"{taskId}_p_{i:D3}",
                    title = $"【{taskId}_{i:D2}】{liveTitles[(i - 1) % liveTitles.Length]}",
                    imageUrl = (string?)null,
                    priceMinCents = 2500 + (i * 50),
                    priceSuggestedCents = 3800 + (i * 50),
                    priceMaxCents = 4800 + (i * 50),
                    orders = 1000 - i * 4,
                    rank = i,
                }).ToArray();
                var ingestLive = await client.InternalIngestCandidatesAsync(new { taskId, sourceServer = "e2e-t3", items = liveItems });
                Assert.True(ingestLive.IsOkEnvelope, $"Ingest failed: {ingestLive.RawBody}");
                var listLive = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=50");
                Assert.True(listLive.IsOkEnvelope);
                ids = listLive.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
                Assert.Equal(12, ids.Count);
            }
            else
            {
                ids = await SeedCandidatesAsync(client, taskId, 12);
            }
            object batchPayload = config.IsLiveMode
                ? new { candidateIds = ids, mode = "keyword", concurrency = 1, delayMs = 6000, format = "json" }
                : new { candidateIds = ids, format = "json" };
            var sourceRes = await client.BatchSourceAsync(batchPayload);
            Assert.True(sourceRes.IsOkEnvelope, $"BatchSource failed: {sourceRes.RawBody}");
            ContractValidators.ValidateBatchSourcingPayload(sourceRes.Envelope!.Data, "json");
            var srcSummary = sourceRes.Envelope.Data.GetProperty("summary");
            Assert.Equal(0, srcSummary.GetProperty("failedCount").GetInt32());
            Assert.True(
                srcSummary.GetProperty("sourcedFrom1688").GetInt32() + srcSummary.GetProperty("reusedExisting").GetInt32() >= 1,
                $"Expected sourcedFrom1688 + reusedExisting >= 1: {sourceRes.RawBody}");

            var aiRes = await client.BatchAiReviewAsync(new { candidateIds = ids, batchSize = 10, format = "json" });
            Assert.True(aiRes.IsOkEnvelope, $"BatchAiReview failed: {aiRes.RawBody}");
            ContractValidators.ValidateBatchAiReviewPayload(aiRes.Envelope!.Data, "json");
            Assert.Equal(12, aiRes.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());

            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
            foreach (var row in list.Envelope!.Data.GetProperty("rows").EnumerateArray())
            {
                ContractValidators.ValidateAiReviewRecord(row);
            }
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(
                config,
                requireLiveChatMode: true,
                timeout: TimeSpan.FromMinutes(10));
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task T3_P08_F6_F7_BatchAiReviewWithAgentRunnerMultiTurnFolding()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var conv = $"t3-p08-{Guid.NewGuid():N}"[..20];
            var chat = await client.ChatAgentAsync("analyst", new
            {
                message = "请分步查询候选池并调用 Api-Review.batch_ai_review 对前2条商品做AI初审汇总。",
                conversationId = conv,
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var ids = await SeedCandidatesAsync(clientH, $"t3_p08_{Guid.NewGuid():N}"[..16], 10);
        var aiRes = await clientH.BatchAiReviewAsync(new { candidateIds = ids, batchSize = 10 });
        Assert.True(aiRes.IsOkEnvelope);
        var aiSummary = aiRes.Envelope!.Data.GetProperty("summary");
        var reviewedCount = aiSummary.GetProperty("reviewedCount").GetInt32();
        var passedCount = aiSummary.GetProperty("passedCount").GetInt32();
        Assert.Equal(10, reviewedCount);

        var foldPrompt = $"基于AI初审结果(reviewed={reviewedCount}, passed={passedCount}, firstCandidateId={ids[0]})执行多轮工具分析。";
        var foldRun = await clientH.PostAsync<JsonElement>("/api/harness/agents/analyst/multi-turn-fold-run", new
        {
            turns = 4,
            keepLastTurns = 2,
            includeErrorTurn = true,
            userPrompt = foldPrompt,
        });
        Assert.True(foldRun.IsOkEnvelope);
        var lastReq = stack.Api.LlmRequests[^1];
        Assert.Contains($"reviewed={reviewedCount}", lastReq.Messages[1]!["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains($"firstCandidateId={ids[0]}", lastReq.Messages[1]!["content"]!.GetValue<string>(), StringComparison.Ordinal);
        var toolMsgs = lastReq.Messages.Where(m => m?["role"]?.GetValue<string>() == "tool").ToList();
        Assert.Equal(3, toolMsgs.Count);
        Assert.StartsWith("[folded", toolMsgs[0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task T3_P09_F5_F9_BatchSourcingOfferIdTo1688FullOfferCollect()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = new McpJsonRpcProbe(config.Mcp1688Url, timeout: TimeSpan.FromSeconds(90));
            await probe.InitializeAsync();
            await probe.SendInitializedNotificationAsync();
            var offerRes = await probe.CallToolAsync("get_offer", new { offerId = "674199987929" });
            Assert.False(offerRes.IsError);
            ContractValidators.ValidateOffer1688DetailData(offerRes.ToolEnvelopeJson!.Value.GetProperty("data"));
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var ids = await SeedCandidatesAsync(clientH, $"t3_p09_{Guid.NewGuid():N}"[..16], 2);
        var batch = await clientH.BatchSourceAsync(new { candidateIds = ids, format = "json" });
        var offerId = batch.Envelope!.Data.GetProperty("items")[0].GetProperty("bestOfferId").GetString()!;

        using var probeH = new McpJsonRpcProbe(stack.Mcp1688.BaseUrl);
        await probeH.InitializeAsync();
        await probeH.SendInitializedNotificationAsync();
        var offer = await probeH.CallToolAsync("get_offer", new { offerId });
        Assert.False(offer.IsError);
        ContractValidators.ValidateOffer1688DetailData(offer.ToolEnvelopeJson!.Value.GetProperty("data"));
    }

    [Fact]
    public async Task T3_P12_F11_F12_StoreCredentialDecryptionToXShopCredential()
    {
        var config = E2ETestConfig.FromEnvironment();
        var creds = config.ParseApiKeyFile();

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var verify = await client.VerifyShopAsync("wx_jjlp");
            Assert.True(verify.IsOkEnvelope);
            ContractValidators.ValidateStoreVerifyData(verify.Envelope!.Data, "wx_jjlp");
            Assert.DoesNotContain(creds.AppSecret, verify.RawBody, StringComparison.Ordinal);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        stack.WeChatUpstream.ConfigureAppSecret(creds.AppId, creds.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);

        var verifyH = await clientH.VerifyShopAsync("wx_jjlp");
        Assert.True(verifyH.IsOkEnvelope);
        ContractValidators.ValidateStoreVerifyData(verifyH.Envelope!.Data, "wx_jjlp");

        var toolCall = Assert.Single(stack.WxShop.Calls, c => c.RpcMethod == "tools/call");
        Assert.False(string.IsNullOrWhiteSpace(toolCall.ShopCredentialHeader));
        Assert.DoesNotContain(creds.AppSecret, verifyH.RawBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T3_P13_F12_F13_VerifiedStoreToStudioAndListingBackend()
    {
        var config = E2ETestConfig.FromEnvironment();
        async Task RunTestAsync(WizstarApiClient client)
        {
            var verify = await client.VerifyShopAsync("wx_jjlp");
            Assert.True(verify.IsOkEnvelope);

            var ids = await SeedCandidatesAsync(client, $"t3_p13_{Guid.NewGuid():N}"[..16], 1, includeImage: false);
            var promoted = await client.PromoteSelectionCandidateAsync(ids[0], new { shopId = "wx_jjlp" });
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();

            var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope, collect.RawBody);

            var draft = await client.CreateDraftListingAsync(new { projectId, shopId = "wx_jjlp", listing = 0 });
            Assert.True(draft.IsOkEnvelope, draft.RawBody);
            ContractValidators.ValidateDraftListingResultData(draft.Envelope!.Data, "wx_jjlp");
            var listingObj = draft.Envelope.Data.GetProperty("listing");
            var listingId = listingObj.GetProperty("id").GetInt64();
            var onlinePid = listingObj.GetProperty("onlineProductId").GetString()!;

            var sync = await client.SyncListingAsync(listingId);
            Assert.True(sync.IsOkEnvelope, sync.RawBody);
            ContractValidators.ValidateListingSyncResultData(sync.Envelope!.Data, onlinePid);
        }

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await RunTestAsync(client);
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var credsH = config.ParseApiKeyFile();
        stack.WeChatUpstream.ConfigureAppSecret(credsH.AppId, credsH.AppSecret);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        await RunTestAsync(clientH);
    }

    [Fact]
    public async Task T3_P14_F13_F14_StudioListingApisToDesktopUiDomIpc()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var idsLive = await SeedCandidatesAsync(client, $"t3_p14_{Guid.NewGuid():N}"[..16], 1);
            var promotedLive = await client.PromoteSelectionCandidateAsync(idsLive[0]);
            Assert.True(promotedLive.IsOkEnvelope, promotedLive.RawBody);
            var projectIdLive = promotedLive.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
            var collectLive = await client.Collect1688ForProjectAsync(projectIdLive, new { offerId = "674199987929" });
            Assert.True(collectLive.IsOkEnvelope, collectLive.RawBody);

            var rStudio = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_04");
            E2ETestHelpers.AssertNodeTestPassed(rStudio, "T3_P14 studio live");
            var rList = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_05");
            E2ETestHelpers.AssertNodeTestPassed(rList, "T3_P14 listing live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var ids = await SeedCandidatesAsync(clientH, $"t3_p14_{Guid.NewGuid():N}"[..16], 1);
        var promoted = await clientH.PromoteSelectionCandidateAsync(ids[0]);
        var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
        await clientH.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var resStudio = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_04");
        E2ETestHelpers.AssertNodeTestPassed(resStudio, "T3_P14 studio harness");

        var resListing = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_05");
        E2ETestHelpers.AssertNodeTestPassed(resListing, "T3_P14 listing harness");
    }

    [Fact]
    public async Task T3_P15_F12_F14_StoreManagementBackendToDesktopUiStoreScope()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            var rShell = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_02");
            E2ETestHelpers.AssertNodeTestPassed(rShell, "T3_P15 shell live");
            var rStores = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_03");
            E2ETestHelpers.AssertNodeTestPassed(rStores, "T3_P15 stores live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var rShellH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_02");
        E2ETestHelpers.AssertNodeTestPassed(rShellH, "T3_P15 shell harness");

        var rStoresH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_03");
        E2ETestHelpers.AssertNodeTestPassed(rStoresH, "T3_P15 stores harness");
    }

    [Fact]
    public async Task T3_P16_F4_F13_F14_CandidateShortlistPromoteAcrossSourcingAndStudioUi()
    {
        var config = E2ETestConfig.FromEnvironment();
        var nodeDir = E2ETestHelpers.ResolveNodeTestDirectory();

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, $"t3_p16_{Guid.NewGuid():N}"[..16], 1);
            var promoted = await client.PromoteSelectionCandidateAsync(ids[0]);
            Assert.True(promoted.IsOkEnvelope);
            var projectId = promoted.Envelope!.Data.GetProperty("project").GetProperty("id").GetInt64();
            var collect = await client.Collect1688ForProjectAsync(projectId, new { offerId = "674199987929" });
            Assert.True(collect.IsOkEnvelope, collect.RawBody);
            var rUi = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], config, null, null, "F14_T1_04");
            E2ETestHelpers.AssertNodeTestPassed(rUi, "T3_P16 live");
            return;
        }

        await using var stack = await E2ETestHelpers.StartMockPipelineStackAsync(seedApiKeyFilePath: config.ApiKeyFilePath);
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(stack.Api);
        var idsH = await SeedCandidatesAsync(clientH, $"t3_p16_{Guid.NewGuid():N}"[..16], 2);
        var promotedH = await clientH.PromoteSelectionCandidateAsync(idsH[0]);
        Assert.True(promotedH.IsOkEnvelope);

        var cfg = E2ETestConfig.ForHarness(stack.Api.BaseUrl);
        var rStudioH = await NodeTestBridge.RunAsync(nodeDir, ["desktop-ui-e2e.test.mjs"], cfg, ExternalHarnessEnv, null, "F14_T1_04");
        E2ETestHelpers.AssertNodeTestPassed(rStudioH, "T3_P16 harness");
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
