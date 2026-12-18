using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Wizstar.E2E.Harness;

public static class E2ETestHelpers
{
    // Valid 1x1 PNG binary (67 bytes)
    public static byte[] CreateTinyPngBytes() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    public static byte[] CreateSolidPngBytes(int width = 800, int height = 800, byte r = 240, byte g = 180, byte b = 120)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);

        // Build raw RGBA scanlines (filter byte 0 + width * 4 bytes per row)
        var stride = 1 + (width * 4);
        var raw = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            raw[rowOffset] = 0; // None filter
            for (var x = 0; x < width; x++)
            {
                var px = rowOffset + 1 + (x * 4);
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
                raw[px + 3] = 255;
            }
        }

        byte[] idat;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(raw, 0, raw.Length);
            }
            idat = compressed.ToArray();
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(ms, "IHDR"u8, ihdr);
        WritePngChunk(ms, "IDAT"u8, idat);
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        output.Write(lenBuf);
        output.Write(chunkType);
        output.Write(data);

        var crc = 0xFFFFFFFFu;
        crc = UpdatePngCrc32(crc, chunkType);
        crc = UpdatePngCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        output.Write(crcBuf);
    }

    private static uint UpdatePngCrc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return crc;
    }

    public static byte[] CreateTinyGifBytes() =>
        "GIF89a\x01\x00\x01\x00\x80\x00\x00\x00\x00\x00\xFF\xFF\xFF!\xF9\x04\x01\x00\x00\x00\x00,\x00\x00\x00\x00\x01\x00\x01\x00\x00\x02\x02D\x01\x00;"u8.ToArray();

    public static byte[] CreateTinyMp4StubBytes() =>
    [
        0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, // ftyp
        0x69, 0x73, 0x6F, 0x6D, 0x00, 0x00, 0x02, 0x00, // isom
        0x69, 0x73, 0x6F, 0x6D, 0x69, 0x73, 0x6F, 0x32, // isomiso2
        0x00, 0x00, 0x00, 0x08, 0x6D, 0x64, 0x61, 0x74, // mdat
    ];

    public static async Task<T> WaitUntilAsync<T>(
        Func<Task<(bool Done, T Value)>> poll,
        TimeSpan timeout,
        TimeSpan interval,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(poll);
        var deadline = DateTimeOffset.UtcNow + timeout;
        T lastValue = default!;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (done, value) = await poll();
            lastValue = value;
            if (done)
            {
                return value;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException($"WaitUntilAsync timed out after {timeout.TotalSeconds:F1}s (last={lastValue}).");
            }

            await Task.Delay(interval, ct);
        }
    }

    public static async Task<MockPipelineFixture> StartMockPipelineStackAsync(
        string? seedApiKeyFilePath = null,
        string hmacKeyId = "shop-1",
        string hmacSecret = "harness-wxshop-secret",
        int maxResultChars = 16000,
        CancellationToken ct = default)
    {
        var upstream = await MockWeChatUpstreamServer.StartAsync(ct);
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(upstream.BaseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(15),
        };

        var compass = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            ServerName = "mock-mcp-douyin-compass",
            RequireSessionId = true,
        }, ct);
        compass.ClearTools();
        compass.RegisterTool(new MockMcpToolDefinition(
            "get_compass_product_rank",
            "Extracts up to Top 200 items from Douyin Compass rankings.",
            "read",
            (args, _) =>
            {
                var limit = Math.Clamp(args["limit"]?.GetValue<int?>() ?? 200, 1, 200);
                var keyword = args["keyword"]?.GetValue<string>() ?? "宠物衣服";
                var topArr = new JsonArray();
                for (var i = 1; i <= limit; i++)
                {
                    topArr.Add(new JsonObject
                    {
                        ["rank"] = i,
                        ["productId"] = $"dy_pet_{i:D4}",
                        ["title"] = $"{keyword}冬季加绒保暖款_{i:D3}_{new string('棉', 36)}",
                        ["imageUrl"] = $"https://p3-aio.ecombdimg.com/pet_{i:D4}.jpg",
                        ["priceMinCents"] = 2500 + (i % 10) * 100,
                        ["priceSuggestedCents"] = 3900 + (i % 10) * 100,
                        ["priceMaxCents"] = 4900 + (i % 10) * 100,
                        ["orders"] = 1000 - i * 3,
                    });
                }
                return Task.FromResult(new JsonObject
                {
                    ["keyword"] = keyword,
                    ["rankType"] = "hot",
                    ["total"] = topArr.Count,
                    ["topLimit"] = limit,
                    ["truncated"] = false,
                    ["capturedRows"] = topArr.Count,
                    ["top"] = topArr,
                });
            }));

        var mcp1688 = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            ServerName = "mock-mcp-1688",
            RequireSessionId = false,
        }, ct);
        mcp1688.ClearTools();
        mcp1688.RegisterTool(new MockMcpToolDefinition(
            "search_by_image",
            "Image search on 1688.",
            "read",
            (_, _) => Task.FromResult(new JsonObject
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
            })));
        mcp1688.RegisterTool(new MockMcpToolDefinition(
            "search_products",
            "Keyword search on 1688.",
            "read",
            (_, _) => Task.FromResult(new JsonObject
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
            })));
        mcp1688.RegisterTool(new MockMcpToolDefinition(
            "get_offer",
            "Full 1688 product offer details.",
            "read",
            (args, _) =>
            {
                var offerId = args["offerId"]?.GetValue<string>() ?? "674199987929";
                return Task.FromResult(new JsonObject
                {
                    ["offerId"] = offerId,
                    ["url"] = $"https://detail.1688.com/offer/{offerId}.html",
                    ["title"] = "宠物保暖加绒卫衣厂家直销",
                    ["price"] = 9.5,
                    ["mainImages"] = new JsonArray
                    {
                        $"https://cbu01.alicdn.com/img/ibank/{offerId}_m1.jpg",
                        $"https://cbu01.alicdn.com/img/ibank/{offerId}_m2.jpg",
                    },
                    ["detailImages"] = new JsonArray
                    {
                        $"https://cbu01.alicdn.com/img/ibank/{offerId}_d1.jpg",
                    },
                    ["description"] = "加绒保暖宠物卫衣",
                    ["videoUrl"] = $"https://cloud.video.taobao.com/play/u/{offerId}.mp4",
                    ["moq"] = 2,
                    ["freight"] = 1.5,
                    ["location"] = new JsonObject { ["province"] = "浙江", ["city"] = "金华" },
                    ["supplier"] = new JsonObject
                    {
                        ["name"] = "义乌宠衣源头厂",
                        ["shopUrl"] = "https://shop123.1688.com",
                        ["years"] = 6,
                        ["verified"] = true,
                        ["tags"] = new JsonArray { "实力商家", "源头工厂" },
                    },
                    ["sku"] = "S/M/L",
                    ["skus"] = new JsonArray
                    {
                        new JsonObject { ["skuId"] = "sku_s", ["specText"] = "S码", ["price"] = 9.5, ["stock"] = 500, ["imageUrl"] = $"https://cbu01.alicdn.com/img/ibank/{offerId}_m1.jpg" },
                        new JsonObject { ["skuId"] = "sku_m", ["specText"] = "M码", ["price"] = 10.5, ["stock"] = 300, ["imageUrl"] = $"https://cbu01.alicdn.com/img/ibank/{offerId}_m2.jpg" },
                    },
                });
            }));

        var wxShop = await MockMcpContractServer.StartAsync(new MockMcpContractOptions
        {
            ServerName = "mock-mcp-weixin-shop",
            RequireSessionId = true,
            HmacKeyId = hmacKeyId,
            HmacSecret = hmacSecret,
            RequireShopCredential = true,
        }, ct);
        wxShop.ClearTools();

        async Task<string> GetWeChatTokenAsync(ShopCredentialInfo cred)
        {
            var payload = new { grant_type = "client_credential", appid = cred.AppId, secret = cred.AppSecret ?? string.Empty };
            using var resp = await http.PostAsync(
                "/cgi-bin/stable_token",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("errcode", out var ec) && ec.GetInt32() != 0)
            {
                var code = ec.GetInt32();
                var msg = doc.RootElement.TryGetProperty("errmsg", out var em) ? em.GetString() : "token error";
                throw new MockContractToolException(43010, $"UPSTREAM_CREDENTIAL {code}: {msg}");
            }
            return doc.RootElement.GetProperty("access_token").GetString()!;
        }

        wxShop.RegisterTool(new MockMcpToolDefinition(
            "search_products",
            "Search WeChat Shop products",
            "read",
            async (args, cred) =>
            {
                if (cred is null) throw new MockContractToolException(43011, "Missing credential");
                var tok = await GetWeChatTokenAsync(cred);
                using var resp = await http.PostAsync(
                    $"/channels/ec/product/list/get?access_token={Uri.EscapeDataString(tok)}",
                    new StringContent(JsonSerializer.Serialize(new { page_size = 10, status = args["status"]?.GetValue<int?>() ?? 5 }), Encoding.UTF8, "application/json"),
                    ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(raw);
                var total = doc.RootElement.TryGetProperty("total_num", out var tn) ? tn.GetInt32() : 0;
                return new JsonObject
                {
                    ["items"] = new JsonArray(),
                    ["total"] = total,
                    ["page"] = args["page"]?.GetValue<int?>() ?? 1,
                    ["pageSize"] = args["pageSize"]?.GetValue<int?>() ?? 10,
                    ["scanned"] = 0,
                    ["hasMore"] = false,
                    ["status"] = args["status"]?.GetValue<int?>() ?? 5,
                    ["dataType"] = args["dataType"]?.GetValue<int?>() ?? 1,
                };
            }));

        wxShop.RegisterTool(new MockMcpToolDefinition(
            "upload_media",
            "Upload media to WeChat CDN",
            "write",
            async (args, cred) =>
            {
                if (cred is null) throw new MockContractToolException(43011, "Missing credential");
                var tok = await GetWeChatTokenAsync(cred);
                var b64 = args["base64"]?.GetValue<string>();
                var bytes = !string.IsNullOrWhiteSpace(b64) ? Convert.FromBase64String(b64) : CreateTinyPngBytes();
                using var form = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(bytes);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(fileContent, "media", args["fileName"]?.GetValue<string>() ?? "upload.png");

                using var resp = await http.PostAsync($"/shop/ec/basics/img/upload?access_token={Uri.EscapeDataString(tok)}&upload_type=0", form, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(raw);
                var pic = doc.RootElement.GetProperty("pic_file");
                return new JsonObject
                {
                    ["mediaId"] = pic.GetProperty("media_id").GetString(),
                    ["imgUrl"] = pic.GetProperty("img_url").GetString(),
                };
            }));

        wxShop.RegisterTool(new MockMcpToolDefinition(
            "save_product_draft",
            "Create WeChat Shop draft product (listing=0).",
            "write",
            async (args, cred) =>
            {
                if (cred is null) throw new MockContractToolException(43011, "Missing credential");
                var tok = await GetWeChatTokenAsync(cred);
                var listing = args["listing"]?.GetValue<int?>() ?? 0;
                var title = args["title"]?.GetValue<string>() ?? "宠物保暖卫衣";
                var headImgs = args["headImgs"]?.DeepClone() ?? new JsonArray("https://mmecimage.cn/p/mock/default.jpg");
                var payload = new JsonObject
                {
                    ["title"] = title,
                    ["listing"] = listing,
                    ["head_imgs"] = headImgs,
                    ["cats"] = new JsonArray { new JsonObject { ["cat_id"] = "381003" } },
                    ["extra_service"] = new JsonObject { ["seven_day_return"] = 1 },
                };
                using var resp = await http.PostAsync(
                    $"/channels/ec/product/add?access_token={Uri.EscapeDataString(tok)}",
                    new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
                    ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(raw);
                var pid = doc.RootElement.GetProperty("data").GetProperty("product_id").GetString()!;
                return new JsonObject
                {
                    ["productId"] = pid,
                    ["action"] = "created",
                    ["listed"] = listing == 1,
                    ["draft"] = listing == 0,
                };
            }));

        wxShop.RegisterTool(new MockMcpToolDefinition(
            "get_product_detail",
            "Query WeChat Shop product/draft detail.",
            "read",
            async (args, cred) =>
            {
                if (cred is null) throw new MockContractToolException(43011, "Missing credential");
                var tok = await GetWeChatTokenAsync(cred);
                var pid = args["productId"]?.GetValue<string>() ?? string.Empty;
                var dataType = args["dataType"]?.GetValue<int?>() ?? 2;
                using var resp = await http.PostAsync(
                    $"/channels/ec/product/get?access_token={Uri.EscapeDataString(tok)}",
                    new StringContent(JsonSerializer.Serialize(new { product_id = pid, data_type = dataType }), Encoding.UTF8, "application/json"),
                    ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("errcode", out var ec) && ec.GetInt32() != 0)
                {
                    throw new MockContractToolException(43010, doc.RootElement.GetProperty("errmsg").GetString() ?? "not found");
                }
                var hasOnline = doc.RootElement.TryGetProperty("product", out _);
                var hasDraft = doc.RootElement.TryGetProperty("edit_product", out var ep);
                var title = hasDraft && ep.TryGetProperty("title", out var tEl) ? tEl.GetString() : "宠物保暖卫衣";
                return new JsonObject
                {
                    ["productId"] = pid,
                    ["title"] = title,
                    ["online"] = hasOnline,
                    ["hasDraft"] = hasDraft,
                    ["headImgs"] = new JsonArray(),
                    ["skus"] = new JsonArray(),
                };
            }));

        var api = await MockWizstarApiContractServer.StartAsync(new MockWizstarApiOptions
        {
            MaxResultChars = maxResultChars,
            McpCompassBaseUrl = compass.BaseUrl,
            Mcp1688BaseUrl = mcp1688.BaseUrl,
            McpWxShopBaseUrl = wxShop.BaseUrl,
            WxShopHmacKeyId = hmacKeyId,
            WxShopHmacSecret = hmacSecret,
            SeedApiKeyFilePath = seedApiKeyFilePath,
        }, ct);

        return new MockPipelineFixture(upstream, compass, mcp1688, wxShop, api, http);
    }

    public static async Task<WizstarApiClient> CreateAuthenticatedLiveClientAsync(
        E2ETestConfig config,
        bool requireLiveChatMode = false,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var client = new WizstarApiClient(config.WizstarApiUrl, config.ApiToken, timeout ?? TimeSpan.FromSeconds(120));
        var health = await client.CheckHealthAsync(ct);
        Assert.True(health.IsOkEnvelope, $"Live /api/health failed ({health.StatusCode}): {health.RawBody}");
        ContractValidators.ValidateApiEnvelope(JsonSerializer.SerializeToElement(health.Envelope, WizstarApiClient.WireJsonOptions), expectSuccess: true);

        if (requireLiveChatMode)
        {
            var chatMode = health.Envelope!.Data.TryGetProperty("chatMode", out var cm) ? cm.GetString() : null;
            Assert.Equal("live", chatMode);
        }

        if (!client.HasBearerToken)
        {
            var login = await client.LoginAsync(config.ApiUser, config.ApiPassword, ct);
            Assert.True(login.IsOkEnvelope, $"Live /api/auth/login failed ({login.StatusCode}): {login.RawBody}");
        }

        return client;
    }

    public static async Task<WizstarApiClient> CreateAuthenticatedHarnessClientAsync(
        MockWizstarApiContractServer server,
        CancellationToken ct = default)
    {
        var client = new WizstarApiClient(server.BaseUrl, timeout: TimeSpan.FromSeconds(30));
        var login = await client.LoginAsync("admin", "admin123", ct);
        Assert.True(login.IsOkEnvelope);
        return client;
    }

    public static async Task<StaticHttpServer> StartStaticHttpServerAsync(
        Func<HttpContext, Task> handler,
        CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        app.Map("/{**catchAll}", handler);
        await app.StartAsync(ct);

        var server = app.Services.GetRequiredService<IServer>();
        var url = server.Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
        return new StaticHttpServer(app, url);
    }

    public static ShopCredentialInfo? TryLoadLiveShopCredential(E2ETestConfig config)
    {
        if (!File.Exists(config.ApiKeyFilePath))
        {
            return null;
        }
        var creds = config.ParseApiKeyFile();
        return new ShopCredentialInfo(creds.AppId, creds.AppSecret, creds.ShopName);
    }

    public static string ResolveE2EProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var csproj = Path.Combine(dir.FullName, "Wizstar.E2E.csproj");
            var nodeDir = Path.Combine(dir.FullName, "node");
            if (File.Exists(csproj) && Directory.Exists(nodeDir))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate Wizstar.E2E.csproj walking up from '{AppContext.BaseDirectory}'.");
    }

    public static string ResolveNodeTestDirectory() =>
        Path.Combine(ResolveE2EProjectDirectory(), "node");

    public static string ResolveRepoRootDirectory()
    {
        var e2eDir = new DirectoryInfo(ResolveE2EProjectDirectory());
        var repoRoot = e2eDir.Parent?.Parent
            ?? throw new DirectoryNotFoundException("Could not resolve repo root from E2E project directory.");
        return repoRoot.FullName;
    }

    public static string ResolveDesktopUiDirectory() =>
        Path.Combine(ResolveRepoRootDirectory(), "DesktopUI");

    public static string ResolveWxShopUploadsDirectory()
    {
        var uploadsDir = Path.Combine(ResolveRepoRootDirectory(), "tools", "mcp-weixin-shop", "data", "uploads");
        Directory.CreateDirectory(uploadsDir);
        return uploadsDir;
    }

    public static string CreateWxShopTempUploadDirectory()
    {
        var tempDir = Path.Combine(ResolveWxShopUploadsDirectory(), $"e2e_tmp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        return tempDir;
    }

    public static void AssertNodeTestPassed(NodeTestRunResult result, string context = "node --test")
    {
        Assert.True(
            result.ExitCode == 0,
            $"{context} failed (ExitCode={result.ExitCode}).\nSTDOUT:\n{result.StdOut}\nSTDERR:\n{result.StdErr}");
        Assert.False(
            Regex.IsMatch(result.StdOut, @"(?m)^\s*1\.\.0\b"),
            $"{context} matched zero subtests (TAP plan 1..0):\n{result.StdOut}");
        Assert.False(
            Regex.IsMatch(result.StdOut, @"# fail [1-9]"),
            $"{context} reported failing tests:\n{result.StdOut}");
        Assert.False(
            Regex.IsMatch(result.StdOut, @"# skipped [1-9]"),
            $"{context} reported skipped tests:\n{result.StdOut}");
        Assert.False(
            Regex.IsMatch(result.StdOut, @"# cancelled [1-9]"),
            $"{context} reported cancelled tests:\n{result.StdOut}");
        Assert.True(
            Regex.IsMatch(result.StdOut, @"(?m)^\s*ok \d+ - (?!.*\.m?js\r?$)"),
            $"{context} did not execute any passing test cases:\n{result.StdOut}");
        Assert.True(
            Regex.IsMatch(result.StdOut, @"# pass [1-9]\d*"),
            $"{context} did not match/pass any tests:\n{result.StdOut}");
    }

    public sealed class StaticHttpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public StaticHttpServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public string BaseUrl { get; }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    public sealed class MockPipelineFixture : IAsyncDisposable
    {
        private readonly HttpClient _upstreamHttp;

        public MockPipelineFixture(
            MockWeChatUpstreamServer weChatUpstream,
            MockMcpContractServer compass,
            MockMcpContractServer mcp1688,
            MockMcpContractServer wxShop,
            MockWizstarApiContractServer api,
            HttpClient upstreamHttp)
        {
            WeChatUpstream = weChatUpstream;
            Compass = compass;
            Mcp1688 = mcp1688;
            WxShop = wxShop;
            Api = api;
            _upstreamHttp = upstreamHttp;
        }

        public MockWeChatUpstreamServer WeChatUpstream { get; }
        public MockMcpContractServer Compass { get; }
        public MockMcpContractServer Mcp1688 { get; }
        public MockMcpContractServer WxShop { get; }
        public MockWizstarApiContractServer Api { get; }

        public async ValueTask DisposeAsync()
        {
            _upstreamHttp.Dispose();
            await Api.DisposeAsync();
            await WxShop.DisposeAsync();
            await Mcp1688.DisposeAsync();
            await Compass.DisposeAsync();
            await WeChatUpstream.DisposeAsync();
        }
    }
}
