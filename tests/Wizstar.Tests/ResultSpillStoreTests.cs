using System.Text.Json;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Tests;

public class ResultSpillStoreTests : IDisposable
{
    private readonly List<string> _dbPaths = [];

    public void Dispose()
    {
        foreach (var path in _dbPaths)
        {
            TryDeleteDb(path);
        }
        GC.SuppressFinalize(this);
    }

    private string CreateTempDbPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"wizstar-spill-{Guid.NewGuid():N}.db");
        _dbPaths.Add(path);
        return path;
    }

    private static void TryDeleteDb(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(path + suffix); } catch { }
        }
    }

    [Fact]
    public async Task SpillAndGet_MemoryMode_ReturnsStoredPayloadWithinTtl()
    {
        using var store = new ResultSpillStore();
        var raw = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new { id = 1, title = "宠物保暖外套", price = 49.9 },
                new { id = 2, title = "防水雨衣", price = 69.0 }
            }
        }, ToolEnvelope.WireOptions);

        var spilled = await store.SpillAsync("mcp-douyin-compass__get_compass_product_rank", raw);

        Assert.Matches("^res_[0-9a-f]{12}$", spilled.RefId);
        Assert.Equal(2, spilled.TotalItems);
        Assert.Equal("items", spilled.ItemsKey);
        Assert.Equal(raw.Length, spilled.TotalChars);

        var lookup = await store.TryGetAsync(spilled.RefId);
        Assert.Equal(SpillLookupStatus.Found, lookup.Status);
        Assert.NotNull(lookup.Entry);
        Assert.Equal(raw, lookup.Entry!.RawContent);
    }

    [Fact]
    public async Task SqliteWal_PersistsAcrossStoreInstances()
    {
        var dbPath = CreateTempDbPath();
        var raw = JsonSerializer.Serialize(new
        {
            top = Enumerable.Range(1, 25).Select(i => new { productId = $"p-{i}", title = $"商品 {i}", sales = i * 10 }).ToArray()
        }, ToolEnvelope.WireOptions);

        string refId;
        using (var first = new ResultSpillStore(dbPath, TimeSpan.FromMinutes(10)))
        {
            var entry = await first.SpillAsync("mcp-douyin-compass__get_compass_product_rank", raw);
            refId = entry.RefId;
        }

        using var second = new ResultSpillStore(dbPath, TimeSpan.FromMinutes(10));
        var lookup = await second.TryGetAsync(refId);
        Assert.Equal(SpillLookupStatus.Found, lookup.Status);
        Assert.Equal(25, lookup.Entry!.TotalItems);
        Assert.Equal("top", lookup.Entry.ItemsKey);

        var query = await second.QueryAsync(new SpillQueryRequest(refId, Keyword: "商品 20", Limit: 10));
        Assert.Equal(SpillLookupStatus.Found, query.Status);
        Assert.Equal(1, query.TotalMatched);
        Assert.Equal("p-20", query.Items[0].GetProperty("productId").GetString());
    }

    [Fact]
    public async Task TtlExpiration_ReturnsExpired_AndPurgeCleansSqliteRows()
    {
        var dbPath = CreateTempDbPath();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

        using var store = new ResultSpillStore(dbPath, TimeSpan.FromSeconds(30), timeProvider: clock);
        var entry = await store.SpillAsync("test__tool", """{"items":[{"id":1}]}""");

        clock.Advance(TimeSpan.FromSeconds(29));
        var validLookup = await store.TryGetAsync(entry.RefId);
        Assert.Equal(SpillLookupStatus.Found, validLookup.Status);

        clock.Advance(TimeSpan.FromSeconds(2)); // 累计 31s > 30s
        var expiredLookup = await store.TryGetAsync(entry.RefId);
        Assert.Equal(SpillLookupStatus.Expired, expiredLookup.Status);

        // 过期后再次写一条并推进时钟，由 PurgeExpiredAsync 显式清理
        var second = await store.SpillAsync("test__tool", """{"items":[{"id":2}]}""");
        clock.Advance(TimeSpan.FromSeconds(31));
        var purged = await store.PurgeExpiredAsync();
        Assert.True(purged >= 1);

        var afterPurge = await store.TryGetAsync(second.RefId);
        Assert.Equal(SpillLookupStatus.NotFound, afterPurge.Status);
    }

    [Fact]
    public async Task ExtractPayload_UnwrapsToolEnvelope_AndExtractsKnownContainers()
    {
        using var store = new ResultSpillStore();

        var topEnvelope = new ToolEnvelope(
            true,
            JsonSerializer.SerializeToElement(new { total = 2, priceBandCents = new { min = 1000 }, top = new[] { new { id = "t1" }, new { id = "t2" } } }, ToolEnvelope.WireOptions),
            null, null, null, "tr-1", false).ToJson();
        var e1 = await store.SpillAsync("compass", topEnvelope);
        Assert.Equal("top", e1.ItemsKey);
        Assert.Equal(2, e1.TotalItems);
        Assert.True(e1.EnvelopeSuccess);
        Assert.True(e1.SummaryMetadata.ContainsKey("priceBandCents"));

        var offersEnvelope = new ToolEnvelope(
            true,
            JsonSerializer.SerializeToElement(new { query = "pet", offers = new[] { new { offerId = "o1" } } }, ToolEnvelope.WireOptions),
            null, null, null, "tr-2", false).ToJson();
        var e2 = await store.SpillAsync("1688", offersEnvelope);
        Assert.Equal("offers", e2.ItemsKey);
        Assert.Single(e2.Items);

        var rootArray = """[{"a":1},{"a":2},{"a":3}]""";
        var e3 = await store.SpillAsync("raw", rootArray);
        Assert.Equal("$root", e3.ItemsKey);
        Assert.Equal(3, e3.TotalItems);

        var nestedData = """{"meta":"ok","result":{"records":[{"k":"v"}]}}""";
        var e4 = await store.SpillAsync("nested", nestedData);
        Assert.Equal("result.records", e4.ItemsKey);
        Assert.Single(e4.Items);
    }

    [Fact]
    public async Task Query_SupportsKeywordFilterSortPaginationAndFormats()
    {
        using var store = new ResultSpillStore();
        // 使用 JsonSerializer 默认转义（中文会转成 \uXXXX）以验证关键字检索对转义与非转义均生效
        var payload = JsonSerializer.Serialize(new
        {
            items = new object?[]
            {
                new { id = "1", title = "宠物冬季加绒衣服", status = "ok", price = 88.5, supplier = new { years = 5 }, verified = true },
                new { id = "2", title = "宠物夏季透气背心", status = "ok", price = 35.0, supplier = new { years = 2 }, verified = false },
                new { id = "3", title = "猫咪防抓棉衣", status = "paused", price = 120.0, supplier = new { years = 8 }, verified = true },
                new { id = "4", title = "大型犬加厚外套", status = "ok", price = (double?)null, supplier = new { years = 10 }, verified = true },
                new { id = "5", title = "宠物礼服套装", status = "ok", price = 150.0, supplier = new { years = 3 }, verified = true }
            }
        });
        var entry = await store.SpillAsync("test__list", payload);

        // 1. 中文关键词检索（跨越 \uXXXX 转义）
        var kw = await store.QueryAsync(new SpillQueryRequest(entry.RefId, Keyword: "宠物"));
        Assert.Equal(3, kw.TotalMatched);

        // 2. JSON 对象过滤操作符 + 点路径
        using var objFilterDoc = JsonDocument.Parse("""{"status":{"eq":"ok"},"price":{"gte":50},"supplier.years":{"gte":3}}""");
        var objFiltered = await store.QueryAsync(new SpillQueryRequest(
            entry.RefId,
            Filter: objFilterDoc.RootElement.Clone(),
            SortBy: "price",
            SortDir: "desc"));
        Assert.Equal(2, objFiltered.TotalMatched);
        Assert.Equal("5", objFiltered.Items[0].GetProperty("id").GetString());
        Assert.Equal("1", objFiltered.Items[1].GetProperty("id").GetString());

        // 3. 字符串表达式过滤
        using var strFilterDoc = JsonDocument.Parse("\"status=ok && price>=80\"");
        var strFiltered = await store.QueryAsync(new SpillQueryRequest(entry.RefId, Filter: strFilterDoc.RootElement.Clone()));
        Assert.Equal(2, strFiltered.TotalMatched);

        // 4. Sort nulls last（不论 asc 还是 desc）
        var sortedAsc = await store.QueryAsync(new SpillQueryRequest(entry.RefId, SortBy: "price", SortDir: "asc"));
        Assert.Equal("4", sortedAsc.Items[^1].GetProperty("id").GetString());
        var sortedDesc = await store.QueryAsync(new SpillQueryRequest(entry.RefId, SortBy: "price", SortDir: "desc"));
        Assert.Equal("4", sortedDesc.Items[^1].GetProperty("id").GetString());

        // 5. 分页与 limit 钳位
        var page1 = await store.QueryAsync(new SpillQueryRequest(entry.RefId, Offset: 1, Limit: 2));
        Assert.Equal(5, page1.TotalItems);
        Assert.Equal(5, page1.TotalMatched);
        Assert.Equal(2, page1.Items.Count);
        Assert.True(page1.HasMore);

        var clamped = await store.QueryAsync(new SpillQueryRequest(entry.RefId, Offset: 0, Limit: 999));
        Assert.Equal(200, clamped.Limit);
        Assert.False(clamped.HasMore);

        // 6. Markdown 与 TSV 输出
        var md = await store.QueryAsync(new SpillQueryRequest(entry.RefId, Limit: 2, Format: "markdown"));
        Assert.Equal("markdown", md.Format);
        Assert.NotNull(md.Table);
        Assert.Contains("| id | title |", md.Table);
        Assert.Contains("| --- |", md.Table);

        var tsv = await store.QueryAsync(new SpillQueryRequest(entry.RefId, Limit: 2, Format: "tsv"));
        Assert.Equal("tsv", tsv.Format);
        Assert.NotNull(tsv.Table);
        Assert.Contains("id\ttitle\t", tsv.Table);
    }

    [Fact]
    public async Task Query_InvalidOrEmptyRef_ReturnsNotFoundError()
    {
        using var store = new ResultSpillStore();

        var empty = await store.QueryAsync(new SpillQueryRequest(""));
        Assert.Equal(SpillLookupStatus.NotFound, empty.Status);
        Assert.False(string.IsNullOrWhiteSpace(empty.ErrorMessage));

        var missing = await store.QueryAsync(new SpillQueryRequest("res_deadbeefcafe"));
        Assert.Equal(SpillLookupStatus.NotFound, missing.Status);
        Assert.Contains("res_deadbeefcafe", missing.ErrorMessage);
    }

    [Fact]
    public async Task ConcurrentSpillAndQuery_OnSqliteWal_IsThreadSafe()
    {
        var dbPath = CreateTempDbPath();
        using var store = new ResultSpillStore(dbPath);

        var tasks = Enumerable.Range(0, 16).Select(async i =>
        {
            var json = JsonSerializer.Serialize(new
            {
                items = Enumerable.Range(0, 10).Select(j => new { worker = i, seq = j }).ToArray()
            });
            var spilled = await store.SpillAsync($"tool_{i}", json);
            var queried = await store.QueryAsync(new SpillQueryRequest(spilled.RefId, SortBy: "seq", SortDir: "desc", Limit: 5));
            Assert.Equal(SpillLookupStatus.Found, queried.Status);
            Assert.Equal(10, queried.TotalMatched);
            Assert.Equal(9, queried.Items[0].GetProperty("seq").GetInt32());
        });

        await Task.WhenAll(tasks);
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
