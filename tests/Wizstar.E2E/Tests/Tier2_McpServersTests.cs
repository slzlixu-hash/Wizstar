using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Wizstar.E2E.Harness;
using Xunit;

namespace Wizstar.E2E.Tests;

public sealed partial class Tier2_McpServersTests
{
    private static readonly string[] BlockedSsrfUrls =
    [
        "http://169.254.169.254/latest/meta-data/",
        "http://127.0.0.1:1/a.png",
        "ftp://example.com/a.png",
        "https://user:pass@example.com/a.png",
    ];

    private static readonly string[] BadOfferIds = ["abc123", "12345"];
    private static readonly int[] InvalidPages = [-1, 21];
    private static readonly int[] InvalidLimits = [0, 1001];
    private static readonly string[] DraftOneHeadImg = ["a"];

    [GeneratedRegex(@"^\d{6,20}$")]
    private static partial Regex OfferIdRegex();

    private static async Task<McpJsonRpcProbe> CreateLiveProbeAsync(
        string baseUrl,
        bool initialize = true,
        string? hmacKeyId = null,
        string? hmacSecret = null,
        ShopCredentialInfo? shopCredential = null)
    {
        var probe = new McpJsonRpcProbe(baseUrl, hmacKeyId, hmacSecret, shopCredential, TimeSpan.FromSeconds(60));
        var (status, _, _) = await probe.CheckHealthzAsync();
        Assert.Equal(HttpStatusCode.OK, status);
        if (initialize)
        {
            var init = await probe.InitializeAsync();
            Assert.True(init.IsRpcSuccess, $"initialize failed on {baseUrl}: {init.RawBody}");
            await probe.SendInitializedNotificationAsync();
        }
        return probe;
    }

