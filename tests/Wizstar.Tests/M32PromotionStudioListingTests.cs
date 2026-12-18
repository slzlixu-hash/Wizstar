using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SqlSugar;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Pipelines;
using Wizstar.Api.Services;
using Wizstar.Data;
using Wizstar.Data.Entities.Business;
using Wizstar.Mcp;

namespace Wizstar.Tests;

public class M32PromotionStudioListingTests : IDisposable
{
    private readonly List<string> _tempFiles = [];
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { }
            }
        }
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
        GC.SuppressFinalize(this);
    }

    private string NewTempFile(string prefix, string ext)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}{ext}");
        _tempFiles.Add(path);
        return path;
    }

    private string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    private SqlSugarScope CreateSqliteDb()
    {
        var dbPath = NewTempFile("wizstar-m32-db", ".db");
        var db = OpenSqliteDb(dbPath);
        db.CodeFirst.InitTables(DbInitializer.RegisteredEntityTypes.ToArray());
        return db;
    }

    private static SqlSugarScope OpenSqliteDb(string dbPath) =>
        new(new ConnectionConfig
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

    private static IConfiguration BuildConfig(Dictionary<string, string?>? values = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values ?? new Dictionary<string, string?>())
            .Build();

    private static async Task<(int StatusCode, JsonDocument Body)> ExecuteResultAsync(IResult result)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(opt =>
            {
                opt.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                opt.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            })
            .BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };

        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        return (ctx.Response.StatusCode, doc);
    }

    private static async Task<(int StatusCode, byte[] Bytes, string? ContentType, string? AcceptRanges)> ExecuteFileResultAsync(
        IResult result,
        string? rangeHeader = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(opt =>
            {
                opt.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                opt.SerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            })
            .BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() }
        };
        ctx.Request.Method = HttpMethods.Get;
        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            ctx.Request.Headers.Range = rangeHeader;
        }

        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var ms = new MemoryStream();
        await ctx.Response.Body.CopyToAsync(ms);
        return (
            ctx.Response.StatusCode,
            ms.ToArray(),
            ctx.Response.ContentType,
            ctx.Response.Headers.AcceptRanges.ToString());
    }

    private static readonly string[] SampleMainImages =
    [
        "https://cbu01.alicdn.com/main1.jpg",
        "https://cbu01.alicdn.com/main1.jpg",
        "https://cbu01.alicdn.com/main2.jpg"
    ];
    private static readonly string[] SampleDetailImages = ["https://cbu01.alicdn.com/detail1.jpg"];
    private static readonly byte[] SamplePngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] SampleMp4Bytes = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70];

    private static (McpCatalog Catalog, McpReconciler Reconciler, McpToolProvider Tools) BuildMcpInfra(
        string configFilePath,
        StoreCredentialResolver? credentialProvider = null)
    {
        var config = BuildConfig(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = configFilePath });
        var catalog = new McpCatalog(config, new SimpleHttpClientFactory(), NullLogger<McpCatalog>.Instance);
        var reconciler = new McpReconciler(catalog, NullLogger<McpReconciler>.Instance);
        var tools = new McpToolProvider(catalog, NullLogger<McpToolProvider>.Instance, credentialProvider);
        return (catalog, reconciler, tools);
    }

    private string WriteMcpServicesConfig(params (string Id, string BaseUrl, string AuthType, string? KeyId, string? Secret)[] servers)
    {
        var path = NewTempFile("wizstar-m32-mcp", ".json");
        var dict = new Dictionary<string, object>();
        foreach (var s in servers)
        {
            dict[s.Id] = new
            {
                name = s.Id,
                transport = "http",
                url = s.BaseUrl,
                authType = s.AuthType,
                authKeyId = s.KeyId,
                authSecret = s.Secret,
                enabled = true,
                autoStart = true,
                builtin = true,
                timeoutSeconds = 15,
            };
        }
        File.WriteAllText(path, JsonSerializer.Serialize(new { mcpServers = dict }));
        return path;
    }

    /* ------------------------------------------------------------------ */
    /* 1. Candidate Promotion Tests                                        */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task PromoteCandidate_CreatesProjectSourcingVariantMedia_ClampsBounds_AndIsIdempotent()
    {
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;

        var longTitle = new string('宠', 280);
        var longOfferId = new string('9', 80);
        var longUrl = "https://detail.1688.com/offer/" + new string('a', 520);
        var validImageUrl = "https://img.alicdn.com/imgextra/i1/123456.jpg";

        var candidate = new SelectionCandidate
        {
            TaskId = "TASK-PET-001",
            SourceServer = "mcp-douyin-compass",
            ProductId = "dy-998877",
            Title = longTitle,
            TitleNorm = "norm-pet-1",
            ImageUrl = validImageUrl,
            PriceMinCents = 2900,
            PriceSuggestedCents = 4990,
            PriceMaxCents = 5990,
            RankTypes = "hot,search",
            BestRank = 2,
            HitCount = 3,
            PayAmountCents = 500000,
            Clicks = 12000,
            Orders = 350,
            PayRate = 0.03,
            Status = "shortlisted",
            CreatedAt = now,
            UpdatedAt = now,
        };
        candidate.Id = await db.Insertable(candidate).ExecuteReturnBigIdentityAsync();

        // 供应商评分故意超出 DECIMAL(3,2) 上限 (98.5 -> 9.99)，且成本=100元/售价=1元触发极低负毛利率夹紧 (-999.99)
        var quote = new CandidateSupplierQuote
        {
            CandidateId = candidate.Id,
            ProviderCode = "1688",
            SupplierName = "义乌宠物服饰源头工厂",
            SupplierUrl = longUrl,
            OfferId = longOfferId,
            OfferUrl = longUrl,
            ImageUrl = validImageUrl,
            Title = "同款宠物卫衣",
            UnitPriceCents = 50000, // 500 元远超 1 元售价，毛利率 <-1000%
            ShippingFeeCents = 500,
            Moq = 0, // 应兜底为 >= 1
            FactoryScore = 98.50m, // 应夹紧为 9.99
            DispatchAddress = "浙江金华",
            MatchType = "exact",
            IsSelected = true,
            RawJson = "{invalid-json-truncated", // 损坏的 JSON 不得写入 JSON 列，必须转为 null
            CreatedAt = now,
            UpdatedAt = now,
        };
        await db.Insertable(quote).ExecuteCommandAsync();

        var pipeDir = NewTempDir("wizstar-m32-pipe");
        File.WriteAllText(Path.Combine(pipeDir, "douyin.yaml"), """
            pipeline_id: douyin_compass_flow
            name: 抖音罗盘流
            trigger_source: douyin_compass
            stages:
              - code: creative_media
                name: 改图生视频
                type: auto
                agent: creative
                next: null
            """);
        var catalog = new PipelineCatalog(pipeDir, NullLogger<PipelineCatalog>.Instance);

        var (status1, body1) = await ExecuteResultAsync(
            await SourcingWorkbenchEndpoints.PromoteCandidateAsync(
                candidate.Id,
                new PromoteCandidateRequest(RetailPriceCents: 100, CategoryName: "宠物服饰", ShopId: "wx_jjlp"),
                db,
                catalog,
                new DefaultHttpContext()));

        Assert.Equal(200, status1);
        Assert.True(body1.RootElement.GetProperty("success").GetBoolean());
        var data1 = body1.RootElement.GetProperty("data");
        Assert.False(data1.GetProperty("alreadyPromoted").GetBoolean());

        var updatedCandidate = await db.Queryable<SelectionCandidate>().FirstAsync(c => c.Id == candidate.Id);
        Assert.Equal("promoted", updatedCandidate.Status);

        var project = await db.Queryable<SkuProject>().FirstAsync();
        Assert.NotNull(project);
        Assert.True(project.Title.Length <= 255);
        Assert.True(project.CoverImageUrl.Length <= 255);
        Assert.Equal("douyin_compass", project.SelectionSource);
        Assert.Equal("douyin_compass_flow", project.PipelineId);
        Assert.Equal("creative_media", project.CurrentStage);
        Assert.Equal("sourced", project.Status);
        Assert.InRange(project.AvgMarginRate, -999.99m, 999.99m);
        Assert.Equal(-999.99m, project.AvgMarginRate);
        Assert.True((project.TaskParamsJson?.Length ?? 0) <= 2000);
        using (var tpDoc = JsonDocument.Parse(project.TaskParamsJson!))
        {
            Assert.Equal(candidate.Id, tpDoc.RootElement.GetProperty("candidateId").GetInt64());
        }

        var sourcing = await db.Queryable<SkuSourcing>().FirstAsync(s => s.ProjectId == project.Id);
        Assert.NotNull(sourcing);
        Assert.Equal(9.99m, sourcing.FactoryScore);
        Assert.InRange(sourcing.FactoryScore!.Value, 0.00m, 9.99m);
        Assert.True(sourcing.MinOrderQuantity >= 1);
        Assert.Equal(5.00m, sourcing.ShippingFee);
        Assert.True(sourcing.SupplierOfferId.Length <= 64);
        Assert.True(sourcing.SupplierOfferUrl!.Length <= 512);
        Assert.True(sourcing.SupplierShopUrl!.Length <= 512);
        Assert.Null(sourcing.RawPayloadJson); // 损坏 JSON 不可半截入库

        var variant = await db.Queryable<SkuVariant>().FirstAsync(v => v.ProjectId == project.Id);
        Assert.NotNull(variant);
        Assert.Equal("默认规格", variant.SpecName);
        Assert.Equal(500.00m, variant.CostPrice);
        Assert.Equal(1.00m, variant.SellingPrice);
        Assert.Equal(-999.99m, variant.MarginRate);

        var media = await db.Queryable<SkuMedia>().FirstAsync(m => m.ProjectId == project.Id);
        Assert.NotNull(media);
        Assert.Equal("image_main", media.MediaType);
        Assert.Equal("raw_1688", media.SourceType);
        Assert.True(media.IsCover);
        Assert.True(media.Url.Length <= 512);

        // 幂等重入：不新增 SkuProject，返回 alreadyPromoted = true
        var (status2, body2) = await ExecuteResultAsync(
            await SourcingWorkbenchEndpoints.PromoteCandidateAsync(
                candidate.Id, null, db, catalog, new DefaultHttpContext()));
        Assert.Equal(200, status2);
        var data2 = body2.RootElement.GetProperty("data");
        Assert.True(data2.GetProperty("alreadyPromoted").GetBoolean());
        Assert.Equal(project.ProjectNo, data2.GetProperty("project").GetProperty("projectNo").GetString());
        Assert.Equal(1, await db.Queryable<SkuProject>().CountAsync());
    }

    [Fact]
    public async Task PromoteCandidate_MissingCandidate_Returns404_AndValidRawJsonPreserved()
    {
        using var db = CreateSqliteDb();
        var (notFoundStatus, _) = await ExecuteResultAsync(
            await SourcingWorkbenchEndpoints.PromoteCandidateAsync(
                99999, null, db, null, new DefaultHttpContext()));
        Assert.Equal(404, notFoundStatus);

        var now = DateTime.UtcNow;
        var candidate = new SelectionCandidate
        {
            TaskId = "TASK-2",
            SourceServer = "url_import",
            ProductId = "p-valid-json",
            Title = "宠物透气牵引绳",
            TitleNorm = "norm-leash",
            PriceMinCents = 1000,
            PriceSuggestedCents = 3900,
            PriceMaxCents = 4900,
            Status = "pending",
            CreatedAt = now,
            UpdatedAt = now,
        };
        candidate.Id = await db.Insertable(candidate).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new CandidateSupplierQuote
        {
            CandidateId = candidate.Id,
            ProviderCode = "1688",
            SupplierName = "温州宠物用品厂",
            OfferId = "674199987929",
            UnitPriceCents = 800,
            ShippingFeeCents = 200,
            Moq = 2,
            FactoryScore = -1.5m, // 下限夹紧 0.00
            MatchType = "exact",
            IsSelected = true,
            RawJson = """{"offerId":"674199987929","tags":["实力商家"]}""",
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommandAsync();

        var (okStatus, okBody) = await ExecuteResultAsync(
            await SourcingWorkbenchEndpoints.PromoteCandidateAsync(
                candidate.Id, null, db, null, new DefaultHttpContext()));
        Assert.Equal(200, okStatus);
        Assert.True(okBody.RootElement.GetProperty("success").GetBoolean());

        var sourcing = await db.Queryable<SkuSourcing>().FirstAsync();
        Assert.Equal(0.00m, sourcing.FactoryScore);
        Assert.NotNull(sourcing.RawPayloadJson);
        using var parsed = JsonDocument.Parse(sourcing.RawPayloadJson!);
        Assert.Equal("674199987929", parsed.RootElement.GetProperty("offerId").GetString());
    }

    /* ------------------------------------------------------------------ */
    /* 2. Studio APIs & Security Tests                                     */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task Studio_Collect1688_PersistsYuanCostShippingFeeVariantsAndDeduplicatedRawMedia()
    {
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var project = new SkuProject
        {
            ProjectNo = "SP20261128-0001",
            BatchId = "B1",
            Title = "加绒宠物卫衣",
            CategoryName = "宠物服饰",
            SelectionSource = "douyin_compass",
            PipelineId = "douyin_compass_flow",
            Status = "sourced",
            SuggestedPrice = 39.90m,
            CoverImageUrl = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new SkuSourcing
        {
            ProjectId = project.Id,
            SupplierPlatform = "1688",
            SupplierShopName = "源头工厂",
            SupplierOfferId = "674199987929",
            MinOrderQuantity = 1,
            ShippingFee = 0m,
            IsPrimary = true,
            CreatedAt = now,
        }).ExecuteCommandAsync();

        using var fake1688 = new ScriptedMcpHttpServer("mcp-1688", (toolName, args) =>
        {
            Assert.Equal("get_offer", toolName);
            Assert.Equal("674199987929", args.GetProperty("offerId").GetString());
            return JsonSerializer.Serialize(new
            {
                success = true,
                data = new
                {
                    offerId = "674199987929",
                    url = "https://detail.1688.com/offer/674199987929.html",
                    title = "加绒宠物卫衣",
                    price = new { text = "12.50", min = 12.50, max = 16.80 },
                    shippingFeeCents = 450,
                    moq = 2,
                    location = new { province = "浙江", city = "义乌" },
                    supplier = new { name = "义乌宠爱针织厂", shopUrl = "https://shop123.1688.com" },
                    mainImages = SampleMainImages,
                    detailImages = SampleDetailImages,
                    videoUrl = "https://cloud.video.taobao.com/offer.mp4",
                    skus = new[]
                    {
                        new { skuId = "sku-s", specText = "红色 S码", price = 12.50, stock = 200, imageUrl = "https://cbu01.alicdn.com/s.jpg" },
                        new { skuId = "sku-l", specText = "蓝色 L码", price = 15.00, stock = 150, imageUrl = "https://cbu01.alicdn.com/l.jpg" }
                    }
                }
            });
        });
        fake1688.Start();

        var cfgPath = WriteMcpServicesConfig(("mcp-1688", fake1688.BaseUrl, "none", null, null));
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath);
        var studio = new StudioService(db, catalog, reconciler, tools, BuildConfig(), NullLogger<StudioService>.Instance);

        // 通过 ProjectNo 调用 collect-1688（空 body，自动读取 primary SkuSourcing.SupplierOfferId）
        var (collectStatus, collectBody) = await ExecuteResultAsync(
            await StudioEndpoints.Collect1688Async(project.ProjectNo, null, studio, new DefaultHttpContext()));
        Assert.Equal(200, collectStatus);
        Assert.True(collectBody.RootElement.GetProperty("success").GetBoolean());
        var collectData = collectBody.RootElement.GetProperty("data");
        Assert.Equal(4, collectData.GetProperty("addedMediaCount").GetInt32()); // 2 main + 1 detail + 1 video

        var sourcing = await db.Queryable<SkuSourcing>().FirstAsync(s => s.ProjectId == project.Id);
        Assert.Equal(4.50m, sourcing.ShippingFee);
        Assert.Equal(2, sourcing.MinOrderQuantity);
        Assert.Equal("浙江 义乌", sourcing.DispatchAddress);
        Assert.NotNull(sourcing.RawPayloadJson);
        using (JsonDocument.Parse(sourcing.RawPayloadJson!)) { }

        var variants = await db.Queryable<SkuVariant>().Where(v => v.ProjectId == project.Id).OrderBy(v => v.Id).ToListAsync();
        Assert.Equal(2, variants.Count);
        Assert.Equal(12.50m, variants[0].CostPrice);
        Assert.Equal(39.90m, variants[0].SellingPrice);
        Assert.Equal(15.00m, variants[1].CostPrice);

        var (listStatus, listBody) = await ExecuteResultAsync(
            await StudioEndpoints.ListProjectsAsync(studio, new DefaultHttpContext()));
        Assert.Equal(200, listStatus);
        var row = listBody.RootElement.GetProperty("data").GetProperty("rows")[0];
        var counts = row.GetProperty("mediaCounts");
        Assert.Equal(4, counts.GetProperty("raw1688Count").GetInt32());
        Assert.Equal(2, counts.GetProperty("mainImageCount").GetInt32());
        Assert.Equal(1, counts.GetProperty("detailImageCount").GetInt32());
        Assert.Equal(1, counts.GetProperty("videoCount").GetInt32());

        var (mediaStatus, mediaBody) = await ExecuteResultAsync(
            await StudioEndpoints.GetProjectMediaAsync(project.Id.ToString(CultureInfo.InvariantCulture), studio, new DefaultHttpContext()));
        Assert.Equal(200, mediaStatus);
        Assert.Equal(4, mediaBody.RootElement.GetProperty("data").GetProperty("media").GetArrayLength());
    }

    [Fact]
    public async Task Studio_MediaFileSecurity_AndPutDeleteCoverFallback()
    {
        using var db = CreateSqliteDb();
        var allowedDir = NewTempDir("wizstar-m32-allowed");
        var outsideDir = NewTempDir("wizstar-m32-outside");

        var validPng = Path.Combine(allowedDir, "ok.png");
        File.WriteAllBytes(validPng, SamplePngBytes);

        var validPng2 = Path.Combine(allowedDir, "ok2.png");
        File.WriteAllBytes(validPng2, SamplePngBytes);

        var disallowedExt = Path.Combine(allowedDir, "secret.txt");
        File.WriteAllText(disallowedExt, "not-media");

        var outsidePng = Path.Combine(outsideDir, "outside.png");
        File.WriteAllBytes(outsidePng, SamplePngBytes);

        // 构造路径穿越字符串（从 allowedDir 穿越到 outsideDir）
        var traversalPath = Path.Combine(allowedDir, "..", Path.GetFileName(outsideDir), "outside.png");

        var now = DateTime.UtcNow;
        var project = new SkuProject
        {
            ProjectNo = "SP20261128-SEC",
            BatchId = "B-SEC",
            Title = "安全测试商品",
            CategoryName = "宠物服饰",
            SelectionSource = "manual",
            Status = "creative_ready",
            CoverImageUrl = validPng,
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();

        var mValid1 = new SkuMedia { ProjectId = project.Id, MediaType = "image_main", SourceType = "ai_generated", Url = validPng, SortOrder = 0, IsCover = true, CreatedAt = now };
        var mValid2 = new SkuMedia { ProjectId = project.Id, MediaType = "image_main", SourceType = "ai_generated", Url = validPng2, SortOrder = 1, IsCover = false, CreatedAt = now };
        var mOutside = new SkuMedia { ProjectId = project.Id, MediaType = "image_main", SourceType = "manual", Url = outsidePng, SortOrder = 2, IsCover = false, CreatedAt = now };
        var mTraversal = new SkuMedia { ProjectId = project.Id, MediaType = "image_main", SourceType = "manual", Url = traversalPath, SortOrder = 3, IsCover = false, CreatedAt = now };
        var mTxt = new SkuMedia { ProjectId = project.Id, MediaType = "image_main", SourceType = "manual", Url = disallowedExt, SortOrder = 4, IsCover = false, CreatedAt = now };

        mValid1.Id = await db.Insertable(mValid1).ExecuteReturnBigIdentityAsync();
        mValid2.Id = await db.Insertable(mValid2).ExecuteReturnBigIdentityAsync();
        mOutside.Id = await db.Insertable(mOutside).ExecuteReturnBigIdentityAsync();
        mTraversal.Id = await db.Insertable(mTraversal).ExecuteReturnBigIdentityAsync();
        mTxt.Id = await db.Insertable(mTxt).ExecuteReturnBigIdentityAsync();

        // 可选：尝试创建指向允许目录外的符号链接（若当前进程具备权限则一并验证防逃逸）
        SkuMedia? mSymlink = null;
        var symlinkPath = Path.Combine(allowedDir, "escape-link.png");
        try
        {
            File.CreateSymbolicLink(symlinkPath, outsidePng);
            mSymlink = new SkuMedia { ProjectId = project.Id, MediaType = "image_main", SourceType = "manual", Url = symlinkPath, SortOrder = 5, IsCover = false, CreatedAt = now };
            mSymlink.Id = await db.Insertable(mSymlink).ExecuteReturnBigIdentityAsync();
        }
        catch (UnauthorizedAccessException)
        {
            // 非提权环境无符号链接创建权限时跳过符号链接断言
        }
        catch (IOException)
        {
        }

        var cfgPath = WriteMcpServicesConfig();
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath);
        var studioConfig = BuildConfig(new Dictionary<string, string?>
        {
            ["Studio:AllowedMediaRoots:0"] = allowedDir
        });
        var studio = new StudioService(db, catalog, reconciler, tools, studioConfig, NullLogger<StudioService>.Instance);

        // 1. 白名单内正常媒体读取 + Range 请求支持
        var (okCode, bytes, mime, acceptRanges) = await ExecuteFileResultAsync(
            await StudioEndpoints.GetMediaFileAsync(mValid1.Id, studio, new DefaultHttpContext()));
        Assert.Equal(200, okCode);
        Assert.Equal("image/png", mime);
        Assert.Equal("bytes", acceptRanges);
        Assert.Equal(8, bytes.Length);

        var (rangeCode, rangeBytes, _, _) = await ExecuteFileResultAsync(
            await StudioEndpoints.GetMediaFileAsync(mValid1.Id, studio, new DefaultHttpContext()),
            rangeHeader: "bytes=0-3");
        Assert.Equal(206, rangeCode);
        Assert.Equal(4, rangeBytes.Length);

        // 2. 拒绝白名单外任意文件 / 路径穿越 / 非媒体扩展名 / 符号链接逃逸
        var (outCode, _) = await ExecuteResultAsync(
            await StudioEndpoints.GetMediaFileAsync(mOutside.Id, studio, new DefaultHttpContext()));
        Assert.Equal(403, outCode);

        var (travCode, _) = await ExecuteResultAsync(
            await StudioEndpoints.GetMediaFileAsync(mTraversal.Id, studio, new DefaultHttpContext()));
        Assert.Equal(403, travCode);

        var (txtCode, _) = await ExecuteResultAsync(
            await StudioEndpoints.GetMediaFileAsync(mTxt.Id, studio, new DefaultHttpContext()));
        Assert.Equal(403, txtCode);

        if (mSymlink is not null)
        {
            var (symCode, _) = await ExecuteResultAsync(
                await StudioEndpoints.GetMediaFileAsync(mSymlink.Id, studio, new DefaultHttpContext()));
            Assert.Equal(403, symCode);
        }

        // 3. PUT 切换封面，DELETE 封面后自动降级提升下一张 image_main 或清空 CoverImageUrl
        var (putCode, _) = await ExecuteResultAsync(
            await StudioEndpoints.UpdateMediaAsync(
                mValid2.Id,
                new UpdateStudioMediaRequest(IsCover: true, SortOrder: 0),
                studio,
                new DefaultHttpContext()));
        Assert.Equal(200, putCode);
        var refreshedM1 = await db.Queryable<SkuMedia>().FirstAsync(m => m.Id == mValid1.Id);
        var refreshedM2 = await db.Queryable<SkuMedia>().FirstAsync(m => m.Id == mValid2.Id);
        Assert.False(refreshedM1.IsCover);
        Assert.True(refreshedM2.IsCover);

        // 删除当前封面 mValid2 -> 应自动提升 mValid1 为新封面
        var (del1Code, del1Body) = await ExecuteResultAsync(
            await StudioEndpoints.DeleteMediaAsync(mValid2.Id, studio, new DefaultHttpContext()));
        Assert.Equal(200, del1Code);
        Assert.Equal(mValid1.Id, del1Body.RootElement.GetProperty("data").GetProperty("newCoverMediaId").GetInt64());
        Assert.True((await db.Queryable<SkuMedia>().FirstAsync(m => m.Id == mValid1.Id)).IsCover);
        Assert.Equal(validPng, (await db.Queryable<SkuProject>().FirstAsync(p => p.Id == project.Id)).CoverImageUrl);
    }

    /* ------------------------------------------------------------------ */
    /* 3. Listing APIs Tests                                               */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task Listing_DraftAndSync_UploadsMediaSendsCredentialHeaderAndPersistsListing()
    {
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var outDir = NewTempDir("wizstar-m32-listing-media");
        var localMain = Path.Combine(outDir, "head1.png");
        File.WriteAllBytes(localMain, SamplePngBytes);

        var cfg = BuildConfig(new Dictionary<string, string?> { ["Security:MasterKey"] = "unit-master-m32" });
        var resolver = new StoreCredentialResolver(db, cfg, NullLogger<StoreCredentialResolver>.Instance);

        var secretText = "super-secret-wx-app-key-999999";
        var store = new StoreInstance
        {
            ShopId = "wx_jjlp",
            ShopName = "简居良品店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wxdb12345678904581",
            AppSecretCipher = resolver.EncryptAppSecret(secretText),
            DailyListingLimit = 30,
            DsrScore = 4.80m,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await db.Insertable(store).ExecuteCommandAsync();

        var project = new SkuProject
        {
            ProjectNo = "SP20261128-LIST1",
            BatchId = "B-LIST1",
            Title = "宠物四季通用加厚猫窝",
            CategoryName = "宠物窝垫",
            SelectionSource = "douyin_compass",
            Status = "creative_ready",
            SuggestedPrice = 49.90m,
            AvgMarginRate = 42.50m,
            CoverImageUrl = localMain,
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new SkuVariant
        {
            ProjectId = project.Id,
            SpecName = "米白色 M",
            SkuCode = "PET-W-M",
            CostPrice = 18.00m,
            SellingPrice = 49.90m,
            MarginRate = 63.93m,
            StockQuantity = 88,
            CreatedAt = now,
        }).ExecuteCommandAsync();
        await db.Insertable(new SkuMedia
        {
            ProjectId = project.Id,
            MediaType = "image_main",
            SourceType = "ai_generated",
            Url = localMain,
            SortOrder = 0,
            IsCover = true,
            CreatedAt = now,
        }).ExecuteCommandAsync();
        await db.Insertable(new SkuMedia
        {
            ProjectId = project.Id,
            MediaType = "image_detail",
            SourceType = "raw_1688",
            Url = "https://cbu01.alicdn.com/detail-abc.jpg",
            SortOrder = 1,
            IsCover = false,
            CreatedAt = now,
        }).ExecuteCommandAsync();

        var capturedCalls = new List<(string Tool, string ArgsJson, string? CredHeader)>();
        using var fakeWxShop = new ScriptedMcpHttpServer("mcp-weixin-shop", (toolName, args, credHeader) =>
        {
            var rawArgs = args.GetRawText();
            capturedCalls.Add((toolName, rawArgs, credHeader));
            // 红线：凭证绝不能泄漏进 JSON-RPC arguments
            Assert.DoesNotContain(secretText, rawArgs, StringComparison.Ordinal);
            Assert.DoesNotContain("appSecret", rawArgs, StringComparison.OrdinalIgnoreCase);

            if (toolName == "upload_media")
            {
                var src = args.GetProperty("source").GetString()!;
                var cdn = src.Contains("head1.png")
                    ? "https://mmecimage.cn/p/cdn_head_1.png"
                    : "https://mmecimage.cn/p/cdn_detail_1.jpg";
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { mediaType = "image", url = cdn, uploaded = true, mode = "local_multipart" }
                });
            }
            if (toolName == "save_product_draft")
            {
                Assert.True(args.GetProperty("autoMatch").GetBoolean());
                Assert.Equal("2100000000", args.GetProperty("brandId").GetString());
                Assert.Equal(0, args.GetProperty("deliverMethod").GetInt32());
                Assert.Equal(500, args.GetProperty("expressWeight").GetInt32());
                Assert.Equal(1, args.GetProperty("extraService").GetProperty("seven_day_return").GetInt32());
                Assert.Equal("https://mmecimage.cn/p/cdn_head_1.png", args.GetProperty("headImgs")[0].GetString());
                Assert.Equal("https://mmecimage.cn/p/cdn_detail_1.jpg", args.GetProperty("detailImgs")[0].GetString());
                // salePrice 必须为整数分 (49.90 * 100 = 4990)
                Assert.Equal(4990, args.GetProperty("skus")[0].GetProperty("salePrice").GetInt32());

                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        productId = "wx_prod_100088",
                        action = "created",
                        listed = false,
                        draft = true,
                        autoMatched = new { catsV2 = new[] { new { cat_id = 510012 } } },
                        note = "商品草稿已创建（listing=0，草稿箱）"
                    }
                });
            }
            if (toolName == "get_product_detail")
            {
                var dt = args.GetProperty("dataType").GetInt32();
                if (dt == 3)
                {
                    // 验证 dataType=3 失败时自动回退到 dataType=2
                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        error = new { code = "10020065", message = "草稿态请改用 dataType=2", retryable = false }
                    });
                }
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        productId = "wx_prod_100088",
                        title = "宠物四季通用加厚猫窝（已同步）",
                        auditState = "online",
                        minPriceCents = 4990,
                    }
                });
            }
            if (toolName == "get_publish_status")
            {
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        productId = "wx_prod_100088",
                        status = 5,
                        editStatus = 4,
                        auditState = "online",
                        rejectReason = (string?)null,
                    }
                });
            }
            throw new InvalidOperationException("Unexpected tool: " + toolName);
        });
        fakeWxShop.Start();

        var cfgPath = WriteMcpServicesConfig(("mcp-weixin-shop", fakeWxShop.BaseUrl, "none", null, null));
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath, resolver);
        var studioCfg = BuildConfig(new Dictionary<string, string?> { ["Studio:AllowedMediaRoots:0"] = outDir });
        var listingService = new ListingService(db, resolver, catalog, reconciler, tools, NullLogger<ListingService>.Instance, studioCfg);

        // 省略 shopId：应默认选中「简居良品店 (wx_jjlp)」
        var draftReq = new CreateListingDraftRequest(
            ProjectId: JsonSerializer.SerializeToElement(project.Id));
        var (draftStatus, draftBody) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(draftReq, listingService, new DefaultHttpContext()));
        Assert.Equal(200, draftStatus);
        var draftData = draftBody.RootElement.GetProperty("data");
        Assert.Equal("wx_jjlp", draftData.GetProperty("store").GetProperty("shopId").GetString());
        Assert.Equal("draft", draftData.GetProperty("listing").GetProperty("channelStatus").GetString());
        Assert.Equal("wx_prod_100088", draftData.GetProperty("listing").GetProperty("onlineProductId").GetString());
        Assert.Equal("510012", draftData.GetProperty("listing").GetProperty("channelCategoryId").GetString());
        Assert.All(capturedCalls, c => Assert.False(string.IsNullOrWhiteSpace(c.CredHeader)));

        // GET /listings 绝不可包含 AppSecret / AppSecretCipher
        var (listStatus, listBody) = await ExecuteResultAsync(
            await ListingEndpoints.ListListingsAsync(listingService, new DefaultHttpContext()));
        Assert.Equal(200, listStatus);
        var rawListJson = listBody.RootElement.GetRawText();
        Assert.DoesNotContain(secretText, rawListJson, StringComparison.Ordinal);
        Assert.DoesNotContain("appSecret", rawListJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, listBody.RootElement.GetProperty("data").GetProperty("summary").GetProperty("draftCount").GetInt32());

        // Sync：dataType=3 回退 dataType=2 + get_publish_status -> 更新状态为 online
        var savedListing = await db.Queryable<SkuChannelListing>().FirstAsync();
        var (syncStatus, syncBody) = await ExecuteResultAsync(
            await ListingEndpoints.SyncListingAsync(savedListing.Id, listingService, new DefaultHttpContext()));
        Assert.Equal(200, syncStatus);
        Assert.Equal("online", syncBody.RootElement.GetProperty("data").GetProperty("listing").GetProperty("channelStatus").GetString());
        var updatedProject = await db.Queryable<SkuProject>().FirstAsync(p => p.Id == project.Id);
        Assert.Equal("published", updatedProject.Status);
    }

    [Fact]
    public async Task Listing_HandlesStringWeixinErrorCode_AndMarksStoreExpired()
    {
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var cfg = BuildConfig(new Dictionary<string, string?> { ["Security:MasterKey"] = "unit-master-m32-err" });
        var resolver = new StoreCredentialResolver(db, cfg, NullLogger<StoreCredentialResolver>.Instance);

        await db.Insertable(new StoreInstance
        {
            ShopId = "wx_jjlp",
            ShopName = "简居良品店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wxdb00001111222233",
            AppSecretCipher = resolver.EncryptAppSecret("bad-secret"),
            DailyListingLimit = 30,
            DsrScore = 4.80m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommandAsync();

        var project = new SkuProject
        {
            ProjectNo = "SP20261128-ERR1",
            BatchId = "B-ERR1",
            Title = "异常错误码测试款",
            CategoryName = "宠物用品",
            SelectionSource = "manual",
            Status = "creative_ready",
            SuggestedPrice = 29.90m,
            CoverImageUrl = "https://mmecimage.cn/p/ok.jpg",
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new SkuMedia
        {
            ProjectId = project.Id,
            MediaType = "image_main",
            SourceType = "manual",
            Url = "https://mmecimage.cn/p/ok.jpg",
            IsCover = true,
            CreatedAt = now,
        }).ExecuteCommandAsync();

        using var fakeWxShop = new ScriptedMcpHttpServer("mcp-weixin-shop", (toolName, _, _) =>
            JsonSerializer.Serialize(new
            {
                success = false,
                error = new
                {
                    code = "43011", // 字符串 error.code
                    retryable = false,
                    message = "店铺 AppSecret 无效或未配置",
                    hint = "请检查店铺凭证"
                }
            }));
        fakeWxShop.Start();

        var cfgPath = WriteMcpServicesConfig(("mcp-weixin-shop", fakeWxShop.BaseUrl, "none", null, null));
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath, resolver);
        var listingService = new ListingService(db, resolver, catalog, reconciler, tools, NullLogger<ListingService>.Instance);

        var (status, body) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.ProjectNo)),
                listingService,
                new DefaultHttpContext()));

        Assert.Equal(502, status);
        Assert.False(body.RootElement.GetProperty("success").GetBoolean());
        var errMsg = body.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("店铺 AppSecret 无效", errMsg);

        var store = await db.Queryable<StoreInstance>().FirstAsync(s => s.ShopId == "wx_jjlp");
        Assert.Equal("expired", store.AuthStatus);
    }

    /* ------------------------------------------------------------------ */
    /* 4. Real Pipeline Catalog Validation Test                            */
    /* ------------------------------------------------------------------ */

    [Fact]
    public void RealPipelinesDirectory_DouyinCompassFlow_ValidatesWithZeroErrors()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var pipelinesDir = Path.Combine(repoRoot, "pipelines");
        Assert.True(Directory.Exists(pipelinesDir), $"Expected pipelines directory at {pipelinesDir}");

        var catalog = new PipelineCatalog(pipelinesDir, NullLogger<PipelineCatalog>.Instance);
        var issues = catalog.Issues;
        Assert.DoesNotContain(issues, i => string.Equals(i.Level, "error", StringComparison.OrdinalIgnoreCase));

        var recipe = catalog.Get("douyin_compass_flow");
        Assert.NotNull(recipe);
        Assert.True(recipe!.Enabled);
        Assert.Equal("douyin_compass", recipe.TriggerSource);
        Assert.Equal("douyin_compass_flow", catalog.ResolveBySource("douyin_compass")?.PipelineId);

        var stageCodes = recipe.Stages.Select(s => s.Code).ToList();
        Assert.Contains("scout_ingest", stageCodes);
        Assert.Contains("sourcing_1688", stageCodes);
        Assert.Contains("qualification_gate", stageCodes);
        Assert.Contains("creative_media", stageCodes);
        Assert.Contains("push_shop_draft", stageCodes);
        Assert.Contains("publish_online", stageCodes);
        Assert.Equal("listing_0", recipe.FindStage("push_shop_draft")?.Mode);
        Assert.Equal("draft_box", recipe.FindStage("publish_online")?.Mode);
    }

    /* ------------------------------------------------------------------ */
    /* 5. Iteration 2 Regression Tests (Challenger Bug Fixes)              */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task OperationIds_With140CharProjectNo_PreserveDisambiguatorAndAvoidCollision()
    {
        var longAsciiProjectNo = new string('P', 140);
        var longNonAsciiProjectNo = new string('宠', 140);

        // 1. 直接校验 BuildWeixinOperationId (<= 96)
        var wxIds = new[]
        {
            ListingService.BuildWeixinOperationId(longAsciiProjectNo, "up1"),
            ListingService.BuildWeixinOperationId(longAsciiProjectNo, "up2"),
            ListingService.BuildWeixinOperationId(longAsciiProjectNo, "draft"),
            ListingService.BuildWeixinOperationId(longNonAsciiProjectNo, "up1"),
            ListingService.BuildWeixinOperationId(longNonAsciiProjectNo, "draft"),
        };
        Assert.Equal(wxIds.Length, wxIds.Distinct(StringComparer.Ordinal).Count());
        foreach (var opId in wxIds)
        {
            Assert.InRange(opId.Length, 10, 96);
            Assert.Matches(@"^op-[A-Za-z0-9._:-]+$", opId);
        }
        Assert.Contains("-up1-", wxIds[0]);
        Assert.Contains("-up2-", wxIds[1]);
        Assert.Contains("-draft-", wxIds[2]);

        // 2. 端到端验证 CreateDraftAsync 对 140 字符 ProjectNo 不发生 operationId 碰撞
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var outDir = NewTempDir("wizstar-m32-longop-media");
        var imgPath = Path.Combine(outDir, "main.png");
        var detailPath = Path.Combine(outDir, "detail.png");
        File.WriteAllBytes(imgPath, SamplePngBytes);
        File.WriteAllBytes(detailPath, SamplePngBytes);

        var cfg = BuildConfig(new Dictionary<string, string?> { ["Security:MasterKey"] = "unit-master-m32-longop" });
        var resolver = new StoreCredentialResolver(db, cfg, NullLogger<StoreCredentialResolver>.Instance);
        await db.Insertable(new StoreInstance
        {
            ShopId = "wx_jjlp",
            ShopName = "简居良品店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wxdb12345678901111",
            AppSecretCipher = resolver.EncryptAppSecret("secret-longop"),
            DailyListingLimit = 30,
            DsrScore = 4.90m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommandAsync();

        var project = new SkuProject
        {
            ProjectNo = longAsciiProjectNo,
            BatchId = "B-LONG",
            Title = "超长编号幂等验证款",
            CategoryName = "宠物服饰",
            SelectionSource = "douyin_compass",
            Status = "sourced",
            SuggestedPrice = 49.90m,
            CoverImageUrl = imgPath,
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new SkuMedia
        {
            ProjectId = project.Id,
            MediaType = "image_main",
            SourceType = "raw_1688",
            Url = imgPath,
            IsCover = true,
            CreatedAt = now,
        }).ExecuteCommandAsync();
        await db.Insertable(new SkuMedia
        {
            ProjectId = project.Id,
            MediaType = "image_detail",
            SourceType = "raw_1688",
            Url = detailPath,
            IsCover = false,
            CreatedAt = now,
        }).ExecuteCommandAsync();

        var wxSeenOps = new HashSet<string>(StringComparer.Ordinal);
        using var fakeWx = new ScriptedMcpHttpServer("mcp-weixin-shop", (toolName, args, _) =>
        {
            var opId = args.GetProperty("operationId").GetString()!;
            Assert.InRange(opId.Length, 10, 96);
            Assert.Matches(@"^op-[A-Za-z0-9._:-]+$", opId);
            Assert.True(wxSeenOps.Add(opId), $"WeChat Shop operationId collided: {opId}");
            if (toolName == "upload_media")
            {
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { mediaType = "image", url = $"https://mmecimage.cn/p/{wxSeenOps.Count}.png" }
                });
            }
            if (toolName == "save_product_draft")
            {
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { productId = "wx_long_draft_1", listed = false, draft = true }
                });
            }
            throw new InvalidOperationException("Unexpected tool: " + toolName);
        });
        fakeWx.Start();

        var cfgPath = WriteMcpServicesConfig(
            ("mcp-weixin-shop", fakeWx.BaseUrl, "none", null, null));
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath, resolver);
        var studioCfg = BuildConfig(new Dictionary<string, string?> { ["Studio:AllowedMediaRoots:0"] = outDir });
        var studio = new StudioService(db, catalog, reconciler, tools, studioCfg, NullLogger<StudioService>.Instance);
        var listing = new ListingService(db, resolver, catalog, reconciler, tools, NullLogger<ListingService>.Instance, studioCfg, studio);

        var (draftStatus, _) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(longAsciiProjectNo)),
                listing,
                new DefaultHttpContext()));
        Assert.Equal(200, draftStatus);
        Assert.Equal(3, wxSeenOps.Count); // 2 upload_media + 1 save_product_draft
    }

    [Fact]
    public async Task PromoteCandidate_ConcurrentCalls_CreateExactlyOneSkuProject()
    {
        var dbPath = NewTempFile("wizstar-m32-conc-db", ".db");
        long candidateId;
        var extraCandidateIds = new List<long>();
        using (var setupDb = OpenSqliteDb(dbPath))
        {
            setupDb.CodeFirst.InitTables(DbInitializer.RegisteredEntityTypes.ToArray());
            var now = DateTime.UtcNow;
            var candidate = new SelectionCandidate
            {
                TaskId = "TASK-CONC-1",
                SourceServer = "mcp-douyin-compass",
                ProductId = "dy-conc-1",
                Title = "并发立项防重宠物背包",
                TitleNorm = "norm-conc-1",
                ImageUrl = "https://img.alicdn.com/conc1.jpg",
                PriceMinCents = 2500,
                PriceSuggestedCents = 4900,
                PriceMaxCents = 5900,
                Status = "shortlisted",
                CreatedAt = now,
                UpdatedAt = now,
            };
            candidateId = await setupDb.Insertable(candidate).ExecuteReturnBigIdentityAsync();

            for (var i = 0; i < 4; i++)
            {
                var other = new SelectionCandidate
                {
                    TaskId = $"TASK-CONC-OTHER-{i}",
                    SourceServer = "mcp-douyin-compass",
                    ProductId = $"dy-conc-other-{i}",
                    Title = $"并发不同商品-{i}",
                    TitleNorm = $"norm-conc-other-{i}",
                    PriceSuggestedCents = 3900,
                    Status = "shortlisted",
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                extraCandidateIds.Add(await setupDb.Insertable(other).ExecuteReturnBigIdentityAsync());
            }
        }

        // 5 个并发请求（各自独立 SqlSugarScope 连接）同时转正同一候选商品 -> 仅 1 个新建，其余 4 个 alreadyPromoted = true
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 5).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            using var connDb = OpenSqliteDb(dbPath);
            return await ExecuteResultAsync(
                await SourcingWorkbenchEndpoints.PromoteCandidateAsync(
                    candidateId,
                    null,
                    connDb,
                    null,
                    new DefaultHttpContext()));
        })).ToArray();

        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(200, r.StatusCode));
        var newlyPromotedCount = results.Count(r => !r.Body.RootElement.GetProperty("data").GetProperty("alreadyPromoted").GetBoolean());
        var alreadyPromotedCount = results.Count(r => r.Body.RootElement.GetProperty("data").GetProperty("alreadyPromoted").GetBoolean());
        Assert.Equal(1, newlyPromotedCount);
        Assert.Equal(4, alreadyPromotedCount);

        var returnedProjectNos = results
            .Select(r => r.Body.RootElement.GetProperty("data").GetProperty("project").GetProperty("projectNo").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Single(returnedProjectNos);

        // 同时并发转正 4 个不同候选商品 -> ProjectNoAllocationLock 保证生成 4 个互不冲突的 ProjectNo
        var gateOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherTasks = extraCandidateIds.Select(cid => Task.Run(async () =>
        {
            await gateOther.Task;
            using var connDb = OpenSqliteDb(dbPath);
            return await ExecuteResultAsync(
                await SourcingWorkbenchEndpoints.PromoteCandidateAsync(
                    cid,
                    null,
                    connDb,
                    null,
                    new DefaultHttpContext()));
        })).ToArray();

        gateOther.SetResult();
        var otherResults = await Task.WhenAll(otherTasks);
        Assert.All(otherResults, r =>
        {
            Assert.Equal(200, r.StatusCode);
            Assert.False(r.Body.RootElement.GetProperty("data").GetProperty("alreadyPromoted").GetBoolean());
        });

        using var verifyDb = OpenSqliteDb(dbPath);
        var allProjects = await verifyDb.Queryable<SkuProject>().ToListAsync();
        Assert.Equal(5, allProjects.Count); // 1 (from 5 concurrent same-id) + 4 (from 4 different ids)
        Assert.Equal(5, allProjects.Select(p => p.ProjectNo).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void BusinessDataGuard_Truncate_DoesNotSplitUtf16SurrogatePairs()
    {
        var input = new string('a', 254) + "🐶";
        var truncated = BusinessDataGuard.Truncate(input, 255);

        Assert.NotNull(truncated);
        Assert.Equal(254, truncated!.Length);
        Assert.False(char.IsHighSurrogate(truncated[^1]));
        Assert.Equal(new string('a', 254), truncated);

        // 恰好完整容纳 surrogate pair (253 + 2 = 255) 时不得多截
        var exactFit = new string('a', 253) + "🐶";
        var truncatedExact = BusinessDataGuard.Truncate(exactFit, 255);
        Assert.Equal(255, truncatedExact!.Length);
        Assert.Equal(exactFit, truncatedExact);

        // maxLen = 1 时单个 emoji 不得留下孤立高代理
        var singleEmoji = BusinessDataGuard.Truncate("🐶", 1);
        Assert.Equal(string.Empty, singleEmoji);

        // TruncateRequired 同样保证不残留孤立高代理
        var reqResult = BusinessDataGuard.TruncateRequired(input, 255, "fallback");
        Assert.Equal(254, reqResult.Length);
        Assert.False(char.IsHighSurrogate(reqResult[^1]));
    }

    [Fact]
    public async Task ListingCreateDraft_ExplicitUnknownShopIdReturns404_MissingDefaultStoreReturns400()
    {
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var cfg = BuildConfig(new Dictionary<string, string?> { ["Security:MasterKey"] = "unit-master-m32-404" });
        var resolver = new StoreCredentialResolver(db, cfg, NullLogger<StoreCredentialResolver>.Instance);

        var project = new SkuProject
        {
            ProjectNo = "SP20261129-SHOP404",
            BatchId = "B-404",
            Title = "宠物毛衣",
            CategoryName = "宠物服饰",
            SelectionSource = "manual",
            Status = "creative_ready",
            SuggestedPrice = 39.90m,
            CoverImageUrl = "https://mmecimage.cn/p/ok.jpg",
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();

        var cfgPath = WriteMcpServicesConfig();
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath, resolver);
        var listingService = new ListingService(db, resolver, catalog, reconciler, tools, NullLogger<ListingService>.Instance);

        var (notFoundCode, _) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.Id), ShopId: "nonexistent_shop_999"),
                listingService,
                new DefaultHttpContext()));
        Assert.Equal(404, notFoundCode);

        var (badReqCode, _) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.Id), ShopId: null),
                listingService,
                new DefaultHttpContext()));
        Assert.Equal(400, badReqCode);
    }

    [Fact]
    public async Task ListingService_TryCompressLocalImageForWeChatAsync_CompressesOversizedLocalBmp_AndSkipsSmallOrRemote()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"wx_compress_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string? compressed = null;
        try
        {
            Assert.Null(await ListingService.TryCompressLocalImageForWeChatAsync(
                "https://example.com/a.jpg", NullLogger<ListingService>.Instance, CancellationToken.None));
            Assert.Null(await ListingService.TryCompressLocalImageForWeChatAsync(
                Path.Combine(tempDir, "missing.jpg"), NullLogger<ListingService>.Instance, CancellationToken.None));

            var smallPath = Path.Combine(tempDir, "small.jpg");
            await File.WriteAllBytesAsync(smallPath, new byte[1024]);
            Assert.Null(await ListingService.TryCompressLocalImageForWeChatAsync(
                smallPath, NullLogger<ListingService>.Instance, CancellationToken.None, allowedMediaRoots: [tempDir]));

            // Generate a valid 1000x1000 24-bit uncompressed BMP (~3.0 MB > WeChatMaxUploadImageBytes)
            const int width = 1000;
            const int height = 1000;
            const int pixelBytes = width * height * 3;
            var bmp = new byte[54 + pixelBytes];
            bmp[0] = (byte)'B';
            bmp[1] = (byte)'M';
            BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
            BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
            BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
            BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), width);
            BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), height);
            BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
            BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
            for (var i = 54; i < bmp.Length; i += 3)
            {
                bmp[i] = (byte)((i * 31) & 0xFF);
                bmp[i + 1] = (byte)((i * 17) & 0xFF);
                bmp[i + 2] = (byte)((i * 7) & 0xFF);
            }

            var bigBmpPath = Path.Combine(tempDir, "oversized.bmp");
            await File.WriteAllBytesAsync(bigBmpPath, bmp);
            compressed = await ListingService.TryCompressLocalImageForWeChatAsync(
                bigBmpPath, NullLogger<ListingService>.Instance, CancellationToken.None, allowedMediaRoots: [tempDir]);

            Assert.NotNull(compressed);
            Assert.True(File.Exists(compressed));
            Assert.InRange(new FileInfo(compressed).Length, 1, ListingService.WeChatMaxUploadImageBytes);
        }
        finally
        {
            if (compressed is not null && File.Exists(compressed))
            {
                try { File.Delete(compressed); } catch { }
            }
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task ListingService_CreateDraft_Long48CharJpgStemOverLimit_UsesDistinctTempPathAndPreservesOriginalFile()
    {
        var tempDir = NewTempDir("wizstar-m32-longjpg");
        var bmpPath = Path.Combine(tempDir, "seed.bmp");
        var stem48 = new string('a', 48);
        var longJpgPath = Path.Combine(tempDir, $"{stem48}.jpg");

        // Build a 1600x1600 noisy 24-bit BMP and encode high-quality JPEG (> 1.85MB)
        const int width = 1600;
        const int height = 1600;
        const int pixelBytes = width * height * 3;
        var bmp = new byte[54 + pixelBytes];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2, 4), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18, 4), width);
        BitConverter.TryWriteBytes(bmp.AsSpan(22, 4), height);
        BitConverter.TryWriteBytes(bmp.AsSpan(26, 2), (ushort)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28, 2), (ushort)24);
        var rng = new Random(42);
        rng.NextBytes(bmp.AsSpan(54));
        await File.WriteAllBytesAsync(bmpPath, bmp);

        using (var genProc = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            }
        })
        {
            genProc.StartInfo.ArgumentList.Add("-y");
            genProc.StartInfo.ArgumentList.Add("-i");
            genProc.StartInfo.ArgumentList.Add(bmpPath);
            genProc.StartInfo.ArgumentList.Add("-q:v");
            genProc.StartInfo.ArgumentList.Add("1");
            genProc.StartInfo.ArgumentList.Add(longJpgPath);
            Assert.True(genProc.Start());
            await genProc.WaitForExitAsync();
            Assert.Equal(0, genProc.ExitCode);
        }

        var originalLen = new FileInfo(longJpgPath).Length;
        Assert.True(originalLen > ListingService.WeChatMaxUploadImageBytes, $"Expected > 1.85MB JPEG, got {originalLen}");

        // 1. Direct helper check: tempPath != source and retains .wx_<guid>.jpg
        var compressed = await ListingService.TryCompressLocalImageForWeChatAsync(
            longJpgPath, NullLogger<ListingService>.Instance, CancellationToken.None, allowedMediaRoots: [tempDir]);
        Assert.NotNull(compressed);
        Assert.False(string.Equals(compressed, longJpgPath, StringComparison.OrdinalIgnoreCase));
        Assert.Matches(@"\.wx_[0-9a-f]{32}\.jpg$", Path.GetFileName(compressed!));
        Assert.True(File.Exists(compressed));
        Assert.InRange(new FileInfo(compressed).Length, 1, ListingService.WeChatMaxUploadImageBytes);
        Assert.Equal(originalLen, new FileInfo(longJpgPath).Length);
        File.Delete(compressed!);

        // 2. Full CreateDraftAsync check: uploads compressed temp, cleans .wx_*.jpg, preserves original source file
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var cfg = BuildConfig(new Dictionary<string, string?> { ["Security:MasterKey"] = "unit-master-m32-longjpg" });
        var resolver = new StoreCredentialResolver(db, cfg, NullLogger<StoreCredentialResolver>.Instance);
        await db.Insertable(new StoreInstance
        {
            ShopId = "wx_jjlp",
            ShopName = "简居良品店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wxdb12345678902222",
            AppSecretCipher = resolver.EncryptAppSecret("secret-longjpg"),
            DailyListingLimit = 30,
            DsrScore = 4.90m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommandAsync();

        var project = new SkuProject
        {
            ProjectNo = "SP20261130-LONGJPG",
            BatchId = "B-LONGJPG",
            Title = "长文件名大图压图保护测试",
            CategoryName = "宠物服饰",
            SelectionSource = "douyin_compass",
            Status = "creative_ready",
            SuggestedPrice = 49.90m,
            CoverImageUrl = longJpgPath,
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();
        await db.Insertable(new SkuMedia
        {
            ProjectId = project.Id,
            MediaType = "image_main",
            SourceType = "ai_generated",
            Url = longJpgPath,
            IsCover = true,
            CreatedAt = now,
        }).ExecuteCommandAsync();

        var uploadedLocalPaths = new List<string>();
        using var fakeWx = new ScriptedMcpHttpServer("mcp-weixin-shop", (toolName, args, _) =>
        {
            if (toolName == "upload_media")
            {
                var p = args.GetProperty("source").GetString()!;
                uploadedLocalPaths.Add(p);
                Assert.False(string.Equals(p, longJpgPath, StringComparison.OrdinalIgnoreCase));
                Assert.Matches(@"\.wx_[0-9a-f]{32}\.jpg$", Path.GetFileName(p));
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { mediaType = "image", url = "https://mmecimage.cn/p/compressed_ok.jpg" }
                });
            }
            if (toolName == "save_product_draft")
            {
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { productId = "wx_longjpg_draft_1", listed = false, draft = true }
                });
            }
            throw new InvalidOperationException("Unexpected tool: " + toolName);
        });
        fakeWx.Start();

        var cfgPath = WriteMcpServicesConfig(("mcp-weixin-shop", fakeWx.BaseUrl, "none", null, null));
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath, resolver);
        var studioCfg = BuildConfig(new Dictionary<string, string?> { ["Studio:AllowedMediaRoots:0"] = tempDir });
        var listing = new ListingService(db, resolver, catalog, reconciler, tools, NullLogger<ListingService>.Instance, studioCfg);

        var (status, body) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.ProjectNo)),
                listing,
                new DefaultHttpContext()));

        Assert.Equal(200, status);
        Assert.True(body.RootElement.GetProperty("success").GetBoolean());
        Assert.Single(uploadedLocalPaths);
        Assert.True(File.Exists(longJpgPath), "Original >=48-char .jpg source file must be preserved");
        Assert.Equal(originalLen, new FileInfo(longJpgPath).Length);
        Assert.Empty(Directory.GetFiles(tempDir, "*.wx_*.jpg"));
    }

    [Fact]
    public async Task T5_03_ListingCreateDraft_RejectsDisallowedLocalHeadDetailVideoPaths_BeforeFfmpegOrMcp()
    {
        using var db = CreateSqliteDb();
        var now = DateTime.UtcNow;
        var allowedDir = NewTempDir("wizstar-m32-t503-allow");
        var outsideDir = NewTempDir("wizstar-m32-t503-out");

        var allowedImg = Path.Combine(allowedDir, "ok.png");
        File.WriteAllBytes(allowedImg, SamplePngBytes);

        // 构造一个 >1.85MB 的越权路径，确认既不会写 .wx_*.jpg 进 outsideDir 也不会调 upload_media
        var outsideImg = Path.Combine(outsideDir, "secret_big.png");
        File.WriteAllBytes(outsideImg, new byte[ListingService.WeChatMaxUploadImageBytes + 1024]);
        var outsideVid = Path.Combine(outsideDir, "secret.mp4");
        File.WriteAllBytes(outsideVid, SampleMp4Bytes);

        var cfg = BuildConfig(new Dictionary<string, string?>
        {
            ["Security:MasterKey"] = "unit-master-t503",
            ["Studio:AllowedMediaRoots:0"] = allowedDir,
        });
        var resolver = new StoreCredentialResolver(db, cfg, NullLogger<StoreCredentialResolver>.Instance);
        await db.Insertable(new StoreInstance
        {
            ShopId = "wx_jjlp",
            ShopName = "简居良品店",
            Platform = "weixin_shop",
            AuthStatus = "valid",
            AppId = "wxdb00000000005031",
            AppSecretCipher = resolver.EncryptAppSecret("secret-t503"),
            DailyListingLimit = 30,
            DsrScore = 4.90m,
            CreatedAt = now,
            UpdatedAt = now,
        }).ExecuteCommandAsync();

        var project = new SkuProject
        {
            ProjectNo = "SP-T503",
            BatchId = "B-T503",
            Title = "路径白名单测试商品",
            CategoryName = "宠物服饰",
            SelectionSource = "manual",
            Status = "creative_ready",
            SuggestedPrice = 49.90m,
            CoverImageUrl = allowedImg,
            CreatedAt = now,
            UpdatedAt = now,
        };
        project.Id = await db.Insertable(project).ExecuteReturnBigIdentityAsync();

        var mcpCalls = 0;
        using var fakeWx = new ScriptedMcpHttpServer("mcp-weixin-shop", (_, _, _) =>
        {
            Interlocked.Increment(ref mcpCalls);
            return JsonSerializer.Serialize(new { success = true, data = new { url = "https://mmecimage.cn/p/ok.png" } });
        });
        fakeWx.Start();

        var cfgPath = WriteMcpServicesConfig(("mcp-weixin-shop", fakeWx.BaseUrl, "none", null, null));
        var (catalog, reconciler, tools) = BuildMcpInfra(cfgPath, resolver);
        var studio = new StudioService(db, catalog, reconciler, tools, cfg, NullLogger<StudioService>.Instance);
        var listing = new ListingService(db, resolver, catalog, reconciler, tools, NullLogger<ListingService>.Instance, cfg, studio);

        // 1) HeadImgs 越权
        var (sHead, bHead) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.Id), HeadImgs: [outsideImg]),
                listing,
                new DefaultHttpContext()));
        Assert.Equal(403, sHead);
        Assert.False(bHead.RootElement.GetProperty("success").GetBoolean());

        // 2) DetailImgs 越权（HeadImgs 合法）
        var (sDetail, bDetail) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.Id), HeadImgs: ["https://mmecimage.cn/p/ok.png"], DetailImgs: [outsideImg]),
                listing,
                new DefaultHttpContext()));
        Assert.Equal(403, sDetail);
        Assert.False(bDetail.RootElement.GetProperty("success").GetBoolean());

        // 3) HeadVideos 越权（HeadImgs 合法）
        var (sVideo, bVideo) = await ExecuteResultAsync(
            await ListingEndpoints.CreateDraftAsync(
                new CreateListingDraftRequest(JsonSerializer.SerializeToElement(project.Id), HeadImgs: ["https://mmecimage.cn/p/ok.png"], HeadVideos: outsideVid),
                listing,
                new DefaultHttpContext()));
        Assert.Equal(403, sVideo);
        Assert.False(bVideo.RootElement.GetProperty("success").GetBoolean());

        // 4) TryCompressLocalImageForWeChatAsync 直接拦截越权路径，不调用 ffmpeg 且不写入 .wx_*.jpg
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ListingService.TryCompressLocalImageForWeChatAsync(
                outsideImg, NullLogger<ListingService>.Instance, CancellationToken.None, allowedMediaRoots: [allowedDir]));
        Assert.Empty(Directory.GetFiles(outsideDir, "*.wx_*.jpg"));
        Assert.Equal(0, mcpCalls);
    }

    [Fact]
    public async Task T5_09_TryCompressLocalImageForWeChatAsync_RejectsAndCleansTempWhenStillExceedsWeChatLimit()
    {
        var tempDir = NewTempDir("wizstar-m32-t509");
        var bigPath = Path.Combine(tempDir, "huge_3mb.png");
        await File.WriteAllBytesAsync(bigPath, new byte[3_000_000]);

        string? capturedTempPath = null;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ListingService.TryCompressLocalImageForWeChatAsync(
                bigPath,
                NullLogger<ListingService>.Instance,
                CancellationToken.None,
                allowedMediaRoots: [tempDir],
                ffmpegPassRunner: async (_, outPath, _, _, ct) =>
                {
                    capturedTempPath = outPath;
                    // 模拟 3MB -> 2.2MB（小于原图但仍大于 WeChatMaxUploadImageBytes 1.85MB）
                    await File.WriteAllBytesAsync(outPath, new byte[2_200_000], ct);
                    return true;
                }));

        Assert.Contains(ListingService.WeChatMaxUploadImageBytes.ToString(CultureInfo.InvariantCulture), ex.Message);
        Assert.NotNull(capturedTempPath);
        Assert.False(File.Exists(capturedTempPath), "超限临时文件必须在抛错前清理");
        Assert.Empty(Directory.GetFiles(tempDir, "*.wx_*.jpg"));
    }

    [Fact]
    public void T5_12_BusinessDataGuardParseMcpError_AlignsWithStoreEndpointsParseMcpVerifyError()
    {
        var cases = new (string Raw, bool ExpectedIsCredential)[]
        {
            ("""{"jsonrpc":"2.0","id":null,"error":{"code":-32001,"message":"[41001] 签名不匹配","data":{"contractCode":"41001","hint":"check hmac"}}}""", false),
            ("""{"success":false,"error":{"code":"41001","message":"[41001] 签名不匹配"}}""", false),
            ("""{"success":false,"error":{"code":"43011","data":{"contractCode":"41001"},"message":"[41001] BAD_SIGNATURE"}}""", false),
            ("""{"success":false,"error":{"code":"43011","message":"access_token 无效","details":{"errcode":41001,"errmsg":"invalid credential"}}}""", true),
            ("""{"success":false,"error":{"code":"43011","message":"店铺 AppSecret 无效或未配置"}}""", true),
            ("""{"success":false,"error":{"code":"43010","message":"商品类目错误","details":{"errcode":10020065}}}""", false),
        };

        foreach (var (raw, expectedCred) in cases)
        {
            var guardRes = BusinessDataGuard.ParseMcpError(raw);
            var storeRes = StoreEndpoints.ParseMcpVerifyError(raw);
            Assert.Equal(expectedCred, guardRes.IsCredentialError);
            Assert.Equal(storeRes.IsCredentialError, guardRes.IsCredentialError);
            Assert.Equal(storeRes.Message, guardRes.Message);
        }
    }

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class ScriptedMcpHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _serverName;
        private readonly Func<string, JsonElement, string?, string> _handler;
        private readonly Func<string, JsonElement, (int StatusCode, string Body)?>? _rawHttpOverride;

        public string BaseUrl { get; }

        public ScriptedMcpHttpServer(
            string serverName,
            Func<string, JsonElement, string> handler,
            Func<string, JsonElement, (int StatusCode, string Body)?>? rawHttpOverride = null)
            : this(serverName, (tool, args, _) => handler(tool, args), rawHttpOverride)
        {
        }

        public ScriptedMcpHttpServer(
            string serverName,
            Func<string, JsonElement, string?, string> handler,
            Func<string, JsonElement, (int StatusCode, string Body)?>? rawHttpOverride = null)
        {
            _serverName = serverName;
            _handler = handler;
            _rawHttpOverride = rawHttpOverride;
            using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/mcp";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        }

        public void Start()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); }
                    catch { return; }
                    try { await HandleAsync(ctx); } catch { }
                }
            });
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET" && ctx.Request.Url!.AbsolutePath == "/mcp/healthz")
            {
                await WriteJsonAsync(ctx.Response, 200, new { status = "ok" });
                return;
            }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : (long?)null;
            var method = doc.RootElement.GetProperty("method").GetString();

            switch (method)
            {
                case "initialize":
                    await WriteJsonAsync(ctx.Response, 200, new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            protocolVersion = McpJsonRpcClient.ProtocolVersion,
                            capabilities = new { tools = new { } },
                            serverInfo = new { name = _serverName, version = "1.0.0" }
                        }
                    });
                    break;
                case "notifications/initialized":
                    ctx.Response.StatusCode = 202;
                    ctx.Response.Close();
                    break;
                case "tools/list":
                    await WriteJsonAsync(ctx.Response, 200, new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new { tools = Array.Empty<object>() }
                    });
                    break;
                case "tools/call":
                    var p = doc.RootElement.GetProperty("params");
                    var toolName = p.GetProperty("name").GetString() ?? string.Empty;
                    var args = p.GetProperty("arguments");
                    if (_rawHttpOverride?.Invoke(toolName, args) is { } rawResp)
                    {
                        var rawBytes = Encoding.UTF8.GetBytes(rawResp.Body);
                        ctx.Response.StatusCode = rawResp.StatusCode;
                        ctx.Response.ContentType = "application/json; charset=utf-8";
                        ctx.Response.ContentLength64 = rawBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(rawBytes);
                        ctx.Response.Close();
                        break;
                    }
                    var credHeader = ctx.Request.Headers["X-Shop-Credential"];
                    var envelopeJson = _handler(toolName, args, credHeader);
                    var isError = false;
                    try
                    {
                        using var envDoc = JsonDocument.Parse(envelopeJson);
                        if (envDoc.RootElement.TryGetProperty("success", out var okProp)
                            && okProp.ValueKind == JsonValueKind.False)
                        {
                            isError = true;
                        }
                    }
                    catch { }

                    await WriteJsonAsync(ctx.Response, 200, new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            content = new[] { new { type = "text", text = envelopeJson } },
                            isError
                        }
                    });
                    break;
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes);
            resp.Close();
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            GC.SuppressFinalize(this);
        }
    }
}
