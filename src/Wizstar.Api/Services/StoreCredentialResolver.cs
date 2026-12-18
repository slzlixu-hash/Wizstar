using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using SqlSugar;
using Wizstar.Agents.Tools;
using Wizstar.Data.Entities.Business;
using Wizstar.Data.Llm;
using Wizstar.Mcp;

namespace Wizstar.Api.Services;

/// <summary>
/// 店铺凭证解析与种子初始化服务：
///  - 解析目标店铺（按 shopId / shopName 或默认微信小店 简居良品店）；
///  - 用 ApiKeyProtector 加解密 store_instance.app_secret_cipher；
///  - 编码 Base64Url(JSON({ appId, appSecret, shopId })) 供 X-Shop-Credential 透传；
///  - 启动时从 tools/apikey.txt 幂等种子化「微信 -> 简居良品店」（绝不打印明文密钥）。
/// </summary>
public sealed class StoreCredentialResolver(
    ISqlSugarClient db,
    IConfiguration configuration,
    ILogger<StoreCredentialResolver> logger,
    string? contentRootPath = null) : IMcpCredentialProvider
{
    private const string DefaultWeixinShopId = "wx_jjlp";
    private const string DefaultWeixinShopName = "简居良品店";
    private const string WeixinPlatform = "weixin_shop";
    private const string WeixinMcpServerId = "mcp-weixin-shop";

    private readonly string? _masterKey = ResolveMasterKey(configuration);
    private readonly string _contentRootPath = string.IsNullOrWhiteSpace(contentRootPath)
        ? Directory.GetCurrentDirectory()
        : contentRootPath;

    private static string? ResolveMasterKey(IConfiguration configuration)
    {
        var configured = configuration["Security:MasterKey"];
        return string.IsNullOrWhiteSpace(configured)
            ? Environment.GetEnvironmentVariable("WIZSTAR_MASTER_KEY")
            : configured;
    }

    public byte[] EncryptAppSecret(string appSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appSecret);
        return ApiKeyProtector.Protect(appSecret.Trim(), _masterKey);
    }

    public string? DecryptAppSecret(StoreInstance? store)
    {
        if (store is null)
        {
            return null;
        }
        return ApiKeyProtector.Unprotect(store.AppSecretCipher, _masterKey);
    }

    public string EncodeShopCredential(string appId, string appSecret, string? shopId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        ArgumentException.ThrowIfNullOrWhiteSpace(appSecret);

        var payload = string.IsNullOrWhiteSpace(shopId)
            ? JsonSerializer.Serialize(new { appId = appId.Trim(), appSecret = appSecret.Trim() })
            : JsonSerializer.Serialize(new { appId = appId.Trim(), appSecret = appSecret.Trim(), shopId = shopId.Trim() });

        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
    }

    public StoreInstance? ResolveStore(string? shopIdOrName = null)
    {
        if (!string.IsNullOrWhiteSpace(shopIdOrName))
        {
            var key = shopIdOrName.Trim();
            return db.Queryable<StoreInstance>().First(s => s.ShopId == key)
                ?? db.Queryable<StoreInstance>().First(s => s.ShopName == key);
        }

        var weixinStores = db.Queryable<StoreInstance>()
            .Where(s => s.Platform == WeixinPlatform)
            .OrderBy(s => s.Id)
            .ToList();
        if (weixinStores.Count == 0)
        {
            return null;
        }

        return weixinStores.FirstOrDefault(s =>
                string.Equals(s.ShopName, DefaultWeixinShopName, StringComparison.Ordinal)
                || string.Equals(s.ShopId, DefaultWeixinShopId, StringComparison.Ordinal))
            ?? weixinStores.FirstOrDefault(s => string.Equals(s.AuthStatus, "valid", StringComparison.OrdinalIgnoreCase))
            ?? weixinStores[0];
    }

    public string? ResolveCredential(string? shopIdOrName = null)
    {
        var store = ResolveStore(shopIdOrName);
        if (store is null || string.IsNullOrWhiteSpace(store.AppId))
        {
            return null;
        }

        var appSecret = DecryptAppSecret(store);
        if (string.IsNullOrWhiteSpace(appSecret))
        {
            return null;
        }

        return EncodeShopCredential(store.AppId, appSecret, store.ShopId);
    }

    public string? TryResolveShopCredential(string serverId, JsonElement arguments, ToolContext context)
    {
        if (!string.Equals(serverId, WeixinMcpServerId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return ResolveCredential(ExtractRequestedShopId(arguments));
    }

    public string? TryResolveTenantScope(string serverId, JsonElement arguments, ToolContext context)
    {
        if (!string.Equals(serverId, WeixinMcpServerId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var store = ResolveStore(ExtractRequestedShopId(arguments));
        return store is null || string.IsNullOrWhiteSpace(store.ShopId)
            ? null
            : $"shop:{store.ShopId}";
    }

    private static string? ExtractRequestedShopId(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (arguments.TryGetProperty("shopId", out var sidNode) && sidNode.ValueKind == JsonValueKind.String)
        {
            return sidNode.GetString();
        }

        if (arguments.TryGetProperty("taskRef", out var taskRefNode)
            && taskRefNode.ValueKind == JsonValueKind.Object
            && taskRefNode.TryGetProperty("shopId", out var refSidNode)
            && refSidNode.ValueKind == JsonValueKind.String)
        {
            return refSidNode.GetString();
        }

        return null;
    }

    /// <summary>
    /// 幂等种子化：若配置或默认位置存在 apikey.txt，则在 store_instance 中补齐「微信 -> 简居良品店」。
    /// 若已存在且已有密文则绝不覆盖用户编辑；若已存在但密文为空则仅回填密文。
    /// </summary>
    public bool EnsureSeedFromFile(string? overridePath = null)
    {
        var path = ResolveSeedFilePath(overridePath);
        if (path is null)
        {
            return false;
        }

        var parsed = ParseApiKeyFile(path);
        if (parsed is null)
        {
            logger.LogWarning("店铺种子文件格式不完整，已跳过: {Path}", path);
            return false;
        }

        var (shopName, appId, appSecret) = parsed.Value;
        var existing = db.Queryable<StoreInstance>()
            .First(s => s.ShopName == shopName || s.AppId == appId);

        var now = DateTime.Now;
        if (existing is null)
        {
            var shopId = db.Queryable<StoreInstance>().Any(s => s.ShopId == DefaultWeixinShopId)
                ? $"wx_{Guid.NewGuid().ToString("N")[..8]}"
                : DefaultWeixinShopId;

            var entity = new StoreInstance
            {
                ShopId = shopId,
                ShopName = shopName,
                Platform = WeixinPlatform,
                AuthStatus = "valid",
                AppId = appId,
                AppSecretCipher = EncryptAppSecret(appSecret),
                BrowserEnvId = null,
                DailyListingLimit = 30,
                DsrScore = 4.80m,
                SettingsJson = null,
                LastSyncAt = null,
                CreatedAt = now,
                UpdatedAt = now,
            };

            db.Insertable(entity).ExecuteCommand();
            logger.LogInformation("已种子化默认微信店铺: shopId={ShopId} shopName={ShopName} appId={AppIdHint}",
                shopId, shopName, ApiKeyProtector.Hint(appId));
            return true;
        }

        if (existing.AppSecretCipher is null || existing.AppSecretCipher.Length == 0)
        {
            var cipher = EncryptAppSecret(appSecret);
            db.Updateable<StoreInstance>()
                .SetColumns(s => new StoreInstance
                {
                    AppSecretCipher = cipher,
                    UpdatedAt = now,
                })
                .Where(s => s.Id == existing.Id)
                .ExecuteCommand();

            logger.LogInformation("已回填微信店铺密钥密文: shopId={ShopId} shopName={ShopName} appId={AppIdHint}",
                existing.ShopId, existing.ShopName, ApiKeyProtector.Hint(existing.AppId));
            return true;
        }

        return false;
    }

    private string? ResolveSeedFilePath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            var full = Path.GetFullPath(overridePath.Trim());
            return File.Exists(full) ? full : null;
        }

        var configured = configuration["StoreSeed:ApiKeyFilePath"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var candidates = Path.IsPathRooted(configured)
                ? new[] { Path.GetFullPath(configured) }
                : new[]
                {
                    Path.GetFullPath(Path.Combine(_contentRootPath, configured)),
                    Path.GetFullPath(configured),
                };
            return candidates.FirstOrDefault(File.Exists);
        }

        string[] defaultCandidates =
        [
            Path.GetFullPath(Path.Combine(_contentRootPath, "../../tools/apikey.txt")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "tools/apikey.txt")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "../../tools/apikey.txt")),
        ];
        return defaultCandidates.FirstOrDefault(File.Exists);
    }

    private static (string ShopName, string AppId, string AppSecret)? ParseApiKeyFile(string path)
    {
        string? shopName = null;
        string? appId = null;
        string? appSecret = null;

        char[] separators = ['\uFF1A', ':', '='];
        foreach (var rawLine in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var idx = line.IndexOfAny(separators);
            if (idx <= 0 || idx >= line.Length - 1)
            {
                continue;
            }

            var key = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (string.Equals(key, "店铺名称", StringComparison.Ordinal)
                || string.Equals(key, "shopName", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
            {
                shopName = value;
            }
            else if (string.Equals(key, "AppID", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "app_id", StringComparison.OrdinalIgnoreCase))
            {
                appId = value;
            }
            else if (string.Equals(key, "AppSecret", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "app_secret", StringComparison.OrdinalIgnoreCase))
            {
                appSecret = value;
            }
        }

        if (string.IsNullOrWhiteSpace(shopName) || string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appSecret))
        {
            return null;
        }

        return (shopName, appId, appSecret);
    }
}
