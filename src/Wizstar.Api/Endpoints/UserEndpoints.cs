using System.Text.RegularExpressions;
using Wizstar.Api.Middleware;
using Wizstar.Api.Services;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 系统用户管理端点（sys_user 表 CRUD + 密码重置 + 启停）。
/// 口径：
///  - 永远不回传 PasswordHash；
///  - 写操作需要 admin 角色（开发关闭 Auth 时放行）；
///  - 内置 admin 账号不可删除，且不允许停用当前登录账号或移除最后一位启用中的管理员。
/// </summary>
public static class UserEndpoints
{
    private static readonly Regex UsernamePattern = new("^[a-zA-Z0-9._@-]{2,64}$", RegexOptions.Compiled);
    private static readonly HashSet<string> AllowedRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin",
        "operator",
        "viewer",
    };

    public static void MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users").WithTags("Users");

        group.MapGet("/", (IUserStore store, HttpContext context) =>
        {
            var users = store.ListAll().Select(ToView).ToArray();
            return Results.Ok(ApiEnvelope<object>.Ok(users, context.TraceIdentifier));
        });

        group.MapPost("/", (CreateUserRequest? request, IUserStore store, HttpContext context) =>
        {
            var denied = RequireAdmin(context);
            if (denied is not null) return denied;

            if (request is null)
            {
                return Fail(ErrorCodes.ValidationError, "请求体不能为空", StatusCodes.Status400BadRequest, context);
            }

            var username = (request.Username ?? string.Empty).Trim();
            if (!UsernamePattern.IsMatch(username))
            {
                return Fail(ErrorCodes.ValidationError, "账号需为 2-64 位字母、数字或 . _ @ - 字符", StatusCodes.Status400BadRequest, context);
            }

            var displayName = (request.DisplayName ?? string.Empty).Trim();
            if (displayName.Length == 0)
            {
                displayName = username;
            }
            if (displayName.Length > 64)
            {
                return Fail(ErrorCodes.ValidationError, "显示名称不能超过 64 个字符", StatusCodes.Status400BadRequest, context);
            }

            var password = request.Password ?? string.Empty;
            if (password.Length < 6)
            {
                return Fail(ErrorCodes.ValidationError, "登录密码至少 6 位", StatusCodes.Status400BadRequest, context);
            }

            var role = NormalizeRole(request.Role);
            if (role is null)
            {
                return Fail(ErrorCodes.ValidationError, "角色仅支持 admin / operator / viewer", StatusCodes.Status400BadRequest, context);
            }

            if (store.FindByUsername(username) is not null)
            {
                return Fail(ErrorCodes.ValidationError, $"账号「{username}」已存在", StatusCodes.Status409Conflict, context);
            }

            var now = DateTime.Now;
            var entity = new SysUser
            {
                Username = username,
                DisplayName = displayName,
                PasswordHash = PasswordHasher.Hash(password),
                Role = role,
                IsActive = request.IsActive ?? true,
                // 兼容既有库 last_login_at NOT NULL 约束
                LastLoginAt = now,
                CreatedAt = now,
            };
            store.Insert(entity);

            var saved = store.FindByUsername(username) ?? entity;
            return Results.Ok(ApiEnvelope<object>.Ok(ToView(saved), context.TraceIdentifier));
        });

        group.MapPut("/{id:long}", (long id, UpdateUserRequest? request, IUserStore store, HttpContext context) =>
        {
            var denied = RequireAdmin(context);
            if (denied is not null) return denied;

            if (request is null)
            {
                return Fail(ErrorCodes.ValidationError, "请求体不能为空", StatusCodes.Status400BadRequest, context);
            }

            var target = store.FindById(id);
            if (target is null)
            {
                return Fail(ErrorCodes.ValidationError, $"用户不存在: {id}", StatusCodes.Status404NotFound, context);
            }

            var actor = CurrentUser.From(context);
            var nextDisplayName = request.DisplayName is null ? target.DisplayName : request.DisplayName.Trim();
            if (nextDisplayName.Length == 0 || nextDisplayName.Length > 64)
            {
                return Fail(ErrorCodes.ValidationError, "显示名称不能为空且不超过 64 个字符", StatusCodes.Status400BadRequest, context);
            }

            var nextRole = request.Role is null ? target.Role : NormalizeRole(request.Role);
            if (nextRole is null)
            {
                return Fail(ErrorCodes.ValidationError, "角色仅支持 admin / operator / viewer", StatusCodes.Status400BadRequest, context);
            }

            var nextActive = request.IsActive ?? target.IsActive;
            if (actor is not null && actor.Id == target.Id && !nextActive)
            {
                return Fail(ErrorCodes.PermissionDenied, "不能停用当前登录账号", StatusCodes.Status400BadRequest, context);
            }

            if (string.Equals(target.Username, AuthService.DefaultUsername, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(nextRole, "admin", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(ErrorCodes.PermissionDenied, "默认管理员账号 admin 不能降级角色", StatusCodes.Status400BadRequest, context);
            }

            var wasActiveAdmin = target.IsActive && string.Equals(target.Role, "admin", StringComparison.OrdinalIgnoreCase);
            var willBeActiveAdmin = nextActive && string.Equals(nextRole, "admin", StringComparison.OrdinalIgnoreCase);
            if (wasActiveAdmin && !willBeActiveAdmin && CountActiveAdmins(store) <= 1)
            {
                return Fail(ErrorCodes.PermissionDenied, "系统至少需要保留一位启用中的管理员", StatusCodes.Status400BadRequest, context);
            }

            if (!string.IsNullOrEmpty(request.Password))
            {
                if (request.Password.Length < 6)
                {
                    return Fail(ErrorCodes.ValidationError, "新密码至少 6 位", StatusCodes.Status400BadRequest, context);
                }
                target.PasswordHash = PasswordHasher.Hash(request.Password);
            }

            target.DisplayName = nextDisplayName;
            target.Role = nextRole;
            target.IsActive = nextActive;
            store.Update(target);

            var updated = store.FindById(id) ?? target;
            return Results.Ok(ApiEnvelope<object>.Ok(ToView(updated), context.TraceIdentifier));
        });

        group.MapDelete("/{id:long}", (long id, IUserStore store, HttpContext context) =>
        {
            var denied = RequireAdmin(context);
            if (denied is not null) return denied;

            var target = store.FindById(id);
            if (target is null)
            {
                return Fail(ErrorCodes.ValidationError, $"用户不存在: {id}", StatusCodes.Status404NotFound, context);
            }

            if (string.Equals(target.Username, AuthService.DefaultUsername, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(ErrorCodes.PermissionDenied, "默认管理员账号 admin 不可删除", StatusCodes.Status403Forbidden, context);
            }

            var actor = CurrentUser.From(context);
            if (actor is not null && actor.Id == target.Id)
            {
                return Fail(ErrorCodes.PermissionDenied, "不能删除当前登录账号", StatusCodes.Status400BadRequest, context);
            }

            if (target.IsActive
                && string.Equals(target.Role, "admin", StringComparison.OrdinalIgnoreCase)
                && CountActiveAdmins(store) <= 1)
            {
                return Fail(ErrorCodes.PermissionDenied, "系统至少需要保留一位启用中的管理员", StatusCodes.Status400BadRequest, context);
            }

            store.Delete(id);
            return Results.Ok(ApiEnvelope<object>.Ok(new { id, deleted = true }, context.TraceIdentifier));
        });
    }

    private static IResult? RequireAdmin(HttpContext context)
    {
        var actor = CurrentUser.From(context);
        if (actor is not null && !string.Equals(actor.Role, "admin", StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ErrorCodes.PermissionDenied, "仅系统管理员可执行该操作", StatusCodes.Status403Forbidden, context);
        }
        return null;
    }

    private static int CountActiveAdmins(IUserStore store) =>
        store.ListAll().Count(u => u.IsActive && string.Equals(u.Role, "admin", StringComparison.OrdinalIgnoreCase));

    private static string? NormalizeRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role)) return "operator";
        var normalized = role.Trim().ToLowerInvariant();
        return AllowedRoles.Contains(normalized) ? normalized : null;
    }

    private static object ToView(SysUser user) => new
    {
        id = user.Id,
        username = user.Username,
        displayName = user.DisplayName,
        role = user.Role,
        isActive = user.IsActive,
        lastLoginAt = user.LastLoginAt,
        createdAt = user.CreatedAt,
        avatar = user.Avatar,
        isBuiltin = string.Equals(user.Username, AuthService.DefaultUsername, StringComparison.OrdinalIgnoreCase),
    };

    private static IResult Fail(int code, string message, int statusCode, HttpContext context) =>
        Results.Json(ApiEnvelope<object>.Fail(code, message, context.TraceIdentifier), statusCode: statusCode);
}

public sealed record CreateUserRequest(
    string? Username,
    string? DisplayName,
    string? Password,
    string? Role,
    bool? IsActive);

public sealed record UpdateUserRequest(
    string? DisplayName,
    string? Role,
    bool? IsActive,
    string? Password);
