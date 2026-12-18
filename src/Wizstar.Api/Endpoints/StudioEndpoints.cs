using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Wizstar.Api.Services;
using Wizstar.Contracts;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 内容制作工坊端点（/api/business/studio/*）：
///   - GET    /projects
///   - GET    /projects/{projectId}/media
///   - POST   /projects/{projectId}/collect-1688
///   - GET    /media/{mediaId}/file
///   - PUT    /media/{mediaId}
///   - DELETE /media/{mediaId}
/// </summary>
public static class StudioEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static void MapStudioEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/business/studio").WithTags("Studio");
        group.MapGet("/projects", ListProjectsAsync);
        group.MapGet("/projects/{projectId}/media", GetProjectMediaAsync);
        group.MapPost("/projects/{projectId}/collect-1688", Collect1688HttpAsync);
        group.MapGet("/media/{mediaId:long}/file", GetMediaFileAsync);
        group.MapPut("/media/{mediaId:long}", UpdateMediaAsync);
        group.MapDelete("/media/{mediaId:long}", DeleteMediaAsync);
    }

    internal static async Task<IResult> ListProjectsAsync(
        StudioService studio,
        HttpContext http,
        [FromQuery] string? keyword = null,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        var data = await studio.ListProjectsAsync(keyword, status, ct).ConfigureAwait(false);
        return Results.Ok(ApiEnvelope<object>.Ok(data, http.TraceIdentifier));
    }

    internal static async Task<IResult> GetProjectMediaAsync(
        string projectId,
        StudioService studio,
        HttpContext http,
        CancellationToken ct = default)
    {
        var res = await studio.GetProjectMediaAsync(projectId, ct).ConfigureAwait(false);
        return ToResult(res, http);
    }

    private static async Task<IResult> Collect1688HttpAsync(
        string projectId,
        StudioService studio,
        HttpContext http,
        CancellationToken ct)
    {
        var (ok, req, errResult) = await TryReadOptionalJsonAsync<Collect1688Request>(http, ct).ConfigureAwait(false);
        if (!ok) return errResult!;
        return await Collect1688Async(projectId, req, studio, http, ct).ConfigureAwait(false);
    }

    internal static async Task<IResult> Collect1688Async(
        string projectId,
        Collect1688Request? request,
        StudioService studio,
        HttpContext http,
        CancellationToken ct = default)
    {
        var res = await studio.Collect1688Async(projectId, request?.OfferId, http.TraceIdentifier, ct).ConfigureAwait(false);
        return ToResult(res, http);
    }

    internal static async Task<IResult> GetMediaFileAsync(
        long mediaId,
        StudioService studio,
        HttpContext http,
        CancellationToken ct = default)
    {
        var resolution = await studio.ResolveMediaFileAsync(mediaId, ct).ConfigureAwait(false);
        if (!resolution.Success)
        {
            return Results.Json(
                ApiEnvelope<object>.Fail(resolution.ErrorCode, resolution.ErrorMessage ?? "无法读取媒体文件", http.TraceIdentifier),
                statusCode: resolution.HttpStatus);
        }

        return Results.File(resolution.FilePath!, resolution.ContentType!, enableRangeProcessing: true);
    }

    internal static async Task<IResult> UpdateMediaAsync(
        long mediaId,
        UpdateStudioMediaRequest? request,
        StudioService studio,
        HttpContext http,
        CancellationToken ct = default)
    {
        var res = await studio.UpdateMediaAsync(mediaId, request, ct).ConfigureAwait(false);
        return ToResult(res, http);
    }

    internal static async Task<IResult> DeleteMediaAsync(
        long mediaId,
        StudioService studio,
        HttpContext http,
        CancellationToken ct = default)
    {
        var res = await studio.DeleteMediaAsync(mediaId, ct).ConfigureAwait(false);
        return ToResult(res, http);
    }

    private static IResult ToResult(StudioCallResult res, HttpContext http)
    {
        if (res.Success)
        {
            return Results.Ok(ApiEnvelope<object>.Ok(res.Data!, http.TraceIdentifier));
        }
        return Results.Json(
            ApiEnvelope<object>.Fail(res.ErrorCode, res.ErrorMessage ?? "请求失败", http.TraceIdentifier),
            statusCode: res.HttpStatus);
    }

    private static async Task<(bool Ok, T? Value, IResult? ErrorResult)> TryReadOptionalJsonAsync<T>(
        HttpContext http,
        CancellationToken ct) where T : class
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            return (true, null, null);
        }

        try
        {
            var value = await http.Request.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
            return (true, value, null);
        }
        catch (JsonException)
        {
            return (false, null, Results.Json(
                ApiEnvelope<object>.Fail(ErrorCodes.ValidationError, "请求体 JSON 格式不正确", http.TraceIdentifier),
                statusCode: StatusCodes.Status400BadRequest));
        }
    }
}
