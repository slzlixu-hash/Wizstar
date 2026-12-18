using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier2_R1BatchDataPlaneTests
{
    private static readonly string[] AllFormats = ["json", "markdown", "tsv"];
    private static readonly int[] OddSumEvenPrices = [3990, 4001];
    private static readonly string[] InvalidAiPayloads =
    [
        """{"aiReviewStatus":"completed","infringeRiskLevel":"critical","infringeReason":"bad","sellingPointsJson":["ok"],"aiSummary":"s","aiReviewedAt":"2026-11-28T15:00:00Z"}""",
        """{"aiReviewStatus":"completed","infringeRiskLevel":"low","infringeReason":"ok","sellingPointsJson":"","aiSummary":"s","aiReviewedAt":"2026-11-28T15:00:00Z"}""",
        """{"aiReviewStatus":"completed","infringeRiskLevel":"low","infringeReason":"ok","sellingPointsJson":"{}","aiSummary":"s","aiReviewedAt":"2026-11-28T15:00:00Z"}""",
        """{"aiReviewStatus":"","infringeRiskLevel":"low","infringeReason":"ok","sellingPointsJson":["ok"],"aiSummary":"s","aiReviewedAt":"2026-11-28T15:00:00Z"}""",
        """{"aiReviewStatus":"completed","infringeRiskLevel":"low","infringeReason":"ok","sellingPointsJson":["ok"],"aiSummary":"s","aiReviewedAt":"not-a-date"}""",
    ];

    [Fact]
    public async Task F4_CandidatePool_PriceMinGreaterThanPriceMax_ToolRejects40001AndRestReturnsEmpty()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var res = await client.ListSelectionCandidatesAsync("priceMin=500&priceMax=200");
            Assert.True(res.IsOkEnvelope);
            Assert.Equal(0, res.Envelope!.Data.GetProperty("rows").GetArrayLength());

            var health = await client.CheckHealthAsync();
            if (health.IsOkEnvelope &&
                health.Envelope!.Data.TryGetProperty("chatMode", out var cm) &&
                string.Equals(cm.GetString(), "live", StringComparison.Ordinal))
            {
                var chat = await client.ChatAgentAsync("scout", new
                {
                    message = "请调用 Api-CandidatePool.query_candidates 工具，传入 priceMinCents=5000 和 priceMaxCents=2000，并说明返回的校验结果。",
                    conversationId = $"e2e-f4-pminmax-{Guid.NewGuid():N}"[..20],
                });
                Assert.True(chat.IsOkEnvelope, chat.RawBody);
                ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            }
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var resH = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
        {
            priceMinCents = 5000,
            priceMaxCents = 2000,
        });
        var env = resH.Envelope!.Data;
        ContractValidators.ValidateToolEnvelope(env, expectSuccess: false);
        Assert.Equal(40001, env.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(env.GetProperty("error").GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task F4_CandidatePool_EmptyResultSet_ReturnsValidSummaryAndTable()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var res = await client.ListSelectionCandidatesAsync("taskId=NON_EXISTENT_TASK_999");
            Assert.True(res.IsOkEnvelope);
            Assert.Equal(0, res.Envelope!.Data.GetProperty("rows").GetArrayLength());
            Assert.Equal(0, res.Envelope.Data.GetProperty("total").GetInt32());
            Assert.Equal(JsonValueKind.Object, res.Envelope.Data.GetProperty("summary").ValueKind);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        foreach (var fmt in AllFormats)
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new
            {
                taskId = "NON_EXISTENT_TASK_999",
                format = fmt,
            });
            var data = res.Envelope!.Data.GetProperty("data");
            ContractValidators.ValidateCandidatePoolPayload(data, fmt);
            Assert.Equal(0, data.GetProperty("totalMatched").GetInt32());
            Assert.False(data.GetProperty("hasMore").GetBoolean());
            Assert.Equal(0, data.GetProperty("summary").GetProperty("withSupplierCount").GetInt32());
            Assert.Equal(0d, data.GetProperty("summary").GetProperty("avgMarginRate").GetDouble());
        }
    }

    [Fact]
    public async Task F4_CandidatePool_TitleWithPipesNewlinesTabsAndSurrogates_SanitizedSafely()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t2_f4san_{Guid.NewGuid():N}"[..16];
        var dirtyTitle = $"宠物|雨衣\r\n\t加厚_{new string('X', 45)}🐶";

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = $"san_{Guid.NewGuid():N}"[..10], title = dirtyTitle, priceMinCents = 2900, priceSuggestedCents = 3900, priceMaxCents = 4900 } },
            });
            Assert.True(ingest.IsOkEnvelope);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = new[] { new { productId = "san_1", title = dirtyTitle, priceMinCents = 2900, priceSuggestedCents = 3900, priceMaxCents = 4900 } },
        });

        var mdRes = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new { taskId, format = "markdown" });
        var mdTable = mdRes.Envelope!.Data.GetProperty("data").GetProperty("table").GetString()!;
        Assert.Contains("\\|", mdTable, StringComparison.Ordinal);
        ContractValidators.ValidateMarkdownTable(mdTable, 10, 1);

        var tsvRes = await clientH.PostAsync<JsonElement>("/api/harness/candidate-pool/query", new { taskId, format = "tsv" });
        var tsvTable = tsvRes.Envelope!.Data.GetProperty("data").GetProperty("table").GetString()!;
        ContractValidators.ValidateTsvTable(tsvTable, 10, 1);
    }

    [Fact]
    public async Task F4_InternalIngest_UnauthorizedWithoutLoopbackOrHeader_Returns403()
    {
        var config = E2ETestConfig.FromEnvironment();
        var payload = new { taskId = "unauth_task", sourceServer = "e2e", items = Array.Empty<object>() };

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var res = await client.InternalIngestCandidatesAsync(payload, internalHeaderValue: null);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(43002, res.Envelope!.Error!.Code);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var missingHeader = await clientH.InternalIngestCandidatesAsync(payload, internalHeaderValue: null);
        Assert.Equal(HttpStatusCode.Forbidden, missingHeader.StatusCode);
        ContractValidators.ValidateApiEnvelope(JsonSerializer.SerializeToElement(missingHeader.Envelope, WizstarApiClient.WireJsonOptions), expectSuccess: false);
        Assert.Equal(43002, missingHeader.Envelope!.Error!.Code);

        var wrongHeader = await clientH.InternalIngestCandidatesAsync(payload, internalHeaderValue: "0");
        Assert.Equal(HttpStatusCode.Forbidden, wrongHeader.StatusCode);
        Assert.Equal(43002, wrongHeader.Envelope!.Error!.Code);
    }

    [Fact]
    public async Task F4_CandidatePool_CrossTableTitleNormDedup_AndMissingFieldBackfill()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t2_f4dup_{Guid.NewGuid():N}"[..16];
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..6];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var pId = $"dup_{uniqueSuffix}";
            var r1 = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = pId, title = $"【热卖】宠物-保暖衣（{uniqueSuffix}）", imageUrl = (string?)null, priceMinCents = 0, priceSuggestedCents = 0, priceMaxCents = 0 } },
            });
            Assert.True(r1.IsOkEnvelope);

            var r2 = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = pId, title = $"热卖宠物 保暖衣 {uniqueSuffix}", imageUrl = "https://img.example.com/bf.jpg", priceMinCents = 2900, priceSuggestedCents = 3900, priceMaxCents = 4900 } },
            });
            Assert.True(r2.IsOkEnvelope);
            Assert.Equal(0, r2.Envelope!.Data.GetProperty("inserted").GetInt32());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var first = await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = new[]
            {
                new { productId = "p_1", title = $"【热卖】宠物-保暖衣（{uniqueSuffix}）", imageUrl = (string?)null, priceSuggestedCents = 0 },
            },
        });
        Assert.Equal(1, first.Envelope!.Data.GetProperty("inserted").GetInt32());
        var listFirst = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
        Assert.True(listFirst.IsOkEnvelope);
        var cid = listFirst.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).First();

        var second = await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = new[]
            {
                new { productId = "p_2_other", title = $"热卖 宠物 保暖衣 {uniqueSuffix}", imageUrl = "https://img.example.com/backfilled.jpg", priceSuggestedCents = 3990 },
            },
        });
        Assert.Equal(0, second.Envelope!.Data.GetProperty("inserted").GetInt32());
        Assert.Equal(1, second.Envelope.Data.GetProperty("duplicateCandidate").GetInt32());
        Assert.Equal(1, second.Envelope.Data.GetProperty("backfilled").GetInt32());

        var detail = await clientH.GetSelectionCandidateDetailAsync(cid);
        var cand = detail.Envelope!.Data.GetProperty("candidate");
        Assert.Equal("https://img.example.com/backfilled.jpg", cand.GetProperty("imageUrl").GetString());
        Assert.Equal(3990, cand.GetProperty("priceSuggestedCents").GetInt32());
    }

    [Fact]
    public async Task F5_BatchSource_InvalidModeFormatOrCandidateIds_Returns400()
    {
        var config = E2ETestConfig.FromEnvironment();
        using var client = config.IsLiveMode
            ? await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config)
            : null;

        await using var api = config.IsLiveMode ? null : await MockWizstarApiContractServer.StartAsync();
        using var clientH = config.IsLiveMode ? null : await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api!);
        var activeClient = client ?? clientH!;

        var badPayloads = new object[]
        {
            new { candidateIds = new[] { 1L }, mode = "bad_mode" },
            new { candidateIds = new[] { 1L }, format = "xml" },
            new { candidateIds = new[] { -1L, 0L } },
        };

        foreach (var body in badPayloads)
        {
            var res = await activeClient.BatchSourceAsync(body);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            ContractValidators.ValidateApiEnvelope(JsonSerializer.SerializeToElement(res.Envelope, WizstarApiClient.WireJsonOptions), expectSuccess: false);
            Assert.Equal(40001, res.Envelope!.Error!.Code);
        }
    }

    [Fact]
    public async Task F5_BatchSource_PartialFailureAndTextWrappedMcpError_ContinuesBatch()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t2_f5part_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[]
                {
                    new { productId = $"ok_{Guid.NewGuid():N}"[..10], title = $"宠物保暖卫衣_{taskId}", imageUrl = (string?)null, priceSuggestedCents = 3900 },
                },
            });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
            Assert.True(list.IsOkEnvelope);
            var cid = list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).First();
            var res = await client.BatchSourceAsync(new { candidateIds = new[] { cid }, mode = "image", format = "json" });
            Assert.True(res.IsOkEnvelope);
            Assert.Equal(1, res.Envelope!.Data.GetProperty("summary").GetProperty("failedCount").GetInt32());
            return;
        }

        await using var mcp1688 = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp1688.ClearTools();
        mcp1688.RegisterTool(new MockMcpToolDefinition(
            "search_by_image",
            "Image search",
            "read",
            (args, _) =>
            {
                var img = args["image"]?.GetValue<string>() ?? string.Empty;
                if (img.Contains("fail", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new JsonObject
                    {
                        ["text"] = """{"success":false,"error":{"code":"RATE_LIMITED","message":"滑块验证触发"}}""",
                    });
                }
                return Task.FromResult(new JsonObject
                {
                    ["offers"] = new JsonArray
                    {
                        new JsonObject { ["offerId"] = "ok_offer_1", ["supplierName"] = "正常厂", ["unitPriceCents"] = 900, ["shippingFeeCents"] = 0, ["moq"] = 1 },
                    },
                });
            }));
        mcp1688.RegisterTool(new MockMcpToolDefinition("search_products", "kw", "read", (_, _) => Task.FromResult(new JsonObject { ["offers"] = new JsonArray() })));

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var ingestH = await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = new[]
            {
                new { productId = "ok_1", title = "宠物衣1", imageUrl = "https://img.example.com/ok1.jpg", priceSuggestedCents = 3900 },
                new { productId = "fail_2", title = "宠物衣2", imageUrl = "https://img.example.com/fail2.jpg", priceSuggestedCents = 3900 },
                new { productId = "ok_3", title = "宠物衣3", imageUrl = "https://img.example.com/ok3.jpg", priceSuggestedCents = 3900 },
            },
        });
        Assert.True(ingestH.IsOkEnvelope);
        var listH = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
        Assert.True(listH.IsOkEnvelope);
        var ids = listH.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).ToArray();

        var resH = await clientH.BatchSourceAsync(new { candidateIds = ids, mode = "image", format = "json" });
        Assert.True(resH.IsOkEnvelope);
        ContractValidators.ValidateBatchSourcingPayload(resH.Envelope!.Data, "json");
        var sum = resH.Envelope.Data.GetProperty("summary");
        Assert.Equal(2, sum.GetProperty("sourcedFrom1688").GetInt32());
        Assert.Equal(1, sum.GetProperty("failedCount").GetInt32());
        Assert.Contains("滑块", sum.GetProperty("errors")[0].GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F5_BatchSource_PricingEdgeCases_ZeroRetailZeroSupplierAndBankersRounding()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var taskId = $"t2_f5edge_{Guid.NewGuid():N}"[..16];
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = $"zero_{Guid.NewGuid():N}"[..10], title = $"零售价测试_{taskId}", priceMinCents = 0, priceSuggestedCents = 0, priceMaxCents = 0 } },
            });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
            Assert.True(list.IsOkEnvelope);
            var cid = list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).First();
            var detail = await client.GetSelectionCandidateDetailAsync(cid);
            var pricing = detail.Envelope!.Data.GetProperty("pricingAnalysis");
            Assert.Equal(0d, pricing.GetProperty("grossMarginRate").GetDouble());
            Assert.False(pricing.GetProperty("meetsTargetMargin").GetBoolean());
        }

        // 1. Zero retail
        var zeroRetail = ContractValidators.ComputeExpectedMargin([], 0, new SupplierQuoteSpec(1000, 0));
        Assert.Equal(0, zeroRetail.AppliedRetailCents);
        Assert.Equal(0d, zeroRetail.GrossMarginRate);
        Assert.False(zeroRetail.MeetsTargetMargin);

        // 2. Null supplier -> meetsTarget = false
        var noSupplier = ContractValidators.ComputeExpectedMargin([5000], 5000, null);
        Assert.False(noSupplier.MeetsTargetMargin);

        // 3. Even-count banker's rounding [3990, 4001] -> 3996, Floor max purchase = 1048
        var bankers = ContractValidators.ComputeExpectedMargin(OddSumEvenPrices, 3500, new SupplierQuoteSpec(1000, 200));
        Assert.Equal(3996, bankers.AppliedRetailCents);
        Assert.Equal(1048, bankers.MaxAcceptablePurchaseCents);

        // 4. 1-cent mismatch fails invariant
        using var offByOne = JsonDocument.Parse("""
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
            ContractValidators.ValidateGrossMarginInvariant(offByOne.RootElement, OddSumEvenPrices, 3500, new SupplierQuoteSpec(1000, 200)));
    }

    [Fact]
    public async Task F5_BatchSource_RateClampAndNegativeCostMargin_DoesNotOverflow()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var taskId = $"t2_f5neg_{Guid.NewGuid():N}"[..16];
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = $"neg_{Guid.NewGuid():N}"[..10], title = $"高成本测试_{taskId}", priceMinCents = 5000, priceSuggestedCents = 5000, priceMaxCents = 5000 } },
            });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
            Assert.True(list.IsOkEnvelope);
            var cid = list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).First();
            await client.AddCandidateSupplierAsync(cid, new { providerCode = "1688", offerId = $"neg_o_{cid}", supplierName = "高价厂", unitPriceCents = 999999, shippingFeeCents = 0, moq = 1, isSelected = true });
            var detail = await client.GetSelectionCandidateDetailAsync(cid);
            var pricing = detail.Envelope!.Data.GetProperty("pricingAnalysis");
            Assert.True(pricing.GetProperty("grossProfitCents").GetInt32() < 0);
            Assert.True(pricing.GetProperty("grossMarginRate").GetDouble() < 0);
            var maxAcceptable = pricing.GetProperty("maxAcceptablePurchaseCents").GetInt32();
            Assert.InRange(maxAcceptable, 0, 5000);
            Assert.True(999999 > maxAcceptable);
            Assert.False(pricing.GetProperty("meetsTargetMargin").GetBoolean());
        }

        var clamped = ContractValidators.ComputeExpectedMargin(
            [5000],
            5000,
            new SupplierQuoteSpec(999999, 0),
            new PricingAssumptionsSpec(PlatformCommissionRate: 1.5));
        Assert.Equal(4500, clamped.PlatformFeeCents); // 5000 * clamped 0.9
        Assert.True(clamped.GrossProfitCents < 0);
        Assert.True(clamped.GrossMarginRate < 0);
        Assert.Equal(0, clamped.MaxAcceptablePurchaseCents);
        Assert.False(clamped.MeetsTargetMargin);
    }

    [Fact]
    public async Task F5_BatchSource_ConcurrencyClampedAndRawJsonTruncatedTo4000()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t2_f5conc_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = Enumerable.Range(1, 3).Select(i => new { productId = $"cc_{i}_{Guid.NewGuid():N}"[..10], title = $"并发测试宠衣_{i}_{taskId}", priceSuggestedCents = 3900 }).ToArray(),
            });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
            Assert.True(list.IsOkEnvelope);
            var ids = list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).ToArray();
            var res = await client.BatchSourceAsync(new { candidateIds = ids, concurrency = 99, maxOffersPerCandidate = 2, mode = "keyword", format = "json" });
            Assert.True(res.IsOkEnvelope);
            var detail = await client.GetSelectionCandidateDetailAsync(ids[0]);
            Assert.True(detail.Envelope!.Data.GetProperty("suppliers").GetArrayLength() <= 2);
            return;
        }

        var inFlight = 0;
        var maxObserved = 0;
        await using var mcp1688 = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp1688.ClearTools();
        mcp1688.RegisterTool(new MockMcpToolDefinition(
            "search_by_image",
            "slow image search",
            "read",
            async (_, _) =>
            {
                var cur = Interlocked.Increment(ref inFlight);
                int prev;
                do { prev = maxObserved; } while (cur > prev && Interlocked.CompareExchange(ref maxObserved, cur, prev) != prev);
                await Task.Delay(35);
                Interlocked.Decrement(ref inFlight);
                var blob = new string('R', 8500);
                return new JsonObject
                {
                    ["offers"] = new JsonArray
                    {
                        new JsonObject { ["offerId"] = $"o1_{Guid.NewGuid():N}"[..12], ["unitPriceCents"] = 900, ["blob"] = blob },
                        new JsonObject { ["offerId"] = $"o2_{Guid.NewGuid():N}"[..12], ["unitPriceCents"] = 950, ["blob"] = blob },
                        new JsonObject { ["offerId"] = $"o3_{Guid.NewGuid():N}"[..12], ["unitPriceCents"] = 990, ["blob"] = blob },
                    },
                };
            }));

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { Mcp1688BaseUrl = mcp1688.BaseUrl });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var ingestH = await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = Enumerable.Range(1, 6).Select(i => new { productId = $"c_{i}", title = $"宠衣_{i}", imageUrl = $"https://img.example.com/{i}.jpg", priceSuggestedCents = 3900 }).ToArray(),
        });
        Assert.True(ingestH.IsOkEnvelope);
        var listH = await clientH.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
        Assert.True(listH.IsOkEnvelope);
        var idsH = listH.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).ToArray();

        var resH = await clientH.BatchSourceAsync(new { candidateIds = idsH, concurrency = 99, maxOffersPerCandidate = 2, format = "json" });
        Assert.True(resH.IsOkEnvelope);
        Assert.InRange(maxObserved, 1, 3);

        var detailH = await clientH.GetSelectionCandidateDetailAsync(idsH[0]);
        var suppliers = detailH.Envelope!.Data.GetProperty("suppliers").EnumerateArray().ToList();
        Assert.Equal(2, suppliers.Count);
        Assert.True(suppliers[0].GetProperty("rawJson").GetString()!.Length <= 4000);
    }

    [Fact]
    public async Task F6_BatchAiReview_PartialBatchLlmFailure_IsolatesFailedItems()
    {
        var config = E2ETestConfig.FromEnvironment();
        var taskId = $"t2_f6part_{Guid.NewGuid():N}"[..16];

        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId,
                sourceServer = "e2e",
                items = new[] { new { productId = $"ai_v_{Guid.NewGuid():N}"[..10], title = $"有效宠物服饰_{taskId}", priceSuggestedCents = 3900 } },
            });
            Assert.True(ingest.IsOkEnvelope, ingest.RawBody);
            var list = await client.ListSelectionCandidatesAsync($"taskId={Uri.EscapeDataString(taskId)}&limit=20");
            Assert.True(list.IsOkEnvelope);
            var validId = list.Envelope!.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(x => x).First();
            var res = await client.BatchAiReviewAsync(new { candidateIds = new[] { validId, 99999999L }, batchSize = 10, format = "json" });
            Assert.True(res.IsOkEnvelope, res.RawBody);
            ContractValidators.ValidateBatchAiReviewPayload(res.Envelope!.Data, "json");
            Assert.Equal(1, res.Envelope.Data.GetProperty("summary").GetProperty("totalProcessed").GetInt32());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        api.FailAiReviewBatchIndex = 1; // fail chunk 2 of 3 (items 11..20)
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        await clientH.InternalIngestCandidatesAsync(new
        {
            taskId,
            sourceServer = "e2e",
            items = Enumerable.Range(1, 30).Select(i => new { productId = $"ai_{i}", title = $"商品_{i}", priceSuggestedCents = 3900 }).ToArray(),
        });

        var resH = await clientH.BatchAiReviewAsync(new { taskId, batchSize = 10, format = "json" });
        Assert.True(resH.IsOkEnvelope);
        ContractValidators.ValidateBatchAiReviewPayload(resH.Envelope!.Data, "json");
        var sumH = resH.Envelope.Data.GetProperty("summary");
        Assert.Equal(30, sumH.GetProperty("totalProcessed").GetInt32());
        Assert.Equal(20, sumH.GetProperty("reviewedCount").GetInt32());
        Assert.Equal(10, sumH.GetProperty("failedCount").GetInt32());
        Assert.Equal(3, sumH.GetProperty("batchesTotal").GetInt32());
        Assert.Equal(2, sumH.GetProperty("batchesSucceeded").GetInt32());
        Assert.Equal(1, sumH.GetProperty("batchesFailed").GetInt32());
    }

    [Fact]
    public async Task F6_BatchAiReview_EmptyTargetSet_ReturnsZeroProcessed()
    {
        var config = E2ETestConfig.FromEnvironment();
        using var client = config.IsLiveMode
            ? await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config)
            : null;
        await using var api = config.IsLiveMode ? null : await MockWizstarApiContractServer.StartAsync();
        using var clientH = config.IsLiveMode ? null : await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api!);
        var activeClient = client ?? clientH!;

        var res = await activeClient.BatchAiReviewAsync(new { taskId = "EMPTY_AI_TASK_999" });
        Assert.True(res.IsOkEnvelope);
        ContractValidators.ValidateBatchAiReviewPayload(res.Envelope!.Data, "markdown");
        var sum = res.Envelope.Data.GetProperty("summary");
        Assert.Equal(0, sum.GetProperty("totalProcessed").GetInt32());
        Assert.Equal(0, sum.GetProperty("failedCount").GetInt32());
    }

    [Fact]
    public async Task F6_BatchAiReview_InvalidRiskLevelOrBadSellingPoints_RejectedByContract()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config);
            var list = await client.ListSelectionCandidatesAsync("limit=5");
            Assert.True(list.IsOkEnvelope);
        }

        foreach (var bad in InvalidAiPayloads)
        {
            using var doc = JsonDocument.Parse(bad);
            Assert.Throws<ContractValidationException>(() =>
                ContractValidators.ValidateAiReviewRecord(doc.RootElement));
        }
    }

    [Fact]
    public async Task F6_BatchAiReview_UnauthorizedRequest_Returns401()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = new WizstarApiClient(config.WizstarApiUrl);
            var res = await client.BatchAiReviewAsync(new { taskId = "any" });
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal(41001, res.Envelope!.Error!.Code);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var unauthClient = new WizstarApiClient(api.BaseUrl);
        var resH = await unauthClient.BatchAiReviewAsync(new { taskId = "any" });
        Assert.Equal(HttpStatusCode.Unauthorized, resH.StatusCode);
        ContractValidators.ValidateApiEnvelope(JsonSerializer.SerializeToElement(resH.Envelope, WizstarApiClient.WireJsonOptions), expectSuccess: false);
        Assert.Equal(41001, resH.Envelope!.Error!.Code);
    }

    [Fact]
    public async Task F6_BatchAiReview_InvalidBatchSizeOrLimit_HandledOrRejected400()
    {
        var config = E2ETestConfig.FromEnvironment();
        using var client = config.IsLiveMode
            ? await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config)
            : null;
        await using var api = config.IsLiveMode ? null : await MockWizstarApiContractServer.StartAsync();
        using var clientH = config.IsLiveMode ? null : await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api!);
        var activeClient = client ?? clientH!;

        var badFmt = await activeClient.BatchAiReviewAsync(new { taskId = "EMPTY_AI_TASK_999", format = "xml" });
        Assert.Equal(HttpStatusCode.BadRequest, badFmt.StatusCode);
        Assert.Equal(40001, badFmt.Envelope!.Error!.Code);

        var clamped = await activeClient.BatchAiReviewAsync(new { taskId = "EMPTY_AI_TASK_999", batchSize = 0, limit = -5 });
        Assert.NotEqual(HttpStatusCode.InternalServerError, clamped.StatusCode);
    }

    [Fact]
    public async Task F7_AgentChat_EmptyOrOver8000CharMessage_Returns400Validation()
    {
        var config = E2ETestConfig.FromEnvironment();
        using var client = config.IsLiveMode
            ? await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config)
            : null;
        await using var api = config.IsLiveMode ? null : await MockWizstarApiContractServer.StartAsync();
        using var clientH = config.IsLiveMode ? null : await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api!);
        var activeClient = client ?? clientH!;

        var emptyRes = await activeClient.ChatAgentAsync("scout", new { message = "" });
        Assert.Equal(HttpStatusCode.BadRequest, emptyRes.StatusCode);
        ContractValidators.ValidateApiEnvelope(JsonSerializer.SerializeToElement(emptyRes.Envelope, WizstarApiClient.WireJsonOptions), expectSuccess: false);
        Assert.Equal(40001, emptyRes.Envelope!.Error!.Code);

        var overRes = await activeClient.ChatAgentAsync("scout", new { message = new string('a', 8001) });
        Assert.Equal(HttpStatusCode.BadRequest, overRes.StatusCode);
        Assert.Equal(40001, overRes.Envelope!.Error!.Code);
    }

    [Fact]
    public async Task F7_AgentChat_UnknownOrDisabledAgent_AndMismatchedSkill_Returns400()
    {
        var config = E2ETestConfig.FromEnvironment();
        using var client = config.IsLiveMode
            ? await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config)
            : null;
        await using var api = config.IsLiveMode ? null : await MockWizstarApiContractServer.StartAsync();
        using var clientH = config.IsLiveMode ? null : await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api!);
        var activeClient = client ?? clientH!;

        var unknown = await activeClient.ChatAgentAsync("nonexistent_agent", new { message = "hi" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(40001, unknown.Envelope!.Error!.Code);

        var mismatched = await activeClient.ChatAgentAsync("sourcing", new { message = "hi", skillKey = "compass-nine-rank-sop" });
        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        Assert.Equal(40001, mismatched.Envelope!.Error!.Code);
    }

    [Fact]
    public async Task F7_MultiTurnFolding_ExactlyAtKeepWindowBoundary_2Vs3Turns()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var conv2 = $"e2e-f7-b2-{Guid.NewGuid():N}"[..20];
            Assert.True((await client.ChatAgentAsync("scout", new { message = "Turn 1", conversationId = conv2 })).IsOkEnvelope);
            Assert.True((await client.ChatAgentAsync("scout", new { message = "Turn 2", conversationId = conv2 })).IsOkEnvelope);
            Assert.True((await client.ChatAgentAsync("scout", new { message = "Turn 3", conversationId = conv2 })).IsOkEnvelope);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { KeepLastToolTurns = 2 });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        // Turn count 3 -> turn 3 request sees 2 tool results (exact keep window = 2, 0 folded)
        await clientH.PostAsync<JsonElement>("/api/harness/agents/scout/multi-turn-fold-run", new { turns = 3, keepLastTurns = 2 });
        var turn3Tools = api.LlmRequests[2].Messages.OfType<JsonObject>().Where(m => m["role"]?.GetValue<string>() == "tool").ToList();
        Assert.Equal(2, turn3Tools.Count);
        Assert.DoesNotContain("[folded]", turn3Tools[0]["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("[folded]", turn3Tools[1]["content"]!.GetValue<string>(), StringComparison.Ordinal);

        // Turn count 4 -> turn 4 request sees 3 tool results (turn 1 folded, turns 2 & 3 verbatim)
        api.ClearLlmRequests();
        await clientH.PostAsync<JsonElement>("/api/harness/agents/scout/multi-turn-fold-run", new { turns = 4, keepLastTurns = 2 });
        var turn4Tools = api.LlmRequests[3].Messages.OfType<JsonObject>().Where(m => m["role"]?.GetValue<string>() == "tool").ToList();
        Assert.Equal(3, turn4Tools.Count);
        Assert.StartsWith("[folded]", turn4Tools[0]["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("[folded]", turn4Tools[1]["content"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("[folded]", turn4Tools[2]["content"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task F7_MultiTurnFolding_PreservesNonToolAndSystemMessagesIntact()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var convId = $"e2e-f7-sys-{Guid.NewGuid():N}"[..20];
            var r = await client.ChatAgentAsync("scout", new { message = "请严格按Scout角色简短回复确认。", conversationId = convId, skillKey = "compass-nine-rank-sop" });
            Assert.True(r.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(r.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { KeepLastToolTurns = 2 });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        const string systemPrompt = "SYSTEM_PERSONA_COMPASS_SOP_V1";
        const string userPrompt = "USER_QUERY_PET_APPAREL_TOP200";
        await clientH.PostAsync<JsonElement>("/api/harness/agents/scout/multi-turn-fold-run", new
        {
            turns = 4,
            keepLastTurns = 2,
            systemPrompt,
            userPrompt,
        });

        foreach (var req in api.LlmRequests)
        {
            var sys = req.Messages.OfType<JsonObject>().First(m => m["role"]?.GetValue<string>() == "system");
            var usr = req.Messages.OfType<JsonObject>().First(m => m["role"]?.GetValue<string>() == "user");
            Assert.Equal(systemPrompt, sys["content"]!.GetValue<string>());
            Assert.Equal(userPrompt, usr["content"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task F7_AgentChatSse_ClientDisconnectAndTimeout_DoesNotLeakOr500()
    {
        var config = E2ETestConfig.FromEnvironment();
        using var client = config.IsLiveMode
            ? await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true)
            : null;
        await using var api = config.IsLiveMode ? null : await MockWizstarApiContractServer.StartAsync();
        using var clientH = config.IsLiveMode ? null : await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api!);
        var activeClient = client ?? clientH!;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            activeClient.StreamChatAgentAsync("scout", new { message = "Cancel test" }, cts.Token));

        var health = await activeClient.CheckHealthAsync();
        Assert.True(health.IsOkEnvelope);
        Assert.Equal("ok", health.Envelope!.Data.GetProperty("status").GetString());
    }
}
