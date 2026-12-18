using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using Wizstar.Agents.Tools;
using Wizstar.Api.Services;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;
using Wizstar.Data.Llm;
using Wizstar.Mcp;

namespace Wizstar.Api.Endpoints;

/// <summary>
/// 店铺管理端点：店铺矩阵列表、增删改与微信小店实时凭证校验（/api/business/shops*）。
/// 安全红线：永远不向前端返回 AppSecret 或 AppSecretCipher，只返回掩码 AppID 与 hasAppSecret。
/// </summary>
public static class StoreEndpoints
{
    private const string WeixinMcpServerId = "mcp-weixin-shop";

    private static readonly Dictionary<string, string> PlatformLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["weixin_shop"] = "微信小店",
        ["douyin"] = "抖音小店",
        ["pinduoduo"] = "拼多多",
        ["taobao"] = "淘宝",
        ["jd"] = "京东",
        ["manual"] = "手工录入",
    };

    public static void MapStoreEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/business/shops").WithTags("Stores");
        group.MapGet("/", ListShopsAsync);
        group.MapPost("/", CreateShopAsync);
        group.MapPut("/{shopId}", UpdateShopAsync);
        group.MapDelete("/{shopId}", DeleteShopAsync);
        group.MapPost("/{shopId}/verify", VerifyShopAsync);
    }

    internal static async Task<IResult> ListShopsAsync(
        ISqlSugarClient db,
        HttpContext http,
        [FromQuery] string? keyword = null,
        CancellationToken ct = default)
    {
        var shops = await db.Queryable<StoreInstance>().ToListAsync(ct).ConfigureAwait(false);
        var today = DateTime.Today;

        var gmvByShop = await QueryTodayGmvByShopAsync(db, today, ct).ConfigureAwait(false);

        var rows = shops
            .OrderBy(s => s.ShopId)
            .Select(s => ToStoreView(s, gmvByShop.GetValueOrDefault(s.ShopId)))
            .ToList();

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            rows = rows.Where(r =>
                    r.ShopName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    r.PlatformLabel.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    r.ShopId.Contains(kw, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var dtoRows = rows.Select(r => r.Payload).ToList();
        var stats = new object[]
        {
            new { label = "已绑定店铺", value = shops.Count.ToString(CultureInfo.InvariantCulture), unit = "家" },
            new { label = "授权正常", value = shops.Count(s => string.Equals(s.AuthStatus, "valid", StringComparison.OrdinalIgnoreCase)).ToString(CultureInfo.InvariantCulture), unit = "家" },
            new { label = "今日 GMV", value = Money(gmvByShop.Values.Sum()), unit = "" },
            new { label = "临期授权", value = shops.Count(s => string.Equals(s.AuthStatus, "expired", StringComparison.OrdinalIgnoreCase)).ToString(CultureInfo.InvariantCulture), unit = "家" },
        };

        return Results.Ok(ApiEnvelope<object>.Ok(new { stats, rows = dtoRows, total = dtoRows.Count }, http.TraceIdentifier));
    }

    internal static async Task<IResult> CreateShopAsync(
        UpsertStoreRequest? request,
        ISqlSugarClient db,
        StoreCredentialResolver resolver,
        HttpContext http,
        CancellationToken ct = default)
    {
        if (request is null)
        {
            return Fail(ErrorCodes.ValidationError, "请求体不能为空", StatusCodes.Status400BadRequest, http);
        }

        var shopName = (request.ShopName ?? string.Empty).Trim();
        if (shopName.Length == 0 || shopName.Length > 64)
        {
            return Fail(ErrorCodes.ValidationError, "店铺名称不能为空且不超过 64 个字符", StatusCodes.Status400BadRequest, http);
        }

        var appId = (request.AppId ?? string.Empty).Trim();
        if (appId.Length == 0 || appId.Length > 128)
        {
            return Fail(ErrorCodes.ValidationError, "AppID 不能为空且不超过 128 个字符", StatusCodes.Status400BadRequest, http);
        }

        var appSecret = (request.AppSecret ?? string.Empty).Trim();
        if (appSecret.Length == 0)
        {
            return Fail(ErrorCodes.ValidationError, "AppSecret 不能为空", StatusCodes.Status400BadRequest, http);
        }

        var platform = string.IsNullOrWhiteSpace(request.Platform)
            ? "weixin_shop"
            : request.Platform.Trim().ToLowerInvariant();
        if (platform.Length > 32)
        {
            return Fail(ErrorCodes.ValidationError, "平台标识不能超过 32 个字符", StatusCodes.Status400BadRequest, http);
        }

        if (!TryNormalizeSettingsJson(request.Settings, request.SettingsJson, out var settingsJson, out var settingsErr))
        {
            return Fail(ErrorCodes.ValidationError, settingsErr!, StatusCodes.Status400BadRequest, http);
        }

        var shopId = string.IsNullOrWhiteSpace(request.ShopId)
            ? BuildShopId(platform)
            : request.ShopId.Trim();
        if (shopId.Length > 64)
        {
            return Fail(ErrorCodes.ValidationError, "shopId 不能超过 64 个字符", StatusCodes.Status400BadRequest, http);
        }

        var exists = await db.Queryable<StoreInstance>()
            .AnyAsync(s => s.ShopId == shopId, ct).ConfigureAwait(false);
        if (exists)
        {
            return Fail(ErrorCodes.ValidationError, $"店铺 ID「{shopId}」已存在", StatusCodes.Status409Conflict, http);
        }

        var now = DateTime.Now;
        var entity = new StoreInstance
        {
            ShopId = shopId,
            ShopName = shopName,
            Platform = platform,
            AuthStatus = NormalizeAuthStatus(request.AuthStatus, "valid"),
            AppId = appId,
            AppSecretCipher = resolver.EncryptAppSecret(appSecret),
            BrowserEnvId = NullIfEmpty(request.BrowserEnvId, 64),
            DailyListingLimit = Math.Clamp(request.DailyListingLimit ?? 30, 1, 500),
            DsrScore = Math.Clamp(request.DsrScore ?? 4.80m, 0m, 5.00m),
            SettingsJson = settingsJson,
            LastSyncAt = null,
            CreatedAt = now,
            UpdatedAt = now,
        };

        entity.Id = await db.Insertable(entity).ExecuteReturnBigIdentityAsync(ct).ConfigureAwait(false);
        var view = ToStoreView(entity, 0m);
        return Results.Ok(ApiEnvelope<object>.Ok(view.Payload, http.TraceIdentifier));
    }

    internal static async Task<IResult> UpdateShopAsync(
        string shopId,
        UpsertStoreRequest? request,
        ISqlSugarClient db,
        StoreCredentialResolver resolver,
        HttpContext http,
        CancellationToken ct = default)
    {
        if (request is null)
        {
            return Fail(ErrorCodes.ValidationError, "请求体不能为空", StatusCodes.Status400BadRequest, http);
        }

        var key = (shopId ?? string.Empty).Trim();
        var store = await db.Queryable<StoreInstance>().FirstAsync(s => s.ShopId == key, ct).ConfigureAwait(false);
        if (store is null)
        {
            return Fail(ErrorCodes.ValidationError, $"店铺不存在: {key}", StatusCodes.Status404NotFound, http);
        }

        if (request.ShopName is not null)
        {
            var nextName = request.ShopName.Trim();
            if (nextName.Length == 0 || nextName.Length > 64)
            {
                return Fail(ErrorCodes.ValidationError, "店铺名称不能为空且不超过 64 个字符", StatusCodes.Status400BadRequest, http);
            }
            store.ShopName = nextName;
        }

        if (request.Platform is not null)
        {
            var nextPlatform = request.Platform.Trim().ToLowerInvariant();
            if (nextPlatform.Length == 0 || nextPlatform.Length > 32)
            {
                return Fail(ErrorCodes.ValidationError, "平台标识不能为空且不超过 32 个字符", StatusCodes.Status400BadRequest, http);
            }
            store.Platform = nextPlatform;
        }

        if (request.AppId is not null)
        {
            var nextAppId = request.AppId.Trim();
            if (nextAppId.Length == 0 || nextAppId.Length > 128)
            {
                return Fail(ErrorCodes.ValidationError, "AppID 不能为空且不超过 128 个字符", StatusCodes.Status400BadRequest, http);
            }
            store.AppId = nextAppId;
        }

        if (!string.IsNullOrWhiteSpace(request.AppSecret))
        {
            store.AppSecretCipher = resolver.EncryptAppSecret(request.AppSecret);
        }

        if (request.BrowserEnvId is not null)
        {
            store.BrowserEnvId = NullIfEmpty(request.BrowserEnvId, 64);
        }

        if (request.DailyListingLimit.HasValue)
        {
            store.DailyListingLimit = Math.Clamp(request.DailyListingLimit.Value, 1, 500);
        }

        if (request.DsrScore.HasValue)
        {
            store.DsrScore = Math.Clamp(request.DsrScore.Value, 0m, 5.00m);
        }

        if (request.AuthStatus is not null)
        {
            store.AuthStatus = NormalizeAuthStatus(request.AuthStatus, store.AuthStatus);
        }

        if (request.Settings.HasValue || request.SettingsJson is not null)
        {
            if (!TryNormalizeSettingsJson(request.Settings, request.SettingsJson, out var settingsJson, out var settingsErr))
            {
                return Fail(ErrorCodes.ValidationError, settingsErr!, StatusCodes.Status400BadRequest, http);
            }
            store.SettingsJson = settingsJson;
        }

        store.UpdatedAt = DateTime.Now;
        await db.Updateable(store).ExecuteCommandAsync(ct).ConfigureAwait(false);

        var todayGmv = await QueryTodayGmvForShopAsync(db, store.ShopId, DateTime.Today, ct).ConfigureAwait(false);

        return Results.Ok(ApiEnvelope<object>.Ok(ToStoreView(store, todayGmv).Payload, http.TraceIdentifier));
    }

    internal static async Task<IResult> DeleteShopAsync(
        string shopId,
        ISqlSugarClient db,
        HttpContext http,
        CancellationToken ct = default)
    {
        var key = (shopId ?? string.Empty).Trim();
        var affected = await db.Deleteable<StoreInstance>()
            .Where(s => s.ShopId == key)
            .ExecuteCommandAsync(ct).ConfigureAwait(false);
        if (affected == 0)
        {
            return Fail(ErrorCodes.ValidationError, $"店铺不存在: {key}", StatusCodes.Status404NotFound, http);
        }

        return Results.Ok(ApiEnvelope<object>.Ok(new { deleted = true, shopId = key }, http.TraceIdentifier));
    }

    internal static async Task<IResult> VerifyShopAsync(
        string shopId,
        ISqlSugarClient db,
        StoreCredentialResolver resolver,
        McpCatalog catalog,
        McpReconciler reconciler,
        McpToolProvider mcpTools,
        HttpContext http,
        CancellationToken ct = default)
    {
        var key = (shopId ?? string.Empty).Trim();
        var store = await db.Queryable<StoreInstance>().FirstAsync(s => s.ShopId == key, ct).ConfigureAwait(false);
        if (store is null)
        {
            return Fail(ErrorCodes.ValidationError, $"店铺不存在: {key}", StatusCodes.Status404NotFound, http);
        }

        var appSecret = resolver.DecryptAppSecret(store);
        if (string.IsNullOrWhiteSpace(store.AppId) || string.IsNullOrWhiteSpace(appSecret))
        {
            return Fail(ErrorCodes.ValidationError, "店铺缺少有效的 AppID 或 AppSecret，请重新配置后再验证", StatusCodes.Status400BadRequest, http);
        }

        var encodedCredential = resolver.EncodeShopCredential(store.AppId, appSecret, store.ShopId);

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
            return Fail(ErrorCodes.NetworkError, reason, StatusCodes.Status502BadGateway, http);
        }

        var args = JsonSerializer.SerializeToElement(new
        {
            page = 1,
            pageSize = 1,
            maxScan = 1,
            status = 5,
        });

        var envelope = await mcpTools.InvokeWithCredentialAsync(
            WeixinMcpServerId,
            "search_products",
            args,
            new ToolContext("publisher", http.TraceIdentifier, $"shop-verify-{store.ShopId}", DryRun: false),
            encodedCredential,
            ct).ConfigureAwait(false);

        if (envelope.Success)
        {
            var now = DateTime.Now;
            store.AuthStatus = "valid";
            store.LastSyncAt = now;
            store.UpdatedAt = now;

            await db.Updateable<StoreInstance>()
                .SetColumns(s => new StoreInstance
                {
                    AuthStatus = "valid",
                    LastSyncAt = now,
                    UpdatedAt = now,
                })
                .Where(s => s.Id == store.Id)
                .ExecuteCommandAsync(ct).ConfigureAwait(false);

            int totalOnlineProducts = 0;
            if (envelope.Data is { ValueKind: JsonValueKind.Object } dataObj
                && dataObj.TryGetProperty("total", out var totalNode)
                && totalNode.TryGetInt32(out var totalVal))
            {
                totalOnlineProducts = totalVal;
            }

            return Results.Ok(ApiEnvelope<object>.Ok(new
            {
                shopId = store.ShopId,
                verified = true,
                authStatus = "valid",
                lastSyncAt = now,
                totalOnlineProducts,
            }, http.TraceIdentifier));
        }

        var rawError = envelope.Error?.Message ?? "微信小店连通性校验失败";
        var (readableMessage, isCredentialError) = ParseMcpVerifyError(rawError);
        if (isCredentialError)
        {
            var now = DateTime.Now;
            await db.Updateable<StoreInstance>()
                .SetColumns(s => new StoreInstance
                {
                    AuthStatus = "expired",
                    UpdatedAt = now,
                })
                .Where(s => s.Id == store.Id)
                .ExecuteCommandAsync(ct).ConfigureAwait(false);
        }

        return Fail(
            isCredentialError ? ErrorCodes.BusinessRejected : (envelope.Error?.Code ?? ErrorCodes.NetworkError),
            readableMessage,
            StatusCodes.Status502BadGateway,
            http);
    }

    internal static (string Message, bool IsCredentialError) ParseMcpVerifyError(string raw)
    {
        var (message, _, isCredentialError) = BusinessDataGuard.ParseMcpError(raw, raw);
        return (message, isCredentialError);
    }

    private static (string ShopId, string ShopName, string PlatformLabel, object Payload) ToStoreView(StoreInstance s, decimal todayGmv)
    {
        var auth = (s.AuthStatus ?? string.Empty).ToLowerInvariant() switch
        {
            "valid" => ("授权正常", "green"),
            "expiring" => ("即将到期", "amber"),
            "expired" => ("已过期", "rose"),
            _ => ("未授权", "slate"),
        };

        var platformLabel = PlatformLabels.TryGetValue(s.Platform ?? string.Empty, out var lbl)
            ? lbl
            : (s.Platform ?? "—");

        var payload = new
        {
            // 既有 /api/business/shops 字段（向后兼容）
            id = s.ShopId,
            name = s.ShopName,
            platform = platformLabel,
            auth = auth.Item1,
            tone = auth.Item2,
            rawAuth = s.AuthStatus,
            expire = s.LastSyncAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "—",
            gmv = Money(todayGmv),
            listingLimit = s.DailyListingLimit,
            dsr = s.DsrScore,
            // M3 扩展字段（永不返回 AppSecret / AppSecretCipher）
            shopId = s.ShopId,
            shopName = s.ShopName,
            rawPlatform = s.Platform,
            authStatus = s.AuthStatus,
            appIdMasked = ApiKeyProtector.Hint(s.AppId ?? string.Empty),
            hasAppSecret = s.AppSecretCipher is { Length: > 0 },
            dailyListingLimit = s.DailyListingLimit,
            dsrScore = s.DsrScore,
            browserEnvId = s.BrowserEnvId,
            settings = TryParseSettings(s.SettingsJson),
            lastSyncAt = s.LastSyncAt,
            todayGmv,
            createdAt = s.CreatedAt,
            updatedAt = s.UpdatedAt,
        };

        return (s.ShopId, s.ShopName, platformLabel, payload);
    }

    private static JsonElement? TryParseSettings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryNormalizeSettingsJson(
        JsonElement? settings,
        string? rawSettingsJson,
        out string? normalizedJson,
        out string? error)
    {
        error = null;
        if (settings.HasValue)
        {
            var el = settings.Value;
            switch (el.ValueKind)
            {
                case JsonValueKind.Undefined:
                case JsonValueKind.Null:
                    normalizedJson = null;
                    return true;
                case JsonValueKind.Object:
                case JsonValueKind.Array:
                    normalizedJson = el.GetRawText();
                    return true;
                case JsonValueKind.String:
                    return ValidateSettingsString(el.GetString(), out normalizedJson, out error);
                default:
                    normalizedJson = null;
                    error = "settings 必须是合法 JSON 对象或数组";
                    return false;
            }
        }

        if (rawSettingsJson is not null)
        {
            return ValidateSettingsString(rawSettingsJson, out normalizedJson, out error);
        }

        normalizedJson = null;
        return true;
    }

    private static bool ValidateSettingsString(string? raw, out string? normalizedJson, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalizedJson = null;
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                normalizedJson = null;
                error = "settings 必须是合法 JSON 对象或数组";
                return false;
            }
            normalizedJson = doc.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            normalizedJson = null;
            error = "settings 不是合法 JSON";
            return false;
        }
    }

    private static string BuildShopId(string platform)
    {
        var prefix = platform switch
        {
            "weixin_shop" => "wx",
            "douyin" => "dy",
            "pinduoduo" => "pdd",
            _ => "shop",
        };
        return $"{prefix}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    private static string NormalizeAuthStatus(string? value, string fallback)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "valid" or "expiring" or "expired" ? normalized : fallback;
    }

    private static string? NullIfEmpty(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static async Task<Dictionary<string, decimal>> QueryTodayGmvByShopAsync(
        ISqlSugarClient db, DateTime today, CancellationToken ct)
    {
        try
        {
            if (!db.DbMaintenance.IsAnyTable("ecom_order", false))
            {
                return new Dictionary<string, decimal>(StringComparer.Ordinal);
            }

            var orders = await db.Queryable<EcomOrder>().ToListAsync(ct).ConfigureAwait(false);
            return orders
                .Where(o => (o.PaidAt ?? o.CreatedAt) >= today)
                .GroupBy(o => o.ShopId)
                .ToDictionary(g => g.Key, g => g.Sum(o => o.OrderAmount));
        }
        catch (Exception)
        {
            return new Dictionary<string, decimal>(StringComparer.Ordinal);
        }
    }

    private static async Task<decimal> QueryTodayGmvForShopAsync(
        ISqlSugarClient db, string shopId, DateTime today, CancellationToken ct)
    {
        try
        {
            if (!db.DbMaintenance.IsAnyTable("ecom_order", false))
            {
                return 0m;
            }

            var orders = await db.Queryable<EcomOrder>()
                .Where(o => o.ShopId == shopId)
                .ToListAsync(ct).ConfigureAwait(false);
            return orders
                .Where(o => (o.PaidAt ?? o.CreatedAt) >= today)
                .Sum(o => o.OrderAmount);
        }
        catch (Exception)
        {
            return 0m;
        }
    }

    private static string Money(decimal amount) => "¥" + amount.ToString("N2", CultureInfo.InvariantCulture);

    private static IResult Fail(int code, string message, int status, HttpContext http) =>
        Results.Json(ApiEnvelope<object>.Fail(code, message, http.TraceIdentifier), statusCode: status);
}

public sealed record UpsertStoreRequest(
    string? ShopId,
    string? ShopName,
    string? Platform,
    string? AppId,
    string? AppSecret,
    string? BrowserEnvId,
    int? DailyListingLimit,
    decimal? DsrScore,
    JsonElement? Settings,
    string? SettingsJson = null,
    string? AuthStatus = null);
