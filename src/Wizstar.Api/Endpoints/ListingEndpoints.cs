using Microsoft.AspNetCore.Mvc;
using Wizstar.Api.Services;
using Wizstar.Contracts;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 多平台上架端点（/api/business/listings/*）：
///   - GET  /           刊登列表与 KPI 摘要
///   - POST /draft      推送至微信小店草稿箱（listing=0）
///   - POST /{id}/sync  回查微信小店商品详情与审核状态
/// </summary>
public static class ListingEndpoints
{
    public static void MapListingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/business/listings").WithTags("Listings");
        group.MapGet("/", ListListingsAsync);
        group.MapPost("/draft", CreateDraftAsync);
        group.MapPost("/{listingId:long}/sync", SyncListingAsync);
    }

    internal static async Task<IResult> ListListingsAsync(
        ListingService listings,
        HttpContext http,
        [FromQuery] string? shopId = null,
        [FromQuery] string? status = null,
        [FromQuery] string? keyword = null,
        CancellationToken ct = default)
    {
        var data = await listings.ListListingsAsync(shopId, status, keyword, ct).ConfigureAwait(false);
        return Results.Ok(ApiEnvelope<object>.Ok(data, http.TraceIdentifier));
    }

    internal static async Task<IResult> CreateDraftAsync(
        CreateListingDraftRequest? request,
        ListingService listings,
        HttpContext http,
        CancellationToken ct = default)
    {
        var res = await listings.CreateDraftAsync(request, http.TraceIdentifier, ct).ConfigureAwait(false);
        return ToResult(res, http);
    }

    internal static async Task<IResult> SyncListingAsync(
        long listingId,
        ListingService listings,
        HttpContext http,
        CancellationToken ct = default)
    {
        var res = await listings.SyncListingAsync(listingId, http.TraceIdentifier, ct).ConfigureAwait(false);
        return ToResult(res, http);
    }

    private static IResult ToResult(ListingCallResult res, HttpContext http)
    {
        if (res.Success)
        {
            return Results.Ok(ApiEnvelope<object>.Ok(res.Data!, http.TraceIdentifier));
        }
        return Results.Json(
            ApiEnvelope<object>.Fail(res.ErrorCode, res.ErrorMessage ?? "请求失败", http.TraceIdentifier),
            statusCode: res.HttpStatus);
    }
}
