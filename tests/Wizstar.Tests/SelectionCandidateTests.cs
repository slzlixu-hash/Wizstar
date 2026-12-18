using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SqlSugar;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;
using Wizstar.Mcp;

namespace Wizstar.Tests;

/// <summary>
/// 选品候选池口径单测：标题归一化（两表查重键）与去重规则。
/// 纯内存验证，不依赖 MySQL / MCP 探针。
/// </summary>
public class SelectionCandidateTests
{
    [Theory]
    [InlineData("妙泊仕 家用去油去污（泡沫型）", "妙泊仕家用去油去污泡沫型")]
    [InlineData("ＡＢＣ 连衣裙", "abc连衣裙")]
    [InlineData("某某-品牌_T恤/夏季", "某某品牌t恤夏季")]
    [InlineData("  M187 卫衣  ", "m187卫衣")]
    public void Normalize_RemovesSpacePunctuationAndFullWidth(string raw, string expected)
    {
        Assert.Equal(expected, TitleNormalizer.Normalize(raw));
    }

    [Fact]
    public void Normalize_SameTitleDifferentWriting_YieldsSameKey()
    {
        // 两表查重的核心：不同书写形式归到同一个 norm 键
        var a = TitleNormalizer.Normalize("厨房油污清洁剂【大瓶装】");
        var b = TitleNormalizer.Normalize("厨房油污清洁剂 大瓶装");
        Assert.Equal(a, b);
        Assert.NotEmpty(a);
    }

