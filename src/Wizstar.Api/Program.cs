using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Wizstar.Agents.Audit;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Api.Middleware;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Pipelines;
using Wizstar.Api.Services;
using Wizstar.Api.Skills;
using Wizstar.Contracts;
using Wizstar.Data;
using Wizstar.Data.Llm;
using Wizstar.Data.Settings;
using SqlSugar;
using Wizstar.Mcp;

var builder = WebApplication.CreateBuilder(args);

// ── JSON：camelCase + 中文不转 \uXXXX（与信封层同一口径）──────────────────────
builder.Services.AddControllers().AddJsonOptions(options =>
{
    options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
    options.JsonSerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
});

// 框架级模型绑定失败也走统一错误信封
builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory = context =>
    {
        var fields = context.ModelState
            .Where(entry => entry.Value?.Errors.Count > 0)
            .Select(entry => entry.Key)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct()
            .ToArray();

        var message = fields.Length == 0
            ? "请求参数不合法"
            : $"请求参数不合法: {string.Join(", ", fields)}";

        return new BadRequestObjectResult(
            new ApiEnvelope<object>(false, null,
                new ApiError(ErrorCodes.ValidationError, message, context.HttpContext.TraceIdentifier),
                context.HttpContext.TraceIdentifier))
        {
            ContentTypes = { "application/json; charset=utf-8" }
        };
    };
});

// ── CORS：Electron file://（Origin: null）可直连；本期无鉴权，不启用 Credentials ──
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

// ── HttpClient 命名通道 ──────────────────────────────────────────────────────
// llm：OpenAI 兼容模型端点；mcp：MCP JSON-RPC 调用。
// 本地回环服务不得走系统代理（实测：HTTP_PROXY 会把 127.0.0.1 的 POST /mcp 串成
// 绝对地址转发，Node 端 req.url 失配返回 404）。挂 LoopbackBypassProxy 强制直连回环。
builder.Services.AddHttpClient("llm")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        Proxy = new LoopbackBypassProxy(HttpClient.DefaultProxy),
        UseProxy = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });
builder.Services.AddHttpClient("mcp", client =>
    {
        // 多商品比价 / 罗盘 Top200 / Flow 生图可能超过默认 100s，放宽到 180s（由下游 toolTimeoutMs 与取消令牌兜底）
        client.Timeout = TimeSpan.FromMinutes(3);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = true,
        Proxy = new LoopbackBypassProxy(HttpClient.DefaultProxy)
    });
// internal：Agent 层复合工具调用本进程内部 API（两表查重 / 候选池入库），同样直连回环
builder.Services.AddHttpClient("internal")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = true,
        Proxy = new LoopbackBypassProxy(HttpClient.DefaultProxy)
    });

// ── MAF 内核 ────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<AgentCatalog>(sp => new AgentCatalog(
    Path.Combine(builder.Environment.ContentRootPath, "config/agents.yaml"),
    sp.GetRequiredService<ILogger<AgentCatalog>>()));
builder.Services.AddSingleton<AgentStore>();
builder.Services.AddSingleton<PluginCatalogService>();
builder.Services.AddSingleton<ExpertArchitectService>();
// Agent 级 MCP 工具切片：管理界面保存的精确勾选，覆盖 agents.yaml 中该服务的默认授权
builder.Services.AddSingleton(sp => new AgentMcpPolicyStore(
    Path.Combine(builder.Environment.ContentRootPath, "config/agent-mcp-policies.json"),
    sp.GetRequiredService<ILogger<AgentMcpPolicyStore>>()));
// 会话与上下文：会话历史落 MySQL（按 Agent 独立），长期记忆/知识库按字符上限注入
builder.Services.AddSingleton<IConversationStore, DbConversationStore>();
builder.Services.AddSingleton<IAgentContextProvider, DbAgentContextProvider>();
builder.Services.AddSingleton<AgentMemoryService>();
builder.Services.AddSingleton<WorkingMemoryStore>();
builder.Services.AddSingleton<ChatClientProvider>();
builder.Services.AddSingleton<AgentRunner>();
// 群聊会诊：复用 wiz_agent_session（AgentKey=__group__），参会人/标题落 participants_json/title
builder.Services.AddSingleton<GroupChatService>();