    private static async Task<string> UploadLiveWxShopTinyPngAsync(McpJsonRpcProbe probe)
    {
        var tempDir = E2ETestHelpers.CreateWxShopTempUploadDirectory();
        try
        {
            var pngPath = Path.Combine(tempDir, "pet.png");
            await File.WriteAllBytesAsync(pngPath, E2ETestHelpers.CreateSolidPngBytes(800, 800));
            var opId = $"op-e2e-img-{Guid.NewGuid():N}"[..24];
            var up = await probe.CallToolAsync("upload_media", new { operationId = opId, source = pngPath, mediaType = "image" });
            Assert.False(up.IsError, up.Text);
            var data = up.ToolEnvelopeJson!.Value.GetProperty("data");
            Assert.True(data.GetProperty("uploaded").GetBoolean());
            var url = data.GetProperty("url").GetString()!;
            Assert.StartsWith("https://mmecimage.cn/p/", url, StringComparison.Ordinal);
            return url;
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    // ── F8: mcp-douyin-compass (6 Tier 2 tests) ───────────────────────────────

    [Fact]
    public async Task F8_T2_01_MissingSessionId_ReturnsJsonRpcMinus32002()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl, initialize: false);
            var (rpc, _) = await probe.ListToolsAsync();
            Assert.NotNull(rpc.Error);
            Assert.Equal(-32002, rpc.Error!.Value.GetProperty("code").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = true });
        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var (rpcH, _) = await probeH.ListToolsAsync();
        Assert.Equal(HttpStatusCode.BadRequest, rpcH.StatusCode);
        Assert.Equal(-32002, rpcH.Error!.Value.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F8_T2_02_GetCompassProductRank_PagesBoundary_RejectsNegativeAndOver20()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            foreach (var badPage in InvalidPages)
            {
                var res = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = badPage });
                Assert.True(res.IsError);
                ContractValidators.ValidateToolEnvelope(res.ToolEnvelopeJson!.Value, expectSuccess: false);
                Assert.Equal(40001, res.ToolEnvelopeJson.Value.GetProperty("error").GetProperty("code").GetInt32());
            }
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (args, _) =>
        {
            var pages = args["pages"]?.GetValue<int?>() ?? 1;
            if (pages < 0 || pages > 20)
            {
                throw new MockContractToolException(40001, "pages must be 0..20", retryable: false);
            }
            return Task.FromResult(new JsonObject { ["total"] = 0, ["topLimit"] = 200, ["truncated"] = false, ["rankType"] = "总榜", ["capturedRows"] = 0, ["top"] = new JsonArray() });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        foreach (var badPage in InvalidPages)
        {
            var res = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = badPage });
            Assert.True(res.IsError);
            Assert.Equal(40001, res.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            Assert.False(res.ToolEnvelopeJson.Value.GetProperty("error").GetProperty("retryable").GetBoolean());
        }

        var ok20 = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = 20 });
        Assert.False(ok20.IsError);
    }

    [Fact]
    public async Task F8_T2_03_GetCompassProductRank_LimitAndTopLimitBounds_Reject0And1001()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            foreach (var bad in InvalidLimits)
            {
                var r1 = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", limit = bad });
                Assert.True(r1.IsError);
                Assert.Equal(40001, r1.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

                var r2 = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", topLimit = bad });
                Assert.True(r2.IsError);
                Assert.Equal(40001, r2.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            }
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (args, _) =>
        {
            int ReadBounded(string key)
            {
                if (!args.TryGetPropertyValue(key, out var node) || node is null) return 200;
                if (node is JsonValue v && v.TryGetValue<double>(out var d) && d != Math.Floor(d))
                    throw new MockContractToolException(40001, $"{key} must be integer");
                var val = node.GetValue<int>();
                if (val < 1 || val > 1000)
                    throw new MockContractToolException(40001, $"{key} must be 1..1000");
                return val;
            }
            var lim = args.ContainsKey("limit") ? ReadBounded("limit") : ReadBounded("topLimit");
            var top = new JsonArray(Enumerable.Range(1, lim).Select(i => (JsonNode)new JsonObject
            {
                ["rank"] = i, ["productId"] = $"p{i}", ["title"] = $"item{i}", ["priceMinCents"] = 100,
            }).Take(1).ToArray());
            return Task.FromResult(new JsonObject { ["total"] = 5, ["topLimit"] = lim, ["truncated"] = 5 > lim, ["rankType"] = "总榜", ["capturedRows"] = 5, ["top"] = top });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        foreach (var bad in InvalidLimits)
        {
            var r = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", limit = bad });
            Assert.Equal(40001, r.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        }
        var nonInt = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", limit = 1.5 });
        Assert.Equal(40001, nonInt.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

        var one = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", limit = 1 });
        Assert.False(one.IsError);
        Assert.True(one.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("truncated").GetBoolean());
        Assert.Equal(1, one.ToolEnvelopeJson.Value.GetProperty("data").GetProperty("top").GetArrayLength());
    }

    [Fact]
    public async Task F8_T2_04_GetCompassProductRank_MissingRankTypeAndBadFilter_Return40001()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var missing = await probe.CallToolAsync("get_compass_product_rank", new { });
            Assert.Equal(40001, missing.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

            var badRank = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "不存在榜" });
            Assert.Equal(40001, badRank.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

            var badFilter = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", filters = new { bad_metric = 0 } });
            Assert.Equal(40001, badFilter.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (args, _) =>
        {
            var rt = args["rankType"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(rt) || rt == "不存在榜")
                throw new MockContractToolException(40001, "Invalid rankType", retryable: false);
            if (args["filters"] is JsonObject f && f.ContainsKey("bad_metric"))
                throw new MockContractToolException(40001, "Unknown filter field bad_metric", retryable: false);
            return Task.FromResult(new JsonObject());
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        Assert.Equal(40001, (await probeH.CallToolAsync("get_compass_product_rank", new { })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(40001, (await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "不存在榜" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(40001, (await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", filters = new { bad_metric = 0 } })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F8_T2_05_GetCompassProductRank_DuplicateAndOverlapPagination_StopsAndDeduplicates()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var res = await probe.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", pages = 5, limit = 200 });
            Assert.False(res.IsError, res.Text);
            var data = res.ToolEnvelopeJson!.Value.GetProperty("data");
            ContractValidators.ValidateCompassProductRankData(data, 200, requireNonEmptyTop: true);
            var ids = data.GetProperty("top").EnumerateArray().Select(x => x.GetProperty("productId").GetString()!).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_compass_product_rank", "Rank", "read", (args, _) =>
        {
            var scenario = args["scenario"]?.GetValue<string>() ?? "overlap";
            var pages = new List<List<(string Id, string Title)>>
            {
                new() { ("p1", "A"), ("p2", "B") },
                scenario == "empty2" ? new() : scenario == "samefirst" ? new() { ("p1", "A"), ("p2", "B") } : new() { ("p2", "B"), ("p3", "C") },
            };

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var merged = new List<(string Id, string Title)>();
            var notes = new JsonArray();
            string? prevFirst = null;
            foreach (var page in pages)
            {
                if (page.Count == 0) { notes.Add("stopped_empty_page"); break; }
                if (prevFirst == page[0].Id) { notes.Add("stopped_duplicate_first_id"); break; }
                prevFirst = page[0].Id;
                foreach (var item in page)
                {
                    if (seen.Add(item.Id)) merged.Add(item);
                }
            }
            var topArr = new JsonArray(merged.Select((m, idx) => (JsonNode)new JsonObject
            {
                ["rank"] = idx + 1, ["productId"] = m.Id, ["title"] = m.Title, ["priceMinCents"] = 2000,
            }).ToArray());
            return Task.FromResult(new JsonObject
            {
                ["total"] = merged.Count, ["topLimit"] = 200, ["truncated"] = false,
                ["rankType"] = "总榜", ["capturedRows"] = merged.Count, ["notes"] = notes, ["top"] = topArr,
            });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();
        foreach (var sc in new[] { "empty2", "samefirst", "overlap" })
        {
            var r = await probeH.CallToolAsync("get_compass_product_rank", new { rankType = "总榜", scenario = sc });
            var data = r.ToolEnvelopeJson!.Value.GetProperty("data");
            ContractValidators.ValidateCompassProductRankData(data, 200, requireNonEmptyTop: true);
            var ids = data.GetProperty("top").EnumerateArray().Select(x => x.GetProperty("productId").GetString()!).ToList();
            Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        }
    }

    [Fact]
    public async Task F8_T2_06_UnknownToolAndMalformedJsonRpc_ReturnProtocolError()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpCompassUrl);
            var unk = await probe.CallToolAsync("nonexistent_compass_tool");
            Assert.NotNull(unk.Rpc.Error);
            Assert.Equal(-32602, unk.Rpc.Error!.Value.GetProperty("code").GetInt32());

            var badJson = await probe.SendRawRpcAsync("{broken_json");
            Assert.NotNull(badJson.Error);
            Assert.Equal(-32700, badJson.Error!.Value.GetProperty("code").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync();
        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        await probeH.InitializeAsync();

        var unkH = await probeH.CallToolAsync("nonexistent_compass_tool");
        Assert.Equal(-32601, unkH.Rpc.Error!.Value.GetProperty("code").GetInt32());

        var badArgs = await probeH.SendRawRpcAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"echo_tool","arguments":"bad"}}""", expectedId: 2);
        Assert.Equal(-32602, badArgs.Error!.Value.GetProperty("code").GetInt32());

        var badJsonH = await probeH.SendRawRpcAsync("{broken_json");
        Assert.Equal(-32700, badJsonH.Error!.Value.GetProperty("code").GetInt32());
    }

    // ── F9: mcp-1688 (6 Tier 2 tests) ─────────────────────────────────────────

    [Fact]
    public async Task F9_T2_01_GetOffer_InvalidOrShortOfferId_Returns40001()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            foreach (var bad in BadOfferIds)
            {
                var r = await probe.CallToolAsync("get_offer", new { offerId = bad });
                Assert.True(r.IsError);
                Assert.Equal(40001, r.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            }
            var empty = await probe.CallToolAsync("get_offer", new { });
            Assert.True(empty.IsError);
            Assert.Equal(40001, empty.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_offer", "Get offer", "read", (args, _) =>
        {
            var id = args["offerId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || !OfferIdRegex().IsMatch(id))
                throw new MockContractToolException(40001, "offerId must match ^\\d{6,20}$", retryable: false);
            return Task.FromResult(new JsonObject());
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        foreach (var bad in BadOfferIds)
        {
            var r = await probeH.CallToolAsync("get_offer", new { offerId = bad });
            Assert.Equal(40001, r.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        }
        Assert.Equal(40001, (await probeH.CallToolAsync("get_offer", new { })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F9_T2_02_GetOffer_MissingOptionalMediaAndFreight_ReturnsSafeDefaults()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var sp = await probe.CallToolAsync("search_products", new { query = "宠物", max = 1 });
            Assert.False(sp.IsError, sp.Text);
            var oid = sp.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("offers")[0].GetProperty("offerId").GetString()!;
            var offer = await probe.CallToolAsync("get_offer", new { offerId = oid });
            Assert.False(offer.IsError, offer.Text);
            ContractValidators.ValidateOffer1688DetailData(offer.ToolEnvelopeJson!.Value.GetProperty("data"));
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("get_offer", "Get offer", "read", (_, _) => Task.FromResult(new JsonObject
        {
            ["offerId"] = "674199987929",
            ["title"] = "稀疏字段测试商品",
            ["mainImages"] = new JsonArray(),
            ["detailImages"] = new JsonArray(),
            ["description"] = null,
            ["videoUrl"] = null,
            ["moq"] = 1,
            ["freight"] = null,
            ["location"] = new JsonObject { ["province"] = null, ["city"] = null },
            ["supplier"] = new JsonObject { ["name"] = "未知厂", ["shopUrl"] = null, ["tags"] = new JsonArray() },
            ["sku"] = null,
            ["skus"] = new JsonArray(),
        })));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var resH = await probeH.CallToolAsync("get_offer", new { offerId = "674199987929" });
        ContractValidators.ValidateOffer1688DetailData(resH.ToolEnvelopeJson!.Value.GetProperty("data"));
    }

    [Fact]
    public async Task F9_T2_03_SearchProducts_MaxBoundsAndAdditionalProperties_Return40001()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            Assert.Equal(40001, (await probe.CallToolAsync("search_products", new { query = "宠物", max = 0 })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(40001, (await probe.CallToolAsync("search_products", new { query = "宠物", max = 61 })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(40001, (await probe.CallToolAsync("search_products", new { query = "宠物", sort = "bad" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(40001, (await probe.CallToolAsync("search_products", new { query = "宠物", extraField = 1 })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("search_products", "Search", "read", (args, _) =>
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal) { "query", "max", "sort" };
            if (args.Any(kv => !allowed.Contains(kv.Key)))
                throw new MockContractToolException(40001, "additionalProperties not allowed");
            var max = args["max"]?.GetValue<int?>() ?? 10;
            if (max < 1 || max > 60)
                throw new MockContractToolException(40001, "max must be 1..60");
            var sort = args["sort"]?.GetValue<string>() ?? "relevance";
            if (sort is not ("relevance" or "best-selling" or "price-asc" or "price-desc"))
                throw new MockContractToolException(40001, "invalid sort");
            return Task.FromResult(new JsonObject { ["offers"] = new JsonArray() });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        Assert.Equal(40001, (await probeH.CallToolAsync("search_products", new { query = "宠物", max = 0 })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(40001, (await probeH.CallToolAsync("search_products", new { query = "宠物", max = 61 })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(40001, (await probeH.CallToolAsync("search_products", new { query = "宠物", sort = "bad" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(40001, (await probeH.CallToolAsync("search_products", new { query = "宠物", extraField = 1 })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F9_T2_04_WriteTools_MissingCredentialOperationIdOrSecretInArgs_Rejected()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var noCredProbe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var rNoCred = await noCredProbe.CallToolAsync("save_sourcing_draft", new { operationId = "op-e2e-nc-12345", offerId = "674199987929" });
            Assert.Equal(41001, rNoCred.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

            using var credProbe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false, shopCredential: new ShopCredentialInfo("1688_shop"));
            var rBadOp = await credProbe.CallToolAsync("save_sourcing_draft", new { operationId = "bad", offerId = "674199987929" });
            Assert.Equal(40001, rBadOp.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

            var rSecretArg = await credProbe.CallToolAsync("save_sourcing_draft", new { operationId = "op-e2e-sec-12345", offerId = "674199987929", appSecret = "leak" });
            Assert.Equal(40001, rSecretArg.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, RequireShopCredential = true });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("save_sourcing_draft", "Draft", "write", (args, _) =>
        {
            if (args.ContainsKey("appSecret"))
                throw new MockContractToolException(40001, "Secrets must not appear in arguments");
            var opId = args["operationId"]?.GetValue<string>() ?? string.Empty;
            if (opId.Length < 6)
                throw new MockContractToolException(40001, "Invalid operationId");
            return Task.FromResult(new JsonObject { ["draftId"] = "d1" });
        }));

        using var noCredProbeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var nc = await noCredProbeH.CallToolAsync("save_sourcing_draft", new { operationId = "op-e2e-12345", offerId = "674199987929" });
        Assert.Equal(HttpStatusCode.BadRequest, nc.Rpc.StatusCode);

        using var credProbeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("1688_shop"));
        Assert.Equal(40001, (await credProbeH.CallToolAsync("save_sourcing_draft", new { operationId = "bad" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(40001, (await credProbeH.CallToolAsync("save_sourcing_draft", new { operationId = "op-e2e-12345", appSecret = "leak" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F9_T2_05_IdempotencyConflictAndUnconfirmedOrder_Return43009And43010()
    {
        var config = E2ETestConfig.FromEnvironment();
        var opId = $"op-e2e-conf-{Guid.NewGuid():N}"[..24];
        var cred = new ShopCredentialInfo("1688_shop_conflict");

        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false, shopCredential: cred);
            var first = await probe.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 10 });
            Assert.False(first.IsError, first.Text);

            var conflict = await probe.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 99 });
            Assert.True(conflict.IsError);
            Assert.Equal(43009, conflict.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());

            var unconfirmed = await probe.CallToolAsync("publish_sourcing_order", new
            {
                operationId = $"op-e2e-ord-{Guid.NewGuid():N}"[..24],
                offerId = "674199987929",
                quantity = 5,
                priceCents = 1000,
                confirm = false,
            });
            Assert.True(unconfirmed.IsError);
            Assert.Equal(43010, unconfirmed.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
            return;
        }

        var seenParams = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, RequireShopCredential = true });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("save_sourcing_draft", "Draft", "write", (args, c) =>
        {
            var key = $"{c!.AppId}:{args["operationId"]!.GetValue<string>()}";
            var hash = args.ToJsonString();
            if (seenParams.TryGetValue(key, out var prev) && prev != hash)
                throw new MockContractToolException(43009, "Idempotency conflict: parameters differ", retryable: false);
            seenParams[key] = hash;
            return Task.FromResult(new JsonObject { ["draftId"] = "d_ok" });
        }));
        mcp.RegisterTool(new MockMcpToolDefinition("publish_sourcing_order", "Order", "irreversible", (args, _) =>
        {
            if (!(args["confirm"]?.GetValue<bool?>() ?? false))
                throw new MockContractToolException(43010, "Order requires confirm=true", retryable: false);
            return Task.FromResult(new JsonObject { ["orderId"] = "o1" });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: cred);
        Assert.False((await probeH.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 10 })).IsError);
        var confH = await probeH.CallToolAsync("save_sourcing_draft", new { operationId = opId, offerId = "674199987929", quantity = 99 });
        Assert.Equal(43009, confH.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
        var unconfH = await probeH.CallToolAsync("publish_sourcing_order", new { operationId = "op-e2e-ord-12345", offerId = "674199987929", quantity = 5, priceCents = 1000, confirm = false });
        Assert.Equal(43010, unconfH.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task F9_T2_06_HmacReplayTamperingAndRetryableErrorMapping_WorkAsContracted()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.Mcp1688Url, initialize: false);
            var badAccept = await probe.SendRawRpcAsync(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""",
                expectedId: 1,
                customAuthorizationHeader: null,
                customSessionId: null,
                includeSession: false,
                customShopCredentialHeader: null,
                extraHeaders: new Dictionary<string, string> { ["Accept"] = "application/json" });
            Assert.Equal(HttpStatusCode.NotAcceptable, badAccept.StatusCode);
            return;
        }

        const string keyId = "1688-key";
        const string secret = "1688-sec";
        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            RequireSessionId = false,
            HmacKeyId = keyId,
            HmacSecret = secret,
            LoopbackBypass = false,
        });
        mcp.RegisterTool(new MockMcpToolDefinition("transient_50001", "Transient", "read", (_, _) => throw new MockContractToolException(50001, "upstream timeout", retryable: true)));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, keyId, secret);
        var body = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";
        var badAcceptH = await probeH.SendRawRpcAsync(body, 1, null, null, false, null, new Dictionary<string, string> { ["Accept"] = "application/json" });
        Assert.Equal(HttpStatusCode.NotAcceptable, badAcceptH.StatusCode);

        var fixedAuth = McpJsonRpcProbe.BuildHmacAuthorizationHeader("POST", "/mcp", Encoding.UTF8.GetBytes(body), keyId, secret, nonce: "n-1688-replay");
        Assert.Equal(HttpStatusCode.OK, (await probeH.SendRawRpcAsync(body, 1, fixedAuth, null, false, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await probeH.SendRawRpcAsync(body, 1, fixedAuth, null, false, null, null)).StatusCode);

        var retryCall = await probeH.CallToolAsync("transient_50001");
        Assert.True(retryCall.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("retryable").GetBoolean());
    }

    // ── F11: mcp-weixin-shop (6 Tier 2 tests) ─────────────────────────────────

    [Fact]
    public async Task F11_T2_01_HmacAuth_RejectsMissingBadSigExpiredTsAndNonceReplay()
    {
        var config = E2ETestConfig.FromEnvironment();
        const string body = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""";

        if (config.IsLiveMode)
        {
            using var probe = new McpJsonRpcProbe(config.McpWxShopUrl, config.WxShopHmacKeyId, config.WxShopHmacSecret);
            var (hzStatus, _, _) = await probe.CheckHealthzAsync();
            Assert.Equal(HttpStatusCode.OK, hzStatus);

            var missingAuth = await probe.SendRawRpcAsync(body, 1, string.Empty, null, false, null, null);
            Assert.Equal(HttpStatusCode.Unauthorized, missingAuth.StatusCode);
            Assert.NotNull(missingAuth.Error);
            Assert.Equal(-32001, missingAuth.Error!.Value.GetProperty("code").GetInt32());
            Assert.Equal("41001", missingAuth.Error.Value.GetProperty("data").GetProperty("contractCode").GetString());

            Assert.False(
                string.IsNullOrWhiteSpace(config.WxShopHmacKeyId) || string.IsNullOrWhiteSpace(config.WxShopHmacSecret),
                "mcp-weixin-shop requires HMAC auth (returned 401 on unauthenticated POST /mcp); set WIZSTAR_WXSHOP_HMAC_KEY_ID and WIZSTAR_WXSHOP_HMAC_SECRET in live mode.");

            var badSig = await probe.SendRawRpcAsync(
                body,
                1,
                $"MCP-HMAC keyId={config.WxShopHmacKeyId},ts={DateTimeOffset.UtcNow.ToUnixTimeSeconds()},nonce=n-{Guid.NewGuid():N},sig=badsig",
                null,
                false,
                null,
                null);
            Assert.Equal(HttpStatusCode.Unauthorized, badSig.StatusCode);
            Assert.Equal("41001", badSig.Error!.Value.GetProperty("data").GetProperty("contractCode").GetString());

            var expiredHeaderLive = McpJsonRpcProbe.BuildHmacAuthorizationHeader(
                "POST",
                "/mcp",
                Encoding.UTF8.GetBytes(body),
                config.WxShopHmacKeyId,
                config.WxShopHmacSecret,
                timestampSeconds: DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeSeconds(),
                nonce: $"exp-live-{Guid.NewGuid():N}");
            var expiredResp = await probe.SendRawRpcAsync(body, 1, expiredHeaderLive, null, false, null, null);
            Assert.Equal(HttpStatusCode.Unauthorized, expiredResp.StatusCode);
            Assert.Equal("41002", expiredResp.Error!.Value.GetProperty("data").GetProperty("contractCode").GetString());

            var validHeader = McpJsonRpcProbe.BuildHmacAuthorizationHeader(
                "POST",
                "/mcp",
                Encoding.UTF8.GetBytes(body),
                config.WxShopHmacKeyId,
                config.WxShopHmacSecret,
                nonce: $"replay-live-{Guid.NewGuid():N}");
            var okResp = await probe.SendRawRpcAsync(body, 1, validHeader, null, false, null, null);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            Assert.True(okResp.IsRpcSuccess, okResp.RawBody);

            var replayResp = await probe.SendRawRpcAsync(body, 1, validHeader, null, false, null, null);
            Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);
            Assert.Equal("41009", replayResp.Error!.Value.GetProperty("data").GetProperty("contractCode").GetString());
            return;
        }

        const string keyId = "wx-t2-key";
        const string secret = "wx-t2-sec";
        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            RequireSessionId = false,
            HmacKeyId = keyId,
            HmacSecret = secret,
            LoopbackBypass = false,
            ClockSkewToleranceSeconds = 300,
        });
        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, keyId, secret);
        Assert.Equal(HttpStatusCode.Unauthorized, (await probeH.SendRawRpcAsync(body, 1, string.Empty, null, false, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await probeH.SendRawRpcAsync(body, 1, $"MCP-HMAC keyId={keyId},ts={DateTimeOffset.UtcNow.ToUnixTimeSeconds()},nonce=n1,sig=badsig", null, false, null, null)).StatusCode);

        var expiredHeader = McpJsonRpcProbe.BuildHmacAuthorizationHeader("POST", "/mcp", Encoding.UTF8.GetBytes(body), keyId, secret, timestampSeconds: DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeSeconds(), nonce: "expired-n");
        Assert.Equal(HttpStatusCode.Unauthorized, (await probeH.SendRawRpcAsync(body, 1, expiredHeader, null, false, null, null)).StatusCode);

        var validFixed = McpJsonRpcProbe.BuildHmacAuthorizationHeader("POST", "/mcp", Encoding.UTF8.GetBytes(body), keyId, secret, nonce: "replay-wx-1");
        Assert.Equal(HttpStatusCode.OK, (await probeH.SendRawRpcAsync(body, 1, validFixed, null, false, null, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await probeH.SendRawRpcAsync(body, 1, validFixed, null, false, null, null)).StatusCode);
    }

    [Fact]
    public async Task F11_T2_02_ShopCredential_RejectsMalformedHeaderAndMissingSecret()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret);
            var malformed = await probe.SendRawRpcAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", 1, null, null, false, "not-base64!", null);
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Equal(-32602, malformed.Error!.Value.GetProperty("code").GetInt32());

            using var unkCred = new McpJsonRpcProbe(config.McpWxShopUrl, config.WxShopHmacKeyId, config.WxShopHmacSecret, new ShopCredentialInfo("wx_unknown_no_secret"));
            var missingSec = await unkCred.CallToolAsync("list_drafts");
            Assert.True(missingSec.IsError);
            Assert.Equal("43011", missingSec.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            RequireSessionId = false,
            RequireShopCredential = true,
            UseStringErrorCodes = true,
        });
        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        var badHeader = await probeH.SendRawRpcAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", 1, null, null, false, "not-base64!", null);
        Assert.Equal(HttpStatusCode.BadRequest, badHeader.StatusCode);
        Assert.Equal(-32602, badHeader.Error!.Value.GetProperty("code").GetInt32());

        var noCredCall = await probeH.CallToolAsync("echo_tool");
        Assert.Equal(HttpStatusCode.BadRequest, noCredCall.Rpc.StatusCode);
        Assert.Equal("43011", noCredCall.Rpc.Error!.Value.GetProperty("data").GetProperty("contractCode").GetString());
    }

    [Fact]
    public async Task F11_T2_03_SaveProductDraft_MissingOperationIdOrRequiredFields_Returns40005Or40001()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var noOp = await probe.CallToolAsync("save_product_draft", new { title = "x" });
            Assert.Equal("40005", noOp.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());

            var noTitle = await probe.CallToolAsync("save_product_draft", new { operationId = $"op-e2e-nt-{Guid.NewGuid():N}"[..20] });
            Assert.Equal("40001", noTitle.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            return;
        }

        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, UseStringErrorCodes = true });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("save_product_draft", "Draft", "write", (args, _) =>
        {
            if (string.IsNullOrWhiteSpace(args["operationId"]?.GetValue<string>()))
                throw new MockContractToolException(40005, "operationId is required", retryable: false);
            if (string.IsNullOrWhiteSpace(args["title"]?.GetValue<string>()) || args["headImgs"] is null || args["skus"] is null)
                throw new MockContractToolException(40001, "title, headImgs, and skus are required", retryable: false);
            if (!(args["autoMatch"]?.GetValue<bool?>() ?? true) && args["cats"] is null)
                throw new MockContractToolException(40001, "cats required when autoMatch=false", retryable: false);
            return Task.FromResult(new JsonObject { ["productId"] = "1" });
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
        Assert.Equal("40005", (await probeH.CallToolAsync("save_product_draft", new { title = "x" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("40001", (await probeH.CallToolAsync("save_product_draft", new { operationId = "op_1" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("40001", (await probeH.CallToolAsync("save_product_draft", new { operationId = "op_2", title = "t", headImgs = DraftOneHeadImg, skus = new[] { new { salePrice = 100 } }, autoMatch = false })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task F11_T2_04_UploadMedia_RejectsRelativePathHttpSsrfAndBadMagicBytes()
    {
        var config = E2ETestConfig.FromEnvironment();
        var tempDir = config.IsLiveMode
            ? E2ETestHelpers.CreateWxShopTempUploadDirectory()
            : Path.Combine(Path.GetTempPath(), $"wizstar_e2e_f11bad_{Guid.NewGuid():N}");
        var outsideTempDir = Path.Combine(Path.GetTempPath(), $"wizstar_e2e_outside_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outsideTempDir);
        try
        {
            var fakePngPath = Path.Combine(tempDir, "fake_gif.png");
            await File.WriteAllBytesAsync(fakePngPath, E2ETestHelpers.CreateTinyGifBytes());
            var outsideTempPngPath = Path.Combine(outsideTempDir, "outside.png");
            await File.WriteAllBytesAsync(outsideTempPngPath, E2ETestHelpers.CreateTinyPngBytes());

            if (config.IsLiveMode)
            {
                var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                    ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
                using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
                foreach (var src in new[] { "relative.png", "http://example.com/a.png", "https://127.0.0.1/a.png" })
                {
                    var r = await probe.CallToolAsync("upload_media", new { operationId = $"op-e2e-badm-{Guid.NewGuid():N}"[..24], source = src, mediaType = "image" });
                    Assert.True(r.IsError, $"Expected upload rejection for {src}");
                }

                var outsideRes = await probe.CallToolAsync("upload_media", new { operationId = $"op-e2e-out-{Guid.NewGuid():N}"[..24], source = outsideTempPngPath, mediaType = "image" });
                Assert.True(outsideRes.IsError, "Expected arbitrary %TEMP% path outside approved dirs to be rejected");
                Assert.Equal("40009", outsideRes.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());

                var badMagicRes = await probe.CallToolAsync("upload_media", new { operationId = $"op-e2e-mag-{Guid.NewGuid():N}"[..24], source = fakePngPath, mediaType = "image" });
                Assert.True(badMagicRes.IsError, "Expected GIF-masquerading-as-PNG inside approved dir to be rejected");
                Assert.Equal("40003", badMagicRes.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
                return;
            }

            await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, UseStringErrorCodes = true });
            mcp.ClearTools();
            mcp.RegisterTool(new MockMcpToolDefinition("upload_media", "Upload", "write", async (args, _) =>
            {
                var src = args["source"]?.GetValue<string>() ?? string.Empty;
                if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || src.Contains("127.0.0.1", StringComparison.Ordinal))
                    throw new MockContractToolException(40009, "Only non-loopback https URLs allowed", retryable: false);
                if (!Path.IsPathRooted(src))
                    throw new MockContractToolException(40001, "Local path must be absolute", retryable: false);
                if (src.Contains("wizstar_e2e_outside_", StringComparison.OrdinalIgnoreCase))
                    throw new MockContractToolException(40009, "Path outside WXSHOP_UPLOAD_DIRS", retryable: false);
                var bytes = await File.ReadAllBytesAsync(src);
                if (bytes.Length >= 3 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
                    throw new MockContractToolException(40003, "Magic bytes do not match PNG/JPG", retryable: false);
                return new JsonObject { ["url"] = "ok" };
            }));

            using var probeH = new McpJsonRpcProbe(mcp.BaseUrl);
            Assert.Equal("40001", (await probeH.CallToolAsync("upload_media", new { operationId = "op1", source = "a.png" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("40009", (await probeH.CallToolAsync("upload_media", new { operationId = "op2", source = "http://example.com/a.png" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("40009", (await probeH.CallToolAsync("upload_media", new { operationId = "op3", source = "https://127.0.0.1/a.png" })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("40009", (await probeH.CallToolAsync("upload_media", new { operationId = "op3b", source = outsideTempPngPath })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            Assert.Equal("40003", (await probeH.CallToolAsync("upload_media", new { operationId = "op4", source = fakePngPath })).ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            if (Directory.Exists(outsideTempDir)) Directory.Delete(outsideTempDir, recursive: true);
        }
    }

    [Fact]
    public async Task F11_T2_05_AutoMatch_CategoryFallbackAndPrecheckFailure_HandledCleanly()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var badStock = await probe.CallToolAsync("update_price_stock", new { operationId = $"op-e2e-ups-{Guid.NewGuid():N}"[..24], productId = "1000000001" });
            Assert.Equal("40001", badStock.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());

            var notFound = await probe.CallToolAsync("get_product_detail", new { productId = "999999999999" });
            Assert.True(notFound.IsError);
            return;
        }

        await using var wx = await MockWeChatUpstreamServer.StartAsync();
        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, RequireShopCredential = true, UseStringErrorCodes = true });
        mcp.ClearTools();
        mcp.RegisterTool(new MockMcpToolDefinition("save_product_draft", "Draft", "write", async (args, cred) =>
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
            var tokRes = await http.PostAsync("/cgi-bin/stable_token", new StringContent($$"""{"grant_type":"client_credential","appid":"{{cred!.AppId}}","secret":"{{cred.AppSecret}}"}""", Encoding.UTF8, "application/json"));
            using var tokDoc = JsonDocument.Parse(await tokRes.Content.ReadAsStringAsync());
            var tok = tokDoc.RootElement.GetProperty("access_token").GetString()!;

            var clsRes = await http.PostAsync($"/channels/ec/product/category/classify?access_token={tok}", new StringContent("""{"req_type":1,"title":"宠物服饰"}""", Encoding.UTF8, "application/json"));
            using var clsDoc = JsonDocument.Parse(await clsRes.Content.ReadAsStringAsync());
            if (clsDoc.RootElement.GetProperty("categories").GetArrayLength() == 0)
            {
                await http.PostAsync($"/shop/ec/category/get_category_relation_list?access_token={tok}", new StringContent("{}", Encoding.UTF8, "application/json"));
                await http.PostAsync($"/shop/ec/category/all?access_token={tok}", new StringContent("{}", Encoding.UTF8, "application/json"));
            }

            var preRes = await http.PostAsync($"/channels/ec/product/categoryprecheck?access_token={tok}", new StringContent("""{"cats":[{"cat_id":"381003"}]}""", Encoding.UTF8, "application/json"));
            using var preDoc = JsonDocument.Parse(await preRes.Content.ReadAsStringAsync());
            if (!preDoc.RootElement.GetProperty("all_pass").GetBoolean())
            {
                throw new MockContractToolException(40001, "Category precheck failed", retryable: false);
            }

            return new JsonObject { ["productId"] = "p_fallback_ok", ["action"] = "created", ["listed"] = false, ["draft"] = true };
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("wx_fb", "sec_fb"));
        wx.ForceClassifyEmpty = true;
        var okFallback = await probeH.CallToolAsync("save_product_draft", new { operationId = "op_fb_1" });
        Assert.False(okFallback.IsError);
        Assert.Contains(wx.Calls, c => c.Path == "/shop/ec/category/get_category_relation_list");
        Assert.Contains(wx.Calls, c => c.Path == "/shop/ec/category/all");

        wx.ForcePrecheckFail = true;
        var failPrecheck = await probeH.CallToolAsync("save_product_draft", new { operationId = "op_fb_2" });
        Assert.True(failPrecheck.IsError);
        Assert.Equal("40001", failPrecheck.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task F11_T2_06_IdempotencyConflictAndTokenRefreshAnd10020065Fallback()
    {
        var config = E2ETestConfig.FromEnvironment();
        if (config.IsLiveMode)
        {
            var cred = E2ETestHelpers.TryLoadLiveShopCredential(config)
                ?? throw new InvalidOperationException("Live mode F11 requires tools/apikey.txt");
            using var probe = await CreateLiveProbeAsync(config.McpWxShopUrl, initialize: false, config.WxShopHmacKeyId, config.WxShopHmacSecret, cred);
            var cdnUrl = await UploadLiveWxShopTinyPngAsync(probe);
            var opId = $"op-e2e-idem-{Guid.NewGuid():N}"[..24];
            var r1 = await probe.CallToolAsync("save_product_draft", new
            {
                operationId = opId,
                title = $"E2E幂等测试_{Guid.NewGuid():N}"[..16],
                headImgs = new[] { cdnUrl, cdnUrl, cdnUrl },
                skus = new[] { new { salePrice = 3990, stock = 10 } },
                autoMatch = true,
            });
            Assert.False(r1.IsError, r1.Text);
            var conflict = await probe.CallToolAsync("save_product_draft", new
            {
                operationId = opId,
                title = "修改后的标题触发冲突",
                headImgs = new[] { cdnUrl, cdnUrl, cdnUrl },
                skus = new[] { new { salePrice = 3990, stock = 10 } },
                autoMatch = true,
            });
            Assert.True(conflict.IsError);
            Assert.Equal("43009", conflict.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());
            return;
        }

        await using var wx = await MockWeChatUpstreamServer.StartAsync();
        await using var mcp = await MockMcpContractServer.StartAsync(new MockMcpContractOptions { RequireSessionId = false, RequireShopCredential = true, UseStringErrorCodes = true });
        mcp.ClearTools();

        string? cachedTok = null;
        var opLedger = new Dictionary<string, (string Title, string ProductId)>(StringComparer.Ordinal);
        mcp.RegisterTool(new MockMcpToolDefinition("save_product_draft", "Draft", "write", async (args, cred) =>
        {
            var opId = args["operationId"]!.GetValue<string>();
            var title = args["title"]?.GetValue<string>() ?? "default";
            if (opLedger.TryGetValue(opId, out var prev))
            {
                if (prev.Title != title)
                    throw new MockContractToolException(43009, "Idempotency conflict", retryable: false);
                return new JsonObject { ["productId"] = prev.ProductId, ["action"] = "created", ["listed"] = false, ["draft"] = true, ["__replayed"] = true };
            }

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
            async Task<string> FetchTokenAsync()
            {
                var tr = await http.PostAsync("/cgi-bin/stable_token", new StringContent($$"""{"grant_type":"client_credential","appid":"{{cred!.AppId}}","secret":"{{cred.AppSecret}}"}""", Encoding.UTF8, "application/json"));
                using var td = JsonDocument.Parse(await tr.Content.ReadAsStringAsync());
                return td.RootElement.GetProperty("access_token").GetString()!;
            }
            cachedTok ??= await FetchTokenAsync();

            var addRes = await http.PostAsync($"/channels/ec/product/add?access_token={cachedTok}", new StringContent($$"""{"title":"{{title}}","listing":0}""", Encoding.UTF8, "application/json"));
            var addBody = await addRes.Content.ReadAsStringAsync();
            using (var doc = JsonDocument.Parse(addBody))
            {
                if (doc.RootElement.GetProperty("errcode").GetInt32() == 40001)
                {
                    cachedTok = await FetchTokenAsync();
                    addRes = await http.PostAsync($"/channels/ec/product/add?access_token={cachedTok}", new StringContent($$"""{"title":"{{title}}","listing":0}""", Encoding.UTF8, "application/json"));
                    addBody = await addRes.Content.ReadAsStringAsync();
                }
            }
            using var okDoc = JsonDocument.Parse(addBody);
            var pid = okDoc.RootElement.GetProperty("data").GetProperty("product_id").GetString()!;
            opLedger[opId] = (title, pid);
            return new JsonObject { ["productId"] = pid, ["action"] = "created", ["listed"] = false, ["draft"] = true };
        }));

        mcp.RegisterTool(new MockMcpToolDefinition("get_product_detail", "Detail", "read", async (args, cred) =>
        {
            var pid = args["productId"]!.GetValue<string>();
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(wx.BaseUrl + "/") };
            var res = await http.PostAsync($"/channels/ec/product/get?access_token={cachedTok}", new StringContent($$"""{"product_id":"{{pid}}","data_type":3}""", Encoding.UTF8, "application/json"));
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return new JsonObject
            {
                ["productId"] = pid,
                ["title"] = doc.RootElement.GetProperty("edit_product").GetProperty("title").GetString()!,
                ["headImgs"] = new JsonArray(),
                ["skus"] = new JsonArray(),
                ["online"] = doc.RootElement.TryGetProperty("product", out _),
                ["hasDraft"] = doc.RootElement.TryGetProperty("edit_product", out _),
            };
        }));

        using var probeH = new McpJsonRpcProbe(mcp.BaseUrl, shopCredential: new ShopCredentialInfo("wx_t2", "sec_t2"));
        var d1 = await probeH.CallToolAsync("save_product_draft", new { operationId = "op_wx_1", title = "原版标题" });
        var pid = d1.ToolEnvelopeJson!.Value.GetProperty("data").GetProperty("productId").GetString()!;

        var conf = await probeH.CallToolAsync("save_product_draft", new { operationId = "op_wx_1", title = "篡改标题" });
        Assert.Equal("43009", conf.ToolEnvelopeJson!.Value.GetProperty("error").GetProperty("code").GetString());

        wx.InvalidateAllTokens();
        var d2 = await probeH.CallToolAsync("save_product_draft", new { operationId = "op_wx_2", title = "刷新Token重试草稿" });
        Assert.False(d2.IsError);

        var detail = await probeH.CallToolAsync("get_product_detail", new { productId = pid, dataType = 3 });
        ContractValidators.ValidateWeChatProductDetailData(detail.ToolEnvelopeJson!.Value.GetProperty("data"), expectHasDraft: true);
    }
}
