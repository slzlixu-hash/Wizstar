using Wizstar.Api.Middleware;
using Wizstar.Api.Services;
using Wizstar.Contracts;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 登录端点：账号密码换令牌 + 当前用户查询。
/// 默认管理员由 <see cref="AuthService.EnsureSeed"/> 在启动时写入（admin / admin123）。
/// </summary>
public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");

        group.MapPost("/login", (LoginRequest? request, AuthService auth, IUserStore store, HttpContext context) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
            {
                return Results.BadRequest(ApiEnvelope<object>.Fail(
                    ErrorCodes.ValidationError, "请输入账号和密码", context.TraceIdentifier));
            }

            var result = auth.Login(request.Username, request.Password);
            if (!result.Ok)
            {
                return Results.Json(
                    ApiEnvelope<object>.Fail(ErrorCodes.AuthFailed, result.Error ?? "登录失败", context.TraceIdentifier),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var record = store.FindById(result.User!.Id);
            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                token = result.Token,
                expiresAt = result.ExpiresAt,
                user = new
                {
                    id = result.User.Id,
                    username = result.User.Username,
                    displayName = record?.DisplayName ?? result.User.DisplayName,
                    role = record?.Role ?? result.User.Role,
                    avatar = record?.Avatar,
                },
            }, context.TraceIdentifier));
        });

        group.MapGet("/me", (IUserStore store, HttpContext context) =>
        {
            var user = CurrentUser.From(context);
            if (user is null)
            {
                return Results.Json(
                    ApiEnvelope<object>.Fail(ErrorCodes.AuthFailed, "未登录", context.TraceIdentifier),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var record = store.FindById(user.Id);
            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                id = user.Id,
                username = record?.Username ?? user.Username,
                displayName = record?.DisplayName ?? user.DisplayName,
                role = record?.Role ?? user.Role,
                avatar = record?.Avatar,
            }, context.TraceIdentifier));
        });

        group.MapPut("/profile", (UpdateProfileRequest? request, IUserStore store, HttpContext context) =>
        {
            var actor = CurrentUser.From(context);
            var target = actor is not null
                ? store.FindById(actor.Id)
                : store.FindByUsername(AuthService.DefaultUsername);
            if (target is null)
            {
                return Results.Json(
                    ApiEnvelope<object>.Fail(ErrorCodes.AuthFailed, "未登录或用户不存在", context.TraceIdentifier),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (request is null)
            {
                return Results.BadRequest(ApiEnvelope<object>.Fail(
                    ErrorCodes.ValidationError, "请求体不能为空", context.TraceIdentifier));
            }

            if (request.DisplayName is not null)
            {
                var name = request.DisplayName.Trim();
                if (name.Length == 0 || name.Length > 64)
                {
                    return Results.BadRequest(ApiEnvelope<object>.Fail(
                        ErrorCodes.ValidationError, "账号显示名称不能为空且不超过 64 个字符", context.TraceIdentifier));
                }
                target.DisplayName = name;
            }

            if (!string.IsNullOrEmpty(request.NewPassword))
            {
                if (request.NewPassword.Length < 6)
                {
                    return Results.BadRequest(ApiEnvelope<object>.Fail(
                        ErrorCodes.ValidationError, "新密码至少 6 位", context.TraceIdentifier));
                }
                target.PasswordHash = PasswordHasher.Hash(request.NewPassword);
            }

            if (request.Avatar is not null)
            {
                var avatar = request.Avatar.Trim();
                if (avatar.Length == 0)
                {
                    target.Avatar = null;
                }
                else
                {
                    var validPrefix = avatar.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)
                        || avatar.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
                        || avatar.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase)
                        || avatar.StartsWith("data:image/gif;base64,", StringComparison.OrdinalIgnoreCase);
                    if (!validPrefix)
                    {
                        return Results.BadRequest(ApiEnvelope<object>.Fail(
                            ErrorCodes.ValidationError, "头像仅支持 JPG / PNG / WebP / GIF 格式", context.TraceIdentifier));
                    }
                    if (avatar.Length > 1_500_000)
                    {
                        return Results.BadRequest(ApiEnvelope<object>.Fail(
                            ErrorCodes.ValidationError, "头像图片过大，请选择 1MB 以内的图片", context.TraceIdentifier));
                    }
                    target.Avatar = avatar;
                }
            }

            store.Update(target);
            var updated = store.FindById(target.Id) ?? target;
            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                id = updated.Id,
                username = updated.Username,
                displayName = updated.DisplayName,
                role = updated.Role,
                avatar = updated.Avatar,
            }, context.TraceIdentifier));
        });

        // 令牌无状态：退出仅由客户端丢弃；保留端点便于前端统一调用与后续扩展吊销名单。
        group.MapPost("/logout", (HttpContext context) =>
            Results.Ok(ApiEnvelope<object>.Ok(new { loggedOut = true }, context.TraceIdentifier)));
    }
}

/// <summary>登录入参。</summary>
public sealed record LoginRequest(string? Username, string? Password);

/// <summary>当前用户个人资料（头像、显示名、修改密码）入参。</summary>
public sealed record UpdateProfileRequest(string? DisplayName, string? NewPassword, string? Avatar);