// ── 工具总线：超长结果暂存区 + 内置演示工具 + 指挥官委派 + 实时类目搜索 + MCP 工具桥接 ──
builder.Services.AddSingleton(sp => new ResultSpillStore(
    builder.Configuration["ToolSpill:Path"] ?? builder.Configuration["SpillStore:Path"] ?? "data/tool_spill.db",
    TimeSpan.FromSeconds(builder.Configuration.GetValue("ToolSpill:TtlSeconds",
        builder.Configuration.GetValue("SpillStore:TtlSeconds", 1800))),
    logger: sp.GetRequiredService<ILogger<ResultSpillStore>>()));
builder.Services.AddSingleton<BuiltinToolsProvider>();
builder.Services.AddSingleton<McpToolProvider>();
// 抖店罗盘实时类目服务（零长存储）：供 Agent 模糊查类目与工作流同步共用
builder.Services.AddSingleton(sp => new Wizstar.Api.Tools.CompassCategoryService(
    sp.GetRequiredService<McpToolProvider>(),
    sp.GetRequiredService<ILogger<Wizstar.Api.Tools.CompassCategoryService>>()));
builder.Services.AddSingleton<Wizstar.Api.Tools.CompassCategorySearchTool>();
// 指挥官跨 Agent 委派工具：通过 Func<AgentRunner> 延时解析避免 ToolRegistry <-> AgentRunner 循环依赖
builder.Services.AddSingleton(sp => new AgentDelegationToolProvider(
    sp.GetRequiredService<AgentCatalog>(),
    () => sp.GetRequiredService<AgentRunner>(),
    sp.GetRequiredService<ILogger<AgentDelegationToolProvider>>()));
// 九榜复合工具：Agent 层做合并去重 + 两表标题查重 + 候选池入库；与 MCP 原始工具并存，
// 由 agents.yaml 的 allowedTools 决定哪些 Agent 可见。
builder.Services.AddSingleton<Wizstar.Api.Tools.CompassNineRankTool>();
// M1.2 数据面复合工具：候选池查询 & 批量 1688 寻源核算
builder.Services.AddSingleton<Wizstar.Api.Tools.CandidatePoolToolProvider>();
builder.Services.AddSingleton(sp => new BatchSourcingService(
    sp.GetRequiredService<ISqlSugarClient>(),
    sp.GetRequiredService<McpToolProvider>(),
    sp.GetRequiredService<ILogger<BatchSourcingService>>()));
builder.Services.AddSingleton<Wizstar.Api.Tools.SourcingToolProvider>();
// M1.3 Map-Reduce 批量 AI 初审服务与工具
builder.Services.AddSingleton(sp => new BatchAiReviewService(
    sp.GetRequiredService<ISqlSugarClient>(),
    sp.GetRequiredService<ChatClientProvider>(),
    sp.GetRequiredService<ILogger<BatchAiReviewService>>()));
builder.Services.AddSingleton<Wizstar.Api.Tools.ReviewToolProvider>();
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<BuiltinToolsProvider>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<AgentDelegationToolProvider>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<Wizstar.Api.Tools.CompassCategorySearchTool>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<McpToolProvider>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<Wizstar.Api.Tools.CompassNineRankTool>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<Wizstar.Api.Tools.CandidatePoolToolProvider>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<Wizstar.Api.Tools.SourcingToolProvider>());
builder.Services.AddSingleton<IToolProvider>(sp => sp.GetRequiredService<Wizstar.Api.Tools.ReviewToolProvider>());
builder.Services.AddSingleton<ToolRegistry>();
builder.Services.AddSingleton<ToolInvoker>();

