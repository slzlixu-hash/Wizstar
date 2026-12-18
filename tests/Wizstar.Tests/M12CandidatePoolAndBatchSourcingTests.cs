using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SqlSugar;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Services;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Tests;

public class M12CandidatePoolAndBatchSourcingTests : IDisposable
{
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { }
            }
        }
        GC.SuppressFinalize(this);
    }

    private SqlSugarScope CreateTempSqliteDb()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-m12-{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var db = new SqlSugarScope(new ConnectionConfig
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
            typeof(CandidateMarketPrice),
            typeof(SkuProject));

        return db;
    }

    private static SelectionCandidate MakeCandidate(
        string taskId,
        string productId,
        string title,
        string status = "pending",
        int bestRank = 1,
        int priceSuggestedCents = 6000,
        long orders = 100,
        string? rankTypes = "rank_total,rank_card",
        string? imageUrl = null)
    {
        var now = DateTime.Now;
        return new SelectionCandidate
        {
            TaskId = taskId,
            SourceServer = "mcp-douyin-compass",
            ProductId = productId,
            Title = title,
            TitleNorm = TitleNormalizer.Normalize(title),
            ImageUrl = imageUrl,
            PriceMinCents = priceSuggestedCents - 500,
            PriceSuggestedCents = priceSuggestedCents,
            PriceMaxCents = priceSuggestedCents + 500,
            RankTypes = rankTypes,
            BestRank = bestRank,
            HitCount = 2,
            MetricsJson = "{}",
            PayAmountCents = orders * priceSuggestedCents,
            Clicks = orders * 10,
            Orders = orders,
            PayRate = 0.1,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static long InsertCandidate(SqlSugarScope db, SelectionCandidate candidate)
    {
        candidate.Id = db.Insertable(candidate).ExecuteReturnBigIdentity();
        return candidate.Id;
    }

    private static long InsertQuote(
        SqlSugarScope db,
        long candidateId,
        string offerId,
        int unitPriceCents,
        int shippingFeeCents = 0,
        bool isSelected = false,
        string providerCode = "1688")
    {
        var now = DateTime.Now;
        var quote = new CandidateSupplierQuote
        {
            CandidateId = candidateId,
            ProviderCode = providerCode,
            SupplierName = "义乌测试厂",
            OfferId = offerId,
            OfferUrl = $"https://detail.1688.com/offer/{offerId}.html",
            Title = $"货源-{offerId}",
            UnitPriceCents = unitPriceCents,
            ShippingFeeCents = shippingFeeCents,
            Moq = 1,
            MatchType = "exact",
            IsSelected = isSelected,
            CreatedAt = now,
            UpdatedAt = now,
        };
        quote.Id = db.Insertable(quote).ExecuteReturnBigIdentity();
        return quote.Id;
    }

    private static void InsertMarketPrice(SqlSugarScope db, long candidateId, int salePriceCents, string platform = "douyin")
    {
        var now = DateTime.Now;
        db.Insertable(new CandidateMarketPrice
        {
            CandidateId = candidateId,
            PlatformCode = platform,
            SalePriceCents = salePriceCents,
            OriginalPriceCents = salePriceCents,
            SourceType = "manual",
            CapturedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommand();
    }

    /* ------------------------------------------------------------------ */
    /* F4: CandidatePoolToolProvider Tests                                */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task QueryCandidates_FiltersSortsPaginatesAndFormatsCorrectly()
    {
        using var db = CreateTempSqliteDb();
        var id1 = InsertCandidate(db, MakeCandidate("T-1", "P-1", "宠物防水雨衣|可折叠\n款\t加厚" + new string('A', 40) + "\U0001F436", "shortlisted", 2, 6400, 320, "rank_total,rank_search"));
        var id2 = InsertCandidate(db, MakeCandidate("T-1", "P-2", "宠物保暖卫衣秋冬款", "pending", 1, 5000, 150, "rank_card"));
        var id3 = InsertCandidate(db, MakeCandidate("T-2", "P-3", "猫咪自动喂食器", "rejected", 5, 12000, 50, "rank_live"));

        // id1: 成本 1800+200 + 履约350 + 6400*(0.05+0.08+0.12)=1600 -> 总成本 3950, 毛利 2450/6400 = 0.3828 >= 0.35
        InsertQuote(db, id1, "offer-101", 1800, 200, isSelected: true);
        InsertMarketPrice(db, id1, 5900, "douyin");
        InsertMarketPrice(db, id1, 6900, "taobao");

        // id2: 成本 3500+300 + 履约350 + 5000*0.25=1250 -> 总成本 5400, 毛利 -400/5000 = -0.08 < 0.35
        InsertQuote(db, id2, "offer-201", 3500, 300, isSelected: true);

        var provider = new CandidatePoolToolProvider(db, LoggerFactoryHolder.Create<CandidatePoolToolProvider>());
        Assert.Equal("api", provider.Kind);
        Assert.Equal(RiskLevels.Read, provider.Descriptor.DeclaredRisk);
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(provider.Descriptor));

        // 1) 按 taskId + minMarginRate + aiReviewStatus（null 视为 pending）查询 Markdown
        using var args1 = JsonDocument.Parse("""
        {
          "taskId": "T-1",
          "minMarginRate": 0.35,
          "aiReviewStatus": "pending",
          "format": "markdown"
        }
        """);
        var env1 = await provider.RunAsync(args1.RootElement, CancellationToken.None);
        Assert.True(env1.Success);
        var d1 = env1.Data!.Value;
        Assert.Equal(1, d1.GetProperty("totalMatched").GetInt32());
        Assert.False(d1.GetProperty("hasMore").GetBoolean());
        Assert.Equal("markdown", d1.GetProperty("format").GetString());

        var summary1 = d1.GetProperty("summary");
        Assert.Equal(1, summary1.GetProperty("withSupplierCount").GetInt32());
        Assert.Equal(1, summary1.GetProperty("meetsMarginCount").GetInt32());
        Assert.True(summary1.GetProperty("aiReviewStatusSupported").GetBoolean());
        Assert.False(summary1.TryGetProperty("aiReviewStatusNote", out _));

        var mdTable = d1.GetProperty("table").GetString()!;
        Assert.Contains("| Id | TaskId | Title | Status | BestRank | RetailCents | CostCents | MarginRate | MeetsTarget | Orders |", mdTable);
        Assert.Contains("\\|", mdTable); // 管道符已转义
        Assert.DoesNotContain("\n款", mdTable); // 换行符已被清洗
        Assert.Contains("0.3828", mdTable);
        Assert.Contains("true", mdTable);
        // 确认未产生孤立高代理项
        foreach (var ch in mdTable)
        {
            Assert.False(char.IsHighSurrogate(ch) && mdTable.IndexOf(ch) == mdTable.Length - 1);
        }
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(mdTable) > 0);

        // 2) hasSupplier=false 只命中 id3
        using var args2 = JsonDocument.Parse("""{"hasSupplier": false, "format": "tsv"}""");
        var env2 = await provider.RunAsync(args2.RootElement, CancellationToken.None);
        Assert.True(env2.Success);
        var d2 = env2.Data!.Value;
        Assert.Equal(1, d2.GetProperty("totalMatched").GetInt32());
        Assert.Equal("tsv", d2.GetProperty("format").GetString());
        var tsv = d2.GetProperty("table").GetString()!;
        Assert.Contains("Id\tTaskId\tTitle\tStatus\tBestRank\tRetailCents\tCostCents\tMarginRate\tMeetsTarget\tOrders", tsv);
        Assert.Contains(id3.ToString(CultureInfo.InvariantCulture), tsv);

        // 3) JSON 分页与 rankType/keyword/sortBy=margin desc
        using var args3 = JsonDocument.Parse("""
        {
          "taskId": "T-1",
          "sortBy": "margin",
          "sortDir": "desc",
          "offset": 0,
          "limit": 1,
          "format": "json"
        }
        """);
        var env3 = await provider.RunAsync(args3.RootElement, CancellationToken.None);
        Assert.True(env3.Success);
        var d3 = env3.Data!.Value;
        Assert.Equal(2, d3.GetProperty("totalMatched").GetInt32());
        Assert.True(d3.GetProperty("hasMore").GetBoolean());
        var items = d3.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.Equal(id1, items[0].GetProperty("id").GetInt64());
        Assert.Equal(0.3828, items[0].GetProperty("marginRate").GetDouble(), 4);

        // 4) rankType 子串 & priceMinCents/priceMaxCents
        using var args4 = JsonDocument.Parse("""
        {
          "rankType": "rank_search",
          "priceMinCents": 6000,
          "priceMaxCents": 7000,
          "keyword": "P-1",
          "format": "json"
        }
        """);
        var env4 = await provider.RunAsync(args4.RootElement, CancellationToken.None);
        Assert.True(env4.Success);
        Assert.Equal(1, env4.Data!.Value.GetProperty("totalMatched").GetInt32());
    }

    /* ------------------------------------------------------------------ */
    /* F5: BatchSourcingService / SourcingToolProvider / Endpoint Tests   */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task BatchSourcing_ReusesExisting_Deduplicates_PreservesSelected_AndFallsBackFromImageToKeyword()
    {
        using var db = CreateTempSqliteDb();

        // c1: 已有人工主选报价 (IsSelected=true, 2500分)，非强制刷新时应直接复用，强制刷新时保留 IsSelected
        var c1 = InsertCandidate(db, MakeCandidate("T-B1", "PB-1", "宠物透气牵引绳", "pending", 1, 6500, 200, imageUrl: "https://img.example.com/c1.jpg"));
        InsertQuote(db, c1, "1001", unitPriceCents: 2500, shippingFeeCents: 0, isSelected: true);

        // c2: 无报价、有图，但 search_by_image 返回空 -> 自动回退到 search_products；结果含重复 offerId 及超长 RawJson (>4000)
        var c2 = InsertCandidate(db, MakeCandidate("T-B1", "PB-2", "【爆款】宠物自动伸缩牵引绳（加长版）", "pending", 2, 6400, 180, imageUrl: "https://img.example.com/c2.jpg"));
        InsertMarketPrice(db, c2, 5900, "douyin");
        InsertMarketPrice(db, c2, 6900, "taobao");

        // c3: 无报价、无图 -> 直接走 search_products
        var c3 = InsertCandidate(db, MakeCandidate("T-B1", "PB-3", "狗狗磨牙洁齿骨", "pending", 3, 4000, 90, imageUrl: null));

        var fake1688 = new Fake1688Provider((toolName, args) =>
        {
            if (toolName == "search_by_image")
            {
                var img = args.GetProperty("image").GetString();
                if (img!.Contains("c1.jpg", StringComparison.Ordinal))
                {
                    // 强刷时返回更便宜的 1002 (10元) 和已有 1001 (22元)
                    return OkEnvelope(new
                    {
                        offers = new[]
                        {
                            new { offerId = "1002", title = "超低价牵引绳", url = "https://detail.1688.com/offer/1002.html", price = new { min = 10.0, max = 12.0 }, moq = 0, shippingFeeCents = -5, supplier = new { name = "低价厂" } },
                            new { offerId = "1001", title = "更新后牵引绳", url = "https://detail.1688.com/offer/1001.html", price = new { min = 22.0, max = 24.0 }, moq = 3, shippingFeeCents = 100, supplier = new { name = "原厂" } },
                        }
                    });
                }
                // c2 图片搜索返回 0 条，触发关键词兜底
                return OkEnvelope(new { offers = Array.Empty<object>() });
            }

            // search_products
            var q = args.GetProperty("query").GetString() ?? "";
            if (q.Contains("牵引绳", StringComparison.Ordinal))
            {
                var longNote = new string('X', 4500);
                return OkEnvelope(new
                {
                    offers = new[]
                    {
                        // 最便宜有效报价：18.00 + 2.00 运费 = 2000 分
                        new { offerId = "2001", title = "宠物伸缩牵引绳同款", url = "https://detail.1688.com/offer/2001.html", price = new { min = 18.0, max = 20.0 }, moq = 2, shippingFeeCents = 200, supplier = new { name = "优质宠物厂" }, extraPad = longNote },
                        // 同批重复 offerId 2001 应被去重
                        new { offerId = "2001", title = "重复项", url = "https://detail.1688.com/offer/2001.html", price = new { min = 19.0, max = 21.0 }, moq = 2, shippingFeeCents = 200, supplier = new { name = "优质宠物厂" }, extraPad = "dup" },
                        // 次选报价
                        new { offerId = "2002", title = "备选牵引绳", url = "https://detail.1688.com/offer/2002.html", price = new { min = 24.0, max = 26.0 }, moq = 1, shippingFeeCents = 0, supplier = new { name = "备选厂" }, extraPad = "ok" },
                    }
                });
            }

            return OkEnvelope(new
            {
                offers = new[]
                {
                    new { offerId = "3001", title = "磨牙洁齿骨批发", url = "https://detail.1688.com/offer/3001.html", price = new { min = 12.0, max = 14.0 }, moq = 5, shippingFeeCents = 0, supplier = new { name = "零食厂" } },
                }
            });
        });

        var svc = new BatchSourcingService(db, fake1688, LoggerFactoryHolder.Create<BatchSourcingService>());
        var toolProvider = new SourcingToolProvider(svc);
        Assert.Equal("api", toolProvider.Kind);
        Assert.Equal(RiskLevels.Write, toolProvider.Descriptor.DeclaredRisk);
        Assert.Equal(RiskLevels.Write, RiskClassifier.Classify(toolProvider.Descriptor));

        // 第一次调用（不传 forceRefresh，onlyWithoutSupplier=false，传入指定 candidateIds）：c1 应复用，c2 走以图失败->关键词兜底，c3 走关键词
        using var args1 = JsonDocument.Parse($$"""
        {
          "candidateIds": [{{c1}}, {{c2}}, {{c3}}],
          "mode": "auto",
          "format": "markdown"
        }
        """);
        var env1 = await toolProvider.RunAsync(args1.RootElement, CancellationToken.None);
        Assert.True(env1.Success);
        var data1 = env1.Data!.Value;
        var summary1 = data1.GetProperty("summary");
        Assert.Equal(3, summary1.GetProperty("totalProcessed").GetInt32());
        Assert.Equal(1, summary1.GetProperty("reusedExisting").GetInt32());
        Assert.Equal(2, summary1.GetProperty("sourcedFrom1688").GetInt32());
        Assert.Equal(0, summary1.GetProperty("failedCount").GetInt32());

        var md = data1.GetProperty("table").GetString()!;
        Assert.Contains("| CandidateId | Title | BestOfferId | CostCents | RetailCents | GrossMarginRate | MeetsTarget |", md);
        Assert.Contains("2001", md);
        Assert.Contains("3001", md);

        // 验证 c2 落库去重、RawJson <= 4000、默认选中最便宜 2001
        var c2Quotes = db.Queryable<CandidateSupplierQuote>().Where(q => q.CandidateId == c2).ToList();
        Assert.Equal(2, c2Quotes.Count); // 2001 与 2002，重复的 2001 已被去重
        var c2Selected = Assert.Single(c2Quotes, q => q.IsSelected);
        Assert.Equal("2001", c2Selected.OfferId);
        Assert.All(c2Quotes, q => Assert.True((q.RawJson?.Length ?? 0) <= 4000));
        Assert.All(c2Quotes, q => Assert.True(q.Moq >= 1 && q.ShippingFeeCents >= 0));

        // 第二次调用：针对 c1 开启 forceRefresh=true -> 应保留人工主选 1001，不因新低价 1002 而篡改 IsSelected
        using var args2 = JsonDocument.Parse($$"""
        {
          "candidateIds": [{{c1}}],
          "forceRefresh": true,
          "format": "json"
        }
        """);
        var env2 = await toolProvider.RunAsync(args2.RootElement, CancellationToken.None);
        Assert.True(env2.Success);
        var c1Quotes = db.Queryable<CandidateSupplierQuote>().Where(q => q.CandidateId == c1).ToList();
        Assert.Equal(2, c1Quotes.Count); // 1001 (更新而非重复插入) + 1002 (新增)
        var c1Selected = Assert.Single(c1Quotes, q => q.IsSelected);
        Assert.Equal("1001", c1Selected.OfferId);
        Assert.Equal(2200, c1Selected.UnitPriceCents); // forceRefresh 刷新了价格但保留了人工 IsSelected
        var quote1002 = Assert.Single(c1Quotes, q => q.OfferId == "1002");
        Assert.False(quote1002.IsSelected);
        Assert.Equal(1, quote1002.Moq); // 默认 >= 1
        Assert.Equal(0, quote1002.ShippingFeeCents); // 默认 >= 0
    }

    [Fact]
    public async Task BatchSourcing_HandlesTextWrappedErrors_PartialFailures_AndBoundedConcurrency()
    {
        using var db = CreateTempSqliteDb();
        var ids = new List<long>();
        for (var i = 1; i <= 6; i++)
        {
            var img = i == 2 ? "https://img.example.com/fail-text.jpg" : $"https://img.example.com/item-{i}.jpg";
            ids.Add(InsertCandidate(db, MakeCandidate("T-CONC", $"PC-{i}", $"测试宠物用品_{i}", "pending", i, 6000, 100, imageUrl: img)));
        }

        var fake1688 = new Fake1688Provider(
            (toolName, args) =>
            {
                if (toolName == "search_by_image")
                {
                    var img = args.GetProperty("image").GetString() ?? "";
                    if (img.Contains("fail-text", StringComparison.Ordinal))
                    {
                        // 模拟 McpToolProvider.ParseData 把失败 JSON 包在 { "text": "..." }
                        var wrapped = JsonSerializer.SerializeToElement(new
                        {
                            text = """{"success":false,"error":{"code":"RATE_LIMITED","message":"1688 触发滑块风控"}}"""
                        });
                        return new ToolEnvelope(true, wrapped, new ToolUsageInfo("call", 1), null, null, "t", false);
                    }
                    return OkEnvelope(new
                    {
                        offers = new[]
                        {
                            new { offerId = "OK-" + img[^5..^4], title = "正常货源", url = "https://detail.1688.com/offer/1.html", price = new { min = 15.0 }, moq = 1 }
                        }
                    });
                }

                // 关键词兜底对第 2 个也返回 !env.Success 模拟部分失败
                var q = args.GetProperty("query").GetString() ?? "";
                if (q.Contains("_2", StringComparison.Ordinal) || q.Contains(" 2", StringComparison.Ordinal))
                {
                    return new ToolEnvelope(false, null, new ToolUsageInfo("call", 1),
                        new ToolErrorInfo(ErrorCodes.NetworkError, "关键词搜索超时", true), null, "t", false);
                }
                return OkEnvelope(new { offers = Array.Empty<object>() });
            },
            simulatedDelayMs: 30);

        var svc = new BatchSourcingService(db, fake1688, LoggerFactoryHolder.Create<BatchSourcingService>());

        var result = await svc.ExecuteAsync(new BatchSourcingRequest
        {
            TaskId = "T-CONC",
            Mode = "auto",
            Concurrency = 2,
            Limit = 10,
            Format = "tsv",
        }, "trace-conc", CancellationToken.None);

        Assert.Equal(6, result.TotalProcessed);
        Assert.Equal(5, result.SourcedFrom1688);
        Assert.Equal(1, result.FailedCount);
        Assert.Single(result.Errors);
        Assert.Contains("滑块风控", result.Errors[0].Message);
        Assert.Contains("超时", result.Errors[0].Message);

        // 验证并发数严格不超过 concurrency=2
        Assert.InRange(fake1688.MaxConcurrentCalls, 1, 2);

        // 验证 TSV 格式表头与列数
        var lines = result.Table.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(7, lines.Length); // 1 header + 6 rows
        Assert.Equal("CandidateId\tTitle\tBestOfferId\tCostCents\tRetailCents\tGrossMarginRate\tMeetsTarget", lines[0].TrimEnd('\r'));
    }

    [Fact]
    public async Task BatchSourceEndpoint_ValidatesAndReturnsApiEnvelope()
    {
        using var db = CreateTempSqliteDb();
        var cid = InsertCandidate(db, MakeCandidate("T-HTTP", "PH-1", "宠物窝四季通用", "pending", 1, 8000, 50));

        var fake1688 = new Fake1688Provider((_, _) => OkEnvelope(new
        {
            offers = new[]
            {
                new { offerId = "8801", title = "四季宠物窝源头厂", url = "https://detail.1688.com/offer/8801.html", price = new { min = 20.0 }, moq = 1, shippingFeeCents = 200 }
            }
        }));
        var svc = new BatchSourcingService(db, fake1688, LoggerFactoryHolder.Create<BatchSourcingService>());

        var httpOk = new DefaultHttpContext { TraceIdentifier = "tr-http-ok" };
        var resOk = await SourcingWorkbenchEndpoints.BatchSourceAsync(
            new BatchSourcingRequest { CandidateIds = [cid], TargetMarginRate = 0.30, Format = "json" },
            svc,
            httpOk,
            CancellationToken.None);

        var okResult = Assert.IsAssignableFrom<IValueHttpResult>(resOk);
        var envelope = Assert.IsType<ApiEnvelope<object>>(okResult.Value);
        Assert.True(envelope.Success);
        Assert.Equal("tr-http-ok", envelope.TraceId);

        var json = JsonSerializer.SerializeToElement(envelope.Data, ToolEnvelope.WireOptions);
        Assert.Equal("json", json.GetProperty("format").GetString());
        Assert.Equal(1, json.GetProperty("summary").GetProperty("sourcedFrom1688").GetInt32());
        var item = json.GetProperty("items")[0];
        Assert.Equal("8801", item.GetProperty("bestOfferId").GetString());
        Assert.True(item.GetProperty("meetsTarget").GetBoolean());

        // 校验非法参数返回 400 + ValidationError
        var httpBad = new DefaultHttpContext { TraceIdentifier = "tr-http-bad" };
        var resBad = await SourcingWorkbenchEndpoints.BatchSourceAsync(
            new BatchSourcingRequest { Mode = "invalid_mode" },
            svc,
            httpBad,
            CancellationToken.None);

        var statusResult = Assert.IsAssignableFrom<IStatusCodeHttpResult>(resBad);
        Assert.Equal(StatusCodes.Status400BadRequest, statusResult.StatusCode);
    }

    [Fact]
    public async Task BatchSourcing_DeduplicatesIdenticalKeywordsWithinBatch()
    {
        using var db = CreateTempSqliteDb();
        var ids = Enumerable.Range(1, 3)
            .Select(i => InsertCandidate(db, MakeCandidate("T-DEDUP", $"PD-{i}", "【爆款】宠物保暖加绒卫衣", "pending", i, 5900, 100)))
            .ToList();

        var searchCount = 0;
        var fake1688 = new Fake1688Provider((toolName, _) =>
        {
            if (toolName == "search_products")
            {
                Interlocked.Increment(ref searchCount);
            }
            return OkEnvelope(new
            {
                offers = new[]
                {
                    new { offerId = "8801", title = "宠物保暖加绒卫衣厂家", url = "https://detail.1688.com/offer/8801.html", price = new { min = 18.0 }, moq = 1 }
                }
            });
        }, simulatedDelayMs: 10);

        var svc = new BatchSourcingService(db, fake1688, LoggerFactoryHolder.Create<BatchSourcingService>());
        var result = await svc.ExecuteAsync(new BatchSourcingRequest
        {
            CandidateIds = ids,
            Mode = "keyword",
            Concurrency = 2,
            Format = "json",
        }, "trace-dedup", CancellationToken.None);

        Assert.Equal(3, result.TotalProcessed);
        Assert.Equal(3, result.SourcedFrom1688);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(1, Volatile.Read(ref searchCount));
        Assert.Equal(1, result.McpCallCount);
        foreach (var id in ids)
        {
            Assert.Single(db.Queryable<CandidateSupplierQuote>().Where(q => q.CandidateId == id).ToList());
        }
    }

    [Fact]
    public void SanitizeSearchKeyword_StripsSyntheticHexSuffixes_WhileKeepingShortNumericSuffix()
    {
        Assert.Equal("宠物毛衣", BatchSourcingService.SanitizeSearchKeyword("宠物毛衣_001_7f0e7ce62ba34a3"));
        Assert.Equal("宠物毛衣", BatchSourcingService.SanitizeSearchKeyword("宠物毛衣_deadbeef"));
        Assert.Equal("宠物衣服", BatchSourcingService.SanitizeSearchKeyword("宠物衣服_abcdef"));
        Assert.Equal("宠物加绒卫衣", BatchSourcingService.SanitizeSearchKeyword("【t3_p06_1】宠物加绒卫衣"));
        Assert.Equal("宠物衣服", BatchSourcingService.SanitizeSearchKeyword("【促销【满减】】宠物衣服"));
        Assert.Equal("宠物衣服", BatchSourcingService.SanitizeSearchKeyword("【促销【满减【8折】】】宠物衣服"));
        Assert.Equal("测试宠物用品 2", BatchSourcingService.SanitizeSearchKeyword("测试宠物用品_2"));
        Assert.Equal("宠物衣服 202501", BatchSourcingService.SanitizeSearchKeyword("宠物衣服_202501"));
        Assert.Equal("宠物衣服 123456", BatchSourcingService.SanitizeSearchKeyword("宠物衣服_123456"));
        // T5-15: 5+ level nested promo brackets must strip cleanly without leaking outer promo text
        Assert.Equal("宠物玩具", BatchSourcingService.SanitizeSearchKeyword("【限时特惠【a【b【c【d】】】】】宠物玩具"));
        Assert.Equal("宠物玩具", BatchSourcingService.SanitizeSearchKeyword("【外层【5层【4层【3层【2层【1层】】】】】】宠物玩具"));
    }

    [Fact]
    public async Task BatchSourcing_InnerTaskCanceledException_WithNonCancelledBatchToken_FailsOnlyAffectedCandidate()
    {
        using var db = CreateTempSqliteDb();
        var cFail = InsertCandidate(db, MakeCandidate("T-TCE", "PT-1", "超时商品款", "pending", 1, 6000, 100));
        var cOk = InsertCandidate(db, MakeCandidate("T-TCE", "PT-2", "正常商品款", "pending", 2, 6000, 100));

        var fake1688 = new Fake1688Provider((_, args) =>
        {
            var q = args.GetProperty("query").GetString() ?? "";
            if (q.Contains("超时", StringComparison.Ordinal))
            {
                throw new TaskCanceledException("Simulated HttpClient 100s timeout (not batch ct!)");
            }
            return OkEnvelope(new
            {
                offers = new[]
                {
                    new { offerId = "OK-TCE-1", title = "正常货源", url = "https://detail.1688.com/offer/1.html", price = new { min = 18.0 }, moq = 1 }
                }
            });
        });

        var svc = new BatchSourcingService(db, fake1688, LoggerFactoryHolder.Create<BatchSourcingService>());
        var res = await svc.ExecuteAsync(new BatchSourcingRequest
        {
            CandidateIds = [cFail, cOk],
            Mode = "keyword",
            Concurrency = 1,
            Format = "json",
        }, "trace-tce", CancellationToken.None);

        Assert.Equal(2, res.TotalProcessed);
        Assert.Equal(1, res.SourcedFrom1688);
        Assert.Equal(1, res.FailedCount);
        var failedItem = Assert.Single(res.Items, i => i.CandidateId == cFail);
        Assert.Equal("failed", failedItem.SourceAction);
        Assert.Contains("Simulated HttpClient 100s timeout", failedItem.Error);
        var okItem = Assert.Single(res.Items, i => i.CandidateId == cOk);
        Assert.Equal("sourced", okItem.SourceAction);
        Assert.Equal("OK-TCE-1", okItem.BestOfferId);

        // RunToolAsync path with CancellationToken.None also does not throw unhandled
        var toolProvider = new SourcingToolProvider(svc);
        using var argsDoc = JsonDocument.Parse($$"""{"candidateIds":[{{cFail}}],"mode":"keyword","format":"json"}""");
        var env = await toolProvider.RunAsync(argsDoc.RootElement, CancellationToken.None);
        Assert.True(env.Success);
        Assert.Equal(1, env.Data!.Value.GetProperty("summary").GetProperty("failedCount").GetInt32());

        // Caller cancellation token cancelled -> must still propagate OperationCanceledException
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            svc.ExecuteAsync(new BatchSourcingRequest { CandidateIds = [cOk], Mode = "keyword" }, "trace-cancel", cts.Token));
    }

    [Fact]
    public async Task BatchSourcing_RespectsOnlyWithoutSupplier_AndImageModeValidation_AndQueryJsonSpillsAtItemsArray()
    {
        using var db = CreateTempSqliteDb();
        var cWithQuote = InsertCandidate(db, MakeCandidate("T-FLT", "PF-1", "已有货源商品", "pending", 1, 5000, 10));
        InsertQuote(db, cWithQuote, "exist-1", 1500, isSelected: true);
        var cWithoutQuote = InsertCandidate(db, MakeCandidate("T-FLT", "PF-2", "无图无货源商品", "pending", 2, 5000, 20, imageUrl: null));

        var fake1688 = new Fake1688Provider((_, _) => OkEnvelope(new { offers = Array.Empty<object>() }));
        var svc = new BatchSourcingService(db, fake1688, LoggerFactoryHolder.Create<BatchSourcingService>());

        // onlyWithoutSupplier=true + mode="image"：只命中 cWithoutQuote，且因缺少图片 URL 优雅报错
        var res = await svc.ExecuteAsync(new BatchSourcingRequest
        {
            TaskId = "T-FLT",
            OnlyWithoutSupplier = true,
            Mode = "image",
            Format = "json",
        }, "trace-flt", CancellationToken.None);

        Assert.Equal(1, res.TotalProcessed);
        Assert.Equal(1, res.FailedCount);
        Assert.Equal(0, res.ReusedExisting);
        Assert.Single(res.Items);
        Assert.Equal(cWithoutQuote, res.Items[0].CandidateId);
        Assert.Contains("图片", res.Items[0].Error);

        // 验证 CandidatePoolToolProvider 的 format="json" (items[]) 可被 WizstarToolFunction + ResultSpillStore 在数组边界切分溢写
        for (var i = 3; i <= 15; i++)
        {
            InsertCandidate(db, MakeCandidate("T-FLT", $"PF-{i}", $"长标题候选商品_{i:D2}_加厚保暖防风款", "pending", i, 5000 + i * 100, i * 10));
        }

        using var spillStore = new ResultSpillStore();
        var poolProvider = new CandidatePoolToolProvider(db, LoggerFactoryHolder.Create<CandidatePoolToolProvider>());
        var toolFn = new WizstarToolFunction(
            ToolRegistry.ModelFunctionName(poolProvider.Descriptor.ServerId, poolProvider.Descriptor.Name),
            poolProvider.Descriptor.Description,
            poolProvider.Descriptor.InputSchemaJson,
            async (args, ct) => (await poolProvider.RunAsync(args, ct).ConfigureAwait(false)).ToJson(),
            maxResultChars: 1200,
            spillStore: spillStore);
        var rawObj = await toolFn.InvokeAsync(
            new Microsoft.Extensions.AI.AIFunctionArguments(new Dictionary<string, object?>
            {
                ["taskId"] = "T-FLT",
                ["format"] = "json",
                ["limit"] = 50,
            }),
            CancellationToken.None);
        var rawJson = rawObj!.ToString()!;

        using var spillDoc = JsonDocument.Parse(rawJson);
        Assert.True(spillDoc.RootElement.TryGetProperty("resultRef", out var refProp));
        Assert.StartsWith("res_", refProp.GetString(), StringComparison.Ordinal);
        Assert.Equal(15, spillDoc.RootElement.GetProperty("totalItems").GetInt32());
        Assert.True(spillDoc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
    }

    /* ------------------------------------------------------------------ */
    /* Agents / Skills / Policy Resolution Tests                          */
    /* ------------------------------------------------------------------ */

    [Fact]
    public void RepoAgentsYaml_PolicyStore_AndSkillsYaml_AuthorizeM12Tools()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var agentsYaml = Path.Combine(repoRoot, "src", "Wizstar.Api", "config", "agents.yaml");
        var skillsDir = Path.Combine(repoRoot, "skills");
        var policyPath = Path.Combine(repoRoot, "src", "Wizstar.Api", "config", "agent-mcp-policies.json");

        using var db = CreateTempSqliteDb();
        var poolTool = new CandidatePoolToolProvider(db, LoggerFactoryHolder.Create<CandidatePoolToolProvider>());
        var sourcingService = new BatchSourcingService(
            db,
            new Fake1688Provider((_, _) => OkEnvelope(new { offers = Array.Empty<object>() })),
            LoggerFactoryHolder.Create<BatchSourcingService>());
        var sourcingTool = new SourcingToolProvider(sourcingService);

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var mcpPolicy = new AgentMcpPolicyStore(policyPath, loggerFactory.CreateLogger<AgentMcpPolicyStore>());
        var registry = new ToolRegistry([poolTool, sourcingTool], loggerFactory.CreateLogger<ToolRegistry>());

        foreach (var agentKey in new[] { "scout", "sourcing", "analyst", "commander" })
        {
            var profile = catalog.Find(agentKey);
            Assert.NotNull(profile);
            var tools = registry.ResolveForAgent(profile!)
                .Where(t => !mcpPolicy.HasAgentPolicy(profile.Key)
                    || mcpPolicy.Allows(profile.Key, t.Descriptor.ServerId, t.Descriptor.Name))
                .ToList();

            Assert.Contains(tools, t =>
                t.Descriptor.ServerId == CandidatePoolToolProvider.ApiServerId
                && t.Descriptor.Name == CandidatePoolToolProvider.ToolName);
            Assert.Contains(tools, t =>
                t.Descriptor.ServerId == SourcingToolProvider.ApiServerId
                && t.Descriptor.Name == SourcingToolProvider.ToolName);
        }

        var skills = new SkillCatalog(skillsDir, loggerFactory.CreateLogger<SkillCatalog>());
        foreach (var skillCode in new[]
        {
            "compass-nine-rank-sop",
            "trend-spotting-sop",
            "margin-risk-assessment",
            "price-negotiation-sop",
            "supplier-qualification-check"
        })
        {
            var skill = skills.Get(skillCode);
            Assert.NotNull(skill);
            Assert.Contains("Api-CandidatePool.query_candidates", skill!.AllowedTools);
        }

        foreach (var sourcingSkillCode in new[]
        {
            "margin-risk-assessment",
            "price-negotiation-sop",
            "supplier-qualification-check"
        })
        {
            var skill = skills.Get(sourcingSkillCode);
            Assert.NotNull(skill);
            Assert.Contains("Api-Sourcing.batch_source_and_margin", skill!.AllowedTools);
        }
    }

    private static ToolEnvelope OkEnvelope(object data) => new(
        true,
        JsonSerializer.SerializeToElement(data, ToolEnvelope.WireOptions),
        new ToolUsageInfo("call", 1),
        null,
        new ToolServerInfo(BatchSourcingService.McpServerId, "1.0.0", "1.0", 5),
        "fake-trace",
        false);

    private sealed class Fake1688Provider(
        Func<string, JsonElement, ToolEnvelope> handler,
        int simulatedDelayMs = 0) : IToolProvider
    {
        private int _active;
        private int _maxConcurrent;

        public int MaxConcurrentCalls => Volatile.Read(ref _maxConcurrent);

        public IReadOnlyList<ToolDescriptor> ListTools() =>
        [
            new(BatchSourcingService.McpServerId, BatchSourcingService.SearchByImageTool, "1688以图搜款", null, RiskLevels.Read),
            new(BatchSourcingService.McpServerId, BatchSourcingService.SearchProductsTool, "1688关键词搜款", null, RiskLevels.Read),
        ];

        public async Task<ToolEnvelope> InvokeAsync(
            ToolDescriptor tool,
            JsonElement arguments,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var nowActive = Interlocked.Increment(ref _active);
            UpdateMax(nowActive);
            try
            {
                if (simulatedDelayMs > 0)
                {
                    await Task.Delay(simulatedDelayMs, cancellationToken).ConfigureAwait(false);
                }
                return handler(tool.Name, arguments);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private void UpdateMax(int candidate)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maxConcurrent);
                if (candidate <= current) return;
                if (Interlocked.CompareExchange(ref _maxConcurrent, candidate, current) == current) return;
            }
        }
    }
}
