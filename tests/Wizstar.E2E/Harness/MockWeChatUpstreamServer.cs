using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Wizstar.E2E.Harness;

public sealed record RecordedWeChatCall(
    string Method,
    string Path,
    string QueryString,
    string Body,
    DateTimeOffset TimestampUtc);

public sealed record MockUploadedImage(
    string MediaId,
    string PayMediaId,
    string ImgUrl,
    string UploadType,
    long ByteLength,
    string? SourceUrl);

public sealed record MockUploadedVideo(
    string VideoUploadKey,
    string FileType,
    long FileSize,
    bool Finished,
    string PlayUrl);

public sealed class MockWeChatProduct
{
    public required string ProductId { get; init; }
    public required JsonObject DraftPayload { get; set; }
    public JsonObject? OnlinePayload { get; set; }
    public int Status { get; set; }
    public int EditStatus { get; set; }
    public bool HasEverBeenListed { get; set; }
    public string CreateTime { get; init; } = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}

public sealed class MockWeChatUpstreamServer : IAsyncDisposable
{
    private static readonly string[] DefaultFreightTemplates = ["freight_tpl_default_01"];
    private static readonly string[] DefaultAddressIds = ["addr_default_01"];
    private static readonly string[] PrecheckFailReasons = ["类目资质未满足"];

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<RecordedWeChatCall> _calls = new();
    private readonly ConcurrentDictionary<string, MockWeChatProduct> _products = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _activeTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _expectedAppSecrets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Errcode, string Errmsg)> _forcedErrorsOnce = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<MockUploadedImage> _uploadedImages = new();
    private readonly ConcurrentDictionary<string, MockUploadedVideo> _uploadedVideos = new(StringComparer.Ordinal);
    private long _productSeq = 1000000000;
    private long _tokenSeq;
    private long _mediaSeq;
    private long _videoSeq;

    private MockWeChatUpstreamServer(WebApplication app)
    {
        _app = app;
    }

    public string BaseUrl { get; private set; } = string.Empty;

    public IReadOnlyList<RecordedWeChatCall> Calls => _calls.ToArray();
    public IReadOnlyDictionary<string, MockWeChatProduct> Products => _products;
    public IReadOnlyList<MockUploadedImage> UploadedImages => _uploadedImages.ToArray();
    public IReadOnlyDictionary<string, MockUploadedVideo> UploadedVideos => _uploadedVideos;
    public bool ForceClassifyEmpty { get; set; }
    public bool ForcePrecheckFail { get; set; }

    public void ConfigureAppSecret(string appId, string appSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(appSecret);
        _expectedAppSecrets[appId] = appSecret;
    }

    public void ForceErrorOnce(string path, int errcode, string errmsg)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _forcedErrorsOnce[path] = (errcode, errmsg);
    }

    public void InvalidateAllTokens() => _activeTokens.Clear();

    public void Reset()
    {
        while (_calls.TryDequeue(out _)) { }
        while (_uploadedImages.TryDequeue(out _)) { }
        _products.Clear();
        _activeTokens.Clear();
        _forcedErrorsOnce.Clear();
        _uploadedVideos.Clear();
        _expectedAppSecrets.Clear();
        ForceClassifyEmpty = false;
        ForcePrecheckFail = false;
        Interlocked.Exchange(ref _productSeq, 1000000000);
        Interlocked.Exchange(ref _tokenSeq, 0);
        Interlocked.Exchange(ref _mediaSeq, 0);
        Interlocked.Exchange(ref _videoSeq, 0);
    }

    public static async Task<MockWeChatUpstreamServer> StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        var instance = new MockWeChatUpstreamServer(app);

        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "/";
            string bodyPreview;
            if (ctx.Request.HasFormContentType)
            {
                bodyPreview = "<multipart/form-data>";
            }
            else
            {
                ctx.Request.EnableBuffering();
                using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
                bodyPreview = await reader.ReadToEndAsync();
                ctx.Request.Body.Position = 0;
            }

            instance._calls.Enqueue(new RecordedWeChatCall(
                ctx.Request.Method,
                path,
                ctx.Request.QueryString.Value ?? string.Empty,
                bodyPreview,
                DateTimeOffset.UtcNow));

            await next();
        });

        app.MapPost("/cgi-bin/stable_token", instance.HandleStableTokenAsync);

        app.MapPost("/channels/ec/product/add", ctx => instance.WithTokenAsync(ctx, instance.HandleProductAddAsync));
        app.MapPost("/channels/ec/product/update", ctx => instance.WithTokenAsync(ctx, instance.HandleProductUpdateAsync));
        app.MapPost("/channels/ec/product/get", ctx => instance.WithTokenAsync(ctx, instance.HandleProductGetAsync));
        app.MapPost("/channels/ec/product/list/get", ctx => instance.WithTokenAsync(ctx, instance.HandleProductListGetAsync));
        app.MapPost("/channels/ec/product/listing", ctx => instance.WithTokenAsync(ctx, instance.HandleProductListingAsync));
        app.MapPost("/channels/ec/product/delisting", ctx => instance.WithTokenAsync(ctx, instance.HandleProductDelistingAsync));
        app.MapPost("/channels/ec/product/audit/cancel", ctx => instance.WithTokenAsync(ctx, instance.HandleProductAuditCancelAsync));
        app.MapPost("/channels/ec/product/auditfree", ctx => instance.WithTokenAsync(ctx, instance.HandleProductAuditFreeAsync));

        app.MapPost("/shop/ec/basics/img/upload", ctx => instance.WithTokenAsync(ctx, instance.HandleImgUploadAsync));
        app.MapPost("/shop/ec/basics/img/uploadv2", ctx => instance.WithTokenAsync(ctx, instance.HandleImgUploadV2Async));

        app.MapPost("/shop/ec/basics/video/initupload", ctx => instance.WithTokenAsync(ctx, instance.HandleVideoInitUploadAsync));
        app.MapPost("/shop/ec/basics/video/uploadpart", ctx => instance.WithTokenAsync(ctx, instance.HandleVideoUploadPartAsync));
        app.MapPost("/shop/ec/basics/video/finishupload", ctx => instance.WithTokenAsync(ctx, instance.HandleVideoFinishUploadAsync));
        app.MapGet("/shop/ec/basics/video/getplayinfo", ctx => instance.WithTokenAsync(ctx, instance.HandleVideoGetPlayInfoAsync));

        app.MapPost("/channels/ec/product/category/classify", ctx => instance.WithTokenAsync(ctx, instance.HandleCategoryClassifyAsync));
        app.MapPost("/shop/ec/category/get_category_relation_list", ctx => instance.WithTokenAsync(ctx, instance.HandleCategoryRelationListAsync));
        app.MapPost("/shop/ec/category/all", ctx => instance.WithTokenAsync(ctx, instance.HandleCategoryAllAsync));
        app.MapPost("/shop/ec/category/detail", ctx => instance.WithTokenAsync(ctx, instance.HandleCategoryDetailAsync));
        app.MapPost("/channels/ec/product/categoryprecheck", ctx => instance.WithTokenAsync(ctx, instance.HandleCategoryPrecheckAsync));
        app.MapPost("/channels/ec/merchant/getfreighttemplatelist", ctx => instance.WithTokenAsync(ctx, instance.HandleFreightTemplateListAsync));
        app.MapPost("/channels/ec/merchant/getfreighttemplatedetail", ctx => instance.WithTokenAsync(ctx, instance.HandleFreightTemplateDetailAsync));
        app.MapPost("/channels/ec/merchant/address/list", ctx => instance.WithTokenAsync(ctx, instance.HandleAddressListAsync));
        app.MapPost("/shop/ec/brand/all", ctx => instance.WithTokenAsync(ctx, instance.HandleBrandAllAsync));
        app.MapPost("/channels/ec/brand/valid/list/get", ctx => instance.WithTokenAsync(ctx, instance.HandleBrandValidListAsync));
        app.MapPost("/channels/ec/brand/list/get", ctx => instance.WithTokenAsync(ctx, instance.HandleBrandValidListAsync));
        app.MapPost("/channels/ec/product/productbrandrecommend", ctx => instance.WithTokenAsync(ctx, instance.HandleBrandRecommendAsync));

        await app.StartAsync(ct);

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();
        var actualUrl = addresses?.Addresses.FirstOrDefault()
                        ?? throw new InvalidOperationException("MockWeChatUpstreamServer failed to bind an ephemeral port.");
        instance.BaseUrl = actualUrl.TrimEnd('/');
        return instance;
    }

    private async Task HandleStableTokenAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/cgi-bin/stable_token";
        if (_forcedErrorsOnce.TryRemove(path, out var forced))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = forced.Errcode, errmsg = forced.Errmsg });
            return;
        }

        var (jsonOk, body) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var grantType = ReadString(body, "grant_type");
        var appId = ReadString(body, "appid");
        var secret = ReadString(body, "secret");

        if (!string.Equals(grantType, "client_credential", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(appId) ||
            string.IsNullOrWhiteSpace(secret))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 40013, errmsg = "invalid appid or grant_type" });
            return;
        }

        if (_expectedAppSecrets.TryGetValue(appId, out var expectedSecret) &&
            !string.Equals(expectedSecret, secret, StringComparison.Ordinal))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 40125, errmsg = "invalid appsecret" });
            return;
        }

        var seq = Interlocked.Increment(ref _tokenSeq);
        var token = $"tok-{appId}-{seq}";
        _activeTokens[token] = appId;

        await ctx.Response.WriteAsJsonAsync(new
        {
            access_token = token,
            expires_in = 7200,
        });
    }

    private async Task WithTokenAsync(HttpContext ctx, Func<HttpContext, string, Task> handler)
    {
        var path = ctx.Request.Path.Value ?? string.Empty;
        if (_forcedErrorsOnce.TryRemove(path, out var forced))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = forced.Errcode, errmsg = forced.Errmsg });
            return;
        }

        var token = ctx.Request.Query["access_token"].ToString();
        if (string.IsNullOrWhiteSpace(token) || !_activeTokens.TryGetValue(token, out var appId))
        {
            await ctx.Response.WriteAsJsonAsync(new
            {
                errcode = 40001,
                errmsg = "invalid credential, access_token is invalid or not latest",
            });
            return;
        }

        await handler(ctx, appId);
    }

    private async Task HandleProductAddAsync(HttpContext ctx, string appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var listing = ReadInt(body, "listing") ?? 0;
        var productId = Interlocked.Increment(ref _productSeq).ToString(CultureInfo.InvariantCulture);

        var draft = (JsonObject)body.DeepClone();
        draft["product_id"] = productId;
        draft["appid"] = appId;

        var record = new MockWeChatProduct
        {
            ProductId = productId,
            DraftPayload = draft,
            OnlinePayload = listing == 1 ? (JsonObject)draft.DeepClone() : null,
            Status = listing == 1 ? 5 : 0,
            EditStatus = listing == 1 ? 4 : 1,
            HasEverBeenListed = listing == 1,
        };
        _products[productId] = record;

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            data = new
            {
                product_id = productId,
                create_time = record.CreateTime,
            },
        });
    }

    private async Task HandleProductUpdateAsync(HttpContext ctx, string appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var productId = ReadProductId(body);
        if (string.IsNullOrWhiteSpace(productId) || !_products.TryGetValue(productId, out var existing))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020050, errmsg = "product not found" });
            return;
        }

        var updated = (JsonObject)body.DeepClone();
        updated["product_id"] = productId;
        updated["appid"] = appId;
        existing.DraftPayload = updated;

        var listing = ReadInt(body, "listing");
        if (listing == 1)
        {
            existing.OnlinePayload = (JsonObject)updated.DeepClone();
            existing.Status = 5;
            existing.EditStatus = 4;
            existing.HasEverBeenListed = true;
        }
        else
        {
            existing.EditStatus = 1;
        }

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            data = new { product_id = productId },
        });
    }

    private async Task HandleProductGetAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var productId = ReadProductId(body);
        var dataType = ReadInt(body, "data_type") ?? 1;

        if (string.IsNullOrWhiteSpace(productId) || !_products.TryGetValue(productId, out var existing))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020050, errmsg = "product not found" });
            return;
        }

        var response = new JsonObject
        {
            ["errcode"] = 0,
            ["errmsg"] = "ok",
        };

        if (dataType is 1 or 3 && existing.OnlinePayload is not null)
        {
            var online = (JsonObject)existing.OnlinePayload.DeepClone();
            online["status"] = existing.Status;
            response["product"] = online;
        }

        if (dataType is 2 or 3)
        {
            var edit = (JsonObject)existing.DraftPayload.DeepClone();
            edit["edit_status"] = existing.EditStatus;
            edit["status"] = existing.Status;
            response["edit_product"] = edit;
        }

        response["audit_info"] = new JsonObject
        {
            ["status"] = existing.EditStatus,
            ["audit_reason"] = "",
        };

        await ctx.Response.WriteAsJsonAsync(response);
    }

    private async Task HandleProductListGetAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var status = ReadInt(body, "status");
        var pageSize = Math.Clamp(ReadInt(body, "page_size") ?? 30, 1, 100);
        var nextKeyRaw = ReadString(body, "next_key");
        var offset = int.TryParse(nextKeyRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(0, parsed)
            : 0;

        // Real WeChat Shop excludes never-listed drafts from /channels/ec/product/list/get!
        // status == null or status == 0 means all non-draft, non-recycle listed products.
        var matched = _products.Values
            .Where(p => p.HasEverBeenListed)
            .Where(p => status is null or 0 ? p.Status != 6 : p.Status == status.Value)
            .OrderBy(p => p.ProductId, StringComparer.Ordinal)
            .ToList();

        var page = matched.Skip(offset).Take(pageSize).Select(p => p.ProductId).ToList();
        var nextOffset = offset + page.Count;
        var nextKey = nextOffset < matched.Count
            ? nextOffset.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            product_ids = page,
            next_key = nextKey,
            total_num = matched.Count,
        });
    }

    private async Task HandleProductListingAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var productId = ReadProductId(body);
        if (string.IsNullOrWhiteSpace(productId) || !_products.TryGetValue(productId, out var existing))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020050, errmsg = "product not found" });
            return;
        }

        existing.OnlinePayload = (JsonObject)existing.DraftPayload.DeepClone();
        existing.Status = 5;
        existing.EditStatus = 4;
        existing.HasEverBeenListed = true;

        await ctx.Response.WriteAsJsonAsync(new { errcode = 0, errmsg = "ok" });
    }

    private async Task HandleProductDelistingAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var productId = ReadProductId(body);
        if (string.IsNullOrWhiteSpace(productId) || !_products.TryGetValue(productId, out var existing))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020050, errmsg = "product not found" });
            return;
        }

        existing.Status = 11;
        await ctx.Response.WriteAsJsonAsync(new { errcode = 0, errmsg = "ok" });
    }

    private async Task HandleProductAuditCancelAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var productId = ReadProductId(body);
        if (string.IsNullOrWhiteSpace(productId) || !_products.TryGetValue(productId, out var existing))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020050, errmsg = "product not found" });
            return;
        }

        existing.EditStatus = 1;
        await ctx.Response.WriteAsJsonAsync(new { errcode = 0, errmsg = "ok" });
    }

    private async Task HandleProductAuditFreeAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var productId = ReadProductId(body);
        if (string.IsNullOrWhiteSpace(productId) || !_products.TryGetValue(productId, out var existing))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020050, errmsg = "product not found" });
            return;
        }

        if (body["title"] is JsonNode titleNode)
        {
            existing.DraftPayload["title"] = titleNode.DeepClone();
            if (existing.OnlinePayload is not null)
            {
                existing.OnlinePayload["title"] = titleNode.DeepClone();
            }
        }

        await ctx.Response.WriteAsJsonAsync(new { errcode = 0, errmsg = "ok" });
    }

    private static async Task<(bool Ok, string UploadType, long ByteLength, string? SourceUrl)> ValidateAndReadImageUploadAsync(HttpContext ctx)
    {
        var uploadType = ctx.Request.Query["upload_type"].ToString();
        if (string.IsNullOrWhiteSpace(uploadType))
        {
            uploadType = ctx.Request.HasFormContentType ? "0" : "1";
        }

        if (uploadType == "0")
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { errcode = 41005, errmsg = "multipart/form-data with 'media' is required for upload_type=0" });
                return (false, uploadType, 0, null);
            }

            var form = await ctx.Request.ReadFormAsync();
            var media = form.Files["media"];
            if (media is null || media.Length == 0)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { errcode = 41005, errmsg = "multipart field 'media' missing" });
                return (false, uploadType, 0, null);
            }

            return (true, uploadType, media.Length, null);
        }

        if (uploadType == "1")
        {
            if (ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { errcode = 40001, errmsg = "upload_type=1 requires JSON body with img_url, not multipart/form-data" });
                return (false, uploadType, 0, null);
            }

            var (jsonOk, body) = await TryReadJsonObjectAsync(ctx);
            if (!jsonOk)
            {
                await WriteInvalidJsonAsync(ctx);
                return (false, uploadType, 0, null);
            }

            var sourceUrl = ReadString(body, "img_url");
            if (string.IsNullOrWhiteSpace(sourceUrl))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { errcode = 40001, errmsg = "img_url is required for upload_type=1" });
                return (false, uploadType, 0, null);
            }

            return (true, uploadType, 0, sourceUrl);
        }

        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { errcode = 40001, errmsg = $"unsupported upload_type '{uploadType}'" });
        return (false, uploadType, 0, null);
    }

    private async Task HandleImgUploadAsync(HttpContext ctx, string appId)
    {
        var (ok, uploadType, byteLen, sourceUrl) = await ValidateAndReadImageUploadAsync(ctx);
        if (!ok)
        {
            return;
        }

        var seq = Interlocked.Increment(ref _mediaSeq);
        var mediaId = $"media_{seq}";
        var payMediaId = $"pay_media_{seq}";
        var imgUrl = $"https://mmecimage.cn/p/{appId}/mock_{seq}.jpg";

        _uploadedImages.Enqueue(new MockUploadedImage(mediaId, payMediaId, imgUrl, uploadType, byteLen, sourceUrl));

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            pic_file = new
            {
                media_id = mediaId,
                pay_media_id = payMediaId,
                img_url = imgUrl,
            },
        });
    }

    private async Task HandleImgUploadV2Async(HttpContext ctx, string appId)
    {
        var (ok, uploadType, byteLen, sourceUrl) = await ValidateAndReadImageUploadAsync(ctx);
        if (!ok)
        {
            return;
        }

        var seq = Interlocked.Increment(ref _mediaSeq);
        var mediaId = $"media_v2_{seq}";
        var imgUrl = $"https://mmecimage.cn/p/{appId}/mock_v2_{seq}.jpg";
        _uploadedImages.Enqueue(new MockUploadedImage(mediaId, $"pay_{mediaId}", imgUrl, uploadType, byteLen, sourceUrl));

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            img_info = new
            {
                media_id = mediaId,
                img_url = imgUrl,
            },
        });
    }

    private async Task HandleVideoInitUploadAsync(HttpContext ctx, string appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var fileType = ReadString(body, "file_type") ?? "mp4";
        var fileSize = ReadLong(body, "file_size") ?? 0;
        var seq = Interlocked.Increment(ref _videoSeq);
        var key = $"vid_key_{seq}";
        var playUrl = $"https://mmecvideo.cn/v/{appId}/{key}.{fileType}";
        _uploadedVideos[key] = new MockUploadedVideo(key, fileType, fileSize, false, playUrl);

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            data = new { video_upload_key = key },
        });
    }

    private async Task HandleVideoUploadPartAsync(HttpContext ctx, string _appId)
    {
        var key = ctx.Request.Query["video_upload_key"].ToString();
        if (string.IsNullOrWhiteSpace(key) || !_uploadedVideos.ContainsKey(key))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 40001, errmsg = "invalid video_upload_key" });
            return;
        }

        byte[] partBytes;
        if (ctx.Request.HasFormContentType)
        {
            var form = await ctx.Request.ReadFormAsync();
            var media = form.Files["media"];
            if (media is null)
            {
                await ctx.Response.WriteAsJsonAsync(new { errcode = 41005, errmsg = "missing media part" });
                return;
            }
            using var ms = new MemoryStream();
            await media.CopyToAsync(ms);
            partBytes = ms.ToArray();
        }
        else
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            partBytes = ms.ToArray();
        }

        var sha = Convert.ToHexString(SHA256.HashData(partBytes)).ToLowerInvariant();
        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            data = new { part_sha = sha },
        });
    }

    private async Task HandleVideoFinishUploadAsync(HttpContext ctx, string _appId)
    {
        var (jsonOk, parsedBody) = await TryReadJsonObjectAsync(ctx);
        if (!jsonOk)
        {
            await WriteInvalidJsonAsync(ctx);
            return;
        }

        var body = parsedBody ?? new JsonObject();
        var key = ReadString(body, "video_upload_key") ?? string.Empty;
        if (!_uploadedVideos.TryGetValue(key, out var vid))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 40001, errmsg = "invalid video_upload_key" });
            return;
        }

        _uploadedVideos[key] = vid with { Finished = true };
        await ctx.Response.WriteAsJsonAsync(new { errcode = 0, errmsg = "ok" });
    }

    private async Task HandleVideoGetPlayInfoAsync(HttpContext ctx, string _appId)
    {
        var key = ctx.Request.Query["video_upload_key"].ToString();
        if (!_uploadedVideos.TryGetValue(key, out var vid))
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 40001, errmsg = "invalid video_upload_key" });
            return;
        }

        if (!vid.Finished)
        {
            await ctx.Response.WriteAsJsonAsync(new { errcode = 10020347, errmsg = "video upload not finished" });
            return;
        }

        await ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            data = new { url = vid.PlayUrl },
        });
    }

    private Task HandleCategoryClassifyAsync(HttpContext ctx, string _appId) =>
        ForceClassifyEmpty
            ? ctx.Response.WriteAsJsonAsync(new
            {
                errcode = 0,
                errmsg = "ok",
                categories = Array.Empty<object>(),
                wrong_cat = false,
            })
            : ctx.Response.WriteAsJsonAsync(new
            {
                errcode = 0,
                errmsg = "ok",
                categories = new[]
                {
                    new
                    {
                        cats = new[]
                        {
                            new { cat_info = new { cat_id = "381003" }, has_permission = true },
                        },
                    },
                },
                wrong_cat = false,
            });

    private Task HandleCategoryRelationListAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            list = new[]
            {
                new
                {
                    id = 381003,
                    status = 1,
                    uneffective_reason = string.Empty,
                    effective_time = 0,
                    uneffective_time = 0,
                    qua_id = 0,
                },
            },
        });

    private Task HandleCategoryAllAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            cats_v2 = new[]
            {
                new
                {
                    cat_and_qua = new[]
                    {
                        new
                        {
                            cat = new
                            {
                                cat_id = "381003",
                                f_cat_id = "0",
                                name = "宠物服饰",
                                level = 1,
                            },
                        },
                    },
                },
            },
        });

    private Task HandleCategoryDetailAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            info = new { cat_id = 381003, name = "宠物服饰" },
            attr = new
            {
                shop_no_shipment = false,
                access_permit_required = false,
                pre_sale = false,
                seven_day_return = true,
            },
            product_qua_list = Array.Empty<object>(),
        });

    private Task HandleCategoryPrecheckAsync(HttpContext ctx, string _appId) =>
        ForcePrecheckFail
            ? ctx.Response.WriteAsJsonAsync(new
            {
                errcode = 0,
                errmsg = "ok",
                all_pass = false,
                fail_reasons = PrecheckFailReasons,
            })
            : ctx.Response.WriteAsJsonAsync(new
            {
                errcode = 0,
                errmsg = "ok",
                all_pass = true,
                fail_reasons = Array.Empty<string>(),
            });

    private Task HandleFreightTemplateListAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            template_id_list = DefaultFreightTemplates,
        });

    private Task HandleFreightTemplateDetailAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            freight_template = new
            {
                template_id = DefaultFreightTemplates[0],
                name = "默认运费模板",
                valuation_type = "PIECE",
                delivery_type = 1,
            },
        });

    private Task HandleAddressListAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            address_id_list = DefaultAddressIds,
        });

    private Task HandleBrandAllAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            brands = new[]
            {
                new { brand_id = "2100000000", ch_name = "无品牌", en_name = "No Brand" },
            },
            next_key = string.Empty,
            continue_flag = false,
        });

    private Task HandleBrandValidListAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            brands = new[]
            {
                new { brand_id = "2100000000", ch_name = "无品牌", en_name = "No Brand" },
            },
            next_key = string.Empty,
            continue_flag = false,
        });

    private Task HandleBrandRecommendAsync(HttpContext ctx, string _appId) =>
        ctx.Response.WriteAsJsonAsync(new
        {
            errcode = 0,
            errmsg = "ok",
            brand_id = "2100000000",
            brand_name_chinese = "无品牌",
            brand_name_english = "No Brand",
        });

    private static string? ReadProductId(JsonObject body)
    {
        var node = body["product_id"];
        if (node is null)
        {
            return null;
        }
        return node.GetValueKind() switch
        {
            JsonValueKind.String => node.GetValue<string>(),
            JsonValueKind.Number => node.ToJsonString(),
            _ => null,
        };
    }

    private static string? ReadString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue val)
        {
            return null;
        }

        return val.GetValueKind() == JsonValueKind.String ? val.GetValue<string>() : null;
    }

    private static int? ReadInt(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue val)
        {
            return null;
        }

        return val.TryGetValue<int>(out var result) ? result : null;
    }

    private static long? ReadLong(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue val)
        {
            return null;
        }

        return val.TryGetValue<long>(out var result) ? result : null;
    }

    private static async Task<(bool Ok, JsonObject? Body)> TryReadJsonObjectAsync(HttpContext ctx)
    {
        if (ctx.Request.Body.CanSeek)
        {
            ctx.Request.Body.Position = 0;
        }
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, leaveOpen: true);
        var text = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            return (true, null);
        }

        try
        {
            return JsonNode.Parse(text) is JsonObject obj
                ? (true, obj)
                : (false, null);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private static async Task WriteInvalidJsonAsync(HttpContext ctx)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { errcode = 40097, errmsg = "invalid json" });
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