// ── 治理与账本 ──────────────────────────────────────────────────────────────
builder.Services.AddSingleton<IApprovalStore, InMemoryApprovalStore>();
// 统一审计轨迹：AgentRunner 工具调用 + 流水线动作落 MySQL，供轨迹日志界面查询
builder.Services.AddSingleton<IAuditTrail, DbAuditTrail>();
builder.Services.AddSingleton(sp => new OperationLedger(
    builder.Configuration["Ledger:Path"] ?? "data/ledger.db",
    sp.GetRequiredService<ILogger<OperationLedger>>()));

// ── MCP 即插即用 ────────────────────────────────────────────────────────────
builder.Services.AddSingleton<StoreCredentialResolver>(sp => new StoreCredentialResolver(
    sp.GetRequiredService<ISqlSugarClient>(),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<StoreCredentialResolver>>(),
    builder.Environment.ContentRootPath));
builder.Services.AddSingleton<IMcpCredentialProvider>(sp => sp.GetRequiredService<StoreCredentialResolver>());
builder.Services.AddSingleton<McpClientPool>();
builder.Services.AddSingleton<McpExecutionGate>();
builder.Services.AddSingleton<McpCatalog>();
builder.Services.AddSingleton<McpReconciler>();
builder.Services.AddHostedService<McpHealthMonitor>();

// ── M3.2 内容制作工坊与多平台上架服务 ────────────────────────────────────────
builder.Services.AddSingleton<StudioService>(sp => new StudioService(
    sp.GetRequiredService<ISqlSugarClient>(),
    sp.GetRequiredService<McpCatalog>(),
    sp.GetRequiredService<McpReconciler>(),
    sp.GetRequiredService<McpToolProvider>(),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<StudioService>>(),
    builder.Environment.ContentRootPath));
builder.Services.AddSingleton<ListingService>();

// ── 持久层：SqlSugar + 本地 MySQL（Wizstar 库，CodeFirst）────────────────────
var mySqlConnectionString = builder.Configuration["Database:MySql"] ?? string.Empty;
if (string.IsNullOrWhiteSpace(mySqlConnectionString))
{
    throw new InvalidOperationException("缺少 Database:MySql 连接串配置（appsettings.json）");
}
// SqlSugarClient 单例在并发请求下会复用同一 MySqlConnection；改用 SqlSugarScope 隔离连接。
builder.Services.AddSingleton<ISqlSugarClient>(_ => DbInitializer.CreateScopeClient(mySqlConnectionString));

// ── 平台级运行时配置（sys_risk_policy KV）：风控等级策略 + 环境开关 ──────────────
builder.Services.AddSingleton(sp => new RuntimeSettingsStore(
    sp.GetRequiredService<ISqlSugarClient>(),
    msg => sp.GetRequiredService<ILogger<RuntimeSettingsStore>>().LogWarning("{Message}", msg)));
builder.Services.AddSingleton<IRiskPolicyProvider, DbRiskPolicyProvider>();

// ── 登录鉴权：sys_user 表 + 无状态令牌 ────────────────────────────────────────
// 默认管理员 admin / admin123 首次启动自动种子到 sys_user（已存在则不覆盖密码）；
// 令牌秘钥取 Auth:Secret，留空时按本机机器名/用户名派生稳定密钥（不落仓库）。
builder.Services.AddSingleton<IUserStore, SqlUserStore>();
builder.Services.AddSingleton(_ => new AuthTokenService(
    builder.Configuration["Auth:Secret"],
    builder.Configuration.GetValue("Auth:TokenHours", 12)));
builder.Services.AddSingleton<AuthService>();

// ── 声明式工作流管道（pipelines/*.yaml）──────────────────────────────────────
// 配方目录默认取仓库根 pipelines/（ContentRoot = src/Wizstar.Api，故为 ../../pipelines），
// 可用 Pipelines:ConfigPath 覆盖；来源→配方的映射完全由 YAML 的 trigger_source 声明。
builder.Services.AddSingleton(sp =>
{
    var configured = builder.Configuration["Pipelines:ConfigPath"] ?? "../../pipelines";
    var directory = Path.IsPathRooted(configured)
        ? configured
        : Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, configured));
    return new PipelineCatalog(directory, sp.GetRequiredService<ILogger<PipelineCatalog>>());
});
builder.Services.AddSingleton<IPipelineProjectStore, SqlPipelineProjectStore>();
builder.Services.AddSingleton<PipelineStore>();
builder.Services.AddSingleton<PipelineRunControl>();
builder.Services.AddSingleton<PipelineTaskQueue>();
builder.Services.AddSingleton<IAgentStageExecutor, AgentPipelineStageExecutor>();
builder.Services.AddSingleton<PipelineOrchestrator>();
builder.Services.AddHostedService<PipelineTaskQueueWorker>();

