using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using SqlSugar;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;
using Wizstar.Mcp;

namespace Wizstar.Api.Services;

/// <summary>
/// 内容制作工坊服务（M3.2）：
///   - 1688 商品详情与全套媒体/SKU 采集（mcp-1688.get_offer）；
///   - 商品素材资产管理与排序封面设置（sku_media）；
///   - 严格路径规范化与目录白名单媒体流式读取。
/// </summary>
public sealed partial class StudioService(
    ISqlSugarClient db,
    McpCatalog catalog,
    McpReconciler reconciler,
    McpToolProvider mcpTools,
    IConfiguration configuration,
    ILogger<StudioService> logger,
    string? contentRootPath = null)
{
    private const string Ali1688ServerId = "mcp-1688";

    private static readonly HashSet<string> AllowedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image_main", "image_detail", "video_source", "video_generated"
    };

    private static readonly Dictionary<string, string> AllowedExtensionMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".gif"] = "image/gif",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".mov"] = "video/quicktime",
    };

    private readonly string _contentRootPath = string.IsNullOrWhiteSpace(contentRootPath)
        ? Directory.GetCurrentDirectory()
        : contentRootPath;

    [GeneratedRegex(@"^\d{6,20}$")]
    private static partial Regex OfferIdRegex();

    public async Task<SkuProject?> ResolveProjectAsync(string projectIdOrNo, CancellationToken ct = default)
    {
        var key = (projectIdOrNo ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return null;
        }

        if (long.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId) && numericId > 0)
        {
            var byId = await db.Queryable<SkuProject>().FirstAsync(p => p.Id == numericId, ct).ConfigureAwait(false);
            if (byId is not null)
            {
                return byId;
            }
        }

        return await db.Queryable<SkuProject>().FirstAsync(p => p.ProjectNo == key, ct).ConfigureAwait(false);
    }

    public async Task<object> ListProjectsAsync(string? keyword, string? status, CancellationToken ct = default)
    {
        var projects = await db.Queryable<SkuProject>()
            .OrderByDescending(p => p.UpdatedAt)
            .OrderByDescending(p => p.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            projects = projects.Where(p =>
                    p.Title.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || p.ProjectNo.Contains(kw, StringComparison.OrdinalIgnoreCase)
                    || (p.CategoryName?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var st = status.Trim();
            projects = projects.Where(p => string.Equals(p.Status, st, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var projectIds = projects.Select(p => p.Id).ToList();
        var sourcings = projectIds.Count == 0
            ? []
            : await db.Queryable<SkuSourcing>().Where(s => projectIds.Contains(s.ProjectId)).ToListAsync(ct).ConfigureAwait(false);
        var variants = projectIds.Count == 0
            ? []
            : await db.Queryable<SkuVariant>().Where(v => projectIds.Contains(v.ProjectId)).ToListAsync(ct).ConfigureAwait(false);
        var medias = projectIds.Count == 0
            ? []
            : await db.Queryable<SkuMedia>().Where(m => projectIds.Contains(m.ProjectId)).ToListAsync(ct).ConfigureAwait(false);

        var sourcingByProject = sourcings
            .GroupBy(s => s.ProjectId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Id).First());
        var variantsByProject = variants
            .GroupBy(v => v.ProjectId)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Id).ToList());
        var mediaByProject = medias
            .GroupBy(m => m.ProjectId)
            .ToDictionary(g => g.Key, g => g
                .OrderByDescending(x => x.IsCover)
                .ThenBy(x => x.SortOrder)
                .ThenBy(x => x.Id)
                .ToList());

        var rows = projects.Select(p =>
        {
            var src = sourcingByProject.GetValueOrDefault(p.Id);
            var vars = variantsByProject.GetValueOrDefault(p.Id) ?? [];
            var mList = mediaByProject.GetValueOrDefault(p.Id) ?? [];
            var cover = mList.FirstOrDefault(m => m.IsCover) ?? mList.FirstOrDefault(m => m.MediaType == "image_main");
            var counts = BuildMediaCounts(mList);

            return new
            {
                id = p.Id,
                projectNo = p.ProjectNo,
                title = p.Title,
                categoryName = p.CategoryName,
                selectionSource = p.SelectionSource,
                pipelineId = p.PipelineId,
                currentStage = p.CurrentStage,
                stageStatus = p.StageStatus,
                status = p.Status,
                minCost = p.MinCost,
                suggestedPrice = p.SuggestedPrice,
                avgMarginRate = p.AvgMarginRate,
                coverImageUrl = p.CoverImageUrl,
                createdAt = p.CreatedAt,
                updatedAt = p.UpdatedAt,
                sourcing = src is null ? null : new
                {
                    id = src.Id,
                    supplierPlatform = src.SupplierPlatform,
                    supplierShopName = src.SupplierShopName,
                    supplierOfferId = src.SupplierOfferId,
                    supplierOfferUrl = src.SupplierOfferUrl,
                    supplierShopUrl = src.SupplierShopUrl,
                    factoryScore = src.FactoryScore,
                    minOrderQuantity = src.MinOrderQuantity,
                    shippingFee = src.ShippingFee,
                    dispatchAddress = src.DispatchAddress,
                },
                variantCount = vars.Count,
                totalStock = vars.Sum(v => v.StockQuantity),
                variants = vars.Select(ToVariantDto).ToList(),
                mediaCounts = counts,
                coverMedia = cover is null ? null : ToMediaDto(cover),
                assets = mList.Select(ToMediaDto).ToList(),
            };
        }).ToList();

        var summary = new
        {
            totalProjects = projects.Count,
            totalMedia = medias.Count,
            aiGeneratedMedia = medias.Count(m => string.Equals(m.SourceType, "ai_generated", StringComparison.OrdinalIgnoreCase)),
            creativeReadyCount = projects.Count(p => string.Equals(p.Status, "creative_ready", StringComparison.OrdinalIgnoreCase)),
        };

        return new { summary, rows, total = rows.Count };
    }

    public async Task<StudioCallResult> GetProjectMediaAsync(string projectIdOrNo, CancellationToken ct = default)
    {
        var project = await ResolveProjectAsync(projectIdOrNo, ct).ConfigureAwait(false);
        if (project is null)
        {
            return StudioCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"商品立项不存在: {projectIdOrNo}");
        }

        var media = await db.Queryable<SkuMedia>()
            .Where(m => m.ProjectId == project.Id)
            .OrderByDescending(m => m.IsCover)
            .OrderBy(m => m.SortOrder)
            .OrderBy(m => m.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        return StudioCallResult.Ok(new
        {
            project = ToProjectDto(project),
            media = media.Select(ToMediaDto).ToList(),
            counts = BuildMediaCounts(media),
        });
    }

    public async Task<StudioCallResult> Collect1688Async(
        string projectIdOrNo,
        string? requestOfferId,
        string traceId,
        CancellationToken ct = default)
    {
        var project = await ResolveProjectAsync(projectIdOrNo, ct).ConfigureAwait(false);
        if (project is null)
        {
            return StudioCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"商品立项不存在: {projectIdOrNo}");
        }

        var existingSourcing = await db.Queryable<SkuSourcing>()
            .Where(s => s.ProjectId == project.Id)
            .OrderByDescending(s => s.IsPrimary)
            .OrderBy(s => s.Id)
            .FirstAsync(ct).ConfigureAwait(false);

        var offerId = (string.IsNullOrWhiteSpace(requestOfferId) ? existingSourcing?.SupplierOfferId : requestOfferId)?.Trim() ?? string.Empty;
        if (!OfferIdRegex().IsMatch(offerId))
        {
            return StudioCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError,
                "需要有效的 1688 商品 offerId（6~20 位纯数字）");
        }

        var ensured = await EnsureMcpConnectedAsync(Ali1688ServerId, "1688 采购 MCP（mcp-1688）", ct).ConfigureAwait(false);
        if (!ensured.Ok)
        {
            return StudioCallResult.Fail(StatusCodes.Status502BadGateway, ErrorCodes.NetworkError, ensured.Error!);
        }

        var args = JsonSerializer.SerializeToElement(new { offerId });
        var env = await mcpTools.InvokeWithCredentialAsync(
            Ali1688ServerId,
            "get_offer",
            args,
            new ToolContext("creative", traceId, $"studio-collect-{project.ProjectNo}", DryRun: false),
            shopCredential: null,
            ct).ConfigureAwait(false);

        var (ok, payloadOpt, errMsg) = BusinessDataGuard.ExtractMcpPayload(env, "1688 get_offer 调用失败");
        if (!ok || payloadOpt is not { } payload)
        {
            return StudioCallResult.Fail(StatusCodes.Status502BadGateway, env.Error?.Code ?? ErrorCodes.NetworkError, errMsg ?? "1688 商品采集失败");
        }

        var offerUrl = BusinessDataGuard.GetJsonString(payload, "url")
                       ?? $"https://detail.1688.com/offer/{offerId}.html";

        decimal minYuan = 0m;
        if (payload.TryGetProperty("price", out var priceEl))
        {
            if (priceEl.ValueKind == JsonValueKind.Object)
            {
                minYuan = BusinessDataGuard.GetJsonDecimal(priceEl, "min")
                          ?? BusinessDataGuard.GetJsonDecimal(priceEl, "max")
                          ?? 0m;
            }
            else if (priceEl.ValueKind == JsonValueKind.Number && priceEl.TryGetDecimal(out var pDec))
            {
                minYuan = pDec;
            }
        }
        minYuan = Math.Max(0m, Math.Round(minYuan, 2, MidpointRounding.AwayFromZero));

        int shippingFeeCents = BusinessDataGuard.GetJsonInt(payload, "shippingFeeCents") ?? 0;
        if (shippingFeeCents <= 0 && payload.TryGetProperty("freight", out var freightEl) && freightEl.ValueKind == JsonValueKind.Object)
        {
            shippingFeeCents = BusinessDataGuard.GetJsonInt(freightEl, "shippingFeeCents") ?? 0;
        }
        var shippingFeeYuan = Math.Round(Math.Max(0, shippingFeeCents) / 100m, 2, MidpointRounding.AwayFromZero);

        var moq = Math.Max(1, BusinessDataGuard.GetJsonInt(payload, "moq") ?? 1);

        string? dispatchAddress = null;
        if (payload.TryGetProperty("location", out var locEl) && locEl.ValueKind == JsonValueKind.Object)
        {
            var prov = BusinessDataGuard.GetJsonString(locEl, "province");
            var city = BusinessDataGuard.GetJsonString(locEl, "city");
            var combinedLoc = string.Join(" ", new[] { prov, city }.Where(x => !string.IsNullOrWhiteSpace(x)));
            dispatchAddress = BusinessDataGuard.Truncate(combinedLoc, 128);
        }

        string? supplierName = null;
        string? supplierShopUrl = null;
        if (payload.TryGetProperty("supplier", out var supEl) && supEl.ValueKind == JsonValueKind.Object)
        {
            supplierName = BusinessDataGuard.GetJsonString(supEl, "name");
            supplierShopUrl = BusinessDataGuard.GetJsonString(supEl, "shopUrl");
        }

        var mainImages = ExtractStringArray(payload, "mainImages");
        var detailImages = ExtractStringArray(payload, "detailImages");
        var videoUrl = BusinessDataGuard.GetJsonString(payload, "videoUrl")?.Trim();

        var existingMedia = await db.Queryable<SkuMedia>()
            .Where(m => m.ProjectId == project.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var existingVariants = await db.Queryable<SkuVariant>()
            .Where(v => v.ProjectId == project.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var nowUtc = DateTime.UtcNow;
        var addedMedia = new List<SkuMedia>();
        var upsertedVariants = new List<SkuVariant>();
        SkuSourcing savedSourcing;

        db.Ado.BeginTran();
        try
        {
            if (existingSourcing is not null)
            {
                existingSourcing.SupplierPlatform = "1688";
                existingSourcing.SupplierOfferId = BusinessDataGuard.TruncateRequired(offerId, 64, offerId);
                existingSourcing.SupplierOfferUrl = BusinessDataGuard.Truncate(offerUrl, 512) ?? existingSourcing.SupplierOfferUrl;
                existingSourcing.SupplierShopName = BusinessDataGuard.TruncateRequired(
                    supplierName ?? existingSourcing.SupplierShopName, 128, "1688 供应商");
                existingSourcing.SupplierShopUrl = BusinessDataGuard.Truncate(supplierShopUrl, 512) ?? existingSourcing.SupplierShopUrl;
                existingSourcing.MinOrderQuantity = moq;
                existingSourcing.ShippingFee = shippingFeeYuan;
                existingSourcing.DispatchAddress = dispatchAddress ?? existingSourcing.DispatchAddress;
                existingSourcing.FactoryScore = BusinessDataGuard.ClampFactoryScore(existingSourcing.FactoryScore);
                existingSourcing.RawPayloadJson = BusinessDataGuard.NormalizeValidJsonOrNull(payload.GetRawText());
                await db.Updateable(existingSourcing).ExecuteCommandAsync(ct).ConfigureAwait(false);
                savedSourcing = existingSourcing;
            }
            else
            {
                savedSourcing = new SkuSourcing
                {
                    ProjectId = project.Id,
                    SupplierPlatform = "1688",
                    SupplierShopName = BusinessDataGuard.TruncateRequired(supplierName, 128, "1688 供应商"),
                    SupplierShopUrl = BusinessDataGuard.Truncate(supplierShopUrl, 512),
                    SupplierOfferId = BusinessDataGuard.TruncateRequired(offerId, 64, offerId),
                    SupplierOfferUrl = BusinessDataGuard.Truncate(offerUrl, 512),
                    FactoryScore = null,
                    MinOrderQuantity = moq,
                    ShippingFee = shippingFeeYuan,
                    DispatchAddress = dispatchAddress,
                    IsPrimary = true,
                    RawPayloadJson = BusinessDataGuard.NormalizeValidJsonOrNull(payload.GetRawText()),
                    CreatedAt = nowUtc,
                };
                savedSourcing.Id = await db.Insertable(savedSourcing).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
            }

            // 解析并更新/插入 SKU 变体（注意 1688 get_offer 返回 price 为元）
            var defaultSelling = project.SuggestedPrice > 0
                ? project.SuggestedPrice
                : Math.Round((minYuan > 0 ? minYuan : 10m) * 1.5m, 2, MidpointRounding.AwayFromZero);

            if (payload.TryGetProperty("skus", out var skusEl) && skusEl.ValueKind == JsonValueKind.Array)
            {
                var skuIdx = 0;
                foreach (var sEl in skusEl.EnumerateArray())
                {
                    if (sEl.ValueKind != JsonValueKind.Object) continue;
                    skuIdx++;
                    var rawSkuId = BusinessDataGuard.Truncate(BusinessDataGuard.GetJsonString(sEl, "skuId"), 64);
                    var specText = BusinessDataGuard.TruncateRequired(
                        BusinessDataGuard.GetJsonString(sEl, "specText"),
                        128,
                        $"规格 {skuIdx}");
                    var skuCostYuan = BusinessDataGuard.GetJsonDecimal(sEl, "price") ?? minYuan;
                    skuCostYuan = Math.Max(0m, Math.Round(skuCostYuan, 2, MidpointRounding.AwayFromZero));

                    var sellingYuan = project.SuggestedPrice > 0
                        ? project.SuggestedPrice
                        : Math.Round((skuCostYuan > 0 ? skuCostYuan : 10m) * 1.5m, 2, MidpointRounding.AwayFromZero);

                    var marginPct = sellingYuan > 0
                        ? BusinessDataGuard.ClampMarginRate((sellingYuan - skuCostYuan) / sellingYuan * 100m)
                        : 0m;

                    var stock = BusinessDataGuard.GetJsonInt(sEl, "stock");
                    var stockQty = stock is > 0 ? stock.Value : 999;
                    var rawSpecImg = BusinessDataGuard.GetJsonString(sEl, "imageUrl")?.Trim();
                    var specImg = rawSpecImg is { Length: > 0 and <= 512 } ? rawSpecImg : null;

                    var existingVar = existingVariants.FirstOrDefault(v =>
                        (!string.IsNullOrEmpty(rawSkuId) && string.Equals(v.SourceSkuId, rawSkuId, StringComparison.Ordinal))
                        || string.Equals(v.SpecName, specText, StringComparison.OrdinalIgnoreCase));

                    if (existingVar is not null)
                    {
                        existingVar.SpecName = specText;
                        existingVar.SourceSkuId = rawSkuId ?? existingVar.SourceSkuId;
                        existingVar.CostPrice = skuCostYuan;
                        existingVar.SellingPrice = sellingYuan;
                        existingVar.MarginRate = marginPct;
                        existingVar.StockQuantity = stockQty;
                        existingVar.SpecImageUrl = specImg ?? existingVar.SpecImageUrl;
                        await db.Updateable(existingVar).ExecuteCommandAsync(ct).ConfigureAwait(false);
                        upsertedVariants.Add(existingVar);
                    }
                    else
                    {
                        var createdVar = new SkuVariant
                        {
                            ProjectId = project.Id,
                            SpecName = specText,
                            SkuCode = BusinessDataGuard.Truncate(
                                !string.IsNullOrEmpty(rawSkuId) ? $"{project.ProjectNo}-{rawSkuId}" : $"{project.ProjectNo}-{skuIdx:00}",
                                64),
                            SourceSkuId = rawSkuId,
                            CostPrice = skuCostYuan,
                            SellingPrice = sellingYuan,
                            MarginRate = marginPct,
                            StockQuantity = stockQty,
                            SpecImageUrl = specImg,
                            CreatedAt = nowUtc,
                        };
                        createdVar.Id = await db.Insertable(createdVar).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
                        existingVariants.Add(createdVar);
                        upsertedVariants.Add(createdVar);
                    }
                }
            }

            // 按 (MediaType, Url) 去重写入 SkuMedia
            var hasCover = existingMedia.Any(m => m.IsCover);
            var existingPairs = existingMedia
                .Select(m => $"{m.MediaType}\n{m.Url}")
                .ToHashSet(StringComparer.Ordinal);
            var nextSort = existingMedia.Count == 0 ? 0 : existingMedia.Max(m => m.SortOrder) + 1;

            async Task TryAddMediaAsync(string mediaType, string sourceType, string? rawUrl)
            {
                if (string.IsNullOrWhiteSpace(rawUrl)) return;
                var url = rawUrl.Trim();
                if (url.Length > 512) return;
                var key = $"{mediaType}\n{url}";
                if (!existingPairs.Add(key)) return;

                var setCover = !hasCover && mediaType == "image_main";
                if (setCover) hasCover = true;

                var entity = new SkuMedia
                {
                    ProjectId = project.Id,
                    MediaType = mediaType,
                    SourceType = sourceType,
                    Url = url,
                    ThumbnailUrl = mediaType.StartsWith("image_", StringComparison.Ordinal) ? url : null,
                    SortOrder = nextSort++,
                    IsCover = setCover,
                    CreatedAt = nowUtc,
                };
                entity.Id = await db.Insertable(entity).ExecuteReturnBigIdentityAsync().ConfigureAwait(false);
                existingMedia.Add(entity);
                addedMedia.Add(entity);

                if (setCover && string.IsNullOrWhiteSpace(project.CoverImageUrl) && url.Length <= 255)
                {
                    project.CoverImageUrl = url;
                }
            }

            foreach (var img in mainImages)
            {
                await TryAddMediaAsync("image_main", "raw_1688", Normalize1688ImageUrl(img)).ConfigureAwait(false);
            }
            foreach (var img in detailImages)
            {
                await TryAddMediaAsync("image_detail", "raw_1688", Normalize1688ImageUrl(img)).ConfigureAwait(false);
            }
            if (!string.IsNullOrWhiteSpace(videoUrl))
            {
                await TryAddMediaAsync("video_source", "raw_1688", videoUrl).ConfigureAwait(false);
            }

            if (minYuan > 0)
            {
                project.MinCost = Math.Round(minYuan + shippingFeeYuan, 2, MidpointRounding.AwayFromZero);
            }
            if (project.SuggestedPrice <= 0 && defaultSelling > 0)
            {
                project.SuggestedPrice = defaultSelling;
            }
            if (string.Equals(project.Status, "scouted", StringComparison.OrdinalIgnoreCase))
            {
                project.Status = "sourced";
            }
            project.UpdatedAt = nowUtc;
            await db.Updateable(project).ExecuteCommandAsync(ct).ConfigureAwait(false);

            await db.Insertable(new SkuPipelineAudit
            {
                ProjectId = project.Id,
                AgentKey = "sourcing",
                StepCode = "collect_1688",
                Status = "success",
                Notes = BusinessDataGuard.Truncate($"采集 1688 Offer {offerId}：新增媒体 {addedMedia.Count} 项，规格 {upsertedVariants.Count} 个", 512),
                CreatedAt = nowUtc,
            }).ExecuteCommandAsync(ct).ConfigureAwait(false);

            db.Ado.CommitTran();
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }

        var orderedMedia = existingMedia
            .OrderByDescending(m => m.IsCover)
            .ThenBy(m => m.SortOrder)
            .ThenBy(m => m.Id)
            .Select(ToMediaDto)
            .ToList();

        return StudioCallResult.Ok(new
        {
            offerId,
            project = ToProjectDto(project),
            sourcing = new
            {
                id = savedSourcing.Id,
                supplierPlatform = savedSourcing.SupplierPlatform,
                supplierShopName = savedSourcing.SupplierShopName,
                supplierOfferId = savedSourcing.SupplierOfferId,
                supplierOfferUrl = savedSourcing.SupplierOfferUrl,
                supplierShopUrl = savedSourcing.SupplierShopUrl,
                minOrderQuantity = savedSourcing.MinOrderQuantity,
                shippingFee = savedSourcing.ShippingFee,
                dispatchAddress = savedSourcing.DispatchAddress,
            },
            addedMediaCount = addedMedia.Count,
            totalMediaCount = existingMedia.Count,
            variantCount = existingVariants.Count,
            variants = existingVariants.Select(ToVariantDto).ToList(),
            media = orderedMedia,
        });
    }

    public Task<MediaFileResolution> ResolveMediaFileAsync(long mediaId, CancellationToken ct = default)
        => ResolveMediaFileInternalAsync(mediaId, ct);

    private async Task<MediaFileResolution> ResolveMediaFileInternalAsync(long mediaId, CancellationToken ct)
    {
        var media = await db.Queryable<SkuMedia>().FirstAsync(m => m.Id == mediaId, ct).ConfigureAwait(false);
        if (media is null)
        {
            return MediaFileResolution.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"媒体资源不存在: {mediaId}");
        }

        var rawPath = (media.Url ?? string.Empty).Trim();
        if (rawPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || rawPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return MediaFileResolution.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "远程媒体地址请直接访问原链接");
        }

        var allowedRoots = GetAllowedMediaRoots();
        var validated = ValidateLocalMediaPath(rawPath, allowedRoots, AllowedExtensionMimeTypes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
        if (!validated.Allowed)
        {
            if (validated.HttpStatus == StatusCodes.Status403Forbidden)
            {
                logger.LogWarning("拦截越权媒体文件访问: mediaId={MediaId} rawPath={RawPath} reason={Reason}",
                    mediaId, rawPath, validated.ErrorMessage);
            }
            return MediaFileResolution.Fail(validated.HttpStatus, validated.ErrorCode, validated.ErrorMessage!);
        }

        var resolvedPath = validated.ResolvedPath!;
        var ext = Path.GetExtension(resolvedPath);
        if (!AllowedExtensionMimeTypes.TryGetValue(ext, out var contentType))
        {
            return MediaFileResolution.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, "不支持的媒体文件扩展名");
        }

        return MediaFileResolution.Ok(resolvedPath, contentType);
    }

    internal static LocalMediaValidation ValidateLocalMediaPath(
        string? rawInput,
        IReadOnlyList<string> allowedRoots,
        IReadOnlySet<string>? allowedExtensions = null)
    {
        var rawPath = (rawInput ?? string.Empty).Trim();
        if (rawPath.Length == 0)
        {
            return LocalMediaValidation.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "媒体路径为空");
        }

        if (rawPath.IndexOf('\0') >= 0)
        {
            return LocalMediaValidation.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "非法文件路径（包含空字节）");
        }

        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) || rawPath.StartsWith("//", StringComparison.Ordinal))
        {
            return LocalMediaValidation.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, "禁止访问网络 UNC 路径");
        }

        if (!Path.IsPathRooted(rawPath))
        {
            return LocalMediaValidation.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "媒体文件必须为绝对路径");
        }

        var segments = rawPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => string.Equals(s, "..", StringComparison.Ordinal)))
        {
            return LocalMediaValidation.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, "检测到路径穿越片段，已拒绝访问");
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(rawPath);
        }
        catch (Exception)
        {
            return LocalMediaValidation.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "无效的媒体文件路径");
        }

        var fileInfo = new FileInfo(canonical);
        if (!fileInfo.Exists)
        {
            return LocalMediaValidation.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, "媒体文件不存在或已被移除");
        }

        var resolvedPath = ResolvePhysicalPathWithSymlinks(canonical);
        if (resolvedPath is null)
        {
            return LocalMediaValidation.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, "无法验证媒体文件真实路径");
        }

        if (!IsInsideAnyAllowedRoot(canonical, allowedRoots) || !IsInsideAnyAllowedRoot(resolvedPath, allowedRoots))
        {
            return LocalMediaValidation.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, "文件路径不在允许的媒体目录白名单内");
        }

        var ext = Path.GetExtension(resolvedPath);
        var validExts = allowedExtensions ?? AllowedExtensionMimeTypes.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(ext) || !validExts.Contains(ext))
        {
            return LocalMediaValidation.Fail(StatusCodes.Status403Forbidden, ErrorCodes.PermissionDenied, "不支持的媒体文件扩展名");
        }

        if (!File.Exists(resolvedPath))
        {
            return LocalMediaValidation.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, "目标媒体文件不存在");
        }

        return LocalMediaValidation.Ok(resolvedPath);
    }

    public async Task<StudioCallResult> UpdateMediaAsync(
        long mediaId,
        UpdateStudioMediaRequest? request,
        CancellationToken ct = default)
    {
        if (request is null)
        {
            return StudioCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError, "请求体不能为空");
        }

        var media = await db.Queryable<SkuMedia>().FirstAsync(m => m.Id == mediaId, ct).ConfigureAwait(false);
        if (media is null)
        {
            return StudioCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"媒体资源不存在: {mediaId}");
        }

        if (!string.IsNullOrWhiteSpace(request.MediaType))
        {
            var normalizedType = request.MediaType.Trim().ToLowerInvariant();
            if (!AllowedMediaTypes.Contains(normalizedType))
            {
                return StudioCallResult.Fail(StatusCodes.Status400BadRequest, ErrorCodes.ValidationError,
                    $"不支持的媒体类型：{request.MediaType}");
            }
            media.MediaType = normalizedType;
        }

        if (request.SortOrder.HasValue)
        {
            media.SortOrder = Math.Max(0, request.SortOrder.Value);
        }

        var nowUtc = DateTime.UtcNow;
        db.Ado.BeginTran();
        try
        {
            if (request.IsCover.HasValue)
            {
                if (request.IsCover.Value)
                {
                    await db.Updateable<SkuMedia>()
                        .SetColumns(m => m.IsCover == false)
                        .Where(m => m.ProjectId == media.ProjectId && m.Id != media.Id)
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);
                    media.IsCover = true;

                    var coverUrl = BuildProjectCoverUrl(media);
                    await db.Updateable<SkuProject>()
                        .SetColumns(p => new SkuProject { CoverImageUrl = coverUrl, UpdatedAt = nowUtc })
                        .Where(p => p.Id == media.ProjectId)
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    media.IsCover = false;
                }
            }

            await db.Updateable(media).ExecuteCommandAsync(ct).ConfigureAwait(false);
            db.Ado.CommitTran();
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }

        return StudioCallResult.Ok(ToMediaDto(media));
    }

    public async Task<StudioCallResult> DeleteMediaAsync(long mediaId, CancellationToken ct = default)
    {
        var media = await db.Queryable<SkuMedia>().FirstAsync(m => m.Id == mediaId, ct).ConfigureAwait(false);
        if (media is null)
        {
            return StudioCallResult.Fail(StatusCodes.Status404NotFound, ErrorCodes.ValidationError, $"媒体资源不存在: {mediaId}");
        }

        long? newCoverMediaId = null;
        var nowUtc = DateTime.UtcNow;

        db.Ado.BeginTran();
        try
        {
            await db.Deleteable<SkuMedia>().Where(m => m.Id == mediaId).ExecuteCommandAsync(ct).ConfigureAwait(false);

            if (media.IsCover)
            {
                var nextCover = await db.Queryable<SkuMedia>()
                    .Where(m => m.ProjectId == media.ProjectId && m.MediaType == "image_main")
                    .OrderBy(m => m.SortOrder)
                    .OrderBy(m => m.Id)
                    .FirstAsync(ct).ConfigureAwait(false);

                if (nextCover is not null)
                {
                    nextCover.IsCover = true;
                    newCoverMediaId = nextCover.Id;
                    await db.Updateable<SkuMedia>()
                        .SetColumns(m => m.IsCover == true)
                        .Where(m => m.Id == nextCover.Id)
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);

                    var coverUrl = BuildProjectCoverUrl(nextCover);
                    await db.Updateable<SkuProject>()
                        .SetColumns(p => new SkuProject { CoverImageUrl = coverUrl, UpdatedAt = nowUtc })
                        .Where(p => p.Id == media.ProjectId)
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await db.Updateable<SkuProject>()
                        .SetColumns(p => new SkuProject { CoverImageUrl = string.Empty, UpdatedAt = nowUtc })
                        .Where(p => p.Id == media.ProjectId)
                        .ExecuteCommandAsync(ct).ConfigureAwait(false);
                }
            }

            db.Ado.CommitTran();
        }
        catch
        {
            db.Ado.RollbackTran();
            throw;
        }

        return StudioCallResult.Ok(new
        {
            deleted = true,
            mediaId,
            projectId = media.ProjectId,
            newCoverMediaId,
        });
    }

    internal IReadOnlyList<string> GetAllowedMediaRoots()
        => GetAllowedMediaRoots(configuration, _contentRootPath);

    internal static IReadOnlyList<string> GetAllowedMediaRoots(IConfiguration? configuration, string? contentRootPath)
    {
        _ = contentRootPath;
        var candidates = new List<string?>();

        var configuredRoots = configuration?.GetSection("Studio:AllowedMediaRoots").Get<string[]>();
        if (configuredRoots is not null)
        {
            candidates.AddRange(configuredRoots);
        }

        var normalized = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw.Trim()));
                if (seen.Add(full))
                {
                    normalized.Add(full);
                }
                var physical = ResolveDirectoryPhysicalPath(full);
                if (!string.IsNullOrWhiteSpace(physical))
                {
                    var trimmedPhysical = Path.TrimEndingDirectorySeparator(physical);
                    if (seen.Add(trimmedPhysical))
                    {
                        normalized.Add(trimmedPhysical);
                    }
                }
            }
            catch
            {
                // Ignore invalid configured root paths
            }
        }

        return normalized;
    }

    private static string? ResolvePhysicalPathWithSymlinks(string canonicalFilePath)
    {
        try
        {
            var fileInfo = new FileInfo(canonicalFilePath);
            var target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
            var resolvedFile = target is not null ? Path.GetFullPath(target.FullName) : canonicalFilePath;

            var dir = Path.GetDirectoryName(resolvedFile);
            var fileName = Path.GetFileName(resolvedFile);
            if (string.IsNullOrWhiteSpace(dir))
            {
                return resolvedFile;
            }

            var resolvedDir = ResolveDirectoryPhysicalPath(dir);
            return resolvedDir is null ? resolvedFile : Path.Combine(resolvedDir, fileName);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveDirectoryPhysicalPath(string directoryPath)
    {
        try
        {
            var current = new DirectoryInfo(Path.GetFullPath(directoryPath));
            var suffixParts = new Stack<string>();
            while (current is not null)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var linkTarget = current.ResolveLinkTarget(returnFinalTarget: true);
                    if (linkTarget is not null)
                    {
                        var baseResolved = Path.GetFullPath(linkTarget.FullName);
                        return suffixParts.Count == 0
                            ? baseResolved
                            : Path.Combine(new[] { baseResolved }.Concat(suffixParts).ToArray());
                    }
                }

                if (current.Parent is null)
                {
                    break;
                }
                suffixParts.Push(current.Name);
                current = current.Parent;
            }
            return Path.GetFullPath(directoryPath);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsInsideAnyAllowedRoot(string path, IReadOnlyList<string> allowedRoots)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullFile = Path.GetFullPath(path);
        foreach (var root in allowedRoots)
        {
            var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            if (fullFile.StartsWith(prefix, comparison))
            {
                return true;
            }
        }
        return false;
    }

    private async Task<(bool Ok, string? Error)> EnsureMcpConnectedAsync(
        string serverId,
        string displayName,
        CancellationToken ct)
    {
        var state = catalog.GetState(serverId);
        if (state is null || !string.Equals(state.State, McpServiceState.Connected, StringComparison.Ordinal))
        {
            await reconciler.HandshakeAsync(serverId, ct).ConfigureAwait(false);
            state = catalog.GetState(serverId);
        }

        if (state is null || !string.Equals(state.State, McpServiceState.Connected, StringComparison.Ordinal))
        {
            var reason = string.IsNullOrWhiteSpace(state?.LastError)
                ? $"{displayName} 未连接"
                : $"{displayName} 不可用: {state.LastError}";
            return (false, reason);
        }

        return (true, null);
    }

    private static List<string> ExtractStringArray(JsonElement obj, string propName)
    {
        var list = new List<string>();
        if (obj.ValueKind != JsonValueKind.Object
            || !obj.TryGetProperty(propName, out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var val = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val)) list.Add(val);
            }
        }
        return list;
    }

    private static string BuildProjectCoverUrl(SkuMedia media)
    {
        if (IsLocalFilePath(media.Url))
        {
            return media.Url.Length <= 255
                ? media.Url
                : $"/api/business/studio/media/{media.Id}/file";
        }
        return media.Url.Length <= 255 ? media.Url : string.Empty;
    }

    private static string? Normalize1688ImageUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var url = rawUrl.Trim();
        var pathPart = url.Split('?', '#')[0];

        if (pathPart.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            || pathPart.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Skip 1688/Alibaba small UI sprite/badge icons such as *-tps-15-8.svg or *-tps-36-36.png
        var tpsMatch = Regex.Match(pathPart, @"-tps-(\d+)-(\d+)\.", RegexOptions.IgnoreCase);
        if (tpsMatch.Success
            && int.TryParse(tpsMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(tpsMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            && (w <= 64 || h <= 64))
        {
            return null;
        }

        // Normalize *.jpg_.webp / *.png_.webp CDN variants back to their raster base URL so duplicates dedupe cleanly
        if (url.EndsWith(".jpg_.webp", StringComparison.OrdinalIgnoreCase)
            || url.EndsWith(".jpeg_.webp", StringComparison.OrdinalIgnoreCase)
            || url.EndsWith(".png_.webp", StringComparison.OrdinalIgnoreCase))
        {
            return url[..^6];
        }

        return url;
    }

    private static bool IsLocalFilePath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        var trimmed = url.Trim();
        return !trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               && !trimmed.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
    }

    private static object BuildMediaCounts(List<SkuMedia> media) => new
    {
        raw1688Count = media.Count(m => string.Equals(m.SourceType, "raw_1688", StringComparison.OrdinalIgnoreCase)),
        aiGeneratedCount = media.Count(m => string.Equals(m.SourceType, "ai_generated", StringComparison.OrdinalIgnoreCase)),
        manualCount = media.Count(m => string.Equals(m.SourceType, "manual", StringComparison.OrdinalIgnoreCase)),
        mainImageCount = media.Count(m => string.Equals(m.MediaType, "image_main", StringComparison.OrdinalIgnoreCase)),
        detailImageCount = media.Count(m => string.Equals(m.MediaType, "image_detail", StringComparison.OrdinalIgnoreCase)),
        videoCount = media.Count(m => m.MediaType is "video_source" or "video_generated"),
        totalMediaCount = media.Count,
    };

    private static object ToProjectDto(SkuProject p) => new
    {
        id = p.Id,
        projectNo = p.ProjectNo,
        title = p.Title,
        categoryName = p.CategoryName,
        selectionSource = p.SelectionSource,
        pipelineId = p.PipelineId,
        currentStage = p.CurrentStage,
        stageStatus = p.StageStatus,
        status = p.Status,
        minCost = p.MinCost,
        suggestedPrice = p.SuggestedPrice,
        avgMarginRate = p.AvgMarginRate,
        coverImageUrl = p.CoverImageUrl,
        createdAt = p.CreatedAt,
        updatedAt = p.UpdatedAt,
    };

    private static object ToVariantDto(SkuVariant v) => new
    {
        id = v.Id,
        specName = v.SpecName,
        skuCode = v.SkuCode,
        sourceSkuId = v.SourceSkuId,
        costPrice = v.CostPrice,
        sellingPrice = v.SellingPrice,
        marginRate = v.MarginRate,
        stockQuantity = v.StockQuantity,
        specImageUrl = v.SpecImageUrl,
    };

    private static object ToMediaDto(SkuMedia m)
    {
        var isLocal = IsLocalFilePath(m.Url);
        return new
        {
            id = m.Id,
            projectId = m.ProjectId,
            mediaType = m.MediaType,
            sourceType = m.SourceType,
            url = m.Url,
            thumbnailUrl = m.ThumbnailUrl,
            sortOrder = m.SortOrder,
            isCover = m.IsCover,
            width = m.Width,
            height = m.Height,
            durationSec = m.DurationSec,
            isLocalFile = isLocal,
            previewUrl = isLocal ? $"/api/business/studio/media/{m.Id}/file" : m.Url,
            createdAt = m.CreatedAt,
        };
    }
}

