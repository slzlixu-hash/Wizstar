using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Wizstar.E2E.Harness;

public sealed record MockMcpContractOptions
{
    public string ServerName { get; init; } = "mock-mcp-contract";
    public string ServerVersion { get; init; } = "1.0.0";
    public bool RequireSessionId { get; init; } = true;
    public string? HmacKeyId { get; init; }
    public string? HmacSecret { get; init; }
    public bool LoopbackBypass { get; init; }
    public bool UseStringErrorCodes { get; init; }
    public bool EmitSseResponse { get; init; }
    public bool RequireShopCredential { get; init; }
    public long ClockSkewToleranceSeconds { get; init; } = 300;
    public bool ValidateProtocolVersion { get; init; }
}

public sealed record RecordedMcpCall(
    string Method,
    string Path,
    string? RpcMethod,
    string? SessionId,
    string? AuthorizationHeader,
    string? ShopCredentialHeader,
    string RawBody,
    DateTimeOffset TimestampUtc);

public sealed record MockMcpToolDefinition(
    string Name,
    string Description,
    string XRisk,
    Func<JsonObject, ShopCredentialInfo?, Task<JsonObject>> Handler,
    JsonObject? InputSchema = null,
    string Tier = "semantic");

public sealed class MockMcpContractServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly WebApplication _app;
    private readonly MockMcpContractOptions _options;
    private readonly ConcurrentQueue<RecordedMcpCall> _calls = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _seenNonces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MockMcpToolDefinition> _tools = new(StringComparer.Ordinal);

    private MockMcpContractServer(WebApplication app, MockMcpContractOptions options)
    {
        _app = app;
        _options = options;
        RegisterDefaultTools();
    }

    public string BaseUrl { get; private set; } = string.Empty;
    public IReadOnlyList<RecordedMcpCall> Calls => _calls.ToArray();

    public void RegisterTool(MockMcpToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _tools[tool.Name] = tool;
    }

    public bool UnregisterTool(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return _tools.TryRemove(name, out _);
    }

    public void ClearTools() => _tools.Clear();

    public void Reset()
    {
        while (_calls.TryDequeue(out _)) { }
        _sessions.Clear();
        _seenNonces.Clear();
    }

    public static async Task<MockMcpContractServer> StartAsync(
        MockMcpContractOptions? options = null,
        CancellationToken ct = default)
    {
        var opts = options ?? new MockMcpContractOptions();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        var instance = new MockMcpContractServer(app, opts);

        app.MapGet("/healthz", async ctx =>
        {
            await ctx.Response.WriteAsJsonAsync(new
            {
                status = "ok",
                version = opts.ServerVersion,
                uptimeSec = 1,
            });
        });

        app.MapGet("/mcp", async ctx =>
        {
            var accept = ctx.Request.Headers.Accept.ToString();
            if (!accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(": keepalive\n\n");
            await ctx.Response.Body.FlushAsync();
        });

        app.MapDelete("/mcp", async ctx =>
        {
            var sid = ctx.Request.Headers["Mcp-Session-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(sid))
            {
                instance._sessions.TryRemove(sid, out _);
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true });
        });

        app.MapPost("/mcp", instance.HandlePostMcpAsync);

        await app.StartAsync(ct);

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>();
        var actualUrl = addresses?.Addresses.FirstOrDefault()
                        ?? throw new InvalidOperationException("MockMcpContractServer failed to bind an ephemeral port.");
        instance.BaseUrl = actualUrl.TrimEnd('/');
        return instance;
    }

    private void RegisterDefaultTools()
    {
        RegisterTool(new MockMcpToolDefinition(
            "echo_tool",
            "Echoes input arguments inside a unified ToolEnvelope.",
            "read",
            (args, cred) =>
            {
                var data = new JsonObject
                {
                    ["echo"] = args.DeepClone(),
                    ["shopAppId"] = cred?.AppId,
                };
                return Task.FromResult(data);
            }));

        RegisterTool(new MockMcpToolDefinition(
            "save_product_draft",
            "Creates a product draft in WeChat Shop (listing=0).",
            "write",
            (args, cred) =>
            {
                var data = new JsonObject
                {
                    ["productId"] = "mock_draft_001",
                    ["listing"] = 0,
                    ["title"] = args["title"]?.DeepClone() ?? JsonValue.Create("untitled"),
                    ["appId"] = cred?.AppId,
                };
                return Task.FromResult(data);
            }));

        RegisterTool(new MockMcpToolDefinition(
            "fail_validation",
            "Always returns a ToolEnvelope validation error.",
            "read",
            (_, _) => throw new MockContractToolException(40001, "Simulated validation error", retryable: false)));
    }

    private async Task HandlePostMcpAsync(HttpContext ctx)
    {
        byte[] rawBytes;
        using (var ms = new MemoryStream())
        {
            await ctx.Request.Body.CopyToAsync(ms);
            rawBytes = ms.ToArray();
        }

        var rawBody = Encoding.UTF8.GetString(rawBytes);
        var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault();
        var sessionHeader = ctx.Request.Headers["Mcp-Session-Id"].FirstOrDefault();
        var shopCredHeader = ctx.Request.Headers["X-Shop-Credential"].FirstOrDefault();

        string? rpcMethod = null;
        JsonNode? idNode = null;
        JsonObject? rpcObj = null;
        try
        {
            rpcObj = JsonNode.Parse(rawBody) as JsonObject;
            if (rpcObj?["method"] is JsonValue methodVal && methodVal.GetValueKind() == JsonValueKind.String)
            {
                rpcMethod = methodVal.GetValue<string>();
            }
            idNode = rpcObj?["id"]?.DeepClone();
        }
        catch (JsonException)
        {
            // handled below
        }

        _calls.Enqueue(new RecordedMcpCall(
            ctx.Request.Method,
            ctx.Request.Path.Value ?? "/mcp",
            rpcMethod,
            sessionHeader,
            authHeader,
            shopCredHeader,
            rawBody,
            DateTimeOffset.UtcNow));

        // 0. Streamable HTTP Accept negotiation (must accept both application/json and text/event-stream)
        var accept = ctx.Request.Headers.Accept.ToString();
        if (!accept.Contains("application/json", StringComparison.OrdinalIgnoreCase) ||
            !accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = StatusCodes.Status406NotAcceptable;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var notAcceptable = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode ?? JsonValue.Create((string?)null),
                ["error"] = new JsonObject
                {
                    ["code"] = -32000,
                    ["message"] = "Not Acceptable: Client must accept both application/json and text/event-stream",
                    ["data"] = new JsonObject
                    {
                        ["contractCode"] = FormatErrorCode(40001),
                        ["retryable"] = false,
                    },
                },
            };
            await ctx.Response.WriteAsync(notAcceptable.ToJsonString(JsonOpts));
            return;
        }

        // 1. HMAC verification
        if (!string.IsNullOrWhiteSpace(_options.HmacKeyId) &&
            !string.IsNullOrWhiteSpace(_options.HmacSecret) &&
            !IsLoopbackBypassed(ctx))
        {
            var (ok, errCode, errMsg) = ValidateHmac(ctx.Request.Method, ctx.Request.Path.Value ?? "/mcp", rawBytes, authHeader);
            if (!ok)
            {
                await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status401Unauthorized, idNode, -32001, errMsg, errCode, retryable: false);
                return;
            }
        }

        // 2. X-Shop-Credential parsing
        ShopCredentialInfo? shopCred = null;
        if (!string.IsNullOrWhiteSpace(shopCredHeader))
        {
            shopCred = TryParseShopCredential(shopCredHeader);
            if (shopCred is null || string.IsNullOrWhiteSpace(shopCred.AppId))
            {
                await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32602, "Invalid X-Shop-Credential header", 40001, retryable: false);
                return;
            }
        }
        else if (_options.RequireShopCredential && rpcMethod == "tools/call")
        {
            await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32602, "Missing X-Shop-Credential header", 43011, retryable: false);
            return;
        }

        if (rpcObj is null || string.IsNullOrWhiteSpace(rpcMethod))
        {
            await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32700, "Invalid JSON-RPC request", 40001, retryable: false);
            return;
        }

        // 3. Notifications
        if (rpcMethod == "notifications/initialized")
        {
            ctx.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        // 4. Initialize
        if (rpcMethod == "initialize")
        {
            var newSessionId = Guid.NewGuid().ToString("N");
            _sessions[newSessionId] = DateTimeOffset.UtcNow;
            ctx.Response.Headers["Mcp-Session-Id"] = newSessionId;
            ctx.Response.Headers["MCP-Protocol-Version"] = McpJsonRpcProbe.DefaultProtocolVersion;

            var initResult = new JsonObject
            {
                ["protocolVersion"] = McpJsonRpcProbe.DefaultProtocolVersion,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = false },
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = _options.ServerName,
                    ["version"] = _options.ServerVersion,
                },
            };

            await WriteJsonRpcResultAsync(ctx, idNode, initResult);
            return;
        }

        // 5. Session enforcement
        if (_options.RequireSessionId &&
            (string.IsNullOrWhiteSpace(sessionHeader) || !_sessions.ContainsKey(sessionHeader)))
        {
            await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32002, "Missing or invalid Mcp-Session-Id", 40001, retryable: false);
            return;
        }

        if (_options.ValidateProtocolVersion)
        {
            var protoHeader = ctx.Request.Headers["MCP-Protocol-Version"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(protoHeader) &&
                !string.Equals(protoHeader, McpJsonRpcProbe.DefaultProtocolVersion, StringComparison.Ordinal))
            {
                await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32602, $"Unsupported MCP-Protocol-Version: {protoHeader}", 40001, retryable: false);
                return;
            }
        }

        if (rpcMethod == "ping")
        {
            await WriteJsonRpcResultAsync(ctx, idNode, new JsonObject());
            return;
        }

        if (rpcMethod == "tools/list")
        {
            var includeGenericHeader = ctx.Request.Headers["x-mcp-include-generic"].FirstOrDefault();
            var includeGeneric = string.Equals(includeGenericHeader, "1", StringComparison.Ordinal) ||
                                 string.Equals(includeGenericHeader, "true", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(includeGenericHeader, "yes", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(ctx.Request.Query["includeGeneric"].FirstOrDefault(), "1", StringComparison.Ordinal);

            var toolsArray = new JsonArray();
            foreach (var tool in _tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
            {
                if (!includeGeneric && string.Equals(tool.Tier, "generic", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                JsonObject schemaObj;
                if (tool.InputSchema is not null)
                {
                    schemaObj = (JsonObject)tool.InputSchema.DeepClone();
                    schemaObj["x-risk"] = tool.XRisk;
                }
                else
                {
                    schemaObj = new JsonObject
                    {
                        ["type"] = "object",
                        ["x-risk"] = tool.XRisk,
                        ["properties"] = new JsonObject(),
                    };
                }

                toolsArray.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["x-risk"] = tool.XRisk,
                    ["inputSchema"] = schemaObj,
                    ["_meta"] = new JsonObject
                    {
                        ["x-risk"] = tool.XRisk,
                        ["tier"] = tool.Tier,
                    },
                });
            }

            await WriteJsonRpcResultAsync(ctx, idNode, new JsonObject { ["tools"] = toolsArray });
            return;
        }

        if (rpcMethod == "tools/call")
        {
            if (rpcObj["params"] is not JsonObject paramsObj)
            {
                await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32602, "Invalid params: params must be an object", 40001, retryable: false);
                return;
            }

            if (paramsObj["name"] is not JsonValue nameVal ||
                nameVal.GetValueKind() != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(nameVal.GetValue<string>()))
            {
                await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32602, "Invalid params: name must be a non-empty string", 40001, retryable: false);
                return;
            }

            var toolName = nameVal.GetValue<string>();
            JsonObject args;
            if (paramsObj.TryGetPropertyValue("arguments", out var argsNode))
            {
                if (argsNode is not JsonObject argsObj)
                {
                    await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status400BadRequest, idNode, -32602, "Invalid params: arguments must be an object", 40001, retryable: false);
                    return;
                }
                args = argsObj;
            }
            else
            {
                args = new JsonObject();
            }

            if (!_tools.TryGetValue(toolName, out var tool))
            {
                await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status404NotFound, idNode, -32601, $"Unknown tool: {toolName}", 40001, retryable: false);
                return;
            }

            var traceId = $"tr_{Guid.NewGuid():N}"[..16];
            JsonObject envelope;
            var isError = false;

            try
            {
                var data = await tool.Handler(args, shopCred);
                var replayed = false;
                if (data.TryGetPropertyValue("__replayed", out var repNode) &&
                    repNode is JsonValue repVal &&
                    repVal.TryGetValue<bool>(out var repBool))
                {
                    replayed = repBool;
                    data.Remove("__replayed");
                }

                envelope = new JsonObject
                {
                    ["success"] = true,
                    ["data"] = data,
                    ["usage"] = new JsonObject
                    {
                        ["unit"] = "call",
                        ["quantity"] = 1,
                        ["costCents"] = 0,
                    },
                    ["error"] = null,
                    ["server"] = new JsonObject
                    {
                        ["name"] = _options.ServerName,
                        ["version"] = _options.ServerVersion,
                        ["toolVersion"] = "1.0.0",
                        ["elapsedMs"] = 1,
                    },
                    ["traceId"] = traceId,
                    ["replayed"] = replayed,
                };
            }
            catch (MockContractToolException ex)
            {
                isError = true;
                envelope = new JsonObject
                {
                    ["success"] = false,
                    ["data"] = null,
                    ["usage"] = new JsonObject
                    {
                        ["unit"] = "call",
                        ["quantity"] = 1,
                        ["costCents"] = 0,
                    },
                    ["error"] = new JsonObject
                    {
                        ["code"] = FormatErrorCode(ex.ContractCode),
                        ["message"] = ex.Message,
                        ["retryable"] = ex.Retryable,
                    },
                    ["server"] = new JsonObject
                    {
                        ["name"] = _options.ServerName,
                        ["version"] = _options.ServerVersion,
                        ["toolVersion"] = "1.0.0",
                        ["elapsedMs"] = 1,
                    },
                    ["traceId"] = traceId,
                    ["replayed"] = false,
                };
            }

            var envelopeText = envelope.ToJsonString(JsonOpts);
            var callResult = new JsonObject
            {
                ["isError"] = isError,
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = envelopeText,
                    },
                },
                ["structuredContent"] = envelope.DeepClone(),
            };

            await WriteJsonRpcResultAsync(ctx, idNode, callResult);
            return;
        }

        await WriteJsonRpcErrorAsync(ctx, StatusCodes.Status404NotFound, idNode, -32601, $"Method not found: {rpcMethod}", 40001, retryable: false);
    }

    private bool IsLoopbackBypassed(HttpContext ctx)
    {
        if (!_options.LoopbackBypass)
        {
            return false;
        }

        var ip = ctx.Connection.RemoteIpAddress;
        return ip is not null && IPAddress.IsLoopback(ip);
    }

    private (bool Ok, int ContractCode, string Message) ValidateHmac(
        string method,
        string path,
        byte[] rawBody,
        string? authHeader)
    {
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("MCP-HMAC ", StringComparison.OrdinalIgnoreCase))
        {
            return (false, 41001, "Missing MCP-HMAC authorization header");
        }

        var parts = authHeader["MCP-HMAC ".Length..]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                map[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }
        }

        if (!map.TryGetValue("keyId", out var keyId) ||
            !map.TryGetValue("ts", out var tsRaw) ||
            !map.TryGetValue("nonce", out var nonce) ||
            !map.TryGetValue("sig", out var sig))
        {
            return (false, 41002, "Malformed MCP-HMAC parameters");
        }

        if (!string.Equals(keyId, _options.HmacKeyId, StringComparison.Ordinal))
        {
            return (false, 41003, "Unknown HMAC keyId");
        }

        if (!long.TryParse(tsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts))
        {
            return (false, 41002, "Invalid ts");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - ts) > _options.ClockSkewToleranceSeconds)
        {
            return (false, 41004, "Timestamp outside tolerance window");
        }

        var expectedHeader = McpJsonRpcProbe.BuildHmacAuthorizationHeader(
            method,
            path,
            rawBody,
            keyId,
            _options.HmacSecret!,
            ts,
            nonce);
        var expectedSig = expectedHeader.Split("sig=", 2)[1];

        var actualBytes = Encoding.UTF8.GetBytes(sig);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedSig);
        if (actualBytes.Length != expectedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes))
        {
            return (false, 41001, "HMAC signature mismatch");
        }

        if (!_seenNonces.TryAdd($"{keyId}:{nonce}", now))
        {
            return (false, 41009, "Nonce replay detected");
        }

        return (true, 0, string.Empty);
    }

    private JsonValue FormatErrorCode(int code) =>
        _options.UseStringErrorCodes
            ? JsonValue.Create(code.ToString(CultureInfo.InvariantCulture))
            : JsonValue.Create(code);

    private static ShopCredentialInfo? TryParseShopCredential(string rawHeader)
    {
        try
        {
            string jsonText;
            var trimmed = rawHeader.Trim();
            if (trimmed.StartsWith('{'))
            {
                jsonText = trimmed;
            }
            else
            {
                var padded = trimmed.Replace('-', '+').Replace('_', '/');
                switch (padded.Length % 4)
                {
                    case 2: padded += "=="; break;
                    case 3: padded += "="; break;
                }
                var bytes = Convert.FromBase64String(padded);
                jsonText = Encoding.UTF8.GetString(bytes);
            }

            var obj = JsonNode.Parse(jsonText) as JsonObject;
            if (obj is null)
            {
                return null;
            }

            var appId = obj["appId"]?.GetValue<string>() ?? string.Empty;
            var appSecret = obj["appSecret"]?.GetValue<string>();
            var shopId = obj["shopId"]?.GetValue<string>();
            return new ShopCredentialInfo(appId, appSecret, shopId);
        }
        catch
        {
            return null;
        }
    }

    private async Task WriteJsonRpcResultAsync(HttpContext ctx, JsonNode? idNode, JsonObject result)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode ?? JsonValue.Create(1),
            ["result"] = result,
        };

        await WriteRpcPayloadAsync(ctx, StatusCodes.Status200OK, payload);
    }

    private async Task WriteJsonRpcErrorAsync(
        HttpContext ctx,
        int httpStatus,
        JsonNode? idNode,
        int rpcCode,
        string message,
        int contractCode,
        bool retryable)
    {
        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNode ?? JsonValue.Create(1),
            ["error"] = new JsonObject
            {
                ["code"] = rpcCode,
                ["message"] = message,
                ["data"] = new JsonObject
                {
                    ["contractCode"] = FormatErrorCode(contractCode),
                    ["retryable"] = retryable,
                },
            },
        };

        await WriteRpcPayloadAsync(ctx, httpStatus, payload);
    }

    private async Task WriteRpcPayloadAsync(HttpContext ctx, int httpStatus, JsonObject payload)
    {
        var json = payload.ToJsonString(JsonOpts);
        ctx.Response.StatusCode = httpStatus;

        if (_options.EmitSseResponse)
        {
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            await ctx.Response.WriteAsync($"event: message\ndata: {json}\n\n");
        }
        else
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(json);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public sealed class MockContractToolException : Exception
{
    public MockContractToolException(int contractCode, string message, bool retryable = false)
        : base(message)
    {
        ContractCode = contractCode;
        Retryable = retryable;
    }

    public int ContractCode { get; }
    public bool Retryable { get; }
}
