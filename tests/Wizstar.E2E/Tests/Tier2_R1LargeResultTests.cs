using System.Text.Json;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier2_R1LargeResultTests
{
    private static readonly string[] InvalidSpillPayloads =
    [
        """{"resultRef":"bad_123","totalChars":20000,"totalItems":5,"truncatedAtArrayBoundary":true,"ttlSeconds":60,"summary":{},"preview":[1]}""",
        """{"resultRef":"res_123","totalChars":16000,"totalItems":5,"truncatedAtArrayBoundary":true,"ttlSeconds":60,"summary":{},"preview":[1]}""",
        """{"resultRef":"res_123","totalChars":20000,"totalItems":5,"truncatedAtArrayBoundary":true,"ttlSeconds":0,"summary":{},"preview":[1]}""",
        """{"resultRef":"res_123","totalChars":20000,"totalItems":5,"truncatedAtArrayBoundary":true,"ttlSeconds":60,"summary":{},"preview":"str"}""",
        """{"resultRef":"res_123","totalChars":20000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":[]}""",
        $$"""{"resultRef":"res_123","totalChars":30000,"totalItems":0,"truncatedAtArrayBoundary":false,"ttlSeconds":60,"summary":{},"preview":"{{new string('X', 16050)}}"}""",
    ];

    private static readonly string[] BrokenArraySamples =
    [
        """[{"id":1},{"id":""",
        """{"preview":[{"id":1}""",
        """ "abc" """,
        string.Empty,
    ];

    private static readonly string[] QueryFormats = ["json", "markdown", "tsv"];

    [Fact]
    public async Task F1_ExpiredResultRef_ReturnsValidationError_NotFoundOrExpired()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请尝试调用 builtin.query_result 查询不存在的引用 res_000000000000 并说明结果。",
                conversationId = $"e2e-f1-exp-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            Assert.Equal("completed", chat.Envelope.Data.GetProperty("status").GetString());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var large = new string('K', 20000);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "short_ttl_tool",
            rawPayload = large,
            ttlSeconds = 0,
        });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var query = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
        });
        var env = query.Envelope!.Data;
        ContractValidators.ValidateToolEnvelope(env, expectSuccess: false);
        Assert.Equal(40001, env.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(env.GetProperty("error").GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task F1_MalformedJsonPayload_FallsBackToSafeTextSpill()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var broken = "[{\"a\":1},{\"b\":" + new string('X', 17000);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请确认即使附件包含残缺文本也能安全完成对话而不报错。",
                conversationId = $"e2e-f1-mal-{Guid.NewGuid():N}"[..20],
                attachments = new[] { new { name = "broken.json", mime = "application/json", size = broken.Length, text = broken } },
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var brokenJson = "[{\"a\":1},{\"b\":" + new string('Z', 20000);
        Assert.Throws<ContractValidationException>(() =>
            ContractValidators.ValidateArrayBoundaryTruncation(brokenJson, 30000));

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "broken_json_tool",
            rawPayload = brokenJson,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 16000);
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
        Assert.False(doc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task F1_FirstArrayItemExceedsBudget_ProducesEmptyPreviewArrayWithinBudget()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var bigSingle = JsonSerializer.Serialize(new[] { new { id = 1, blob = new string('M', 18000) } });
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请简要回复收到大对象附件确认。",
                conversationId = $"e2e-f1-big0-{Guid.NewGuid():N}"[..20],
                attachments = new[] { new { name = "big0.json", mime = "application/json", size = bigSingle.Length, text = bigSingle } },
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var payload = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new { id = 1, blob = new string('X', 18000) },
                new { id = 2, blob = "small" },
            },
        });

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "giant_first_item",
            rawPayload = payload,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 16000);
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
        Assert.True(doc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(2, doc.RootElement.GetProperty("totalItems").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("preview").GetArrayLength());
    }

    [Fact]
    public async Task F1_SpillEnvelope_NegativeValidatorRejectsInvalidCombinations()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: false);
            var audit = await client.GetAuditLogsAsync("limit=10");
            Assert.True(audit.IsOkEnvelope);
            Assert.Equal(JsonValueKind.Array, audit.Envelope!.Data.ValueKind);
        }

        foreach (var bad in InvalidSpillPayloads)
        {
            using var doc = JsonDocument.Parse(bad);
            Assert.Throws<ContractValidationException>(() =>
                ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000));
        }
    }

    [Fact]
    public async Task F1_SingleGiantObjectWithoutArray_SpillsWithinBudget()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var giantObj = JsonSerializer.Serialize(new { blob = new string('G', 20000) });
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请确认单对象大文本不会导致对话异常。",
                conversationId = $"e2e-f1-obj-{Guid.NewGuid():N}"[..20],
                attachments = new[] { new { name = "obj.json", mime = "application/json", size = giantObj.Length, text = giantObj } },
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var payload = JsonSerializer.Serialize(new { blob = new string('B', 25000) });

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "giant_obj",
            rawPayload = payload,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 16000);
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
        Assert.False(doc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("totalItems").GetInt32());
    }

    [Fact]
    public async Task F2_QueryResult_MissingOrEmptyRef_Returns40001()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请确认当引用参数为空时，你能妥善处理参数校验错误并继续回答。",
                conversationId = $"e2e-f2-eref-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var missing = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { });
        ContractValidators.ValidateToolEnvelope(missing.Envelope!.Data, expectSuccess: false);
        Assert.Equal(40001, missing.Envelope.Data.GetProperty("error").GetProperty("code").GetInt32());

        var blank = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { @ref = "   " });
        ContractValidators.ValidateToolEnvelope(blank.Envelope!.Data, expectSuccess: false);
        Assert.Equal(40001, blank.Envelope.Data.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F2_QueryResult_OffsetPastEndAndNegativeOffset_ClampedGracefully()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请检查分页偏移越界时候选池查询仍能正常返回。",
                conversationId = $"e2e-f2-off-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var raw = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(1, 25).Select(i => new { id = i, pad = new string('P', 700) }).ToArray(),
        });
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new { toolName = "clamp_test", rawPayload = raw });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var pastEnd = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { @ref = refId, offset = 9999 });
        var pastData = pastEnd.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(pastData, "json");
        Assert.Equal(0, pastData.GetProperty("items").GetArrayLength());
        Assert.False(pastData.GetProperty("hasMore").GetBoolean());
        Assert.Equal(25, pastData.GetProperty("totalMatched").GetInt32());

        var negOffset = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { @ref = refId, offset = -5, limit = 0 });
        var negData = negOffset.Envelope!.Data.GetProperty("data");
        Assert.Equal(0, negData.GetProperty("offset").GetInt32());
        Assert.Equal(20, negData.GetProperty("limit").GetInt32());
        Assert.Equal(20, negData.GetProperty("items").GetArrayLength());

        var overLimit = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new { @ref = refId, limit = 999 });
        Assert.Equal(200, overLimit.Envelope!.Data.GetProperty("data").GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task F2_QueryResult_ZeroMatches_ReturnsEmptyMarkdownAndTsvSafely()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请按关键词 __NO_SUCH_ITEM_XYZ__ 查询候选池并返回结果说明。",
                conversationId = $"e2e-f2-zero-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var raw = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(1, 30).Select(i => new { id = i, title = $"商品_{i}_{new string('Q', 600)}" }).ToArray(),
        });
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new { toolName = "zero_test", rawPayload = raw });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        foreach (var fmt in QueryFormats)
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
            {
                @ref = refId,
                keyword = "__NO_SUCH_ITEM_XYZ__",
                format = fmt,
            });
            var data = res.Envelope!.Data.GetProperty("data");
            ContractValidators.ValidateQueryResultPayload(data, fmt);
            Assert.Equal(0, data.GetProperty("totalMatched").GetInt32());
            Assert.False(data.GetProperty("hasMore").GetBoolean());
            if (fmt == "markdown")
            {
                var table = data.GetProperty("table").GetString()!;
                Assert.Equal("_（无匹配结果）_", table);
                Assert.Throws<ContractValidationException>(() =>
                    ContractValidators.ValidateMarkdownTable(table, 1, 1));
            }
            else if (fmt == "tsv")
            {
                Assert.Equal(string.Empty, data.GetProperty("table").GetString());
            }
        }
    }

    [Fact]
    public async Task F2_QueryResult_OutputExceedingThreshold_CapsWithoutReSpill()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请执行一次读查询并确认未产生二次嵌套溢出。",
                conversationId = $"e2e-f2-nospill-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var raw = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(1, 120).Select(i => new { id = i, desc = new string('R', 300) }).ToArray(),
        });
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new { toolName = "cap_test", rawPayload = raw });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var query = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            limit = 200,
            format = "json",
        });
        var env = query.Envelope!.Data;
        Assert.True(env.GetRawText().Length <= 16000);
        var data = env.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(data, "json");
        Assert.Equal(refId, data.GetProperty("resultRef").GetString());
        Assert.True(data.GetProperty("hasMore").GetBoolean());
        Assert.True(data.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.True(data.GetProperty("items").GetArrayLength() < 120);
    }

    [Fact]
    public async Task F2_QueryResult_InvalidOperatorAndMissingSortField_HandledDeterministically()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请确认遇到不存在排序字段时查询依然稳定完成。",
                conversationId = $"e2e-f2-sortm-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var mixedItems = new object[]
        {
            new { id = 1, title = "no_score_1", pad = new string('X', 1800) },
            new { id = 2, title = "has_score_20", score = 20, pad = new string('X', 1800) },
            new { id = 3, title = "has_score_10", score = 10, pad = new string('X', 1800) },
            new { id = 4, title = "no_score_4", pad = new string('X', 1800) },
            new { id = 5, title = "has_score_30", score = 30, pad = new string('X', 1800) },
            new { id = 6, title = "has_score_5", score = 5, pad = new string('X', 1800) },
        };
        var raw = JsonSerializer.Serialize(new { metaPad = new string('M', 6000), items = mixedItems });
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new { toolName = "sort_missing", rawPayload = raw });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var query = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            sortBy = "score",
            sortDir = "asc",
            filter = "unknownOpField??abc",
            limit = 20,
        });
        var data = query.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(data, "json");
        var returned = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(6, returned.Count);
        Assert.Equal(6, returned[0].GetProperty("id").GetInt32()); // score 5 first
        Assert.Equal(5, returned[3].GetProperty("id").GetInt32()); // score 30 fourth
        Assert.False(returned[4].TryGetProperty("score", out _));   // missing sort keys last
        Assert.False(returned[5].TryGetProperty("score", out _));
    }

    [Fact]
    public async Task F3_ExactBoundary_16000Vs16001_ThresholdSwitch()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var settings = await client.GetLlmSettingsAsync();
            Assert.True(settings.IsOkEnvelope);

            var smallTaskId = $"t2_f3sm_{Guid.NewGuid():N}"[..16];
            var smallIngest = await client.InternalIngestCandidatesAsync(new
            {
                taskId = smallTaskId,
                sourceServer = "e2e-f3-boundary",
                items = Enumerable.Range(1, 2).Select(i => new
                {
                    productId = $"sm_{i}_{Guid.NewGuid():N}"[..12],
                    title = $"边界小款_{i}_{smallTaskId}",
                    priceMinCents = 2000,
                    priceSuggestedCents = 2900,
                    priceMaxCents = 3900,
                }).ToArray(),
            });
            Assert.True(smallIngest.IsOkEnvelope, smallIngest.RawBody);

            var smallChat = await client.ChatAgentAsync("scout", new
            {
                message = $"请调用 Api-CandidatePool.query_candidates 工具（taskId=\"{smallTaskId}\", format=\"json\", limit=10）并简要说明。",
                conversationId = $"e2e-f3-b1-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(smallChat.IsOkEnvelope, smallChat.RawBody);
            ContractValidators.ValidateAgentRunResult(smallChat.Envelope!.Data);

            var largeTaskId = $"t2_f3lg_{Guid.NewGuid():N}"[..16];
            var largeIngest = await client.InternalIngestCandidatesAsync(new
            {
                taskId = largeTaskId,
                sourceServer = "e2e-f3-boundary",
                items = Enumerable.Range(1, 120).Select(i => new
                {
                    productId = $"lg_{i}_{Guid.NewGuid():N}"[..12],
                    title = $"边界大结果宠物卫衣_{i:D3}_{largeTaskId}_{new string('B', 220)}",
                    priceMinCents = 2500,
                    priceSuggestedCents = 3500,
                    priceMaxCents = 4500,
                }).ToArray(),
            });
            Assert.True(largeIngest.IsOkEnvelope, largeIngest.RawBody);

            var largeChat = await client.ChatAgentAsync("scout", new
            {
                message = $"请调用 Api-CandidatePool.query_candidates 工具（taskId=\"{largeTaskId}\", format=\"json\", limit=120）并简要总结结果。",
                conversationId = $"e2e-f3-b2-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(largeChat.IsOkEnvelope, largeChat.RawBody);
            ContractValidators.ValidateAgentRunResult(largeChat.Envelope!.Data);
            Assert.Equal("completed", largeChat.Envelope.Data.GetProperty("status").GetString());

            var audit = await client.GetAuditLogsAsync("agent=scout&limit=10");
            Assert.True(audit.IsOkEnvelope);
            Assert.True(audit.Envelope!.Data.GetArrayLength() >= 1);
            Assert.False(string.IsNullOrWhiteSpace(audit.Envelope.Data[0].GetProperty("resultJson").GetString()));
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var exact16000 = new string('E', 16000);
        var exactRes = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "boundary_16000",
            rawPayload = exact16000,
        });
        Assert.False(exactRes.Envelope!.Data.GetProperty("spilled").GetBoolean());
        Assert.Equal(exact16000, exactRes.Envelope.Data.GetProperty("outputText").GetString());

        var over16001 = new string('E', 16001);
        var overRes = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "boundary_16001",
            rawPayload = over16001,
        });
        Assert.True(overRes.Envelope!.Data.GetProperty("spilled").GetBoolean());
        var outText = overRes.Envelope.Data.GetProperty("outputText").GetString()!;
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
    }

    [Fact]
    public async Task F3_InvalidThresholdConfig_ZeroOrNegative_FallsBackTo16000()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: false);
            var health = await client.CheckHealthAsync();
            Assert.True(health.IsOkEnvelope);
            var settings = await client.GetLlmSettingsAsync();
            Assert.True(settings.IsOkEnvelope);
            Assert.True(settings.Envelope!.Data.TryGetProperty("providers", out _));
            Assert.Equal(16000, ContractValidators.NormalizeMaxResultChars(0));
            Assert.Equal(16000, ContractValidators.NormalizeMaxResultChars(-100));
            Assert.Equal(16000, ContractValidators.NormalizeMaxResultChars(null));
            Assert.Equal(8192, ContractValidators.NormalizeMaxResultChars(8192));
            return;
        }

        Assert.Equal(16000, ContractValidators.NormalizeMaxResultChars(0));
        Assert.Equal(16000, ContractValidators.NormalizeMaxResultChars(-100));
        Assert.Equal(16000, ContractValidators.NormalizeMaxResultChars(null));
        Assert.Equal(8192, ContractValidators.NormalizeMaxResultChars(8192));

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { MaxResultChars = -50 });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var settingsH = await clientH.GetLlmSettingsAsync();
        Assert.Equal(16000, settingsH.Envelope!.Data.GetProperty("maxResultChars").GetInt32());

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "fallback_budget",
            rawPayload = new string('F', 16001),
            maxResultChars = 0,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
    }

    [Fact]
    public async Task F3_TinyThreshold_DropsMetadataAndHintToFitBudget()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请返回简短摘要。",
                conversationId = $"e2e-f3-tiny-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var payload = JsonSerializer.Serialize(new
        {
            hugeMeta1 = new string('M', 200),
            hugeMeta2 = new string('N', 200),
            items = Enumerable.Range(1, 20).Select(i => new { id = i, name = $"item_{i}" }).ToArray(),
        });

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "tiny_budget",
            rawPayload = payload,
            maxResultChars = 300,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 300, $"Expected <= 300 chars, got {outText.Length}: {outText}");
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 300);
        var summary = doc.RootElement.GetProperty("summary");
        Assert.False(summary.TryGetProperty("metadata", out _));
        Assert.False(summary.TryGetProperty("hint", out _));
    }

    [Fact]
    public async Task F3_MidObjectTruncation_RejectedByArrayBoundaryValidator()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: false);
            var audit = await client.GetAuditLogsAsync("limit=10");
            Assert.True(audit.IsOkEnvelope);
        }

        foreach (var bad in BrokenArraySamples)
        {
            Assert.Throws<ContractValidationException>(() =>
                ContractValidators.ValidateArrayBoundaryTruncation(bad, 16000));
        }
    }

    [Fact]
    public async Task F3_UnescapedSurrogatePairsAndEmoji_NotSplitAtBoundary()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var titleWithEmoji = "宠物冬季保暖卫衣🐶🚀_" + Guid.NewGuid().ToString("N")[..8];
            var ingest = await client.InternalIngestCandidatesAsync(new
            {
                taskId = $"e2e-emoji-{Guid.NewGuid():N}"[..16],
                sourceServer = "e2e-test",
                items = new[]
                {
                    new { productId = $"em_{Guid.NewGuid():N}"[..12], title = titleWithEmoji, priceMinCents = 2900, priceSuggestedCents = 3900, priceMaxCents = 4900 },
                },
            });
            Assert.True(ingest.IsOkEnvelope);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var emojiBlob = string.Concat(Enumerable.Repeat("宠物卫衣🐶🚀", 4000));
        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "emoji_spill",
            rawPayload = emojiBlob,
            maxResultChars = 16000,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 16000);
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
        var preview = doc.RootElement.GetProperty("preview").GetString()!;
        for (var i = 0; i < preview.Length; i++)
        {
            if (char.IsHighSurrogate(preview[i]))
            {
                Assert.True(i + 1 < preview.Length && char.IsLowSurrogate(preview[i + 1]), "Detected lone high surrogate!");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(preview[i]), "Detected lone low surrogate!");
            }
        }
    }
}
