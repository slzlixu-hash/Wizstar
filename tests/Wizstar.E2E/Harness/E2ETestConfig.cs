using System.Text;

namespace Wizstar.E2E.Harness;

public sealed record ApiKeyCredentials(string ShopName, string AppId, string AppSecret)
{
    public override string ToString() => Describe();

    public string Describe() =>
        $"ShopName={ShopName}, AppId={Redact(AppId)}, AppSecret={Redact(AppSecret)}";

    internal static string Redact(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(unset)";
        }

        if (value.Length <= 8)
        {
            return "***";
        }

        return $"{value[..2]}***{value[^2..]}";
    }
}

public sealed record E2ETestConfig
{
    private static readonly char[] ApiKeyDelimiters = ['\uFF1A', ':', '='];

    public string Mode { get; init; } = "live";
    public string WizstarApiUrl { get; init; } = "http://127.0.0.1:5301";
    public string ApiToken { get; init; } = string.Empty;
    public string ApiUser { get; init; } = "admin";
    public string ApiPassword { get; init; } = "admin123";
    public string McpCompassUrl { get; init; } = "http://127.0.0.1:5206";
    public string Mcp1688Url { get; init; } = "http://127.0.0.1:5207";
    public string McpWxShopUrl { get; init; } = "http://127.0.0.1:5204";
    public string WxShopHmacKeyId { get; init; } = string.Empty;
    public string WxShopHmacSecret { get; init; } = string.Empty;
    public string ApiKeyFilePath { get; init; } = @"d:\WorkCode\Wizstar\tools\apikey.txt";

    public bool IsLiveMode => string.Equals(Mode, "live", StringComparison.OrdinalIgnoreCase);
    public bool IsHarnessMode => string.Equals(Mode, "harness", StringComparison.OrdinalIgnoreCase);

    public static E2ETestConfig FromEnvironment(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        var rawMode = getEnv("WIZSTAR_E2E_MODE");
        var mode = NormalizeMode(rawMode);

        return new E2ETestConfig
        {
            Mode = mode,
            WizstarApiUrl = ReadOrDefault(getEnv, "WIZSTAR_API_URL", "http://127.0.0.1:5301"),
            ApiToken = ReadOrDefault(getEnv, "WIZSTAR_API_TOKEN", string.Empty),
            ApiUser = ReadOrDefault(getEnv, "WIZSTAR_API_USER", "admin"),
            ApiPassword = ReadOrDefault(getEnv, "WIZSTAR_API_PASSWORD", "admin123"),
            McpCompassUrl = ReadOrDefault(getEnv, "MCP_COMPASS_URL", "http://127.0.0.1:5206"),
            Mcp1688Url = ReadOrDefault(getEnv, "MCP_1688_URL", "http://127.0.0.1:5207"),
            McpWxShopUrl = ReadOrDefault(getEnv, "MCP_WXSHOP_URL", "http://127.0.0.1:5204"),
            WxShopHmacKeyId = ReadOrDefault(getEnv, "WIZSTAR_WXSHOP_HMAC_KEY_ID", string.Empty),
            WxShopHmacSecret = ReadOrDefault(getEnv, "WIZSTAR_WXSHOP_HMAC_SECRET", string.Empty),
            ApiKeyFilePath = ReadOrDefault(getEnv, "WIZSTAR_APIKEY_FILE", @"d:\WorkCode\Wizstar\tools\apikey.txt"),
        };
    }

    public static E2ETestConfig ForHarness(
        string wizstarApiUrl,
        string? mcpCompassUrl = null,
        string? mcp1688Url = null,
        string? mcpWxShopUrl = null) =>
        new()
        {
            Mode = "harness",
            WizstarApiUrl = wizstarApiUrl,
            McpCompassUrl = mcpCompassUrl ?? "http://127.0.0.1:5206",
            Mcp1688Url = mcp1688Url ?? "http://127.0.0.1:5207",
            McpWxShopUrl = mcpWxShopUrl ?? "http://127.0.0.1:5204",
        };

    public ApiKeyCredentials ParseApiKeyFile(string? path = null)
    {
        var targetPath = string.IsNullOrWhiteSpace(path) ? ApiKeyFilePath : path;
        if (!File.Exists(targetPath))
        {
            throw new FileNotFoundException($"API key file not found at '{targetPath}'.", targetPath);
        }

        var content = File.ReadAllText(targetPath, Encoding.UTF8);
        return ParseApiKeyContent(content);
    }

    public static ApiKeyCredentials ParseApiKeyContent(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        string? shopName = null;
        string? appId = null;
        string? appSecret = null;

        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var sepIdx = line.IndexOfAny(ApiKeyDelimiters);
            if (sepIdx <= 0)
            {
                continue;
            }

            var key = line[..sepIdx].Trim();
            var value = line[(sepIdx + 1)..].Trim();

            if (key.Equals("店铺名称", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("shopname", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("shop_name", StringComparison.OrdinalIgnoreCase))
            {
                shopName = value;
            }
            else if (key.Equals("AppID", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("app_id", StringComparison.OrdinalIgnoreCase))
            {
                appId = value;
            }
            else if (key.Equals("AppSecret", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("app_secret", StringComparison.OrdinalIgnoreCase))
            {
                appSecret = value;
            }
        }

        if (string.IsNullOrWhiteSpace(shopName) ||
            string.IsNullOrWhiteSpace(appId) ||
            string.IsNullOrWhiteSpace(appSecret))
        {
            throw new FormatException("API key content is missing one or more required fields (店铺名称, AppID, AppSecret).");
        }

        return new ApiKeyCredentials(shopName, appId, appSecret);
    }

    public string Describe() =>
        $"Mode={Mode}, ApiUrl={WizstarApiUrl}, ApiUser={ApiUser}, ApiToken={ApiKeyCredentials.Redact(ApiToken)}, " +
        $"ApiPassword={(string.IsNullOrEmpty(ApiPassword) ? "(unset)" : "***")}, " +
        $"McpCompass={McpCompassUrl}, Mcp1688={Mcp1688Url}, McpWxShop={McpWxShopUrl}, " +
        $"WxShopHmacKeyId={(string.IsNullOrEmpty(WxShopHmacKeyId) ? "(unset)" : WxShopHmacKeyId)}, " +
        $"WxShopHmacSecret={ApiKeyCredentials.Redact(WxShopHmacSecret)}, ApiKeyFile={ApiKeyFilePath}";

    public override string ToString() => Describe();

    private static string ReadOrDefault(Func<string, string?> getEnv, string key, string fallback)
    {
        var value = getEnv(key);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static string NormalizeMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "live";
        }

        var trimmed = raw.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "live" => "live",
            "harness" => "harness",
            _ => throw new ArgumentException($"Unsupported WIZSTAR_E2E_MODE '{raw}'. Expected 'live' or 'harness'.", nameof(raw))
        };
    }
}
