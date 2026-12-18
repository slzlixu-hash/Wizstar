using System.Globalization;
using System.Text.Json;
using Wizstar.Contracts;

namespace Wizstar.Api.Services;

/// <summary>
/// M3.2 共享数据防线与 MCP 响应解析工具：
///   - MySQL 列宽安全截断与 DECIMAL 边界夹紧（FactoryScore 0..9.99, MarginRate -999.99..999.99）；
///   - JSON 列合法性校验（绝不半截截断破坏 JSON 语法）；
///   - MCP 工具信封解包与跨服务错误解析（兼容字符串/数字 error.code）。
/// </summary>
internal static class BusinessDataGuard
{
    public static string? Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var trimmed = value.Trim();
        if (trimmed.Length <= maxLen)
        {
            return trimmed;
        }
        if (maxLen <= 0)
        {
            return string.Empty;
        }
        var len = maxLen;
        if (char.IsHighSurrogate(trimmed[len - 1]))
        {
            len--;
        }
        return len <= 0 ? string.Empty : trimmed[..len];
    }

    public static string TruncateRequired(string? value, int maxLen, string fallback)
    {
        var result = Truncate(value, maxLen);
        if (!string.IsNullOrEmpty(result))
        {
            return result;
        }
        return Truncate(fallback, maxLen) ?? string.Empty;
    }

    public static decimal? ClampFactoryScore(decimal? score)
    {
        if (!score.HasValue)
        {
            return null;
        }
        return Math.Clamp(Math.Round(score.Value, 2, MidpointRounding.AwayFromZero), 0.00m, 9.99m);
    }

    public static decimal ClampMarginRate(decimal rate)
        => Math.Clamp(Math.Round(rate, 2, MidpointRounding.AwayFromZero), -999.99m, 999.99m);

    /// <summary>
    /// 仅当输入为合法 JSON 对象或数组时返回标准化 JSON 文本；绝不截断半截 JSON，无效时返回 null。
    /// </summary>
    public static string? NormalizeValidJsonOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                return doc.RootElement.GetRawText();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static (bool Ok, JsonElement? Payload, string? ErrorMessage) ExtractMcpPayload(
        ToolEnvelope env,
        string defaultError = "MCP 工具调用失败")
    {
        var (ok, payload, errMsg, _) = ExtractMcpPayloadWithCode(env, defaultError);
        return (ok, payload, errMsg);
    }

    public static (bool Ok, JsonElement? Payload, string? ErrorMessage, string? ErrorCode) ExtractMcpPayloadWithCode(
        ToolEnvelope env,
        string defaultError = "MCP 工具调用失败")
    {
        if (!env.Success)
        {
            var rawErr = env.Error?.Message;
            var (msg, code, _) = ParseMcpError(rawErr, defaultError);
            return (false, null, TruncateRequired(msg, 400, defaultError), code);
        }

        if (env.Data is not { } raw)
        {
            return (false, null, defaultError, null);
        }

        if (raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("text", out var textNode))
        {
            var text = textNode.GetString() ?? defaultError;
            var (msg, code, _) = ParseMcpError(text, text);
            return (false, null, TruncateRequired(msg, 400, defaultError), code);
        }

        var payload = raw.ValueKind == JsonValueKind.Object
            && raw.TryGetProperty("data", out var inner)
            && inner.ValueKind == JsonValueKind.Object
            ? inner
            : raw;

        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("success", out var okProp)
            && okProp.ValueKind == JsonValueKind.False)
        {
            var (msg, code, _) = ParseMcpError(payload.GetRawText(), defaultError);
            return (false, null, TruncateRequired(msg, 400, defaultError), code);
        }

        return (true, payload, null, null);
    }

    private static readonly string[] CredentialErrorMarkers =
    [
        "43011", "40013", "40125", "40164", "45035", "61004", "61005",
        "UPSTREAM_CREDENTIAL", "AppID", "AppSecret", "IP 白名单"
    ];

    public static (string Message, string? ErrorCode, bool IsCredentialError) ParseMcpError(
        string? raw,
        string fallbackMessage = "MCP 调用失败")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (fallbackMessage, null, false);
        }

        var message = raw.Trim();
        string? errorCode = null;
        var isCredentialError = false;
        var isMcpProtocolLayerError = false;

        try
        {
            var jsonStart = raw.IndexOf('{');
            if (jsonStart >= 0)
            {
                using var doc = JsonDocument.Parse(raw[jsonStart..]);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.String)
                    {
                        message = err.GetString() ?? message;
                    }
                    else if (err.ValueKind == JsonValueKind.Object)
                    {
                        errorCode = err.TryGetProperty("code", out var cNode)
                            ? ReadJsonScalarAsString(cNode)
                            : null;
                        var msg = err.TryGetProperty("message", out var mNode)
                            ? ReadJsonScalarAsString(mNode)
                            : null;
                        var hint = err.TryGetProperty("hint", out var hNode)
                            ? ReadJsonScalarAsString(hNode)
                            : null;

                        string? contractCode = null;
                        if (err.TryGetProperty("data", out var dataNode) && dataNode.ValueKind == JsonValueKind.Object)
                        {
                            if (dataNode.TryGetProperty("contractCode", out var ccNode))
                            {
                                contractCode = ReadJsonScalarAsString(ccNode);
                            }
                            if (string.IsNullOrWhiteSpace(hint) && dataNode.TryGetProperty("hint", out var dataHintNode))
                            {
                                hint = ReadJsonScalarAsString(dataHintNode);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(msg))
                        {
                            message = string.IsNullOrWhiteSpace(hint) ? msg : $"{msg}（{hint}）";
                        }

                        var isNegativeRpc = TryReadInt32(err, "code", out var rpcCode) && rpcCode < 0;
                        var isMcpAuthContract = contractCode is "41001" or "41002" or "41003" or "41004" or "41009";
                        if (isNegativeRpc || isMcpAuthContract)
                        {
                            isMcpProtocolLayerError = true;
                        }
                        else
                        {
                            if (string.Equals(errorCode, "43011", StringComparison.Ordinal))
                            {
                                isCredentialError = true;
                            }
                            if (err.TryGetProperty("details", out var details)
                                && details.ValueKind == JsonValueKind.Object
                                && TryReadInt32(details, "errcode", out var wxErr)
                                && wxErr is 40001 or 40013 or 40125 or 40164 or 41001 or 42001 or 45035 or 61004 or 61005)
                            {
                                isCredentialError = true;
                            }
                        }
                    }
                }
                else if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("message", out var topMsg)
                    && topMsg.ValueKind == JsonValueKind.String)
                {
                    message = topMsg.GetString() ?? message;
                }
            }
        }
        catch (JsonException)
        {
            // Keep raw message when non-JSON / truncated JSON
        }

        if (!isCredentialError && !isMcpProtocolLayerError)
        {
            var looksLikeMcpBadSignature =
                raw.Contains("\"-32001\"", StringComparison.Ordinal)
                || raw.Contains(":-32001", StringComparison.Ordinal)
                || raw.Contains("\"contractCode\":\"41001\"", StringComparison.Ordinal)
                || raw.Contains("[41001]", StringComparison.Ordinal)
                || raw.Contains("签名不匹配", StringComparison.Ordinal);

            if (!looksLikeMcpBadSignature)
            {
                isCredentialError = CredentialErrorMarkers.Any(m => raw.Contains(m, StringComparison.OrdinalIgnoreCase));
            }
        }

        return (message, errorCode, isCredentialError);
    }

    public static string? ReadJsonScalarAsString(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => null,
    };

    public static string? GetJsonString(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object
           && el.TryGetProperty(name, out var prop)
           && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public static int? GetJsonInt(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var prop))
        {
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var iv))
        {
            return iv;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var dv))
        {
            return (int)Math.Round(dv);
        }
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sv))
        {
            return sv;
        }
        return null;
    }

    public static decimal? GetJsonDecimal(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var prop))
        {
            return null;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var dv))
        {
            return dv;
        }
        if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var sv))
        {
            return sv;
        }
        return null;
    }

    private static bool TryReadInt32(JsonElement obj, string propName, out int value)
    {
        value = 0;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out var el))
        {
            return false;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
        {
            return true;
        }
        if (el.ValueKind == JsonValueKind.String
            && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        return false;
    }
}