// ── Skill SOP：skills/*.yaml 声明式目录，保存后热加载并立即影响下一次 Agent 运行 ──
builder.Services.AddSingleton(sp =>
{
    var configured = builder.Configuration["Skills:ConfigPath"] ?? "../../skills";
    var directory = Path.IsPathRooted(configured)
        ? configured
        : Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, configured));
    return new SkillCatalog(directory, sp.GetRequiredService<ILogger<SkillCatalog>>());
});
builder.Services.AddSingleton<SkillStore>();

// ── LLM 动态配置：系统设置页写入 → 运行时热切 live/offline ──────────────────────
// 主密钥留空时由 ApiKeyProtector 派生本机开发值；生产环境用 WIZSTAR_MASTER_KEY 注入。
builder.Services.AddSingleton(_ => new LlmRuntimeDefaults(
    builder.Configuration.GetValue("LLM:Temperature", 0.7),
    builder.Configuration.GetValue("LLM:MaxOutputTokens", 2048),
    builder.Configuration.GetValue("LLM:TimeoutSeconds", 120),
    builder.Configuration.GetValue("LLM:MaxResultChars", 16000)));
builder.Services.AddSingleton(sp => new LlmConfigStore(
    sp.GetRequiredService<ISqlSugarClient>(),
    builder.Configuration["Security:MasterKey"],
    sp.GetRequiredService<LlmRuntimeDefaults>(),
    msg => sp.GetRequiredService<ILogger<LlmConfigStore>>().LogWarning("{Message}", msg)));
builder.Services.AddSingleton<ILlmRuntimeSettingsProvider>(sp => sp.GetRequiredService<LlmConfigStore>());

var app = builder.Build();

// 顺序：CORS 最外层（错误响应也带 CORS 头）→ 异常统一 → 登录态校验 → 端点
app.UseCors();
app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseMiddleware<AuthMiddleware>();

app.MapAuthEndpoints();
app.MapUserEndpoints();
app.MapAgentEndpoints();
app.MapAgentMemoryEndpoints();
app.MapGroupChatEndpoints();
app.MapCommanderEndpoints();
app.MapApprovalEndpoints();
app.MapMcpEndpoints();
app.MapPipelineEndpoints();
app.MapSkillEndpoints();
app.MapAuditEndpoints();
app.MapOperationsEndpoints();
app.MapUiEndpoints();
app.MapLlmEndpoints();
app.MapBusinessEndpoints();
app.MapStoreEndpoints();
app.MapStudioEndpoints();
app.MapListingEndpoints();
app.MapSelectionCandidateEndpoints();
app.MapSourcingWorkbenchEndpoints();
app.MapSettingsEndpoints();