public sealed record StudioCallResult(bool Success, int HttpStatus, int ErrorCode, string? ErrorMessage, object? Data)
{
    public static StudioCallResult Ok(object data) => new(true, StatusCodes.Status200OK, 0, null, data);
    public static StudioCallResult Fail(int httpStatus, int errorCode, string message) => new(false, httpStatus, errorCode, message, null);
}

public sealed record MediaFileResolution(bool Success, int HttpStatus, int ErrorCode, string? ErrorMessage, string? FilePath, string? ContentType)
{
    public static MediaFileResolution Ok(string filePath, string contentType) => new(true, StatusCodes.Status200OK, 0, null, filePath, contentType);
    public static MediaFileResolution Fail(int httpStatus, int errorCode, string message) => new(false, httpStatus, errorCode, message, null, null);
}

internal sealed record LocalMediaValidation(bool Allowed, string? ResolvedPath, int HttpStatus, int ErrorCode, string? ErrorMessage)
{
    public static LocalMediaValidation Ok(string resolvedPath) => new(true, resolvedPath, StatusCodes.Status200OK, 0, null);
    public static LocalMediaValidation Fail(int httpStatus, int errorCode, string message) => new(false, null, httpStatus, errorCode, message);
}

public sealed record Collect1688Request(string? OfferId = null);

public sealed record UpdateStudioMediaRequest(
    bool? IsCover = null,
    int? SortOrder = null,
    string? MediaType = null);
