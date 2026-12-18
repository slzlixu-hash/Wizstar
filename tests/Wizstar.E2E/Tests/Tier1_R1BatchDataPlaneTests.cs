using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier1_R1BatchDataPlaneTests
{
    private static readonly string[] AllowedRiskLevels = ["none", "low", "medium", "high"];
    private static readonly string[] TabularFormats = ["markdown", "tsv"];

    private static async Task<List<long>> SeedCandidatesAsync(
        WizstarApiClient client,
        string taskId,
        int count,
        string? titlePrefix = null)
    {
        var items = Enumerable.Range(1, count).Select(i => new
        {
            productId = $"{taskId}_p_{i:D3}",
            title = $"{titlePrefix ?? "宠物保暖卫衣"}_{i:D3}_{Guid.NewGuid().ToString("N")[..4]}",
            imageUrl = $"https://img.example.com/{taskId}_{i}.jpg",
            priceMinCents = 2500 + (i * 100),
            priceSuggestedCents = 3500 + (i * 100),
            priceMaxCents = 4500 + (i * 100),
            orders = 100 + i * 15,
            rank = i,
        }).ToArray();

        var ingest = await client.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e-seed",
            items,
        });
        Assert.True(ingest.IsOkEnvelope, $"Ingest failed: {ingest.RawBody}");

        var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit={Math.Max(50, count)}");
        Assert.True(list.IsOkEnvelope);
        return list.Envelope!.Data.GetProperty("rows").EnumerateArray()
            .Select(r => r.GetProperty("id").GetInt64())
            .ToList();
    }

    private static Task<MockMcpContractServer> StartMock1688ServerAsync(
        Func<JsonObject, ShopCredentialInfo?, Task<JsonObject>>? searchByImageHandler = null,
        Func<JsonObject, ShopCredentialInfo?, Task<JsonObject>>? searchProductsHandler = null)
    {
        return StartServerAsync();

        async Task<MockMcpContractServer> StartServerAsync()
        {
            var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
            {
                ServerName = "mock-mcp-1688",
                RequireSessionId = false,
            });
            mcp.ClearTools();
            mcp.RegisterTool(new MockMcpToolDefinition(
                "search_by_image",
                "Image search on 1688",
                "read",
                searchByImageHandler ?? ((args, _) => Task.FromResult(new JsonObject
                {
                    ["offers"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["offerId"] = "674199987929",
                            ["supplierName"] = "义乌宠衣源头厂",
                            ["unitPriceCents"] = 950,
                            ["shippingFeeCents"] = 150,
                            ["moq"] = 2,
                        },
                    },
                }))));
            mcp.RegisterTool(new MockMcpToolDefinition(
                "search_products",
                "Keyword search on 1688",
                "read",
                searchProductsHandler ?? ((args, _) => Task.FromResult(new JsonObject
                {
                    ["offers"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["offerId"] = "700112233445",
                            ["supplierName"] = "杭州宠物织造厂",
                            ["unitPriceCents"] = 1100,
                            ["shippingFeeCents"] = 0,
                            ["moq"] = 1,
                        },
                    },
                }))));
            return mcp;
        }
    }

    [Fact]
    public async Task F4_CandidatePool_IngestAndQueryByTaskStatusKeyword_RoundTrip()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f4_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 5, "测试宠物雨衣");
            Assert.Equal(5, ids.Count);

            var query = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&status=pending&keyword={Uri.EscapeDataString("宠物雨衣")}");
            Assert.True(query.IsOkEnvelope);
            Assert.Equal(5, query.Envelope!.Data.GetProperty("rows").GetArrayLength());
            Assert.True(query.Envelope.Data.GetProperty("summary").TryGetProperty("pendingCount", out _));
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 5, "测试宠物雨衣");
        Assert.Equal(5, idsH.Count);

        var queryH = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&status=pending&keyword={Uri.EscapeDataString("宠物雨衣")}");
        Assert.True(queryH.IsOkEnvelope);
        ContractValidators.ValidateApiEnvelope(JsonSerializer.SerializeToElement(queryH.Envelope, WizstarApiClient.WireJsonOptions), expectSuccess: true);
        Assert.Equal(5, queryH.Envelope!.Data.GetProperty("rows").GetArrayLength());
        Assert.Equal(5, queryH.Envelope.Data.GetProperty("summary").GetProperty("pendingCount").GetInt32());
    }

    [Fact]
    public async Task F4_CandidatePool_ToolQuery_ReturnsCompactMarkdownAndTsvTables()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请调用 Api-CandidatePool.query_candidates 工具（format='markdown'）查看前5条候选商品。",
                conversationId = $"e2e-f4-tbl-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var taskId = $"t1_f4tbl_{Guid.NewGuid():N}"[..16];
        await SeedCandidatesAsync(clientH, taskId, 4);

        foreach (var fmt in TabularFormats)
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
            {
                taskId,
                format = fmt,
                limit = 10,
            });
            var env = res.Envelope!.Data;
            ContractValidators.ValidateToolEnvelope(env, expectSuccess: true);
            ContractValidators.ValidateCandidatePoolPayload(env.GetProperty("data"), fmt);
        }
    }

    [Fact]
    public async Task F4_CandidatePool_FilterByPriceRangeHasSupplierAndMinMargin()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f4flt_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 3);
            await client.AddCandidateSupplierAsync(ids[0], new { providerCode = "1688", offerId = $"o_{ids[0]}", supplierName = "测试厂", unitPriceCents = 800, shippingFeeCents = 100, moq = 1, isSelected = true });
            await client.AddCandidateMarketPriceAsync(ids[0], new { platformCode = "douyin", salePriceCents = 4990 });

            var res = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&hasSupplier=yes&priceMin=30&priceMax=50");
            Assert.True(res.IsOkEnvelope);
            Assert.True(res.Envelope!.Data.GetProperty("rows").GetArrayLength() >= 1);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 3);
        await clientH.AddCandidateSupplierAsync(idsH[0], new { offerId = "o_hi", unitPriceCents = 800, shippingFeeCents = 100, isSelected = true });
        await clientH.AddCandidateMarketPriceAsync(idsH[0], new { salePriceCents = 4990 });
        await clientH.AddCandidateSupplierAsync(idsH[1], new { offerId = "o_lo", unitPriceCents = 3500, shippingFeeCents = 200, isSelected = true });
        await clientH.AddCandidateMarketPriceAsync(idsH[1], new { salePriceCents = 3900 });

        var query = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
        {
            taskId,
            hasSupplier = true,
            priceMinCents = 3500,
            priceMaxCents = 4500,
            minMarginRate = 0.35,
            format = "json",
        });
        var data = query.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateCandidatePoolPayload(data, "json");
        var items = data.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        ContractValidators.ValidateGrossMarginInvariant(items[0], [4990], 3600, new SupplierQuoteSpec(800, 100));
    }

    [Fact]
    public async Task F4_CandidatePool_SortAndPaginate_JsonAndTableConsistency()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f4pg_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            await SeedCandidatesAsync(client, taskId, 6);
            var res = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&sortBy=orders&sortDir=desc&limit=3");
            Assert.True(res.IsOkEnvelope);
            var rows = res.Envelope!.Data.GetProperty("rows");
            Assert.Equal(3, rows.GetArrayLength());
            Assert.True(rows[0].GetProperty("metrics").GetProperty("orders").GetInt32() >= rows[1].GetProperty("metrics").GetProperty("orders").GetInt32());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var ids = await SeedCandidatesAsync(clientH, taskId, 12);
        for (var i = 0; i < ids.Count; i++)
        {
            await clientH.AddCandidateSupplierAsync(ids[i], new { offerId = $"o_{i}", unitPriceCents = 600 + i * 150, shippingFeeCents = 100, isSelected = true });
            await clientH.AddCandidateMarketPriceAsync(ids[i], new { salePriceCents = 4500 });
        }

        var p1 = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new { taskId, sortBy = "margin", sortDir = "desc", offset = 0, limit = 5, format = "json" });
        var p1Data = p1.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateCandidatePoolPayload(p1Data, "json");
        Assert.Equal(12, p1Data.GetProperty("totalMatched").GetInt32());
        Assert.True(p1Data.GetProperty("hasMore").GetBoolean());
        var items1 = p1Data.GetProperty("items");
        Assert.True(items1[0].GetProperty("grossMarginRate").GetDouble() >= items1[1].GetProperty("grossMarginRate").GetDouble());

        var pLast = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new { taskId, sortBy = "margin", sortDir = "desc", offset = 10, limit = 5, format = "json" });
        Assert.False(pLast.Envelope!.Data.GetProperty("data").GetProperty("hasMore").GetBoolean());
        Assert.Equal(2, pLast.Envelope.Data.GetProperty("data").GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task F4_CandidatePool_UrlImportAndDetailView_PersistsAndComputesPricing()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f4url_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var imp = await client.ImportCandidateUrlsAsync(new
            {
                rawUrls = $"https://detail.1688.com/offer/674199987929.html?t={taskId} | 测试宠物雨衣_{taskId} | 49.90",
                taskId,
                note = "e2e",
                shortlistDirectly = false,
            });
            Assert.True(imp.IsOkEnvelope, imp.RawBody);
            var cid = imp.Envelope!.Data.GetProperty("items")[0].GetProperty("id").GetInt64();
            var detail = await client.GetSelectionCandidateDetailAsync(cid);
            Assert.True(detail.IsOkEnvelope);
            Assert.Equal(4990, detail.Envelope!.Data.GetProperty("pricingAnalysis").GetProperty("recommendedRetailCents").GetInt32());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var impH = await clientH.ImportCandidateUrlsAsync(new
        {
            rawUrls = $"https://detail.1688.com/offer/674199987929.html?t={taskId} | 测试宠物雨衣_{taskId} | 49.90",
            taskId,
        });
        Assert.True(impH.IsOkEnvelope);
        var cidH = impH.Envelope!.Data.GetProperty("items")[0].GetProperty("id").GetInt64();

        var detailH = await clientH.GetSelectionCandidateDetailAsync(cidH);
        Assert.True(detailH.IsOkEnvelope);
        Assert.Equal(4990, detailH.Envelope!.Data.GetProperty("marketPrices")[0].GetProperty("salePriceCents").GetInt32());
        var pricing = detailH.Envelope.Data.GetProperty("pricingAnalysis");
        Assert.Equal(4990, pricing.GetProperty("recommendedRetailCents").GetInt32());
        ContractValidators.ValidateGrossMarginInvariant(pricing, [4990], 4990, null);
    }

    [Fact]
    public async Task F5_BatchSource_Endpoint_SourcingAndGrossMarginExactMatch()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f5_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 1, "宠物冬装卫衣");
            await client.AddCandidateMarketPriceAsync(ids[0], new { platformCode = "douyin", salePriceCents = 3990 });
            await client.AddCandidateMarketPriceAsync(ids[0], new { platformCode = "douyin", salePriceCents = 4001 });

            var res = await client.BatchSourceAsync(new
            {
                candidateIds = new[] { ids[0] },
                mode = "keyword",
                format = "json",
            });
            Assert.True(res.IsOkEnvelope, $"Live batch-source failed: {res.RawBody}");
            ContractValidators.ValidateBatchSourcingPayload(res.Envelope!.Data, "json");
            var summary = res.Envelope.Data.GetProperty("summary");
            Assert.Equal(0, summary.GetProperty("failedCount").GetInt32());
            Assert.True(
                summary.GetProperty("sourcedFrom1688").GetInt32() + summary.GetProperty("reusedExisting").GetInt32() >= 1,
                $"Expected sourcedFrom1688 + reusedExisting >= 1: {res.RawBody}");
            return;
        }

        await using var mcp1688 = await StartMock1688ServerAsync();
        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 1, "宠物冬装卫衣");
        await clientH.AddCandidateMarketPriceAsync(idsH[0], new { salePriceCents = 3990 });
        await clientH.AddCandidateMarketPriceAsync(idsH[0], new { salePriceCents = 4001 });

        var resH = await clientH.BatchSourceAsync(new
        {
            candidateIds = new[] { idsH[0] },
            mode = "auto",
            format = "json",
        });
        Assert.True(resH.IsOkEnvelope);
        ContractValidators.ValidateBatchSourcingPayload(resH.Envelope!.Data, "json");
        Assert.Equal(1, resH.Envelope.Data.GetProperty("summary").GetProperty("sourcedFrom1688").GetInt32());

        var detail = await clientH.GetSelectionCandidateDetailAsync(idsH[0]);
        ContractValidators.ValidateGrossMarginInvariant(
            detail.Envelope!.Data.GetProperty("pricingAnalysis"),
            [3990, 4001],
            3600,
            new SupplierQuoteSpec(950, 150));
    }

    [Fact]
    public async Task F5_BatchSource_ReusesExistingQuotes_WhenNotForceRefreshed()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f5reuse_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 1);
            await client.AddCandidateSupplierAsync(ids[0], new { providerCode = "1688", offerId = $"manual_{ids[0]}", supplierName = "已有厂", unitPriceCents = 1000, shippingFeeCents = 0, moq = 1, isSelected = true });

            var res = await client.BatchSourceAsync(new { candidateIds = new[] { ids[0] }, forceRefresh = false, format = "json" });
            Assert.True(res.IsOkEnvelope);
            Assert.Equal(1, res.Envelope!.Data.GetProperty("summary").GetProperty("reusedExisting").GetInt32());
            Assert.Equal(0, res.Envelope.Data.GetProperty("summary").GetProperty("sourcedFrom1688").GetInt32());
            return;
        }

        await using var mcp1688 = await StartMock1688ServerAsync();
        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 1);

        var first = await clientH.BatchSourceAsync(new { candidateIds = new[] { idsH[0] }, forceRefresh = false, format = "json" });
        Assert.Equal(1, first.Envelope!.Data.GetProperty("summary").GetProperty("sourcedFrom1688").GetInt32());
        var callCountAfterFirst = mcp1688.Calls.Count;

        var second = await clientH.BatchSourceAsync(new { candidateIds = new[] { idsH[0] }, forceRefresh = false, format = "json" });
        Assert.Equal(1, second.Envelope!.Data.GetProperty("summary").GetProperty("reusedExisting").GetInt32());
        Assert.Equal(0, second.Envelope.Data.GetProperty("summary").GetProperty("sourcedFrom1688").GetInt32());
        Assert.Equal(callCountAfterFirst, mcp1688.Calls.Count);
    }

    [Fact]
    public async Task F5_BatchSource_ForceRefresh_PreservesManualIsSelected()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f5sel_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 1);
            var q1 = await client.AddCandidateSupplierAsync(ids[0], new { providerCode = "1688", offerId = $"q1_{ids[0]}", supplierName = "手工首选厂", unitPriceCents = 2500, shippingFeeCents = 200, moq = 1, isSelected = true });
            var q1Id = q1.Envelope!.Data.GetProperty("id").GetInt64();
            await client.SelectCandidateSupplierAsync(ids[0], q1Id);

            var res = await client.BatchSourceAsync(new { candidateIds = new[] { ids[0] }, forceRefresh = true, mode = "keyword", format = "json" });
            Assert.True(res.IsOkEnvelope);
            var detail = await client.GetSelectionCandidateDetailAsync(ids[0]);
            var selected = detail.Envelope!.Data.GetProperty("suppliers").EnumerateArray().First(s => s.GetProperty("isSelected").GetBoolean());
            Assert.Equal(q1Id, selected.GetProperty("id").GetInt64());
            return;
        }

        await using var mcp1688 = await StartMock1688ServerAsync();
        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 1);

        var qA = await clientH.AddCandidateSupplierAsync(idsH[0], new { offerId = "manual_expensive", unitPriceCents = 2800, shippingFeeCents = 200, isSelected = true });
        var qAId = qA.Envelope!.Data.GetProperty("id").GetInt64();

        var refresh = await clientH.BatchSourceAsync(new { candidateIds = new[] { idsH[0] }, forceRefresh = true, format = "json" });
        Assert.True(refresh.IsOkEnvelope);
        var detailH = await clientH.GetSelectionCandidateDetailAsync(idsH[0]);
        var suppliers = detailH.Envelope!.Data.GetProperty("suppliers").EnumerateArray().ToList();
        Assert.True(suppliers.Count >= 2);
        var selectedH = suppliers.Single(s => s.GetProperty("isSelected").GetBoolean());
        Assert.Equal(qAId, selectedH.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task F5_BatchSource_ImageFallbackToKeyword_AndOfferDeduplication()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f5fb_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = $"fb_{Guid.NewGuid():N}"[..10], title = $"宠物保暖棉服_{taskId}", imageUrl = (string?)null, priceMinCents = 3000, priceSuggestedCents = 3900, priceMaxCents = 4900 } },
            });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var listed = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
            Assert.True(listed.IsOkEnvelope);
            var cid = listed.Envelope!.Data.GetProperty("rows")[0].GetProperty("id").GetInt64();
            var res = await client.BatchSourceAsync(new { candidateIds = new[] { cid }, mode = "auto", format = "json" });
            Assert.True(res.IsOkEnvelope);
            Assert.Equal(0, res.Envelope!.Data.GetProperty("summary").GetProperty("failedCount").GetInt32());
            return;
        }

        await using var mcp1688 = await StartMock1688ServerAsync(
            searchByImageHandler: (_, _) => Task.FromResult(new JsonObject { ["offers"] = new JsonArray() }),
            searchProductsHandler: (_, _) => Task.FromResult(new JsonObject
            {
                ["offers"] = new JsonArray
                {
                    new JsonObject { ["offerId"] = "dup_111", ["supplierName"] = "厂A", ["unitPriceCents"] = 900, ["shippingFeeCents"] = 0, ["moq"] = 1 },
                    new JsonObject { ["offerId"] = "dup_111", ["supplierName"] = "厂A", ["unitPriceCents"] = 900, ["shippingFeeCents"] = 0, ["moq"] = 1 },
                },
            }));

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 1);

        var resH = await clientH.BatchSourceAsync(new { candidateIds = new[] { idsH[0] }, mode = "auto", format = "json" });
        Assert.True(resH.IsOkEnvelope);
        Assert.Equal(0, resH.Envelope!.Data.GetProperty("summary").GetProperty("failedCount").GetInt32());
        Assert.Equal(1, resH.Envelope.Data.GetProperty("summary").GetProperty("sourcedFrom1688").GetInt32());

        var detailH = await clientH.GetSelectionCandidateDetailAsync(idsH[0]);
        Assert.Equal(1, detailH.Envelope!.Data.GetProperty("suppliers").GetArrayLength());
    }

    [Fact]
    public async Task F5_BatchSource_CustomAssumptions_AndMarkdownTsvFormats()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f5fmt_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ids = await SeedCandidatesAsync(client, taskId, 1);
            await client.AddCandidateSupplierAsync(ids[0], new { providerCode = "1688", offerId = $"fmt_{ids[0]}", supplierName = "厂", unitPriceCents = 1000, shippingFeeCents = 200, moq = 1, isSelected = true });
            await client.AddCandidateMarketPriceAsync(ids[0], new { platformCode = "douyin", salePriceCents = 5000 });

            foreach (var fmt in TabularFormats)
            {
                var res = await client.BatchSourceAsync(new
                {
                    candidateIds = new[] { ids[0] },
                    targetMarginRate = 0.25,
                    fulfillmentShippingCents = 500,
                    adRate = 0.10,
                    format = fmt,
                });
                Assert.True(res.IsOkEnvelope);
                ContractValidators.ValidateBatchSourcingPayload(res.Envelope!.Data, fmt);
            }
            return;
        }

        await using var mcp1688 = await StartMock1688ServerAsync();
        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 1);
        await clientH.AddCandidateMarketPriceAsync(idsH[0], new { salePriceCents = 5000 });

        var custom = new PricingAssumptionsSpec(TargetMarginRate: 0.25, FulfillmentShippingCents: 500, AdRate: 0.10);
        var jsonRes = await clientH.BatchSourceAsync(new
        {
            candidateIds = new[] { idsH[0] },
            targetMarginRate = custom.TargetMarginRate,
            fulfillmentShippingCents = custom.FulfillmentShippingCents,
            adRate = custom.AdRate,
            format = "json",
        });
        ContractValidators.ValidateBatchSourcingPayload(jsonRes.Envelope!.Data, "json");
        ContractValidators.ValidateGrossMarginInvariant(
            jsonRes.Envelope.Data.GetProperty("items")[0],
            [5000],
            3600,
            new SupplierQuoteSpec(950, 150),
            custom);

        foreach (var fmt in TabularFormats)
        {
            var tabRes = await clientH.BatchSourceAsync(new
            {
                candidateIds = new[] { idsH[0] },
                targetMarginRate = custom.TargetMarginRate,
                fulfillmentShippingCents = custom.FulfillmentShippingCents,
                adRate = custom.AdRate,
                format = fmt,
            });
            ContractValidators.ValidateBatchSourcingPayload(tabRes.Envelope!.Data, fmt);
        }
    }

    [Fact]
    public async Task F6_BatchAiReview_Endpoint_PersistsFieldsAndSchema()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f6_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var ids = await SeedCandidatesAsync(client, taskId, 3);
            var res = await client.BatchAiReviewAsync(new { candidateIds = ids, batchSize = 10, format = "json" });
            Assert.True(res.IsOkEnvelope, $"batch-ai-review failed: {res.RawBody}");
            ContractValidators.ValidateBatchAiReviewPayload(res.Envelope!.Data, "json");

            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
            Assert.True(list.IsOkEnvelope);
            var row = list.Envelope!.Data.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("id").GetInt64() == ids[0]);
            ContractValidators.ValidateAiReviewRecord(row);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 3);

        var resH = await clientH.BatchAiReviewAsync(new { candidateIds = idsH, batchSize = 10, format = "json" });
        Assert.True(resH.IsOkEnvelope);
        ContractValidators.ValidateBatchAiReviewPayload(resH.Envelope!.Data, "json");

        var listH = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
        Assert.True(listH.IsOkEnvelope);
        var rowH = listH.Envelope!.Data.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("id").GetInt64() == idsH[0]);
        ContractValidators.ValidateAiReviewRecord(rowH);
    }

    [Fact]
    public async Task F6_BatchAiReview_MapReduce_ProcessesOver10ItemsIn10ItemBatches()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f6mr_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            await SeedCandidatesAsync(client, taskId, 25);
            var res = await client.BatchAiReviewAsync(new { taskId, batchSize = 10, format = "json" });
            Assert.True(res.IsOkEnvelope);
            ContractValidators.ValidateBatchAiReviewPayload(res.Envelope!.Data, "json");
            Assert.Equal(25, res.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
            Assert.Equal(3, res.Envelope.Data.GetProperty("summary").GetProperty("batchesTotal").GetInt32());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        await SeedCandidatesAsync(clientH, taskId, 25);

        var resH = await clientH.BatchAiReviewAsync(new { taskId, batchSize = 10, format = "json" });
        Assert.True(resH.IsOkEnvelope);
        ContractValidators.ValidateBatchAiReviewPayload(resH.Envelope!.Data, "json");
        var sumH = resH.Envelope.Data.GetProperty("summary");
        Assert.Equal(25, sumH.GetProperty("totalProcessed").GetInt32());
        Assert.Equal(3, sumH.GetProperty("batchesTotal").GetInt32());
        Assert.True(sumH.TryGetProperty("highRiskCount", out _));
    }

    [Fact]
    public async Task F6_BatchAiReview_ClassifiesRiskLevelsAndSellingPoints()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f6rk_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[]
                {
                    new { productId = $"rk1_{Guid.NewGuid():N}"[..10], title = $"Nike 耐克联名宠物卫衣_{taskId}", priceMinCents = 4900, priceSuggestedCents = 5900, priceMaxCents = 6900 },
                    new { productId = $"rk2_{Guid.NewGuid():N}"[..10], title = $"纯棉加绒宠物秋衣_{taskId}", priceMinCents = 1900, priceSuggestedCents = 2900, priceMaxCents = 3900 },
                },
            });
            var res = await client.BatchAiReviewAsync(new { taskId, batchSize = 10, format = "json" });
            Assert.True(res.IsOkEnvelope);
            ContractValidators.ValidateBatchAiReviewPayload(res.Envelope!.Data, "json");
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = new[]
            {
                new { productId = "rk_brand", title = "Nike 耐克联名宠物卫衣", priceMinCents = 4900, priceSuggestedCents = 5900, priceMaxCents = 6900 },
                new { productId = "rk_plain", title = "纯棉加绒宠物秋衣", priceMinCents = 1900, priceSuggestedCents = 2900, priceMaxCents = 3900 },
            },
        });

        var resH = await clientH.BatchAiReviewAsync(new { taskId, batchSize = 10, format = "json" });
        ContractValidators.ValidateBatchAiReviewPayload(resH.Envelope!.Data, "json");

        foreach (var level in AllowedRiskLevels)
        {
            using var validDoc = JsonDocument.Parse($$"""
            {
              "aiReviewStatus": "passed",
              "infringeRiskLevel": "{{level}}",
              "infringeReason": "ok",
              "sellingPointsJson": ["保暖","防风"],
              "aiSummary": "summary",
              "aiReviewedAt": "2026-11-28T15:00:00Z"
            }
            """);
            ContractValidators.ValidateAiReviewRecord(validDoc.RootElement);
        }
    }

    [Fact]
    public async Task F6_BatchAiReview_CompositeTool_InvokableByAgent()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请确认你可以调用 Api-Review.batch_ai_review 工具并对少量候选商品执行初审。",
                conversationId = $"e2e-f6-tool-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var scout = await clientH.GetAgentAsync("scout");
        var allowed = scout.Envelope!.Data.GetProperty("allowedTools").EnumerateArray().Select(t => t.GetString()).ToList();
        Assert.Contains("Api-Review.batch_ai_review", allowed);

        var taskId = $"t1_f6tl_{Guid.NewGuid():N}"[..16];
        await SeedCandidatesAsync(clientH, taskId, 3);
        var res = await clientH.BatchAiReviewAsync(new { taskId, batchSize = 10 });
        Assert.True(res.IsOkEnvelope);
        Assert.True(res.RawBody.Length <= 16000);
        ContractValidators.ValidateBatchAiReviewPayload(res.Envelope!.Data, "markdown");
    }

    [Fact]
    public async Task F6_BatchAiReview_IdempotentSkipWhenOnlyUnreviewedTrue()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t1_f6idem_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            await SeedCandidatesAsync(client, taskId, 2);
            var r1 = await client.BatchAiReviewAsync(new { taskId, onlyUnreviewed = true });
            Assert.True(r1.IsOkEnvelope);
            ContractValidators.ValidateBatchAiReviewPayload(r1.Envelope!.Data, "markdown");
            Assert.Equal(2, r1.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());

            var r2 = await client.BatchAiReviewAsync(new { taskId, onlyUnreviewed = true });
            Assert.True(r2.IsOkEnvelope);
            ContractValidators.ValidateBatchAiReviewPayload(r2.Envelope!.Data, "markdown");
            Assert.Equal(0, r2.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var idsH = await SeedCandidatesAsync(clientH, taskId, 2);

        var r1H = await clientH.BatchAiReviewAsync(new { taskId, onlyUnreviewed = true });
        ContractValidators.ValidateBatchAiReviewPayload(r1H.Envelope!.Data, "markdown");
        Assert.Equal(2, r1H.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
        var list1 = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
        var firstTimestamp = list1.Envelope!.Data.GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("id").GetInt64() == idsH[0])
            .GetProperty("aiReviewedAt").GetString();

        var r2H = await clientH.BatchAiReviewAsync(new { taskId, onlyUnreviewed = true });
        ContractValidators.ValidateBatchAiReviewPayload(r2H.Envelope!.Data, "markdown");
        Assert.Equal(0, r2H.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
        var list2 = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=10");
        var secondTimestamp = list2.Envelope!.Data.GetProperty("rows").EnumerateArray()
            .First(r => r.GetProperty("id").GetInt64() == idsH[0])
            .GetProperty("aiReviewedAt").GetString();
        Assert.Equal(firstTimestamp, secondTimestamp);
    }

    [Fact]
    public async Task F7_MultiTurnAgentLoop_FoldsOlderToolResponses_AndCompletes()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var convId = $"e2e-f7-mt-{Guid.NewGuid():N}"[..20];
            for (var t = 1; t <= 3; t++)
            {
                var res = await client.ChatAgentAsync("scout", new { message = $"第{t}步：请查询一次候选池并简短总结。", conversationId = convId });
                Assert.True(res.IsOkEnvelope);
                ContractValidators.ValidateAgentRunResult(res.Envelope!.Data);
            }
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { KeepLastToolTurns = 2 });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var run = await clientH.PostAsync<JsonElement>("/api/harness/agents/scout/multi-turn-fold-run", new
        {
            turns = 4,
            keepLastTurns = 2,
        });
        Assert.True(run.IsOkEnvelope);
        Assert.Equal(4, api.LlmRequests.Count);

        var turn4Msgs = api.LlmRequests[3].Messages;
        var toolMsgs = turn4Msgs.OfType<JsonObject>()
            .Where(m => m["role"]?.GetValue<string>() == "tool")
            .ToList();
        Assert.Equal(3, toolMsgs.Count);
        Assert.StartsWith("[folded]", toolMsgs[0]["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(toolMsgs[0]["content"]!.GetValue<string>().Length < 300);
        Assert.DoesNotContain("[folded]", toolMsgs[1]["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("[folded]", toolMsgs[2]["content"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task F7_MultiTurnFolding_PreservesResultRefCountsAndErrorCodes()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var convId = $"e2e-f7-ref-{Guid.NewGuid():N}"[..20];
            var r1 = await client.ChatAgentAsync("scout", new { message = "第一步：查询候选池摘要。", conversationId = convId });
            Assert.True(r1.IsOkEnvelope);
            var r2 = await client.ChatAgentAsync("scout", new { message = "第二步：基于上一步继续说明结论。", conversationId = convId });
            Assert.True(r2.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(r2.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { KeepLastToolTurns = 2 });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        await clientH.PostAsync<JsonElement>("/api/harness/agents/scout/multi-turn-fold-run", new
        {
            turns = 5,
            keepLastTurns = 2,
            includeErrorTurn = true,
        });

        var turn5Tools = api.LlmRequests[4].Messages.OfType<JsonObject>()
            .Where(m => m["role"]?.GetValue<string>() == "tool")
            .ToList();
        Assert.Equal(4, turn5Tools.Count);

        var foldedTurn1 = turn5Tools[0]["content"]!.GetValue<string>();
        Assert.Contains("res_turn_01abcdef", foldedTurn1, StringComparison.Ordinal);
        Assert.Contains("200", foldedTurn1, StringComparison.Ordinal);

        var foldedTurn2Err = turn5Tools[1]["content"]!.GetValue<string>();
        Assert.Contains("40001", foldedTurn2Err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F7_AgentChatSseStream_EmitsMetaToolDeltaDoneEvents()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var sse = await client.StreamChatAgentAsync("scout", new
            {
                message = "请用一句话回复当前状态。",
                conversationId = $"e2e-f7-sse-{Guid.NewGuid():N}"[..20],
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, sse.StatusCode);
            Assert.Contains("text/event-stream", sse.ContentType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(sse.Events, e => e.EventName == "meta");
            var doneEvt = sse.Events.LastOrDefault(e => e.EventName == "done");
            Assert.NotNull(doneEvt);
            ContractValidators.ValidateAgentRunResult(doneEvt!.DataJson!.Value);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var sseH = await clientH.StreamChatAgentAsync("scout", new { message = "Run SSE workflow" });

        Assert.Equal(System.Net.HttpStatusCode.OK, sseH.StatusCode);
        Assert.Equal("text/event-stream", sseH.ContentType);
        Assert.Equal("meta", sseH.Events[0].EventName);
        Assert.Contains(sseH.Events, e => e.EventName == "tool");
        Assert.Contains(sseH.Events, e => e.EventName == "delta");
        Assert.Equal("done", sseH.Events[^1].EventName);
        ContractValidators.ValidateAgentRunResult(sseH.Events[^1].DataJson!.Value);
    }

    [Fact]
    public async Task F7_StructuredProjection_MarkdownAndTsvStayWithinTokenBudget()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("analyst", new
            {
                message = "请用 Api-CandidatePool.query_candidates 返回紧凑 Markdown 表格。",
                conversationId = $"e2e-f7-proj-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var taskId = $"t1_f7proj_{Guid.NewGuid():N}"[..16];
        await SeedCandidatesAsync(clientH, taskId, 50);

        foreach (var fmt in TabularFormats)
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
            {
                taskId,
                limit = 50,
                format = fmt,
            });
            var data = res.Envelope!.Data.GetProperty("data");
            ContractValidators.ValidateCandidatePoolPayload(data, fmt);
            var table = data.GetProperty("table").GetString()!;
            Assert.True(table.Length < 16000, $"Expected compact table < 16000 chars, got {table.Length}");
        }
    }

    [Fact]
    public async Task F7_MultiTurnConversationHistory_PersistsAcrossRequests()
    {
        var config = E2ETestConfig.FromEnvironment();
        var convId = $"e2e-f7-hist-{Guid.NewGuid():N}"[..20];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var t1 = await client.ChatAgentAsync("scout", new { message = "请记住代号：STAR-9981。", conversationId = convId });
            Assert.True(t1.IsOkEnvelope);
            var t2 = await client.ChatAgentAsync("scout", new { message = "我刚才让你记住的代号是什么？", conversationId = convId });
            Assert.True(t2.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(t2.Envelope!.Data);
            Assert.Contains("STAR-9981", t2.Envelope.Data.GetProperty("output").GetString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var t1H = await clientH.ChatAgentAsync("scout", new { message = "Turn 1: STAR-9981", conversationId = convId });
        Assert.Equal(2, t1H.Envelope!.Data.GetProperty("historyTurnCount").GetInt32());

        var t2H = await clientH.ChatAgentAsync("scout", new { message = "Turn 2: recall", conversationId = convId });
        Assert.Equal(4, t2H.Envelope!.Data.GetProperty("historyTurnCount").GetInt32());
        var msgs = t2H.Envelope.Data.GetProperty("lastTurnMessages").EnumerateArray().ToList();
        Assert.Contains("STAR-9981", msgs[0].GetProperty("content").GetString()!, StringComparison.Ordinal);
    }
}
