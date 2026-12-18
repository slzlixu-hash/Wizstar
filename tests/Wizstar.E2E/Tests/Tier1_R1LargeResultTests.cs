using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed class Tier1_R1LargeResultTests
{
    private static string Build200ItemCompassJson(int padChars = 140)
    {
        var items = Enumerable.Range(1, 200).Select(i => new
        {
            rank = i,
            productId = $"cp_{i:D4}",
            title = i % 2 == 0
                ? $"PET防水加绒宠物卫衣款_{i:D3}_{new string('A', padChars)}"
                : $"宠物保暖棉服冬季新款_{i:D3}_{new string('B', padChars)}",
            priceCents = 2500 + (i * 50),
            supplier = new { name = $"工厂_{i % 10}", years = (i % 6) + 1 },
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            total = 200,
            categoryId = "20001",
            dateRange = "7d",
            top = items,
        }, WizstarApiClient.WireJsonOptions);
    }

    [Fact]
    public async Task F1_LargeArrayToolOutput_SpillsAndReturnsCompactEnvelope()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请调用一次查询或选品列表工具获取商品数据并简要总结。",
                conversationId = $"e2e-f1-arr-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope, $"Chat failed: {chat.RawBody}");
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            Assert.Equal("completed", chat.Envelope.Data.GetProperty("status").GetString());

            var audit = await client.GetAuditLogsAsync("agent=scout&limit=20");
            Assert.True(audit.IsOkEnvelope);
            Assert.Equal(JsonValueKind.Array, audit.Envelope!.Data.ValueKind);
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = true });
        var largeJson = Build200ItemCompassJson();
        Assert.True(largeJson.Length > 16000);
        mcp.RegisterTool(new MockMcpToolDefinition(
            "large_compass_rank",
            "Returns 200-item ranking",
            "read",
            (_, _) => Task.FromResult((JsonObject)JsonNode.Parse(largeJson)!)));

        using var probe = new McpJsonRpcProbe(mcp.BaseUrl);
        Assert.True((await probe.InitializeAsync()).IsRpcSuccess);
        var call = await probe.CallToolAsync("large_compass_rank");
        Assert.False(call.IsError);
        ContractValidators.ValidateToolEnvelope(call.ToolEnvelopeJson!.Value, expectSuccess: true);

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var spillRes = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "large_compass_rank",
            rawPayload = call.Text,
        });
        Assert.True(spillRes.IsOkEnvelope);
        Assert.True(spillRes.Envelope!.Data.GetProperty("spilled").GetBoolean());
        var outputText = spillRes.Envelope.Data.GetProperty("outputText").GetString()!;
        using var spillDoc = JsonDocument.Parse(outputText);
        ContractValidators.ValidateSpillEnvelope(spillDoc.RootElement, 16000);
        Assert.True(spillDoc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(200, spillDoc.RootElement.GetProperty("totalItems").GetInt32());
        Assert.True(spillDoc.RootElement.GetProperty("preview").GetArrayLength() > 0);
    }

    [Fact]
    public async Task F1_NonArrayTextToolOutput_SpillsWithStringPreview()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var bigAttachmentText = string.Join('\n', Enumerable.Range(1, 800).Select(i => $"商品文本说明_{i}_加绒防风\"引号\"\\反斜杠"));
            Assert.True(bigAttachmentText.Length > 16000);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请阅读附件摘要并回复核心卖点。",
                conversationId = $"e2e-f1-txt-{Guid.NewGuid():N}"[..20],
                attachments = new[] { new { name = "notes.txt", mime = "text/plain", size = bigAttachmentText.Length, text = bigAttachmentText } },
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var rawText = string.Concat(Enumerable.Range(1, 800).Select(i => $"宠物服饰文本_{i}_\"quoted\"_\\slash\\;"));
        Assert.True(rawText.Length > 20000);

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "read_text_blob",
            rawPayload = rawText,
        });
        Assert.True(res.IsOkEnvelope);
        Assert.True(res.Envelope!.Data.GetProperty("spilled").GetBoolean());
        var outText = res.Envelope.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 16000);

        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
        Assert.False(doc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("totalItems").GetInt32());
        Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("preview").ValueKind);
    }

    [Fact]
    public async Task F1_SpillEnvelope_PreservesSummaryMetadataAndHint()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var agent = await client.GetAgentAsync("scout");
            Assert.True(agent.IsOkEnvelope);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请查询候选池并说明是否有可供后续查询的摘要信息。",
                conversationId = $"e2e-f1-meta-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var largeJson = Build200ItemCompassJson();

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "get_compass_product_rank",
            rawPayload = largeJson,
        });
        Assert.True(res.IsOkEnvelope);
        using var doc = JsonDocument.Parse(res.Envelope!.Data.GetProperty("outputText").GetString()!);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);

        var summary = doc.RootElement.GetProperty("summary");
        Assert.Equal("get_compass_product_rank", summary.GetProperty("toolName").GetString());
        Assert.Equal("top", summary.GetProperty("itemsKey").GetString());
        Assert.Equal(doc.RootElement.GetProperty("preview").GetArrayLength(), summary.GetProperty("previewCount").GetInt32());
        Assert.True(summary.GetProperty("envelopeSuccess").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("ttlSeconds").GetInt32() > 0);
        var meta = summary.GetProperty("metadata");
        Assert.Equal(200, meta.GetProperty("total").GetInt32());
        Assert.Equal("20001", meta.GetProperty("categoryId").GetString());
        Assert.Equal("7d", meta.GetProperty("dateRange").GetString());
        Assert.Contains("builtin.query_result", summary.GetProperty("hint").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task F1_AuditTrail_RetainsFullUnspilledPayload()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请务必调用一次 builtin.get_workspace_status 工具获取工作台状态并简短回复。",
                conversationId = $"e2e-f1-aud-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope, $"Chat failed: {chat.RawBody}");
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            Assert.True(chat.Envelope.Data.GetProperty("trace").GetArrayLength() >= 1, "Expected at least 1 tool trace step.");

            var audit = await client.GetAuditLogsAsync("agent=scout&limit=50");
            Assert.True(audit.IsOkEnvelope);
            var rows = audit.Envelope!.Data.EnumerateArray().ToList();
            Assert.True(rows.Count >= 1, "Expected at least 1 audit log record for scout.");
            var latest = rows.FirstOrDefault(r =>
                r.TryGetProperty("action", out var act) &&
                (string.Equals(act.GetString(), "get_workspace_status", StringComparison.Ordinal) ||
                 string.Equals(act.GetString(), "builtin.get_workspace_status", StringComparison.Ordinal)));
            Assert.NotEqual(JsonValueKind.Undefined, latest.ValueKind);
            var resultJson = latest.GetProperty("resultJson").GetString();
            Assert.False(string.IsNullOrWhiteSpace(resultJson));
            using var resultDoc = JsonDocument.Parse(resultJson!);
            ContractValidators.ValidateToolEnvelope(resultDoc.RootElement, expectSuccess: true);
            Assert.False(resultDoc.RootElement.TryGetProperty("truncatedAtArrayBoundary", out _));
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var chatRes = await clientH.ChatAgentAsync("scout", new { message = "Analyze top 200 items" });
        Assert.True(chatRes.IsOkEnvelope);
        ContractValidators.ValidateAgentRunResult(chatRes.Envelope!.Data);

        var auditRes = await clientH.GetAuditLogsAsync("agent=scout&limit=5");
        Assert.True(auditRes.IsOkEnvelope);
        var firstAudit = auditRes.Envelope!.Data[0];
        var rawResultJson = firstAudit.GetProperty("resultJson").GetString()!;
        Assert.True(rawResultJson.Length > 16000);
        using var rawDoc = JsonDocument.Parse(rawResultJson);
        Assert.Equal(200, rawDoc.RootElement.GetProperty("top").GetArrayLength());
    }

    [Fact]
    public async Task F1_SpillStore_ConcurrentWritesGenerateDistinctRefs()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(
                config,
                requireLiveChatMode: true,
                timeout: TimeSpan.FromSeconds(240));
            var tasks = Enumerable.Range(1, 3).Select(i => client.ChatAgentAsync("scout", new
            {
                message = $"并发选品检查 #{i}",
                conversationId = $"e2e-f1-c{i}-{Guid.NewGuid():N}"[..20],
            }));
            var results = await Task.WhenAll(tasks);
            foreach (var r in results)
            {
                Assert.True(r.IsOkEnvelope);
                ContractValidators.ValidateAgentRunResult(r.Envelope!.Data);
            }
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        var payload = Build200ItemCompassJson();
        mcp.RegisterTool(new MockMcpToolDefinition(
            "concurrent_rank",
            "Returns 200 items",
            "read",
            (_, _) => Task.FromResult((JsonObject)JsonNode.Parse(payload)!)));

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var tasksH = Enumerable.Range(1, 5).Select(async i =>
        {
            using var probe = new McpJsonRpcProbe(mcp.BaseUrl);
            var call = await probe.CallToolAsync("concurrent_rank", new { seq = i });
            var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
            {
                toolName = "concurrent_rank",
                rawPayload = call.Text,
            });
            Assert.True(spill.IsOkEnvelope);
            var outText = spill.Envelope!.Data.GetProperty("outputText").GetString()!;
            using var doc = JsonDocument.Parse(outText);
            ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
            return spill.Envelope.Data.GetProperty("resultRef").GetString()!;
        });

        var refs = await Task.WhenAll(tasksH);
        Assert.Equal(5, refs.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task F2_QueryResult_KeywordSearch_CaseInsensitiveAndCjk()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            foreach (var role in new[] { "scout", "sourcing", "analyst" })
            {
                var agent = await client.GetAgentAsync(role);
                Assert.True(agent.IsOkEnvelope);
            }
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "如果存在超大结果引用请用 builtin.query_result 按关键词“宠物”查询。",
                conversationId = $"e2e-f2-kw-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "compass",
            rawPayload = Build200ItemCompassJson(),
        });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var cjkQuery = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            keyword = "防水",
            format = "json",
            limit = 50,
        });
        var cjkData = cjkQuery.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(cjkData, "json");
        Assert.Equal(100, cjkData.GetProperty("totalMatched").GetInt32());

        var asciiQuery = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            keyword = "pet",
            format = "json",
            limit = 50,
        });
        var asciiData = asciiQuery.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(asciiData, "json");
        Assert.Equal(100, asciiData.GetProperty("totalMatched").GetInt32());
    }

    [Fact]
    public async Task F2_QueryResult_StructuredFilterAndDotPathExpression()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("sourcing", new
            {
                message = "请检查当前候选池中高毛利商品（使用读工具，不触发写审批）。",
                conversationId = $"e2e-f2-flt-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            Assert.Equal(0, chat.Envelope.Data.GetProperty("pendingApprovalIds").GetArrayLength());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "compass",
            rawPayload = Build200ItemCompassJson(),
        });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var objFilterRes = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            filter = new
            {
                priceCents = new { gte = 5000 },
                supplier = new { years = new { gte = 4 } },
            },
            limit = 100,
        });
        var objData = objFilterRes.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(objData, "json");

        var strFilterRes = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            filter = "priceCents>=5000 && supplier.years>=4",
            limit = 100,
        });
        var strData = strFilterRes.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(strData, "json");

        Assert.Equal(objData.GetProperty("totalMatched").GetInt32(), strData.GetProperty("totalMatched").GetInt32());
        Assert.True(strData.GetProperty("totalMatched").GetInt32() > 0);
        foreach (var item in strData.GetProperty("items").EnumerateArray())
        {
            Assert.True(item.GetProperty("priceCents").GetInt32() >= 5000);
            Assert.True(item.GetProperty("supplier").GetProperty("years").GetInt32() >= 4);
        }
    }

    [Fact]
    public async Task F2_QueryResult_SortAndPagination_OffsetLimitHasMore()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请调用工具按销量倒序分页列出前5条候选商品。",
                conversationId = $"e2e-f2-pg-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "compass",
            rawPayload = Build200ItemCompassJson(),
        });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        var p1 = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            filter = "priceCents>=10050",
            sortBy = "priceCents",
            sortDir = "desc",
            offset = 0,
            limit = 5,
        });
        var p1Data = p1.Envelope!.Data.GetProperty("data");
        ContractValidators.ValidateQueryResultPayload(p1Data, "json");
        Assert.Equal(50, p1Data.GetProperty("totalMatched").GetInt32());
        Assert.True(p1Data.GetProperty("hasMore").GetBoolean());

        var p2 = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            filter = "priceCents>=10050",
            sortBy = "priceCents",
            sortDir = "desc",
            offset = 5,
            limit = 5,
        });
        var p2Data = p2.Envelope!.Data.GetProperty("data");
        Assert.True(p2Data.GetProperty("hasMore").GetBoolean());

        var p1Ids = p1Data.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("productId").GetString()!).ToList();
        var p2Ids = p2Data.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("productId").GetString()!).ToList();
        Assert.Empty(p1Ids.Intersect(p2Ids));
        Assert.True(p1Data.GetProperty("items")[0].GetProperty("priceCents").GetInt32() > p2Data.GetProperty("items")[0].GetProperty("priceCents").GetInt32());

        var lastPage = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
        {
            @ref = refId,
            filter = "priceCents>=10050",
            sortBy = "priceCents",
            sortDir = "desc",
            offset = 45,
            limit = 5,
        });
        Assert.False(lastPage.Envelope!.Data.GetProperty("data").GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task F2_QueryResult_FormatsJsonMarkdownAndTsv()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("analyst", new
            {
                message = "请查询候选商品并以紧凑 Markdown 表格呈现。",
                conversationId = $"e2e-f2-fmt-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var spill = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "compass",
            rawPayload = Build200ItemCompassJson(),
        });
        var refId = spill.Envelope!.Data.GetProperty("resultRef").GetString()!;

        foreach (var fmt in new[] { "json", "markdown", "tsv" })
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/query-result", new
            {
                @ref = refId,
                limit = 5,
                format = fmt,
            });
            var env = res.Envelope!.Data;
            ContractValidators.ValidateToolEnvelope(env, expectSuccess: true);
            ContractValidators.ValidateQueryResultPayload(env.GetProperty("data"), fmt);
        }
    }

    [Fact]
    public async Task F2_QueryResult_ExecutesAsReadRisk_WithoutApproval()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请查询只读候选数据并确认不需要人工审批。",
                conversationId = $"e2e-f2-risk-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            Assert.Empty(chat.Envelope.Data.GetProperty("pendingApprovalIds").EnumerateArray());
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var chatRes = await clientH.ChatAgentAsync("scout", new { message = "Query read-only result" });
        Assert.True(chatRes.IsOkEnvelope);
        var data = chatRes.Envelope!.Data;
        ContractValidators.ValidateAgentRunResult(data);
        Assert.Equal(0, data.GetProperty("pendingApprovalIds").GetArrayLength());

        var queryTrace = data.GetProperty("trace").EnumerateArray().First(t => t.GetProperty("toolName").GetString() == "query_result");
        Assert.Equal("read", queryTrace.GetProperty("risk").GetString());
        Assert.Equal("executed", queryTrace.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, queryTrace.GetProperty("approvalId").ValueKind);
    }

    [Fact]
    public async Task F3_Below16000Threshold_ReturnsVerbatimWithoutSpill()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请返回简短状态确认（无需调用大数据工具）。",
                conversationId = $"e2e-f3-sm-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var smallPayload = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(1, 20).Select(i => new { id = i, title = $"小结果商品_{i}" }).ToArray(),
        }, WizstarApiClient.WireJsonOptions);
        Assert.True(smallPayload.Length < 16000);

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "small_list",
            rawPayload = smallPayload,
        });
        Assert.True(res.IsOkEnvelope);
        Assert.False(res.Envelope!.Data.GetProperty("spilled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, res.Envelope.Data.GetProperty("resultRef").ValueKind);
        Assert.Equal(smallPayload, res.Envelope.Data.GetProperty("outputText").GetString());
    }

    [Fact]
    public async Task F3_Above16000Threshold_TruncatesStrictlyAtArrayBoundary()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请查询最多200条候选记录并统计数量。",
                conversationId = $"e2e-f3-bd-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "compass_rank",
            rawPayload = Build200ItemCompassJson(),
        });
        var outputText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        ContractValidators.ValidateArrayBoundaryTruncation(outputText, 16000);
        using var doc = JsonDocument.Parse(outputText);
        foreach (var el in doc.RootElement.GetProperty("preview").EnumerateArray())
        {
            Assert.True(el.TryGetProperty("productId", out _));
            Assert.True(el.TryGetProperty("title", out _));
            Assert.True(el.TryGetProperty("priceCents", out _));
        }
    }

    [Fact]
    public async Task F3_CustomMaxResultChars_ConfiguredAndExposed()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: false);
            var settings = await client.GetLlmSettingsAsync();
            Assert.True(settings.IsOkEnvelope);
            Assert.True(settings.Envelope!.Data.TryGetProperty("providers", out _));
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions { MaxResultChars = 4096 });
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var settingsH = await clientH.GetLlmSettingsAsync();
        Assert.True(settingsH.IsOkEnvelope);
        Assert.Equal(4096, settingsH.Envelope!.Data.GetProperty("maxResultChars").GetInt32());

        foreach (var budget in new[] { 1200, 4096, 24000 })
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
            {
                toolName = "compass_rank",
                rawPayload = Build200ItemCompassJson(),
                maxResultChars = budget,
            });
            var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
            using var doc = JsonDocument.Parse(outText);
            ContractValidators.ValidateSpillEnvelope(doc.RootElement, budget);
        }
    }

    [Fact]
    public async Task F3_CjkAndEscapedJson_LengthBudgetStrictlyEnforced()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var escapedText = string.Concat(Enumerable.Range(1, 300).Select(i => $"{{\"title\":\"宠物\\\"加厚\\\"\\\\款_{i}\"}},"));
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请解析附件中的中文商品片段并确认无JSON解析报错。",
                conversationId = $"e2e-f3-esc-{Guid.NewGuid():N}"[..20],
                attachments = new[] { new { name = "escaped.txt", mime = "text/plain", size = escapedText.Length, text = escapedText } },
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);
        var items = Enumerable.Range(1, 150).Select(i => new
        {
            id = i,
            title = $"宠物\"保暖\"\\防风\\卫衣_{i:D3}_{new string('中', 40)}",
        }).ToArray();
        var raw = JsonSerializer.Serialize(new { items });
        Assert.True(raw.Length > 16000);

        var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
        {
            toolName = "cjk_escaped",
            rawPayload = raw,
        });
        var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
        Assert.True(outText.Length <= 16000);
        using var doc = JsonDocument.Parse(outText);
        ContractValidators.ValidateSpillEnvelope(doc.RootElement, 16000);
    }

    [Fact]
    public async Task F3_RootArrayAndNestedContainer_ArrayExtractionAndTruncation()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var client = await E2ETestHelpers.CreateAuthenticatedLiveClientAsync(config, requireLiveChatMode: true);
            var chat = await client.ChatAgentAsync("scout", new
            {
                message = "请运行一次多字段结构化商品查询并简短总结。",
                conversationId = $"e2e-f3-nest-{Guid.NewGuid():N}"[..20],
            });
            Assert.True(chat.IsOkEnvelope);
            ContractValidators.ValidateAgentRunResult(chat.Envelope!.Data);
            return;
        }

        await using var api = await MockWizstarApiContractServer.StartAsync();
        using var clientH = await E2ETestHelpers.CreateAuthenticatedHarnessClientAsync(api);

        var rowElements = Enumerable.Range(1, 180).Select(i => new { id = i, name = $"商品_{i}_{new string('Z', 90)}" }).ToArray();
        var containers = new (string ExpectedKey, string Payload)[]
        {
            ("$root", JsonSerializer.Serialize(rowElements)),
            ("items", JsonSerializer.Serialize(new { items = rowElements })),
            ("top", JsonSerializer.Serialize(new { top = rowElements })),
            ("offers", JsonSerializer.Serialize(new { offers = rowElements })),
            ("rows", JsonSerializer.Serialize(new { result = new { rows = rowElements } })),
        };

        foreach (var (expectedKey, payload) in containers)
        {
            var res = await clientH.PostAsync<JsonElement>("/api/harness/spill-tool", new
            {
                toolName = $"extract_{expectedKey}",
                rawPayload = payload,
            });
            var outText = res.Envelope!.Data.GetProperty("outputText").GetString()!;
            ContractValidators.ValidateArrayBoundaryTruncation(outText, 16000);
            using var doc = JsonDocument.Parse(outText);
            Assert.Equal(expectedKey, doc.RootElement.GetProperty("summary").GetProperty("itemsKey").GetString());
            Assert.Equal(180, doc.RootElement.GetProperty("totalItems").GetInt32());
        }
    }
}