    [Fact]
    public void Normalize_DifferentProducts_NotMerged()
    {
        // 不做语义合并：清洁剂与洗衣液不应因同属家清而被误并
        var a = TitleNormalizer.Normalize("油污清洁剂");
        var b = TitleNormalizer.Normalize("衣物洗衣液");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Normalize_EmptyAndNull_ReturnEmpty()
    {
        Assert.Equal(string.Empty, TitleNormalizer.Normalize(null));
        Assert.Equal(string.Empty, TitleNormalizer.Normalize("   "));
        Assert.Equal(string.Empty, TitleNormalizer.Normalize("！！！…"));
    }

    [Fact]
    public void SelectionCandidate_StatusDefaults_CanHoldRejectionReason()
    {
        // 候选池可追溯淘汰数据：status=rejected + reject_reason，不删除、不写主表
        var c = new SelectionCandidate
        {
            TaskId = "T-20261125-01",
            ProductId = "12345",
            Title = "测试商品",
            TitleNorm = TitleNormalizer.Normalize("测试商品"),
            Status = "rejected",
            RejectReason = "毛利不足",
            HitCount = 3,
            BestRank = 1,
            RankTypes = "rank_total,rank_search",
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
        };
        Assert.Equal("rejected", c.Status);
        Assert.Equal("毛利不足", c.RejectReason);
        Assert.Equal(2, c.RankTypes.Split(',').Length);
    }

    [Fact]
    public void CandidateIngestRequest_AllowsNullNumericPricesFromLiveCompass()
    {
        const string json = """
            {
              "taskId": "compass_null_price",
              "sourceServer": "mcp-douyin-compass",
              "items": [
                {
                  "productId": "3712345",
                  "title": "宠物秋冬保暖卫衣",
                  "priceMinCents": null,
                  "priceSuggestedCents": null,
                  "priceMaxCents": null,
                  "orders": null,
                  "payRate": null
                }
              ]
            }
            """;
        var req = JsonSerializer.Deserialize<CandidateIngestRequest>(
            json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(req);
        Assert.Single(req!.Items!);
        Assert.Null(req.Items[0].PriceMinCents);
        Assert.Null(req.Items[0].PriceSuggestedCents);
        Assert.Null(req.Items[0].Orders);
    }

    [Fact]
    public async Task T5_08_FetchAsync_ReturnsFailEnvelopeOn502WhenCompassToolFails()
    {
        var cfgPath = Path.Combine(Path.GetTempPath(), $"wizstar-sel-empty-{Guid.NewGuid():N}.json");
        File.WriteAllText(cfgPath, """{"mcpServers":{}}""");
        try
        {
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = cfgPath })
                .Build();
            var catalog = new McpCatalog(cfg, new TestHttpClientFactory(), NullLogger<McpCatalog>.Instance);
            var mcpProvider = new McpToolProvider(catalog, NullLogger<McpToolProvider>.Instance);
            var tool = new CompassNineRankTool(mcpProvider, new TestHttpClientFactory(), cfg, NullLogger<CompassNineRankTool>.Instance);

            var services = new ServiceCollection()
                .AddLogging()
                .Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(opt =>
                {
                    opt.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                })
                .BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };

            var result = await SelectionCandidateEndpoints.FetchAsync(
                new ScoutFetchRequest("TASK-FAIL-1", "20001", "宠物衣服", "7", 1),
                tool,
                http,
                CancellationToken.None);

            await result.ExecuteAsync(http);
            http.Response.Body.Position = 0;
            using var doc = await JsonDocument.ParseAsync(http.Response.Body);

            Assert.Equal(502, http.Response.StatusCode);
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("error").ValueKind);
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetProperty("message").GetString()));
        }
        finally
        {
            try { File.Delete(cfgPath); } catch { }
        }
    }

    [Fact]
    public async Task ListAsync_ReturnsRankFacetsAndExactRankTokenMatches()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-sel-list-{Guid.NewGuid():N}.db");
        try
        {
            using var db = new SqlSugarScope(new ConnectionConfig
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
            db.CodeFirst.InitTables(
                typeof(SelectionCandidate),
                typeof(CandidateSupplierQuote),
                typeof(CandidateMarketPrice));

            var now = DateTime.Now;
            await db.Insertable(new[]
            {
                new SelectionCandidate
                {
                    TaskId = "T1", SourceServer = "mcp-douyin-compass", ProductId = "p1",
                    Title = "罗盘商品A", TitleNorm = "罗盘商品a", RankTypes = "rank_live,rank_author",
                    BestRank = 1, HitCount = 2, Status = "pending", CreatedAt = now, UpdatedAt = now,
                },
                new SelectionCandidate
                {
                    TaskId = "T1", SourceServer = "mcp-douyin-compass", ProductId = "p2",
                    Title = "罗盘商品B", TitleNorm = "罗盘商品b", RankTypes = "rank_live",
                    BestRank = 2, HitCount = 1, Status = "pending", CreatedAt = now, UpdatedAt = now,
                },
                new SelectionCandidate
                {
                    TaskId = "T2", SourceServer = "mcp-douyin-compass:search", ProductId = "s1",
                    Title = "搜词商品1", TitleNorm = "搜词商品1", RankTypes = "search_word:宠物",
                    BestRank = 1, HitCount = 1, Status = "pending", CreatedAt = now, UpdatedAt = now,
                },
                new SelectionCandidate
                {
                    TaskId = "T2", SourceServer = "mcp-douyin-compass:search", ProductId = "s2",
                    Title = "搜词商品2", TitleNorm = "搜词商品2", RankTypes = "search_word:宠物衣服",
                    BestRank = 2, HitCount = 1, Status = "pending", CreatedAt = now, UpdatedAt = now,
                },
                new SelectionCandidate
                {
                    TaskId = "T3", SourceServer = "url_import", ProductId = "u1",
                    Title = "导入商品", TitleNorm = "导入商品", RankTypes = "1688",
                    BestRank = 0, HitCount = 1, Status = "pending", CreatedAt = now, UpdatedAt = now,
                },
            }).ExecuteCommandAsync();

            var services = new ServiceCollection()
                .AddLogging()
                .Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(opt =>
                {
                    opt.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                })
                .BuildServiceProvider();

            async Task<JsonDocument> QueryAsync(string? source = null, string? rank = null)
            {
                var http = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };
                var res = await SelectionCandidateEndpoints.ListAsync(db, http, source: source, rank: rank);
                await res.ExecuteAsync(http);
                http.Response.Body.Position = 0;
                return await JsonDocument.ParseAsync(http.Response.Body);
            }

            // 1. 罗盘商品榜单选中 rank_author 时，rows 仅返回 1 条，但 rankFacets 仍保留 rank_live(2) 与 rank_author(1)
            using (var doc = await QueryAsync(source: "mcp-douyin-compass", rank: "rank_author"))
            {
                var data = doc.RootElement.GetProperty("data");
                Assert.Equal(1, data.GetProperty("rows").GetArrayLength());
                Assert.Equal("p1", data.GetProperty("rows")[0].GetProperty("productId").GetString());

                var facets = data.GetProperty("rankFacets").EnumerateArray()
                    .ToDictionary(e => e.GetProperty("code").GetString()!, e => e.GetProperty("count").GetInt32());
                Assert.Equal(2, facets["rank_live"]);
                Assert.Equal(1, facets["rank_author"]);
                Assert.False(facets.ContainsKey("1688"));
            }

            // 2. 精确 token 匹配：search_word:宠物 不应误匹配 search_word:宠物衣服
            using (var doc = await QueryAsync(source: "mcp-douyin-compass:search", rank: "search_word:宠物"))
            {
                var data = doc.RootElement.GetProperty("data");
                var rows = data.GetProperty("rows");
                Assert.Equal(1, rows.GetArrayLength());
                Assert.Equal("s1", rows[0].GetProperty("productId").GetString());

                var facets = data.GetProperty("rankFacets").EnumerateArray()
                    .ToDictionary(e => e.GetProperty("code").GetString()!, e => e.GetProperty("count").GetInt32());
                Assert.Equal(1, facets["search_word:宠物"]);
                Assert.Equal(1, facets["search_word:宠物衣服"]);
            }

            // 3. url_import 分面仅包含平台标签
            using (var doc = await QueryAsync(source: "url_import"))
            {
                var data = doc.RootElement.GetProperty("data");
                var facets = data.GetProperty("rankFacets").EnumerateArray().ToList();
                Assert.Single(facets);
                Assert.Equal("1688", facets[0].GetProperty("code").GetString());
            }
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { }
            }
        }
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