// ── 健康检查（含账本自检；失败 503，不阻塞其余端点）────────────────────────────
app.MapGet("/api/health", async (OperationLedger ledger, ChatClientProvider chat, AgentCatalog catalog, McpCatalog mcp, CancellationToken ct) =>
{
    string ledgerStatus;
    try
    {
        await ledger.ListSinceAsync(DateTimeOffset.UtcNow.AddMinutes(-1), 1, ct).ConfigureAwait(false);
        ledgerStatus = "ok";
    }
    catch (Exception)
    {
        ledgerStatus = "unavailable";
    }

    var snapshots = mcp.ListSnapshots();
    var data = new
    {
        status = ledgerStatus == "ok" ? "ok" : "degraded",
        version = "0.1.0",
        chatMode = chat.Mode,
        chatOfflineReason = chat.OfflineReason,
        agents = catalog.GetAll().Count(p => p.Enabled),
        ledger = ledgerStatus,
        mcp = new
        {
            connected = snapshots.Count(s => s.State == McpServiceState.Connected),
            offline = snapshots.Count(s => s.State == McpServiceState.Offline),
            error = snapshots.Count(s => s.State == McpServiceState.Error),
            disabled = snapshots.Count(s => s.State == McpServiceState.Disabled)
        }
    };

    return ledgerStatus == "ok"
        ? Results.Ok(ApiEnvelope<object>.Ok(data, "health"))
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

// ── 启动自检与首轮流水线：名册 → 账本 → MCP 对账（只补缺，失败不阻塞启动）────────
var logger = app.Logger;

var catalogInstance = app.Services.GetRequiredService<AgentCatalog>();
logger.LogInformation("Agent 名册就绪: {Count} 个 Agent ({Names})",
    catalogInstance.GetAll().Count,
    string.Join(", ", catalogInstance.GetAll().Select(p => p.Key)));

if (builder.Configuration.GetValue("Database:AutoCreateTables", true))
{
    try
    {
        DbInitializer.Initialize(mySqlConnectionString, msg => logger.LogInformation("{Message}", msg));
        logger.LogInformation("MySQL 就绪: Wizstar 库（SqlSugar CodeFirst）");
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "MySQL 初始化失败（连接串或服务状态问题），持久化能力降级");
    }

    // 默认微信店铺种子（tools/apikey.txt -> 简居良品店，幂等补齐且不覆盖用户修改）。
    try
    {
        app.Services.GetRequiredService<StoreCredentialResolver>().EnsureSeedFromFile();
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "默认店铺种子初始化失败，请检查 store_instance 表结构");
    }

    // 默认管理员种子：admin / admin123（仅补缺，不覆盖已有密码）。
    // 单独兜底：种子失败不影响其余启动流程，但登录会不可用，日志需明确。
    try
    {
        app.Services.GetRequiredService<AuthService>().EnsureSeed();
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "默认管理员种子失败（登录可能不可用），请检查 sys_user 表结构");
    }
}

// 种子逐项补缺：内置 DeepSeek + 两条模型定义 + 6 个 Agent 分派。
// 单独兜底：配置库异常不影响后续账本 / MCP 启动，ChatClientProvider 会自动回退 offline。
try
{
    app.Services.GetRequiredService<LlmConfigStore>().EnsureSeed();
    logger.LogInformation("LLM 配置种子就绪: 内置供应商 / 支持模型 / Agent 分派");
}
catch (Exception ex)
{
    logger.LogWarning(ex, "LLM 配置种子初始化失败，动态模型配置暂不可用");
}

try
{
    await app.Services.GetRequiredService<OperationLedger>()
        .ListSinceAsync(DateTimeOffset.UtcNow, 1).ConfigureAwait(false);
    logger.LogInformation("幂等账本就绪: SQLite WAL");
}
catch (Exception ex)
{
    logger.LogWarning(ex, "幂等账本初始化失败，写操作将不可用");
}

try
{
    // 「启动自动握手 MCP 服务」开关：关闭时只登记清单不建连（系统设置页可改，重启生效）
    var runtimeSettings = app.Services.GetRequiredService<RuntimeSettingsStore>();
    var autoHandshake = runtimeSettings.GetFlag(RuntimeSettingsStore.ToggleKey("auto-handshake"), true);

    var summary = await app.Services.GetRequiredService<McpReconciler>()
        .ReconcileAsync(app.Lifetime.ApplicationStopping, autoHandshake).ConfigureAwait(false);
    logger.LogInformation("MCP 对账完成: 新增={Added} 刷新={Refreshed} 移除={Removed} 失败={Failed} 自动握手={AutoHandshake}",
        summary.Added, summary.Refreshed, summary.Removed, summary.Failed, autoHandshake);
}
catch (Exception ex)
{
    logger.LogWarning(ex, "MCP 启动对账失败（健康心跳会在下个周期重试）");
}

app.Run();

/// <summary>供集成测试 / 宿主引用。</summary>
public partial class Program;
