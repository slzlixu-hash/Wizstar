using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SqlSugar;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;
using Wizstar.Data.Llm;
using Wizstar.Mcp;

namespace Wizstar.Api.Services;

/// <summary>
/// 多平台上架与微信小店草稿箱服务（M3.2）：
///   - 查询 SkuChannelListing（关联 SkuProject + StoreInstance，脱敏 AppID，绝不泄露 AppSecret/Cipher）；
///   - 创建微信小店草稿（listing=0，upload_media 上传本地/非微信素材 -> save_product_draft + autoMatch）；
///   - 同步线上审核/刊登状态（get_product_detail dataType=3/2 回退 + get_publish_status）。
/// </summary>
public sealed partial class ListingService(
    ISqlSugarClient db,
    StoreCredentialResolver storeCredentials,
    McpCatalog catalog,
    McpReconciler reconciler,
    McpToolProvider mcpTools,
    ILogger<ListingService> logger,
    IConfiguration? configuration = null,
    StudioService? studioService = null)
{
    private const string WeixinMcpServerId = "mcp-weixin-shop";

    private static readonly HashSet<string> AllowedLocalImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
    };

    private static readonly HashSet<string> AllowedLocalVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".webm"
    };

    private static readonly string[] WeChatCdnHosts =
    [
        "mmecimage.cn",
        "wxapp.tc.qq.com",
        "channels.weixin.qq.com",
        "res.wx.qq.com"
    ];

    [GeneratedRegex(@"[^A-Za-z0-9._:-]+")]
    private static partial Regex OpIdUnsafeRegex();

    public async Task<object> ListListingsAsync(
        string? shopId,
        string? status,
        string? keyword,
        CancellationToken ct = default)
    {
        var listings = await db.Queryable<SkuChannelListing>()
            .OrderByDescending(l => l.LastSyncAt)
            .OrderByDescending(l => l.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var projectIds = listings.Select(l => l.ProjectId).Distinct().ToList();
        var projects = projectIds.Count == 0
            ? []
            : await db.Queryable<SkuProject>().Where(p => projectIds.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);
        var stores = await db.Queryable<StoreInstance>().ToListAsync(ct).ConfigureAwait(false);

        var projectById = projects.ToDictionary(p => p.Id);
        var storeByShopId = stores.ToDictionary(s => s.ShopId, StringComparer.Ordinal);

        var rows = listings.Select(l =>
        {
            projectById.TryGetValue(l.ProjectId, out var proj);
            storeByShopId.TryGetValue(l.ShopId, out var store);

            return new
            {
                id = l.Id,
                projectId = l.ProjectId,
                projectNo = proj?.ProjectNo ?? string.Empty,
                projectTitle = proj?.Title ?? string.Empty,
                coverImageUrl = proj?.CoverImageUrl ?? string.Empty,
                avgMarginRate = proj?.AvgMarginRate ?? 0m,
                projectStatus = proj?.Status ?? string.Empty,
                shopId = l.ShopId,
                shopName = store?.ShopName ?? l.ShopId,
                platform = l.Platform,
                storeAuthStatus = store?.AuthStatus ?? "unknown",
                appIdMasked = store is not null && !string.IsNullOrWhiteSpace(store.AppId)
                    ? ApiKeyProtector.Hint(store.AppId)
                    : string.Empty,
                onlineProductId = l.OnlineProductId,
                channelCategoryId = l.ChannelCategoryId,
                channelTitle = l.ChannelTitle,
                channelStatus = l.ChannelStatus,
                onlinePrice = l.OnlinePrice,
                auditRejectReason = l.AuditRejectReason,
                publishedAt = l.PublishedAt,
                lastSyncAt = l.LastSyncAt,
            };
        }).ToList();

        if (!string.IsNullOrWhiteSpace(shopId) && !string.Equals(shopId.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var sid = shopId.Trim();
            rows = rows.Where(r => string.Equals(r.shopId, sid, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var st = status.Trim();
            rows = rows.Where(r => string.Equals(r.channelStatus, st, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            rows = rows.Where(r =>
                    (r.channelTitle?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)
                    || r.projectTitle.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || r.projectNo.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (r.onlineProductId?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false)
                    || r.shopName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var summary = new
        {
            total = listings.Count,
            draftCount = listings.Count(l => string.Equals(l.ChannelStatus, "draft", StringComparison.OrdinalIgnoreCase)),
            pendingCount = listings.Count(l => string.Equals(l.ChannelStatus, "pending", StringComparison.OrdinalIgnoreCase)),
            auditingCount = listings.Count(l => string.Equals(l.ChannelStatus, "auditing", StringComparison.OrdinalIgnoreCase)),
            onlineCount = listings.Count(l => string.Equals(l.ChannelStatus, "online", StringComparison.OrdinalIgnoreCase)),
            rejectedCount = listings.Count(l => string.Equals(l.ChannelStatus, "rejected", StringComparison.OrdinalIgnoreCase)),
        };

        return new { summary, rows, total = rows.Count };
    }

    public async Task<ListingCallResult> CreateDraftAsync(
        CreateListingDraftRequest? request,
        string traceId,
        CancellationToken ct = default)
    {
        if (request is null)
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "请求体不能为空");
        }

        var projectKey = ReadProjectKey(request.ProjectId);
        if (string.IsNullOrWhiteSpace(projectKey))
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "projectId 不能为空");
        }

        var project = await ResolveProjectAsync(projectKey, ct).ConfigureAwait(false);
        if (project is null)
        {
            return ListingCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"商品立项不存在: {projectKey}");
        }

        var store = storeCredentials.ResolveStore(request.ShopId);
        if (store is null)
        {
            if (!string.IsNullOrWhiteSpace(request.ShopId))
            {
                return ListingCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError,
                    $"店铺不存在: {request.ShopId.Trim()}");
            }

            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError,
                "未找到可用的微信小店店铺，请先在「店铺管理」绑定店铺凭证");
        }

        var shopCredential = storeCredentials.ResolveCredential(store.ShopId);
        if (string.IsNullOrWhiteSpace(shopCredential))
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError,
                $"店铺「{store.ShopName}」缺少有效的 AppID 或 AppSecret");
        }

        var ensured = await EnsureWeixinConnectedAsync(ct).ConfigureAwait(false);
        if (!ensured.Ok)
        {
            return ListingCallResult.Fail(StatusCodes.Status502BadGateway, ErrorCodes.NetworkError, ensured.Error!);
        }

        var medias = await db.Queryable<SkuMedia>()
            .Where(m => m.ProjectId == project.Id)
            .OrderByDescending(m => m.IsCover)
            .OrderBy(m => m.SortOrder)
            .OrderBy(m => m.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var variants = await db.Queryable<SkuVariant>()
            .Where(v => v.ProjectId == project.Id)
            .OrderBy(v => v.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        // 收集主图 / 详情图 / 视频（优先 ai_generated）
        var explicitHeadImgs = request.HeadImgs is { Count: > 0 };
        var rawHeadImgs = explicitHeadImgs
            ? request.HeadImgs!.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Take(9).ToList()
            : medias
                .Where(m => string.Equals(m.MediaType, "image_main", StringComparison.OrdinalIgnoreCase))
                .Where(m => IsSupportedWeChatImageUrl(m.Url))
                .OrderByDescending(m => m.IsCover)
                .ThenBy(m => SourcePriority(m.SourceType))
                .ThenBy(m => m.SortOrder)
                .ThenBy(m => m.Id)
                .Select(m => NormalizeListingImageSource(m.Url.Trim()))
                .Distinct(StringComparer.Ordinal)
                .Take(9)
                .ToList();

        if (rawHeadImgs.Count == 0 && !string.IsNullOrWhiteSpace(project.CoverImageUrl)
            && !project.CoverImageUrl.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            && IsSupportedWeChatImageUrl(project.CoverImageUrl))
        {
            rawHeadImgs.Add(NormalizeListingImageSource(project.CoverImageUrl.Trim()));
        }

        if (rawHeadImgs.Count == 0)
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError,
                "商品缺少主图素材，请先在内容制作工坊采集 1688 原图或生成主图");
        }

        var explicitDetailImgs = request.DetailImgs is { Count: > 0 };
        var rawDetailImgs = explicitDetailImgs
            ? request.DetailImgs!.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Take(20).ToList()
            : medias
                .Where(m => string.Equals(m.MediaType, "image_detail", StringComparison.OrdinalIgnoreCase))
                .Where(m => IsSupportedWeChatImageUrl(m.Url))
                .OrderBy(m => SourcePriority(m.SourceType))
                .ThenBy(m => m.SortOrder)
                .ThenBy(m => m.Id)
                .Select(m => NormalizeListingImageSource(m.Url.Trim()))
                .Distinct(StringComparer.Ordinal)
                .Take(20)
                .ToList();

        var rawVideo = !string.IsNullOrWhiteSpace(request.HeadVideos)
            ? request.HeadVideos.Trim()
            : medias
                .Where(m => m.MediaType is "video_generated" or "video_source")
                .OrderBy(m => string.Equals(m.MediaType, "video_generated", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(m => SourcePriority(m.SourceType))
                .ThenBy(m => m.SortOrder)
                .ThenBy(m => m.Id)
                .Select(m => m.Url.Trim())
                .FirstOrDefault();

        var allowedRoots = GetAllowedMediaRoots();

        // 通过 upload_media 上传本地或非微信域素材到微信 CDN
        var toolContext = new ToolContext("publisher", traceId, $"listing-draft-{project.ProjectNo}", DryRun: false);
        var uploadedCache = new Dictionary<string, string>(StringComparer.Ordinal);
        var uploadCounter = 0;

        async Task<(bool Ok, string? CdnUrl, ListingCallResult? ErrorResult)> EnsureWeChatCdnAsync(string source, string mediaType)
        {
            if (IsWeChatCdnUrl(source))
            {
                return (true, source, null);
            }
            if (uploadedCache.TryGetValue(source, out var cached))
            {
                return (true, cached, null);
            }

            var isRemote = source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (!isRemote)
            {
                var allowedExts = string.Equals(mediaType, "video", StringComparison.OrdinalIgnoreCase)
                    ? AllowedLocalVideoExtensions
                    : AllowedLocalImageExtensions;
                var validation = StudioService.ValidateLocalMediaPath(source, allowedRoots, allowedExts);
                if (!validation.Allowed)
                {
                    logger.LogWarning("拦截上架草稿越权本地媒体路径: source={Source} mediaType={MediaType} reason={Reason}",
                        source, mediaType, validation.ErrorMessage);
                    return (false, null, ListingCallResult.Fail(
                        validation.HttpStatus,
                        validation.ErrorCode,
                        validation.ErrorMessage ?? "文件路径不在允许的媒体目录白名单内"));
                }
                source = validation.ResolvedPath!;
            }

            uploadCounter++;
            var upOpId = BuildWeixinOperationId(project.ProjectNo, $"up{uploadCounter}");
            string? compressedTempPath = null;
            var effectiveSource = source;
            if (!isRemote && string.Equals(mediaType, "image", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    compressedTempPath = await TryCompressLocalImageForWeChatAsync(
                        source,
                        logger,
                        ct,
                        allowedRoots).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException ex)
                {
                    return (false, null, ListingCallResult.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, ex.Message));
                }
                catch (InvalidOperationException ex)
                {
                    return (false, null, ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, ex.Message));
                }

                if (!string.IsNullOrWhiteSpace(compressedTempPath))
                {
                    effectiveSource = compressedTempPath;
                }
            }

            try
            {
                var upArgs = JsonSerializer.SerializeToElement(new
                {
                    operationId = upOpId,
                    source = effectiveSource,
                    mediaType,
                });

                var upEnv = await mcpTools.InvokeWithCredentialAsync(
                    WeixinMcpServerId,
                    "upload_media",
                    upArgs,
                    toolContext,
                    shopCredential,
                    ct).ConfigureAwait(false);

                var (upOk, upDataOpt, upErr) = BusinessDataGuard.ExtractMcpPayload(upEnv, "上传素材到微信 CDN 失败");
                if (!upOk || upDataOpt is not { } upData)
                {
                    var (readable, _, isCredErr) = BusinessDataGuard.ParseMcpError(upEnv.Error?.Message ?? upErr, "上传素材到微信 CDN 失败");
                    if (isCredErr)
                    {
                        await MarkStoreExpiredAsync(store.Id, ct).ConfigureAwait(false);
                    }
                    return (false, null, ListingCallResult.Fail(
                        StatusCodes.Status502BadGateway,
                        isCredErr ? ErrorCodes.BusinessRejected : (upEnv.Error?.Code ?? ErrorCodes.NetworkError),
                        readable));
                }

                var cdnUrl = BusinessDataGuard.GetJsonString(upData, "url");
                if (string.IsNullOrWhiteSpace(cdnUrl))
                {
                    return (false, null, ListingCallResult.Fail(
                        StatusCodes.Status502BadGateway,
                        ErrorCodes.NetworkError,
                        "微信 upload_media 未返回有效 CDN url"));
                }

                uploadedCache[source] = cdnUrl.Trim();
                return (true, cdnUrl.Trim(), null);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(compressedTempPath)
                    && !string.Equals(compressedTempPath, source, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (File.Exists(compressedTempPath))
                        {
                            File.Delete(compressedTempPath);
                        }
                    }
                    catch
                    {
                        // best-effort temp cleanup
                    }
                }
            }
        }

        var cdnHeadImgs = new List<string>();
        foreach (var src in rawHeadImgs)
        {
            var res = await EnsureWeChatCdnAsync(src, "image").ConfigureAwait(false);
            if (!res.Ok)
            {
                if (!explicitHeadImgs
                    && cdnHeadImgs.Count > 0
                    && res.ErrorResult?.ErrorCode is not ErrorCodes.BusinessRejected and not ErrorCodes.PermissionDenied)
                {
                    logger.LogWarning("跳过无效次要主图 {Url}: {Reason}", src, res.ErrorResult?.ErrorMessage);
                    continue;
                }
                return res.ErrorResult!;
            }
            cdnHeadImgs.Add(res.CdnUrl!);
        }

        var cdnDetailImgs = new List<string>();
        foreach (var src in rawDetailImgs)
        {
            var res = await EnsureWeChatCdnAsync(src, "image").ConfigureAwait(false);
            if (!res.Ok)
            {
                if (!explicitDetailImgs
                    && res.ErrorResult?.ErrorCode is not ErrorCodes.BusinessRejected and not ErrorCodes.PermissionDenied)
                {
                    logger.LogWarning("跳过无效详情图 {Url}: {Reason}", src, res.ErrorResult?.ErrorMessage);
                    continue;
                }
                return res.ErrorResult!;
            }
            cdnDetailImgs.Add(res.CdnUrl!);
        }

        string? cdnHeadVideo = null;
        if (!string.IsNullOrWhiteSpace(rawVideo))
        {
            var res = await EnsureWeChatCdnAsync(rawVideo, "video").ConfigureAwait(false);
            if (!res.Ok) return res.ErrorResult!;
            cdnHeadVideo = res.CdnUrl!;
        }

        // 构建 SKU 列表（salePrice 必须为整数分）
        var skuPayloads = new List<object>();
        var minSalePriceCents = int.MaxValue;

        if (variants.Count > 0)
        {
            foreach (var variant in variants)
            {
                var saleCents = request.SalePriceCents is > 0
                    ? request.SalePriceCents.Value
                    : Math.Max(1, (int)Math.Round(variant.SellingPrice * 100m, MidpointRounding.AwayFromZero));
                if (saleCents < minSalePriceCents) minSalePriceCents = saleCents;

                var stock = request.Stock is >= 0
                    ? request.Stock.Value
                    : Math.Max(0, variant.StockQuantity);

                string? thumbCdn = null;
                if (!string.IsNullOrWhiteSpace(variant.SpecImageUrl)
                    && IsSupportedWeChatImageUrl(variant.SpecImageUrl))
                {
                    var thumbRes = await EnsureWeChatCdnAsync(NormalizeListingImageSource(variant.SpecImageUrl.Trim()), "image").ConfigureAwait(false);
                    if (!thumbRes.Ok)
                    {
                        if (thumbRes.ErrorResult?.ErrorCode is ErrorCodes.BusinessRejected or ErrorCodes.PermissionDenied)
                        {
                            return thumbRes.ErrorResult!;
                        }
                        logger.LogWarning("跳过无效 SKU 规格图 {Url}: {Reason}", variant.SpecImageUrl, thumbRes.ErrorResult?.ErrorMessage);
                    }
                    else
                    {
                        thumbCdn = thumbRes.CdnUrl;
                    }
                }

                var skuDict = new Dictionary<string, object?>
                {
                    ["outSkuId"] = BusinessDataGuard.TruncateRequired(variant.SkuCode, 64, $"sku-{variant.Id}"),
                    ["salePrice"] = saleCents,
                    ["stock"] = stock,
                };
                if (!string.IsNullOrWhiteSpace(variant.SkuCode))
                {
                    skuDict["skuCode"] = BusinessDataGuard.Truncate(variant.SkuCode, 64);
                }
                if (!string.IsNullOrWhiteSpace(thumbCdn))
                {
                    skuDict["thumbImg"] = thumbCdn;
                }
                if (!string.IsNullOrWhiteSpace(variant.SpecName))
                {
                    skuDict["attrs"] = new[]
                    {
                        new { key = "规格", value = BusinessDataGuard.TruncateRequired(variant.SpecName, 64, "默认规格") }
                    };
                }
                skuPayloads.Add(skuDict);
            }
        }
        else
        {
            var fallbackCents = request.SalePriceCents is > 0
                ? request.SalePriceCents.Value
                : Math.Max(100, (int)Math.Round(project.SuggestedPrice * 100m, MidpointRounding.AwayFromZero));
            minSalePriceCents = fallbackCents;
            skuPayloads.Add(new Dictionary<string, object?>
            {
                ["outSkuId"] = BusinessDataGuard.TruncateRequired($"{project.ProjectNo}-01", 64, "sku-01"),
                ["salePrice"] = fallbackCents,
                ["stock"] = request.Stock is >= 0 ? request.Stock.Value : 999,
            });
        }

        if (minSalePriceCents == int.MaxValue)
        {
            minSalePriceCents = 0;
        }

        var draftTitle = BusinessDataGuard.TruncateRequired(
            string.IsNullOrWhiteSpace(request.Title) ? project.Title : request.Title,
            120,
            project.ProjectNo);

        var existingListing = await db.Queryable<SkuChannelListing>()
            .Where(l => l.ProjectId == project.Id && l.ShopId == store.ShopId)
            .OrderByDescending(l => l.Id)
            .FirstAsync(ct).ConfigureAwait(false);

        // save_product_draft（严格遵守 additionalProperties: false，固定走 listing=0 草稿箱）
        var draftOpId = BuildWeixinOperationId(project.ProjectNo, "draft");
        var draftArgs = new Dictionary<string, object?>
        {
            ["operationId"] = draftOpId,
            ["title"] = draftTitle,
            ["headImgs"] = cdnHeadImgs,
            ["skus"] = skuPayloads,
            ["autoMatch"] = request.AutoMatch ?? true,
            ["brandId"] = string.IsNullOrWhiteSpace(request.BrandId) ? "2100000000" : request.BrandId.Trim(),
            ["deliverMethod"] = request.DeliverMethod ?? 0,
            ["expressWeight"] = request.ExpressWeight is > 0 ? request.ExpressWeight.Value : 500,
        };

        if (request.ExtraService is { ValueKind: JsonValueKind.Object } customExtra)
        {
            draftArgs["extraService"] = customExtra;
        }
        else
        {
            draftArgs["extraService"] = new { seven_day_return = 1 };
        }

        if (!string.IsNullOrWhiteSpace(request.ShortTitle))
        {
            draftArgs["shortTitle"] = BusinessDataGuard.Truncate(request.ShortTitle, 20);
        }
        if (cdnDetailImgs.Count > 0)
        {
            draftArgs["detailImgs"] = cdnDetailImgs;
        }
        if (!string.IsNullOrWhiteSpace(cdnHeadVideo))
        {
            draftArgs["headVideos"] = cdnHeadVideo;
        }
        if (!string.IsNullOrWhiteSpace(request.Desc))
        {
            draftArgs["desc"] = request.Desc.Trim();
        }
        if (request.Cats is { ValueKind: JsonValueKind.Array } catsArr && catsArr.GetArrayLength() > 0)
        {
            draftArgs["cats"] = catsArr;
        }
        if (!string.IsNullOrWhiteSpace(request.ExpressTemplateId))
        {
            draftArgs["expressTemplateId"] = request.ExpressTemplateId.Trim();
        }
        if (!string.IsNullOrWhiteSpace(request.AfterSaleAddressId))
        {
            draftArgs["afterSaleAddressId"] = request.AfterSaleAddressId.Trim();
        }
        if (!string.IsNullOrWhiteSpace(existingListing?.OnlineProductId))
        {
            draftArgs["productId"] = existingListing.OnlineProductId;
        }

        var draftEnv = await mcpTools.InvokeWithCredentialAsync(
            WeixinMcpServerId,
            "save_product_draft",
            JsonSerializer.SerializeToElement(draftArgs),
            toolContext,
            shopCredential,
            ct).ConfigureAwait(false);

        var (draftOk, draftDataOpt, draftErr) = BusinessDataGuard.ExtractMcpPayload(draftEnv, "微信小店创建草稿失败");
        if (!draftOk || draftDataOpt is not { } draftData)
        {
            var (readable, errCode, isCredErr) = BusinessDataGuard.ParseMcpError(
                draftEnv.Error?.Message ?? draftErr,
                "微信小店创建草稿失败");
            if (isCredErr)
            {
                await MarkStoreExpiredAsync(store.Id, ct).ConfigureAwait(false);
            }
            logger.LogWarning("微信小店 save_product_draft 失败: project={Project} shop={Shop} code={Code} msg={Message}",
                project.ProjectNo, store.ShopId, errCode ?? "-", readable);
            return ListingCallResult.Fail(
                StatusCodes.Status502BadGateway,
                isCredErr ? ErrorCodes.BusinessRejected : (draftEnv.Error?.Code ?? ErrorCodes.NetworkError),
                readable);
        }

        var onlineProductId = BusinessDataGuard.GetJsonString(draftData, "productId");
        var matchedCatId = ExtractMatchedCategoryId(draftData);
        var nowUtc = DateTime.UtcNow;
        var onlinePriceYuan = Math.Round(minSalePriceCents / 100m, 2, MidpointRounding.AwayFromZero);

        SkuChannelListing savedListing;
        db.Ado.BeginTran();
        try
        {
            if (existingListing is not null)
            {
                existingListing.OnlineProductId = BusinessDataGuard.Truncate(onlineProductId, 128) ?? existingListing.OnlineProductId;
                existingListing.ChannelCategoryId = BusinessDataGuard.Truncate(matchedCatId, 64) ?? existingListing.ChannelCategoryId;
                existingListing.ChannelTitle = BusinessDataGuard.Truncate(draftTitle, 255);
                existingListing.ChannelStatus = "draft";
                existingListing.OnlinePrice = onlinePriceYuan;
                existingListing.AuditRejectReason = null;
                existingListing.LastSyncAt = nowUtc;
                await db.Updateable(existingListing).ExecuteCommandAsync(ct).ConfigureAwait(false);
                savedListing = existingListing;
            }
            else
            {
                savedListing = new SkuChannelListing
                {
                    ProjectId = project.Id,
                    ShopId = store.ShopId,
                    Platform = BusinessDataGuard.TruncateRequired(store.Platform, 32, "weixin_shop"),
                    OnlineProductId = BusinessDataGuard.Truncate(onlineProductId, 128),
                    ChannelCategoryId = BusinessDataGuard.Truncate(matchedCatId, 64),
                    ChannelTitle = BusinessDataGuard.Truncate(draftTitle, 255),
                    ChannelStatus = "draft",
                    OnlinePrice = onlinePriceYuan,
                    AuditRejectReason = null,
                    PublishedAt = null,
                    LastSyncAt = nowUtc,
                };
                savedListing.Id = await db.Insertable(savedListing).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
            }

            if (project.Status is "scouted" or "sourced" or "creative_ready")
            {
                project.Status = "pending_review";
            }
            project.UpdatedAt = nowUtc;
            await db.Updateable(project).ExecuteCommandAsync(ct).ConfigureAwait(false);

            await db.Insertable(new SkuPipelineAudit
            {
                ProjectId = project.Id,
                AgentKey = "publisher",
                StepCode = "save_product_draft",
                Status = "success",
                Notes = BusinessDataGuard.Truncate($"已推送至店铺「{store.ShopName}」草稿箱（listing=0, productId={onlineProductId}）", 512),
                CreatedAt = nowUtc,
            }).ExecuteCommandAsync(ct).ConfigureAwait(false);

            db.Ado.CommitTran();
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }

        return ListingCallResult.Ok(new
        {
            listing = ToListingDto(savedListing, project, store),
            store = new
            {
                shopId = store.ShopId,
                shopName = store.ShopName,
                platform = store.Platform,
                appIdMasked = ApiKeyProtector.Hint(store.AppId),
            },
            uploadedMedia = new
            {
                headImgs = cdnHeadImgs,
                detailImgs = cdnDetailImgs,
                headVideo = cdnHeadVideo,
                uploadedCount = uploadedCache.Count,
            },
            mcpResult = draftData.Clone(),
        });
    }

    public async Task<ListingCallResult> SyncListingAsync(
        long listingId,
        string traceId,
        CancellationToken ct = default)
    {
        var listing = await db.Queryable<SkuChannelListing>().FirstAsync(l => l.Id == listingId, ct).ConfigureAwait(false);
        if (listing is null)
        {
            return ListingCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"刊登记录不存在: {listingId}");
        }

        if (string.IsNullOrWhiteSpace(listing.OnlineProductId))
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "该刊登记录尚无平台商品 ID（onlineProductId）");
        }

        var store = storeCredentials.ResolveStore(listing.ShopId);
        if (store is null)
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, $"未找到店铺：{listing.ShopId}");
        }

        var shopCredential = storeCredentials.ResolveCredential(store.ShopId);
        if (string.IsNullOrWhiteSpace(shopCredential))
        {
            return ListingCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError,
                $"店铺「{store.ShopName}」缺少有效的 AppID 或 AppSecret");
        }

        var ensured = await EnsureWeixinConnectedAsync(ct).ConfigureAwait(false);
        if (!ensured.Ok)
        {
            return ListingCallResult.Fail(StatusCodes.Status502BadGateway, ErrorCodes.NetworkError, ensured.Error!);
        }

        var toolContext = new ToolContext("publisher", traceId, $"listing-sync-{listing.Id}", DryRun: false);
        var productId = listing.OnlineProductId.Trim();

        // 先查 get_product_detail(dataType=3)，若失败则回退 dataType=2
        JsonElement? detailData = null;
        var detail3Env = await mcpTools.InvokeWithCredentialAsync(
            WeixinMcpServerId,
            "get_product_detail",
            JsonSerializer.SerializeToElement(new { productId, dataType = 3 }),
            toolContext,
            shopCredential,
            ct).ConfigureAwait(false);

        var (d3Ok, d3Data, _) = BusinessDataGuard.ExtractMcpPayload(detail3Env);
        if (d3Ok && d3Data.HasValue)
        {
            detailData = d3Data.Value;
        }
        else
        {
            var detail2Env = await mcpTools.InvokeWithCredentialAsync(
                WeixinMcpServerId,
                "get_product_detail",
                JsonSerializer.SerializeToElement(new { productId, dataType = 2 }),
                toolContext,
                shopCredential,
                ct).ConfigureAwait(false);
            var (d2Ok, d2Data, d2Err) = BusinessDataGuard.ExtractMcpPayload(detail2Env, "查询微信小店商品详情失败");
            if (d2Ok && d2Data.HasValue)
            {
                detailData = d2Data.Value;
            }
            else
            {
                var (readable, _, isCredErr) = BusinessDataGuard.ParseMcpError(
                    detail2Env.Error?.Message ?? d2Err, "查询微信小店商品详情失败");
                if (isCredErr)
                {
                    await MarkStoreExpiredAsync(store.Id, ct).ConfigureAwait(false);
                }
                return ListingCallResult.Fail(
                    StatusCodes.Status502BadGateway,
                    isCredErr ? ErrorCodes.BusinessRejected : (detail2Env.Error?.Code ?? ErrorCodes.NetworkError),
                    readable);
            }
        }

        // 查询发布/审核状态 get_publish_status
        var statusEnv = await mcpTools.InvokeWithCredentialAsync(
            WeixinMcpServerId,
            "get_publish_status",
            JsonSerializer.SerializeToElement(new { productId }),
            toolContext,
            shopCredential,
            ct).ConfigureAwait(false);

        var (stOk, stDataOpt, stErr) = BusinessDataGuard.ExtractMcpPayload(statusEnv, "查询商品审核状态失败");
        if (!stOk || stDataOpt is not { } stData)
        {
            var (readable, _, isCredErr) = BusinessDataGuard.ParseMcpError(
                statusEnv.Error?.Message ?? stErr, "查询商品审核状态失败");
            if (isCredErr)
            {
                await MarkStoreExpiredAsync(store.Id, ct).ConfigureAwait(false);
            }
            return ListingCallResult.Fail(
                StatusCodes.Status502BadGateway,
                isCredErr ? ErrorCodes.BusinessRejected : (statusEnv.Error?.Code ?? ErrorCodes.NetworkError),
                readable);
        }

        var auditState = BusinessDataGuard.GetJsonString(stData, "auditState")
                         ?? (detailData.HasValue ? BusinessDataGuard.GetJsonString(detailData.Value, "auditState") : null)
                         ?? listing.ChannelStatus
                         ?? "draft";
        var normalizedStatus = BusinessDataGuard.TruncateRequired(auditState.ToLowerInvariant(), 32, "draft");
        var rejectReason = BusinessDataGuard.GetJsonString(stData, "rejectReason");
        var detailTitle = detailData.HasValue ? BusinessDataGuard.GetJsonString(detailData.Value, "title") : null;
        var minPriceCents = detailData.HasValue ? BusinessDataGuard.GetJsonInt(detailData.Value, "minPriceCents") : null;

        var nowUtc = DateTime.UtcNow;
        var project = await db.Queryable<SkuProject>().FirstAsync(p => p.Id == listing.ProjectId, ct).ConfigureAwait(false);

        db.Ado.BeginTran();
        try
        {
            listing.ChannelStatus = normalizedStatus;
            if (!string.IsNullOrWhiteSpace(detailTitle))
            {
                listing.ChannelTitle = BusinessDataGuard.Truncate(detailTitle, 255);
            }
            if (minPriceCents is > 0)
            {
                listing.OnlinePrice = Math.Round(minPriceCents.Value / 100m, 2, MidpointRounding.AwayFromZero);
            }
            listing.AuditRejectReason = BusinessDataGuard.Truncate(rejectReason, 255);
            listing.LastSyncAt = nowUtc;
            if (string.Equals(normalizedStatus, "online", StringComparison.OrdinalIgnoreCase))
            {
                listing.PublishedAt ??= nowUtc;
            }
            await db.Updateable(listing).ExecuteCommandAsync(ct).ConfigureAwait(false);

            if (project is not null)
            {
                if (string.Equals(normalizedStatus, "online", StringComparison.OrdinalIgnoreCase))
                {
                    project.Status = "published";
                    project.UpdatedAt = nowUtc;
                    await db.Updateable(project).ExecuteCommandAsync(ct).ConfigureAwait(false);
                }
                else if (string.Equals(normalizedStatus, "auditing", StringComparison.OrdinalIgnoreCase)
                         && project.Status is "scouted" or "sourced" or "creative_ready")
                {
                    project.Status = "pending_review";
                    project.UpdatedAt = nowUtc;
                    await db.Updateable(project).ExecuteCommandAsync(ct).ConfigureAwait(false);
                }
            }

            await db.Insertable(new SkuPipelineAudit
            {
                ProjectId = listing.ProjectId,
                AgentKey = "publisher",
                StepCode = "listing_sync",
                Status = "success",
                Notes = BusinessDataGuard.Truncate($"同步商品 {productId} 状态：{normalizedStatus}", 512),
                CreatedAt = nowUtc,
            }).ExecuteCommandAsync(ct).ConfigureAwait(false);

            db.Ado.CommitTran();
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }

        return ListingCallResult.Ok(new
        {
            listing = ToListingDto(listing, project, store),
            detail = detailData?.Clone(),
            publishStatus = stData.Clone(),
        });
    }

    private async Task<SkuProject?> ResolveProjectAsync(string key, CancellationToken ct)
    {
        if (long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId) && numericId > 0)
        {
            var byId = await db.Queryable<SkuProject>().FirstAsync(p => p.Id == numericId, ct).ConfigureAwait(false);
            if (byId is not null) return byId;
        }
        return await db.Queryable<SkuProject>().FirstAsync(p => p.ProjectNo == key, ct).ConfigureAwait(false);
    }

    private async Task<(bool Ok, string? Error)> EnsureWeixinConnectedAsync(CancellationToken ct)
    {
        var state = catalog.GetState(WeixinMcpServerId);
        if (state is null || !string.Equals(state.State, McpServiceState.Connected, StringComparison.Ordinal))
        {
            await reconciler.HandshakeAsync(WeixinMcpServerId, ct).ConfigureAwait(false);
            state = catalog.GetState(WeixinMcpServerId);
        }

        if (state is null || !string.Equals(state.State, McpServiceState.Connected, StringComparison.Ordinal))
        {
            var reason = string.IsNullOrWhiteSpace(state?.LastError)
                ? "微信小店 MCP（mcp-weixin-shop）未连接"
                : $"微信小店 MCP（mcp-weixin-shop）不可用: {state.LastError}";
            return (false, reason);
        }

        return (true, null);
    }

    private async Task MarkStoreExpiredAsync(long storeId, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        await db.Updateable<StoreInstance>()
            .SetColumns(s => new StoreInstance { AuthStatus = "expired", UpdatedAt = nowUtc })
            .Where(s => s.Id == storeId)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);
    }

    private static string? ReadProjectKey(JsonElement? el)
    {
        if (!el.HasValue) return null;
        return el.Value.ValueKind switch
        {
            JsonValueKind.String => el.Value.GetString()?.Trim(),
            JsonValueKind.Number => el.Value.GetRawText(),
            _ => null,
        };
    }

    private static bool IsSupportedWeChatImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var pathPart = url.Trim().Split('?', '#')[0];
        if (pathPart.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            || pathPart.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var tpsMatch = System.Text.RegularExpressions.Regex.Match(pathPart, @"-tps-(\d+)-(\d+)\.", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (tpsMatch.Success
            && int.TryParse(tpsMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(tpsMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            && (w <= 64 || h <= 64))
        {
            return false;
        }
        return true;
    }

    private static string NormalizeListingImageSource(string source)
    {
        if (source.EndsWith(".jpg_.webp", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith(".jpeg_.webp", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith(".png_.webp", StringComparison.OrdinalIgnoreCase))
        {
            return source[..^6];
        }
        return source;
    }

    private static bool IsWeChatCdnUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        var host = uri.Host;
        return WeChatCdnHosts.Any(h =>
            string.Equals(host, h, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
    }

    private static int SourcePriority(string? sourceType) => (sourceType ?? string.Empty).ToLowerInvariant() switch
    {
        "ai_generated" => 0,
        "manual" => 1,
        "raw_1688" => 2,
        _ => 3,
    };

    internal static string BuildWeixinOperationId(string projectNo, string step)
    {
        const int maxLen = 96;
        var cleanStep = OpIdUnsafeRegex().Replace(step ?? "step", "-").Trim('-');
        if (cleanStep.Length > 20)
        {
            cleanStep = cleanStep[..20].Trim('-');
        }
        if (string.IsNullOrEmpty(cleanStep))
        {
            cleanStep = "step";
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{projectNo}:{cleanStep}:{Guid.NewGuid():N}"));
        var hash16 = Convert.ToHexString(hashBytes[..8]).ToLowerInvariant();
        var tail = $"-{cleanStep}-{hash16}";
        var maxProjLen = Math.Max(1, maxLen - 3 - tail.Length);

        var cleanProj = OpIdUnsafeRegex().Replace(projectNo ?? "sku", "-").Trim('-');
        if (cleanProj.Length > maxProjLen)
        {
            cleanProj = cleanProj[..maxProjLen].Trim('-');
        }
        if (string.IsNullOrEmpty(cleanProj))
        {
            cleanProj = "sku";
        }

        return $"op-{cleanProj}{tail}";
    }

    private static string? ExtractMatchedCategoryId(JsonElement draftData)
    {
        if (draftData.ValueKind != JsonValueKind.Object) return null;
        if (!draftData.TryGetProperty("autoMatched", out var autoNode) || autoNode.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (autoNode.TryGetProperty("catsV2", out var catsEl) && catsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in catsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("cat_id", out var idEl))
                {
                    return BusinessDataGuard.ReadJsonScalarAsString(idEl);
                }
                if (item.TryGetProperty("catId", out var idEl2))
                {
                    return BusinessDataGuard.ReadJsonScalarAsString(idEl2);
                }
            }
        }
        return null;
    }

    private static object ToListingDto(SkuChannelListing l, SkuProject? proj, StoreInstance? store) => new
    {
        id = l.Id,
        projectId = l.ProjectId,
        projectNo = proj?.ProjectNo ?? string.Empty,
        projectTitle = proj?.Title ?? string.Empty,
        shopId = l.ShopId,
        shopName = store?.ShopName ?? l.ShopId,
        platform = l.Platform,
        appIdMasked = store is not null && !string.IsNullOrWhiteSpace(store.AppId)
            ? ApiKeyProtector.Hint(store.AppId)
            : string.Empty,
        onlineProductId = l.OnlineProductId,
        channelCategoryId = l.ChannelCategoryId,
        channelTitle = l.ChannelTitle,
        channelStatus = l.ChannelStatus,
        onlinePrice = l.OnlinePrice,
        auditRejectReason = l.AuditRejectReason,
        publishedAt = l.PublishedAt,
        lastSyncAt = l.LastSyncAt,
    };

    internal IReadOnlyList<string> GetAllowedMediaRoots()
        => studioService?.GetAllowedMediaRoots()
           ?? StudioService.GetAllowedMediaRoots(configuration, Directory.GetCurrentDirectory());

    internal const long WeChatMaxUploadImageBytes = 1_850_000;

    internal static async Task<string?> TryCompressLocalImageForWeChatAsync(
        string source,
        ILogger logger,
        CancellationToken ct,
        IReadOnlyList<string>? allowedMediaRoots = null,
        Func<string, string, string, string, CancellationToken, Task<bool>>? ffmpegPassRunner = null)
    {
        if (string.IsNullOrWhiteSpace(source)
            || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !Path.IsPathRooted(source)
            || !File.Exists(source))
        {
            return null;
        }

        var effectiveRoots = allowedMediaRoots
            ?? StudioService.GetAllowedMediaRoots(null, Directory.GetCurrentDirectory());
        var validation = StudioService.ValidateLocalMediaPath(source, effectiveRoots, AllowedLocalImageExtensions);
        if (!validation.Allowed)
        {
            throw new UnauthorizedAccessException(validation.ErrorMessage ?? "文件路径不在允许的媒体目录白名单内");
        }
        var resolvedSource = validation.ResolvedPath!;

        long size;
        try
        {
            size = new FileInfo(resolvedSource).Length;
        }
        catch
        {
            return null;
        }

        if (size <= WeChatMaxUploadImageBytes)
        {
            return null;
        }

        var dir = Path.GetDirectoryName(resolvedSource);
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(resolvedSource);
        var safeStem = stem.Length > 24 ? stem[..24] : stem;
        if (safeStem.Length > 0 && char.IsHighSurrogate(safeStem[^1]))
        {
            safeStem = safeStem[..^1];
        }
        if (string.IsNullOrWhiteSpace(safeStem))
        {
            safeStem = "img";
        }
        var tempPath = Path.Combine(dir, $"{safeStem}.wx_{Guid.NewGuid():N}.jpg");
        foreach (var (scale, qv) in new[] { ("scale='min(1600,iw)':-2", "4"), ("scale='min(1200,iw)':-2", "6") })
        {
            try
            {
                bool passOk;
                if (ffmpegPassRunner is not null)
                {
                    passOk = await ffmpegPassRunner(resolvedSource, tempPath, scale, qv, ct).ConfigureAwait(false);
                }
                else
                {
                    using var proc = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = "ffmpeg",
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true,
                        }
                    };
                    proc.StartInfo.ArgumentList.Add("-y");
                    proc.StartInfo.ArgumentList.Add("-i");
                    proc.StartInfo.ArgumentList.Add(resolvedSource);
                    proc.StartInfo.ArgumentList.Add("-vf");
                    proc.StartInfo.ArgumentList.Add(scale);
                    proc.StartInfo.ArgumentList.Add("-q:v");
                    proc.StartInfo.ArgumentList.Add(qv);
                    proc.StartInfo.ArgumentList.Add(tempPath);

                    if (!proc.Start())
                    {
                        break;
                    }

                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter(TimeSpan.FromSeconds(30));
                    await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    passOk = proc.ExitCode == 0;
                }

                if (passOk && File.Exists(tempPath))
                {
                    var outLen = new FileInfo(tempPath).Length;
                    if (outLen > 0 && outLen <= WeChatMaxUploadImageBytes)
                    {
                        return tempPath;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "压缩微信上传图片失败: source={Source}", resolvedSource);
                break;
            }
        }

        long finalLen = 0;
        if (File.Exists(tempPath))
        {
            finalLen = new FileInfo(tempPath).Length;
            if (!string.Equals(tempPath, resolvedSource, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        throw new InvalidOperationException(
            finalLen > WeChatMaxUploadImageBytes
                ? $"本地图片压缩后仍超过微信小店上限（{finalLen} > {WeChatMaxUploadImageBytes} 字节）：{Path.GetFileName(resolvedSource)}"
                : $"本地图片超过微信小店上限（{size} > {WeChatMaxUploadImageBytes} 字节）且压缩失败：{Path.GetFileName(resolvedSource)}");
    }
}

public sealed record ListingCallResult(bool Success, int HttpStatus, int ErrorCode, string? ErrorMessage, object? Data)
{
    public static ListingCallResult Ok(object data) => new(true, StatusCodes.Status200OK, 0, null, data);
    public static ListingCallResult Fail(int httpStatus, int errorCode, string message) => new(false, httpStatus, errorCode, message, null);
}

public sealed record CreateListingDraftRequest(
    JsonElement? ProjectId,
    string? ShopId = null,
    string? Title = null,
    string? ShortTitle = null,
    string? Desc = null,
    JsonElement? Cats = null,
    string? ExpressTemplateId = null,
    int? ExpressWeight = null,
    string? AfterSaleAddressId = null,
    string? BrandId = null,
    int? DeliverMethod = null,
    JsonElement? ExtraService = null,
    bool? AutoMatch = true,
    int? SalePriceCents = null,
    int? Stock = null,
    IReadOnlyList<string>? HeadImgs = null,
    IReadOnlyList<string>? DetailImgs = null,
    string? HeadVideos = null,
    int? Listing = 0);
