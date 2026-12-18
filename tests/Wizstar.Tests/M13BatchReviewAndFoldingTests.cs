using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SqlSugar;
using Wizstar.Agents.Audit;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Api.Endpoints;
using Wizstar.Api.Services;
using Wizstar.Api.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Entities.Business;

namespace Wizstar.Tests;

public class M13BatchReviewAndFoldingTests : IDisposable
{
    private static readonly string[] SampleSellingPoints2 = ["透气亲肤", "耐洗不褪色"];
    private static readonly string[] SampleSellingPoints1 = ["加厚保暖"];
    private static readonly string[] SampleSellingPoints3 = ["食品级滤材", "静音循环", "多型号通用"];

    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { }
            }
        }
        GC.SuppressFinalize(this);
    }

    private SqlSugarScope CreateTempSqliteDb()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-m13-{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbPath);

        var db = new SqlSugarScope(new ConnectionConfig
        {
            ConnectionString = $"DataSource={dbPath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (prop, col) =>
                {
                    if (col.IsPrimarykey && col.IsIdentity && prop.PropertyType == typeof(long))
                    {
                        col.DataType = "INTEGER";
                    }
                }
            }
        });

        db.CodeFirst.InitTables(
            typeof(SelectionCandidate),
            typeof(CandidateSupplierQuote),
            typeof(CandidateMarketPrice),
            typeof(SkuProject));

        return db;
    }

    private static SelectionCandidate MakeCandidate(
        string taskId,
        string productId,
        string title,
        int bestRank = 1,
        string? aiReviewStatus = null)
    {
        var now = DateTime.Now;
        return new SelectionCandidate
        {
            TaskId = taskId,
            SourceServer = "mcp-douyin-compass",
            ProductId = productId,
            Title = title,
            TitleNorm = TitleNormalizer.Normalize(title),
            PriceMinCents = 3000,
            PriceSuggestedCents = 4900,
            PriceMaxCents = 5900,
            RankTypes = "rank_total",
            BestRank = bestRank,
            HitCount = 1,
            MetricsJson = "{}",
            PayAmountCents = 100000,
            Clicks = 1000,
            Orders = 120,
            PayRate = 0.12,
            Status = "pending",
            AiReviewStatus = aiReviewStatus,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static long InsertCandidate(SqlSugarScope db, SelectionCandidate candidate)
    {
        candidate.Id = db.Insertable(candidate).ExecuteReturnBigIdentity();
        return candidate.Id;
    }

    /* ------------------------------------------------------------------ */
    /* F6: SelectionCandidate AI Fields, CandidatePool & Endpoints        */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task SelectionCandidate_AiReviewFields_PersistAndFilterInPoolAndListEndpoint()
    {
        using var db = CreateTempSqliteDb();
        var idNull = InsertCandidate(db, MakeCandidate("T-AI", "P-1", "纯棉宠物背心", bestRank: 1, aiReviewStatus: null));
        var idPassed = InsertCandidate(db, new SelectionCandidate
        {
            TaskId = "T-AI",
            SourceServer = "mcp-douyin-compass",
            ProductId = "P-2",
            Title = "加厚防风狗狗冲锋衣",
            TitleNorm = TitleNormalizer.Normalize("加厚防风狗狗冲锋衣"),
            PriceMinCents = 4000,
            PriceSuggestedCents = 6900,
            PriceMaxCents = 7900,
            RankTypes = "rank_card",
            BestRank = 2,
            HitCount = 2,
            MetricsJson = "{}",
            Status = "pending",
            AiReviewStatus = "passed",
            InfringeRiskLevel = "none",
            InfringeReason = "无品牌词侵权",
            SellingPointsJson = """["防水透气","反光夜行"]""",
            AiSummary = "低风险高卖点机会款",
            AiReviewedAt = DateTime.Now,
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
        });
        var idFlagged = InsertCandidate(db, MakeCandidate("T-AI", "P-3", "疑似联名款猫咪卫衣", bestRank: 3, aiReviewStatus: "flagged"));

        // 1) CandidatePoolToolProvider 按 aiReviewStatus 过滤
        var pool = new CandidatePoolToolProvider(db, LoggerFactoryHolder.Create<CandidatePoolToolProvider>());
        using var argsPassed = JsonDocument.Parse("""{"taskId":"T-AI","aiReviewStatus":"passed","format":"json"}""");
        var envPassed = await pool.RunAsync(argsPassed.RootElement, CancellationToken.None);
        Assert.True(envPassed.Success);
        Assert.True(envPassed.Data!.Value.GetProperty("summary").GetProperty("aiReviewStatusSupported").GetBoolean());
        Assert.Equal(1, envPassed.Data!.Value.GetProperty("totalMatched").GetInt32());
        Assert.Equal(idPassed, envPassed.Data!.Value.GetProperty("items")[0].GetProperty("id").GetInt64());

        using var argsPending = JsonDocument.Parse("""{"taskId":"T-AI","aiReviewStatus":"pending","format":"json"}""");
        var envPending = await pool.RunAsync(argsPending.RootElement, CancellationToken.None);
        Assert.True(envPending.Success);
        Assert.Equal(1, envPending.Data!.Value.GetProperty("totalMatched").GetInt32());
        Assert.Equal(idNull, envPending.Data!.Value.GetProperty("items")[0].GetProperty("id").GetInt64());

        // 2) SelectionCandidateEndpoints.ListAsync 投影 AI 字段并支持 aiReviewStatus 筛选
        var httpAll = new DefaultHttpContext { TraceIdentifier = "tr-list-all" };
        var resAll = await SelectionCandidateEndpoints.ListAsync(db, httpAll, taskId: "T-AI");
        var okAll = Assert.IsAssignableFrom<IValueHttpResult>(resAll);
        var envAll = Assert.IsType<ApiEnvelope<object>>(okAll.Value);
        var jsonAll = JsonSerializer.SerializeToElement(envAll.Data, ToolEnvelope.WireOptions);
        Assert.Equal(3, jsonAll.GetProperty("total").GetInt32());
        var passedRow = jsonAll.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("id").GetInt64() == idPassed);
        Assert.Equal("passed", passedRow.GetProperty("aiReviewStatus").GetString());
        Assert.Equal("none", passedRow.GetProperty("infringeRiskLevel").GetString());
        Assert.Equal("无品牌词侵权", passedRow.GetProperty("infringeReason").GetString());
        Assert.Equal("低风险高卖点机会款", passedRow.GetProperty("aiSummary").GetString());
        Assert.Equal(2, passedRow.GetProperty("sellingPoints").GetArrayLength());

        var httpPending = new DefaultHttpContext { TraceIdentifier = "tr-list-pending" };
        var resPending = await SelectionCandidateEndpoints.ListAsync(db, httpPending, taskId: "T-AI", aiReviewStatus: "pending");
        var jsonPending = JsonSerializer.SerializeToElement(
            Assert.IsType<ApiEnvelope<object>>(Assert.IsAssignableFrom<IValueHttpResult>(resPending).Value).Data,
            ToolEnvelope.WireOptions);
        Assert.Equal(1, jsonPending.GetProperty("total").GetInt32());
        Assert.Equal(idNull, jsonPending.GetProperty("rows")[0].GetProperty("id").GetInt64());

        var httpFlagged = new DefaultHttpContext { TraceIdentifier = "tr-list-flagged" };
        var resFlagged = await SelectionCandidateEndpoints.ListAsync(db, httpFlagged, taskId: "T-AI", aiReviewStatus: "flagged");
        var jsonFlagged = JsonSerializer.SerializeToElement(
            Assert.IsType<ApiEnvelope<object>>(Assert.IsAssignableFrom<IValueHttpResult>(resFlagged).Value).Data,
            ToolEnvelope.WireOptions);
        Assert.Equal(1, jsonFlagged.GetProperty("total").GetInt32());
        Assert.Equal(idFlagged, jsonFlagged.GetProperty("rows")[0].GetProperty("id").GetInt64());
    }

    /* ------------------------------------------------------------------ */
    /* F6: BatchAiReviewService Map-Reduce, Partial Failures & Offline    */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task BatchAiReviewService_MapReduce25Items_Chunks10Parallel_AndPersistsToDb()
    {
        using var db = CreateTempSqliteDb();
        var ids = new List<long>();
        for (var i = 1; i <= 25; i++)
        {
            ids.Add(InsertCandidate(db, MakeCandidate("T-MR", $"PM-{i:D2}", $"宠物四季服饰_{i:D2}", bestRank: i)));
        }
        // 已审核商品在 onlyUnreviewed=true 时应跳过
        var alreadyReviewedId = InsertCandidate(db, MakeCandidate("T-MR", "PM-99", "已审宠物衣", bestRank: 99, aiReviewStatus: "passed"));

        var fakeClient = new FakeBatchReviewChatClient(async batch =>
        {
            await Task.Delay(25);
            var list = batch.Select(item => new
            {
                id = item.Id,
                aiReviewStatus = item.Id % 5 == 0 ? "flagged" : item.Id % 11 == 0 ? "rejected" : "passed",
                infringeRiskLevel = item.Id % 11 == 0 ? "high" : item.Id % 5 == 0 ? "medium" : "none",
                infringeReason = item.Id % 11 == 0 ? "疑似知名品牌商标词" : item.Id % 5 == 0 ? "图案需人工复核" : "未发现明显侵权风险",
                sellingPoints = SampleSellingPoints2,
                aiSummary = $"商品 {item.Id} 完成初审"
            }).ToArray();

            // 测试对 ```json ... ``` 代码块与 { "items": [...] } 包装的兼容解析
            if (batch.Count == 5)
            {
                return "```json\n" + JsonSerializer.Serialize(new { items = list }, ToolEnvelope.WireOptions) + "\n```";
            }
            return JsonSerializer.Serialize(list, ToolEnvelope.WireOptions);
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>(), fakeClient);
        var service = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());

        var result = await service.ExecuteAsync(new BatchAiReviewRequest
        {
            TaskId = "T-MR",
            OnlyUnreviewed = true,
            Limit = 50,
            BatchSize = 10,
            Concurrency = 3,
            Format = "markdown"
        }, "trace-mr-25", CancellationToken.None);

        Assert.False(result.Offline);
        Assert.Equal(25, result.TotalProcessed);
        Assert.Equal(25, result.ReviewedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(3, result.BatchesTotal);
        Assert.Equal(3, result.BatchesSucceeded);
        Assert.Equal(0, result.BatchesFailed);

        // 验证分片为 10, 10, 5 且并发受限于 1..3（实际达到并行）
        Assert.Equal([5, 10, 10], fakeClient.BatchSizes.OrderBy(x => x).ToArray());
        Assert.InRange(fakeClient.MaxConcurrentCalls, 2, 3);

        // 验证数据库持久化 6 个字段（且未改动已审核商品）
        var rows = await db.Queryable<SelectionCandidate>().Where(x => ids.Contains(x.Id)).ToListAsync();
        Assert.Equal(25, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.NotNull(r.AiReviewStatus);
            Assert.NotNull(r.InfringeRiskLevel);
            Assert.NotNull(r.InfringeReason);
            Assert.NotNull(r.SellingPointsJson);
            Assert.NotNull(r.AiSummary);
            Assert.NotNull(r.AiReviewedAt);
        });

        var untouched = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == alreadyReviewedId);
        Assert.Equal("passed", untouched.AiReviewStatus);
        Assert.Null(untouched.AiReviewedAt);

        Assert.Contains("| CandidateId | Title | AiReviewStatus | InfringeRiskLevel | SellingPoints | AiSummary |", result.Table);
    }

    [Fact]
    public async Task BatchAiReviewService_PartialBatchFailure_PersistsSuccessfulBatchesAndReportsFailed()
    {
        using var db = CreateTempSqliteDb();
        var ids = new List<long>();
        for (var i = 1; i <= 15; i++)
        {
            ids.Add(InsertCandidate(db, MakeCandidate("T-PART", $"PP-{i:D2}", $"宠物商品_{i:D2}", bestRank: i)));
        }

        var fakeClient = new FakeBatchReviewChatClient(batch =>
        {
            if (batch.Count == 10)
            {
                throw new InvalidOperationException("上游模型分片超时");
            }

            var ok = batch.Select(item => new
            {
                id = item.Id,
                aiReviewStatus = "passed",
                infringeRiskLevel = "low",
                infringeReason = "低风险",
                sellingPoints = SampleSellingPoints1,
                aiSummary = "通过"
            });
            return Task.FromResult(JsonSerializer.Serialize(ok, ToolEnvelope.WireOptions));
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>());
        var service = new BatchAiReviewService(
            db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>(), chatClientOverride: fakeClient);

        var result = await service.ExecuteAsync(new BatchAiReviewRequest
        {
            TaskId = "T-PART",
            BatchSize = 10,
            Concurrency = 2,
            Format = "tsv"
        }, "trace-partial", CancellationToken.None);

        Assert.Equal(15, result.TotalProcessed);
        Assert.Equal(5, result.ReviewedCount);
        Assert.Equal(5, result.PassedCount);
        Assert.Equal(10, result.FailedCount);
        Assert.Equal(2, result.BatchesTotal);
        Assert.Equal(1, result.BatchesSucceeded);
        Assert.Equal(1, result.BatchesFailed);
        Assert.NotEmpty(result.Errors);
        Assert.Contains("CandidateId\tTitle\tAiReviewStatus\tInfringeRiskLevel\tSellingPoints\tAiSummary", result.Table);

        var dbRows = await db.Queryable<SelectionCandidate>().Where(x => ids.Contains(x.Id)).ToListAsync();
        Assert.Equal(5, dbRows.Count(r => r.AiReviewStatus == "passed"));
        Assert.Equal(10, dbRows.Count(r => r.AiReviewStatus == "failed"));
    }

    [Fact]
    public async Task BatchAiReviewService_OfflineMode_ExplicitlyFailsWithoutFakingPassedReviews()
    {
        using var db = CreateTempSqliteDb();
        var id = InsertCandidate(db, MakeCandidate("T-OFF", "PO-1", "宠物牵引绳"));

        var offlineConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), offlineConfig, LoggerFactoryHolder.Create<ChatClientProvider>());
        Assert.Equal("offline", chatProvider.Mode);

        var service = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());
        var result = await service.ExecuteAsync(new BatchAiReviewRequest { CandidateIds = [id] }, "trace-off", CancellationToken.None);

        Assert.True(result.Offline);
        Assert.False(string.IsNullOrWhiteSpace(result.OfflineReason));
        Assert.Equal(0, result.ReviewedCount);
        Assert.Equal(0, result.PassedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Contains("离线", result.Errors[0].Message);

        // 确认 DB 未伪造 passed 或失败写脏
        var dbRow = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id);
        Assert.Null(dbRow.AiReviewStatus);
        Assert.Null(dbRow.AiReviewedAt);

        // 工具与 HTTP 端点也应显式返回错误信封
        var tool = new ReviewToolProvider(service);
        using var args = JsonDocument.Parse($$"""{"candidateIds":[{{id}}]}""");
        var toolEnv = await tool.RunAsync(args.RootElement, CancellationToken.None);
        Assert.False(toolEnv.Success);
        Assert.Equal(ErrorCodes.BusinessRejected, toolEnv.Error!.Code);

        var http = new DefaultHttpContext { TraceIdentifier = "tr-http-off" };
        var httpRes = await SelectionCandidateEndpoints.BatchAiReviewAsync(
            new BatchAiReviewRequest { CandidateIds = [id] }, service, http, CancellationToken.None);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(httpRes);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status.StatusCode);
    }

    [Fact]
    public async Task ReviewToolProvider_AndHttpEndpoint_ValidateInputs_AndSupportJsonSpill()
    {
        using var db = CreateTempSqliteDb();
        var ids = new List<long>();
        for (var i = 1; i <= 12; i++)
        {
            ids.Add(InsertCandidate(db, MakeCandidate("T-TOOL", $"PT-{i:D2}", $"宠物自动饮水机滤芯加厚套装_{i:D2}_超长标题用于测试溢出", bestRank: i)));
        }

        var fakeClient = new FakeBatchReviewChatClient(batch =>
        {
            var res = batch.Select(item => new
            {
                id = item.Id,
                aiReviewStatus = "passed",
                infringeRiskLevel = "none",
                infringeReason = "无侵权风险",
                sellingPoints = SampleSellingPoints3,
                aiSummary = "适合作为宠物饮水机高复购耗材上架测试"
            });
            return Task.FromResult(JsonSerializer.Serialize(res, ToolEnvelope.WireOptions));
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>(), fakeClient);
        var service = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());
        var tool = new ReviewToolProvider(service);

        Assert.Equal("api", tool.Kind);
        Assert.Equal(RiskLevels.Write, tool.Descriptor.DeclaredRisk);
        Assert.Equal("Api-Review", tool.Descriptor.ServerId);
        Assert.Equal("batch_ai_review", tool.Descriptor.Name);

        // 非法 candidateIds（非正整数 / 字符串）必须显式拒绝对话
        using var badNumArgs = JsonDocument.Parse("""{"candidateIds":[1, 0]}""");
        var badNumEnv = await tool.RunAsync(badNumArgs.RootElement, CancellationToken.None);
        Assert.False(badNumEnv.Success);
        Assert.Equal(ErrorCodes.ValidationError, badNumEnv.Error!.Code);

        using var badStrArgs = JsonDocument.Parse("""{"candidateIds":["bad"]}""");
        var badStrEnv = await tool.RunAsync(badStrArgs.RootElement, CancellationToken.None);
        Assert.False(badStrEnv.Success);
        Assert.Equal(ErrorCodes.ValidationError, badStrEnv.Error!.Code);

        // HTTP 端点成功与 400 校验
        var httpOk = new DefaultHttpContext { TraceIdentifier = "tr-ai-ok" };
        var resOk = await SelectionCandidateEndpoints.BatchAiReviewAsync(
            new BatchAiReviewRequest { CandidateIds = [ids[0], ids[1]], Format = "json" },
            service, httpOk, CancellationToken.None);
        var envOk = Assert.IsType<ApiEnvelope<object>>(Assert.IsAssignableFrom<IValueHttpResult>(resOk).Value);
        Assert.True(envOk.Success);
        var payloadOk = JsonSerializer.SerializeToElement(envOk.Data, ToolEnvelope.WireOptions);
        Assert.Equal("json", payloadOk.GetProperty("format").GetString());
        Assert.Equal(2, payloadOk.GetProperty("summary").GetProperty("passedCount").GetInt32());

        var httpBad = new DefaultHttpContext { TraceIdentifier = "tr-ai-bad" };
        var resBad = await SelectionCandidateEndpoints.BatchAiReviewAsync(
            new BatchAiReviewRequest { CandidateIds = [-5] },
            service, httpBad, CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(resBad).StatusCode);

        // 验证 format="json" 可通过 WizstarToolFunction + ResultSpillStore 在 items[] 边界溢写
        using var spillStore = new ResultSpillStore();
        var toolFn = new WizstarToolFunction(
            ToolRegistry.ModelFunctionName(tool.Descriptor.ServerId, tool.Descriptor.Name),
            tool.Descriptor.Description,
            tool.Descriptor.InputSchemaJson,
            async (args, ct) => (await tool.RunAsync(args, ct).ConfigureAwait(false)).ToJson(),
            maxResultChars: 1200,
            spillStore: spillStore);

        var rawSpill = (await toolFn.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["taskId"] = "T-TOOL",
                ["onlyUnreviewed"] = false,
                ["format"] = "json",
            }),
            CancellationToken.None))!.ToString()!;

        using var spillDoc = JsonDocument.Parse(rawSpill);
        Assert.StartsWith("res_", spillDoc.RootElement.GetProperty("resultRef").GetString(), StringComparison.Ordinal);
        Assert.Equal(12, spillDoc.RootElement.GetProperty("totalItems").GetInt32());
        Assert.True(spillDoc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
    }

    [Fact]
    public void RepoAgentsYaml_PolicyStore_AndSkillsYaml_AuthorizeApiReview()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var agentsYaml = Path.Combine(repoRoot, "src", "Wizstar.Api", "config", "agents.yaml");
        var skillsDir = Path.Combine(repoRoot, "skills");
        var policyPath = Path.Combine(repoRoot, "src", "Wizstar.Api", "config", "agent-mcp-policies.json");

        using var db = CreateTempSqliteDb();
        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>());
        var reviewService = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());
        var reviewTool = new ReviewToolProvider(reviewService);

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var mcpPolicy = new AgentMcpPolicyStore(policyPath, loggerFactory.CreateLogger<AgentMcpPolicyStore>());
        var registry = new ToolRegistry([reviewTool], loggerFactory.CreateLogger<ToolRegistry>());

        foreach (var agentKey in new[] { "scout", "sourcing", "analyst", "commander" })
        {
            var profile = catalog.Find(agentKey);
            Assert.NotNull(profile);
            var tools = registry.ResolveForAgent(profile!)
                .Where(t => !mcpPolicy.HasAgentPolicy(profile.Key)
                    || mcpPolicy.Allows(profile.Key, t.Descriptor.ServerId, t.Descriptor.Name))
                .ToList();

            Assert.Contains(tools, t =>
                t.Descriptor.ServerId == ReviewToolProvider.ApiServerId
                && t.Descriptor.Name == ReviewToolProvider.ToolName);
        }

        var skills = new SkillCatalog(skillsDir, loggerFactory.CreateLogger<SkillCatalog>());
        foreach (var skillCode in new[]
        {
            "compass-nine-rank-sop",
            "trend-spotting-sop",
            "margin-risk-assessment",
            "price-negotiation-sop",
            "supplier-qualification-check"
        })
        {
            var skill = skills.Get(skillCode);
            Assert.NotNull(skill);
            Assert.Contains("Api-Review.batch_ai_review", skill!.AllowedTools);
        }
    }

    [Fact]
    public async Task BatchAiReviewService_SellingPointsEscapingAndColumnBounds_NeverExceedDbColumnLimits()
    {
        using var db = CreateTempSqliteDb();
        var idQuotes = InsertCandidate(db, MakeCandidate("T-BOUND", "PB-1", "引号转义超长测试", bestRank: 1));
        var idBackslashes = InsertCandidate(db, MakeCandidate("T-BOUND", "PB-2", "反斜杠与emoji测试", bestRank: 2));
        var idMulti = InsertCandidate(db, MakeCandidate("T-BOUND", "PB-3", "多卖点裁剪测试", bestRank: 3));

        var quotePoint = new string('"', 1500);
        var backslashEmojiPoint = new string('\\', 1200) + string.Concat(Enumerable.Repeat("\U0001F436", 400));
        var multiFirstPoint = new string('"', 1100);
        var multiSecondPoint = "次要卖点应被裁掉";
        var longReason = new string('R', 508) + "\U0001F436" + "超长侵权说明";
        var longSummary = new string('S', 996) + "\U0001F436" + "超长初审总结";

        var fakeClient = new FakeBatchReviewChatClient(batch =>
        {
            var payload = batch.Select(item =>
            {
                string[] points = item.Id == idQuotes
                    ? [quotePoint]
                    : item.Id == idBackslashes
                        ? [backslashEmojiPoint]
                        : [multiFirstPoint, multiSecondPoint];

                return new
                {
                    id = item.Id,
                    aiReviewStatus = "passed",
                    infringeRiskLevel = "none",
                    infringeReason = longReason,
                    sellingPoints = points,
                    aiSummary = longSummary
                };
            });
            return Task.FromResult(JsonSerializer.Serialize(payload, ToolEnvelope.WireOptions));
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>(), fakeClient);
        var service = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());

        var result = await service.ExecuteAsync(new BatchAiReviewRequest
        {
            TaskId = "T-BOUND",
            BatchSize = 10,
            Format = "json"
        }, "trace-bounds", CancellationToken.None);

        Assert.Equal(3, result.ReviewedCount);
        Assert.Equal(0, result.FailedCount);

        var rows = await db.Queryable<SelectionCandidate>()
            .Where(x => x.TaskId == "T-BOUND")
            .ToListAsync();
        Assert.Equal(3, rows.Count);

        foreach (var row in rows)
        {
            Assert.NotNull(row.SellingPointsJson);
            Assert.InRange(row.SellingPointsJson!.Length, 2, 2000);
            var parsedPoints = JsonSerializer.Deserialize<string[]>(row.SellingPointsJson, ToolEnvelope.WireOptions);
            Assert.NotNull(parsedPoints);
            Assert.NotEmpty(parsedPoints!);
            Assert.All(parsedPoints!, pt => AssertValidUtf16(pt));

            Assert.NotNull(row.InfringeReason);
            Assert.InRange(row.InfringeReason!.Length, 1, 512);
            AssertValidUtf16(row.InfringeReason);

            Assert.NotNull(row.AiSummary);
            Assert.InRange(row.AiSummary!.Length, 1, 1000);
            AssertValidUtf16(row.AiSummary);
        }

        // 极端小上限边界：即使 [""] 也超限时回退为 []
        Assert.Equal("[]", BatchAiReviewService.SerializeSellingPointsBounded(["abc"], maxChars: 2));
        Assert.Equal("[]", BatchAiReviewService.SerializeSellingPointsBounded(["abc"], maxChars: 3));
        var tinyBounded = BatchAiReviewService.SerializeSellingPointsBounded([new string('"', 20)], maxChars: 12);
        Assert.True(tinyBounded.Length <= 12);
        Assert.NotNull(JsonSerializer.Deserialize<string[]>(tinyBounded, ToolEnvelope.WireOptions));
    }

    [Fact]
    public async Task BatchAiReviewService_ExtractsBalancedJsonAcrossCommentaryBracketsQuotedBracketsAndMultipleFences()
    {
        using var db = CreateTempSqliteDb();
        var idNotePrefix = InsertCandidate(db, MakeCandidate("T-JSON", "PJ-1", "前置[Note]标签测试", bestRank: 1));
        var idEndSuffix = InsertCandidate(db, MakeCandidate("T-JSON", "PJ-2", "后置[End]标签测试", bestRank: 2));
        var idQuotedAndFences = InsertCandidate(db, MakeCandidate("T-JSON", "PJ-3", "引号括号与多代码块测试", bestRank: 3));

        var fakeClient = new FakeBatchReviewChatClient(batch =>
        {
            var id = batch.Single().Id;
            if (id == idNotePrefix)
            {
                var body = JsonSerializer.Serialize(new
                {
                    items = new[]
                    {
                        new
                        {
                            id,
                            aiReviewStatus = "passed",
                            infringeRiskLevel = "none",
                            infringeReason = "无风险",
                            sellingPoints = SampleSellingPoints1,
                            aiSummary = "通过"
                        }
                    }
                }, ToolEnvelope.WireOptions);
                return Task.FromResult($"[Note] Here is the JSON result:\n{body}");
            }

            if (id == idEndSuffix)
            {
                var body = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id,
                        aiReviewStatus = "flagged",
                        infringeRiskLevel = "medium",
                        infringeReason = "包含 [待核] 标记",
                        sellingPoints = SampleSellingPoints2,
                        aiSummary = "需人工复核"
                    }
                }, ToolEnvelope.WireOptions);
                return Task.FromResult($"{body}\n[End]");
            }

            var escapedPayload = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id,
                    aiReviewStatus = "passed",
                    infringeRiskLevel = "low",
                    infringeReason = "含 \"引号\" [方括号] 与 \\ 反斜杠",
                    sellingPoints = SampleSellingPoints1,
                    aiSummary = "多代码块解析通过"
                }
            }, ToolEnvelope.WireOptions);

            return Task.FromResult(
                "[Note] \"quoted [bracket]\" and \"unclosed [bracket\" before fences\n"
                + "```text\n[Draft] {not: valid json}\n```\n"
                + "```json\n" + escapedPayload + "\n```\n[End]");
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>(), fakeClient);
        var service = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());

        // batchSize=1 逐条测试三种干扰响应模式
        var result = await service.ExecuteAsync(new BatchAiReviewRequest
        {
            CandidateIds = [idNotePrefix, idEndSuffix, idQuotedAndFences],
            BatchSize = 1,
            Concurrency = 1,
            Format = "json"
        }, "trace-json-brackets", CancellationToken.None);

        Assert.Equal(3, result.TotalProcessed);
        Assert.Equal(3, result.ReviewedCount);
        Assert.Equal(2, result.PassedCount);
        Assert.Equal(1, result.FlaggedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(3, result.BatchesSucceeded);
        Assert.Equal(0, result.BatchesFailed);

        var rows = (await db.Queryable<SelectionCandidate>()
            .Where(x => x.TaskId == "T-JSON")
            .ToListAsync()).ToDictionary(x => x.Id);

        Assert.Equal("passed", rows[idNotePrefix].AiReviewStatus);
        Assert.Equal("flagged", rows[idEndSuffix].AiReviewStatus);
        Assert.Equal("passed", rows[idQuotedAndFences].AiReviewStatus);
        Assert.Contains("[方括号]", rows[idQuotedAndFences].InfringeReason);

        // 补充直接覆盖无代码块引号括号、未闭合代码块、前置废块外置 JSON、未闭合前缀括号及纯非法 JSON
        Assert.True(BatchAiReviewService.TryParseBatchResponse(
            "[Note] \"quoted [bracket]\" and \\\"escaped\\\" before {\"items\":[{\"id\":101,\"aiReviewStatus\":\"passed\",\"infringeReason\":\"[ok]\"}]}\n[End]",
            out var p1, out _));
        Assert.Equal("passed", p1[101].AiReviewStatus);

        Assert.True(BatchAiReviewService.TryParseBatchResponse(
            "```json\n[{\"id\":102,\"aiReviewStatus\":\"flagged\"}]",
            out var p2, out _));
        Assert.Equal("flagged", p2[102].AiReviewStatus);

        Assert.True(BatchAiReviewService.TryParseBatchResponse(
            "```text\n[Note]\n```\n[{\"id\":103,\"aiReviewStatus\":\"passed\"}]",
            out var p3, out _));
        Assert.Equal("passed", p3[103].AiReviewStatus);

        Assert.True(BatchAiReviewService.TryParseBatchResponse(
            "[Draft: {\"items\":[{\"id\":104,\"aiReviewStatus\":\"passed\"}]}",
            out var p4, out _));
        Assert.Equal("passed", p4[104].AiReviewStatus);

        Assert.False(BatchAiReviewService.TryParseBatchResponse(
            "[Note] {not: valid json}\n[End]",
            out _, out var parseErr));
        Assert.False(string.IsNullOrWhiteSpace(parseErr));
    }

    [Fact]
    public async Task BatchAiReviewService_RetriesMissingItemsAndPersistsSafeDefaultsOnFailure()
    {
        using var db = CreateTempSqliteDb();
        var id1 = InsertCandidate(db, MakeCandidate("T-RETRY", "PR-1", "宠物保暖卫衣1", bestRank: 1));
        var id2 = InsertCandidate(db, MakeCandidate("T-RETRY", "PR-2", "宠物保暖卫衣2", bestRank: 2));
        var id3 = InsertCandidate(db, MakeCandidate("T-RETRY", "PR-3", "宠物保暖卫衣3", bestRank: 3));

        var callCount = 0;
        var fakeRetryClient = new FakeBatchReviewChatClient(batch =>
        {
            var idx = Interlocked.Increment(ref callCount);
            if (idx == 1)
            {
                // First call returns only the first 2 items, omitting id3
                var partial = batch.Take(2).Select(item => new
                {
                    id = item.Id,
                    aiReviewStatus = "passed",
                    infringeRiskLevel = "",
                    infringeReason = "无风险",
                    sellingPoints = SampleSellingPoints1,
                    aiSummary = "通过"
                });
                return Task.FromResult(JsonSerializer.Serialize(partial, ToolEnvelope.WireOptions));
            }

            // Retry call receives only missing item (id3)
            var recovered = batch.Select(item => new
            {
                id = item.Id,
                aiReviewStatus = "passed",
                infringeRiskLevel = "none",
                infringeReason = "重试补齐",
                sellingPoints = SampleSellingPoints1,
                aiSummary = "通过"
            });
            return Task.FromResult(JsonSerializer.Serialize(recovered, ToolEnvelope.WireOptions));
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>(), fakeRetryClient);
        var service = new BatchAiReviewService(db, chatProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());

        var recoveredResult = await service.ExecuteAsync(new BatchAiReviewRequest
        {
            CandidateIds = [id1, id2, id3],
            BatchSize = 10,
            Concurrency = 1,
            Format = "json"
        }, "trace-retry-ok", CancellationToken.None);

        Assert.Equal(3, recoveredResult.ReviewedCount);
        Assert.Equal(0, recoveredResult.FailedCount);
        Assert.Equal([1, 3], fakeRetryClient.BatchSizes.OrderBy(x => x).ToArray());
        var row1 = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id1);
        var row3 = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == id3);
        Assert.Equal("low", row1.InfringeRiskLevel);
        Assert.Equal("passed", row3.AiReviewStatus);
        Assert.Equal("none", row3.InfringeRiskLevel);

        // Even when an item stays omitted after retry, persisted failure row keeps valid enum/JSON invariants
        var idStayMissing = InsertCandidate(db, MakeCandidate("T-FAIL-DEF", "PF-1", "持续缺失商品", bestRank: 1));
        var idPresent = InsertCandidate(db, MakeCandidate("T-FAIL-DEF", "PF-2", "正常返回商品", bestRank: 2));
        var fakeFailClient = new FakeBatchReviewChatClient(batch =>
        {
            var onlyPresent = batch.Where(b => b.Id == idPresent).Select(item => new
            {
                id = item.Id,
                aiReviewStatus = "passed",
                infringeRiskLevel = "none",
                infringeReason = "正常",
                sellingPoints = SampleSellingPoints1,
                aiSummary = "通过"
            });
            return Task.FromResult(JsonSerializer.Serialize(onlyPresent, ToolEnvelope.WireOptions));
        });
        var failProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), ConfigHolder.Build("execute"),
            LoggerFactoryHolder.Create<ChatClientProvider>(), fakeFailClient);
        var failService = new BatchAiReviewService(db, failProvider, LoggerFactoryHolder.Create<BatchAiReviewService>());
        var failResult = await failService.ExecuteAsync(new BatchAiReviewRequest
        {
            CandidateIds = [idStayMissing, idPresent],
            BatchSize = 10,
            Concurrency = 1,
            Format = "json"
        }, "trace-fail-defaults", CancellationToken.None);

        Assert.Equal(1, failResult.ReviewedCount);
        Assert.Equal(1, failResult.FailedCount);
        var failedRow = await db.Queryable<SelectionCandidate>().FirstAsync(x => x.Id == idStayMissing);
        Assert.Equal("failed", failedRow.AiReviewStatus);
        Assert.Equal("medium", failedRow.InfringeRiskLevel);
        Assert.False(string.IsNullOrWhiteSpace(failedRow.InfringeReason));
        Assert.Equal("[]", failedRow.SellingPointsJson);
    }

    private static void AssertValidUtf16(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                Assert.True(i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]));
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[i]));
            }
        }
    }

    /* ------------------------------------------------------------------ */
    /* F7: TabularProjection & AgentRunner Multi-Turn Folding             */
    /* ------------------------------------------------------------------ */

    [Fact]
    public async Task TabularProjection_HandlesSurrogatePairs_Escaping_Tsv_AndSpillStore()
    {
        // 1) Surrogate pair 不在截断边界分裂
        var emojiText = new string('A', 76) + "\U0001F436" + "尾字";
        var truncated = TabularProjection.TruncateSafe(emojiText, 80);
        Assert.DoesNotContain(truncated, ch => char.IsHighSurrogate(ch) && truncated.IndexOf(ch) == truncated.Length - 1);
        for (var i = 0; i < truncated.Length; i++)
        {
            if (char.IsHighSurrogate(truncated[i]))
            {
                Assert.True(i + 1 < truncated.Length && char.IsLowSurrogate(truncated[i + 1]));
            }
        }

        // 2) Markdown 先转义反斜杠再转义管道符；TSV 消除制表符与换行符
        var mdCell = TabularProjection.SanitizeCell("C:\\dir|col1\nline2\tcol2", markdown: true, maxCellChars: 80);
        Assert.Equal("C:\\\\dir\\|col1 line2 col2", mdCell);

        var tsvCell = TabularProjection.SanitizeCell("val1\tval2\r\nval3", markdown: false, maxCellChars: 80);
        Assert.Equal("val1 val2  val3", tsvCell);
        Assert.DoesNotContain('\t', tsvCell);
        Assert.DoesNotContain('\n', tsvCell);

        // 3) 空数组处理
        var (emptyCols, emptyMd) = TabularProjection.FormatJsonElements([], "markdown");
        Assert.Empty(emptyCols);
        Assert.Equal("_（无匹配结果）_", emptyMd);

        // 4) ResultSpillStore 复用 TabularProjection 后代理对安全且正确转义管道符
        using var spillStore = new ResultSpillStore();
        var raw = JsonSerializer.Serialize(new
        {
            items = new[]
            {
                new { id = 1, title = new string('品', 72) + "|测试加" + "\U0001F436" + "尾字" }
            }
        }, ToolEnvelope.WireOptions);
        var spilled = await spillStore.SpillAsync("test__emoji", raw);
        var queried = await spillStore.QueryAsync(new SpillQueryRequest(spilled.RefId, Format: "markdown"));
        Assert.Equal(SpillLookupStatus.Found, queried.Status);
        Assert.Contains("\\|", queried.Table);
        Assert.Equal(0, queried.Table!.Count(char.IsHighSurrogate) - queried.Table!.Count(char.IsLowSurrogate));
    }

    [Fact]
    public async Task AgentRunner_MultiTurnFolding_KeepLast2Turns_FoldsOlderTurns_PreservingIdsRefsAndErrors()
    {
        var ledgerPath = Path.Combine(Path.GetTempPath(), $"wizstar-fold-ledger-{Guid.NewGuid():N}.db");
        var spillDbPath = Path.Combine(Path.GetTempPath(), $"wizstar-fold-spill-{Guid.NewGuid():N}.db");
        var agentsPath = Path.Combine(Path.GetTempPath(), $"wizstar-fold-agents-{Guid.NewGuid():N}.yaml");
        _tempFiles.Add(ledgerPath);
        _tempFiles.Add(spillDbPath);
        _tempFiles.Add(agentsPath);

        File.WriteAllText(agentsPath, """
            agents:
              - key: scout
                name: scout
                displayName: 选品专家
                description: 选品
                systemPrompt: |
                  你是选品专家。
                allowedTools:
                  - "mcp-compass.*"
                  - "builtin.*"
                maxSteps: 8
                enabled: true
            """);

        using var spillStore = new ResultSpillStore(spillDbPath);
        var largeProvider = new LargeCompassStubProvider();
        var builtin = new BuiltinToolsProvider(spillStore);

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsPath, loggerFactory.CreateLogger<AgentCatalog>());
        var registry = new ToolRegistry([largeProvider, builtin], loggerFactory.CreateLogger<ToolRegistry>());
        using var ledger = new OperationLedger(ledgerPath, loggerFactory.CreateLogger<OperationLedger>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Governance:WriteMode"] = "execute",
                ["LLM:MaxResultChars"] = "16000",
                ["LLM:RecentToolTurnsToKeep"] = "2"
            })
            .Build();
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var auditTrail = new CapturingAuditTrail();

        string? spilledRef = null;
        var seenToolContentsPerStep = new List<List<(string CallId, string Content)>>();

        var chat = new InspectingChatClient(messages =>
        {
            var toolMsgs = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            seenToolContentsPerStep.Add(toolMsgs
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .Select(frc => (frc.CallId, frc.Result?.ToString() ?? string.Empty))
                .ToList());

            if (toolMsgs.Count == 0)
            {
                return MakeToolCall("call-turn-1", "mcp-compass__get_compass_product_rank", """{"categoryId":"202"}""");
            }
            if (toolMsgs.Count == 1)
            {
                var turn1Raw = toolMsgs[0].Contents.OfType<FunctionResultContent>().First().Result!.ToString()!;
                using var doc = JsonDocument.Parse(turn1Raw);
                spilledRef = doc.RootElement.GetProperty("resultRef").GetString();
                // 第 2 轮故意传不存在的 ref 触发错误信封
                return MakeToolCall("call-turn-2", "builtin__query_result", """{"ref":"res_000000000000"}""");
            }
            if (toolMsgs.Count == 2)
            {
                // 第 3 轮正常分页查询 spilledRef
                return MakeToolCall("call-turn-3", "builtin__query_result",
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["ref"] = spilledRef, ["limit"] = 3, ["format"] = "markdown" }));
            }
            if (toolMsgs.Count == 3)
            {
                // 第 4 轮调用 get_workspace_status
                return MakeToolCall("call-turn-4", "builtin__get_workspace_status", "{}");
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, $"已完成 {spilledRef} 4 轮工具检索与汇总。"));
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(),
            auditTrail: auditTrail, spillStore: spillStore);

        var run = await runner.RunAsync(new AgentRunOptions("scout", "conv-fold-4", "执行 4 轮工具调用"));

        Assert.Equal("completed", run.Status);
        Assert.Equal(4, run.Trace.Count);
        Assert.NotNull(spilledRef);
        Assert.Equal(5, seenToolContentsPerStep.Count);

        // 第 5 次进模型时共看到 4 轮 tool 结果：前 2 轮折叠，后 2 轮保留原文
        var finalTurnTools = seenToolContentsPerStep[4];
        Assert.Equal(4, finalTurnTools.Count);

        var folded1 = finalTurnTools[0];
        Assert.Equal("call-turn-1", folded1.CallId);
        Assert.StartsWith("[folded ", folded1.Content, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', folded1.Content);
        Assert.Contains("tool=mcp-compass__get_compass_product_rank", folded1.Content);
        Assert.Contains($"resultRef={spilledRef}", folded1.Content);
        Assert.Contains("items=200", folded1.Content);

        var folded2 = finalTurnTools[1];
        Assert.Equal("call-turn-2", folded2.CallId);
        Assert.StartsWith("[folded ", folded2.Content, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', folded2.Content);
        Assert.Contains("tool=builtin__query_result", folded2.Content);
        Assert.Contains("status=error", folded2.Content);
        Assert.Contains("res_000000000000", folded2.Content);

        // 最近 2 轮保持原文（非折叠摘要）
        Assert.Equal("call-turn-3", finalTurnTools[2].CallId);
        Assert.DoesNotContain("[folded ", finalTurnTools[2].Content, StringComparison.Ordinal);
        Assert.Contains("resultRef", finalTurnTools[2].Content);

        Assert.Equal("call-turn-4", finalTurnTools[3].CallId);
        Assert.DoesNotContain("[folded ", finalTurnTools[3].Content, StringComparison.Ordinal);
        Assert.Contains("uptimeSeconds", finalTurnTools[3].Content);

        // ResultSpillStore 与 IAuditTrail 仍保留未折叠的原始大报文
        var lookup = await spillStore.TryGetAsync(spilledRef!);
        Assert.Equal(SpillLookupStatus.Found, lookup.Status);
        Assert.Equal(200, lookup.Entry!.TotalItems);
        Assert.Equal(4, auditTrail.Entries.Count);
        Assert.True(auditTrail.Entries[0].ResultJson!.Length > 16000);
    }

    [Fact]
    public async Task AgentRunner_MultiTurnFolding_RecentZero_FoldsAllPriorTurns_AndDoesNotMutateInputs()
    {
        var ledgerPath = Path.Combine(Path.GetTempPath(), $"wizstar-fold0-ledger-{Guid.NewGuid():N}.db");
        var agentsPath = Path.Combine(Path.GetTempPath(), $"wizstar-fold0-agents-{Guid.NewGuid():N}.yaml");
        _tempFiles.Add(ledgerPath);
        _tempFiles.Add(agentsPath);

        File.WriteAllText(agentsPath, """
            agents:
              - key: scout
                name: scout
                displayName: 选品专家
                description: 选品
                systemPrompt: |
                  你是选品专家。
                allowedTools:
                  - "builtin.*"
                maxSteps: 6
                enabled: true
            """);

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsPath, loggerFactory.CreateLogger<AgentCatalog>());
        var registry = new ToolRegistry([new BuiltinToolsProvider()], loggerFactory.CreateLogger<ToolRegistry>());
        using var ledger = new OperationLedger(ledgerPath, loggerFactory.CreateLogger<OperationLedger>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Governance:WriteMode"] = "execute",
                ["LLM:RecentToolTurnsToKeep"] = "0"
            })
            .Build();
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        var seenAtLastTurn = new List<string>();
        var chat = new InspectingChatClient(messages =>
        {
            var toolMsgs = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolMsgs.Count < 3)
            {
                return MakeToolCall($"call-z-{toolMsgs.Count + 1}", "builtin__get_workspace_status", "{}");
            }

            seenAtLastTurn = toolMsgs
                .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
                .Select(frc => frc.Result?.ToString() ?? string.Empty)
                .ToList();
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "全部折叠完成"));
        });

        var chatProvider = new ChatClientProvider(
            new HttpClientFactoryHolder(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        Assert.Equal(0, chatProvider.GetEffectiveRecentToolTurnsToKeep("scout"));

        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>());

        var run = await runner.RunAsync(new AgentRunOptions("scout", "conv-fold-0", "测试 keep=0"));
        Assert.Equal("completed", run.Status);
        Assert.Equal(3, seenAtLastTurn.Count);
        Assert.All(seenAtLastTurn, content => Assert.StartsWith("[folded ", content, StringComparison.Ordinal));

        // 额外验证直接调用 ToolResultFoldingChatClient.FoldMessages 的不可变性、Exception 摘要与幂等性
        var originalResult = new FunctionResultContent("call-err-1", "raw") { Exception = new TimeoutException("连接超时 30s") };
        var originalToolMsg = new ChatMessage(ChatRole.Tool, [originalResult]);
        var inputMsgs = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new FunctionCallContent("call-err-1", "mcp-1688__get_offer")]),
            originalToolMsg,
        };

        var folder = new ToolResultFoldingChatClient(chat, recentToolTurnsToKeep: 0);
        var foldedOnce = folder.FoldMessages(inputMsgs);
        var foldedTwice = folder.FoldMessages(foldedOnce);

        // 原对象未被修改
        Assert.Equal("raw", originalResult.Result?.ToString());
        var foldedText = foldedOnce[1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.Contains("tool=mcp-1688__get_offer", foldedText);
        Assert.Contains("callId=call-err-1", foldedText);
        Assert.Contains("status=error", foldedText);
        Assert.Contains("连接超时 30s", foldedText);

        // 幂等：再次折叠保持一致
        var foldedTwiceText = foldedTwice[1].Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;
        Assert.Equal(foldedText, foldedTwiceText);
    }

    [Fact]
    public async Task ToolResultFoldingChatClient_OpenAiWireSerialization_PreservesCallIds_AndDoesNotDisposeInner()
    {
        string? capturedWireBody = null;
        var handler = new CapturingHttpHandler(body =>
        {
            capturedWireBody = body;
            return """{"choices":[{"message":{"role":"assistant","content":"最终总结"}}]}""";
        });
        using var httpClient = new HttpClient(handler);
        var openAiClient = new TrackingOpenAiWrapper(
            new OpenAiCompatibleChatClient(httpClient, "https://api.example.com/v1", "deepseek-chat", "sk-test", 0.2, 512));

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "查一下榜单和状态"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_old_1", "mcp-compass__get_compass_product_rank", new Dictionary<string, object?> { ["categoryId"] = "202" })]),
            new(ChatRole.Tool, [new FunctionResultContent("call_old_1", """{"resultRef":"res_aabbccddeeff","totalChars":25000,"totalItems":200,"truncatedAtArrayBoundary":true,"ttlSeconds":1800,"summary":{"toolName":"mcp-compass__get_compass_product_rank","itemsKey":"top","previewCount":5},"preview":[]}""")]),
            new(ChatRole.Assistant, [new FunctionCallContent("call_recent_2", "builtin__get_workspace_status", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("call_recent_2", """{"success":true,"data":{"uptimeSeconds":42}}""")]),
        };

        using (var foldingClient = new ToolResultFoldingChatClient(openAiClient, recentToolTurnsToKeep: 1))
        {
            var resp = await foldingClient.GetResponseAsync(messages, cancellationToken: CancellationToken.None);
            Assert.Equal("最终总结", resp.Text);
        }

        // 外层 using 释放 ToolResultFoldingChatClient 时绝不能释放共享底层 client
        Assert.False(openAiClient.Disposed);
        Assert.NotNull(capturedWireBody);

        using var wireDoc = JsonDocument.Parse(capturedWireBody!);
        var wireMsgs = wireDoc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(5, wireMsgs.Count);

        var oldToolMsg = wireMsgs[2];
        Assert.Equal("tool", oldToolMsg.GetProperty("role").GetString());
        Assert.Equal("call_old_1", oldToolMsg.GetProperty("tool_call_id").GetString());
        var oldContent = oldToolMsg.GetProperty("content").GetString()!;
        Assert.StartsWith("[folded ", oldContent, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', oldContent);
        Assert.Contains("resultRef=res_aabbccddeeff", oldContent);
        Assert.Contains("items=200", oldContent);

        var recentToolMsg = wireMsgs[4];
        Assert.Equal("tool", recentToolMsg.GetProperty("role").GetString());
        Assert.Equal("call_recent_2", recentToolMsg.GetProperty("tool_call_id").GetString());
        Assert.Contains("uptimeSeconds", recentToolMsg.GetProperty("content").GetString());
    }

    /* ------------------------------------------------------------------ */
    /* Test Helpers                                                       */
    /* ------------------------------------------------------------------ */

    private sealed class FakeBatchReviewChatClient(
        Func<IReadOnlyList<BatchInputItem>, Task<string>> handler) : IChatClient
    {
        private int _active;
        private int _maxConcurrent;

        public ConcurrentBag<int> BatchSizes { get; } = [];
        public int MaxConcurrentCalls => Volatile.Read(ref _maxConcurrent);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var activeNow = Interlocked.Increment(ref _active);
            UpdateMax(activeNow);
            try
            {
                var userText = messages.Last(m => m.Role == ChatRole.User).Text ?? string.Empty;
                var idx = userText.IndexOf('[');
                var json = idx >= 0 ? userText[idx..] : "[]";
                var items = JsonSerializer.Deserialize<List<BatchInputItem>>(json, ToolEnvelope.WireOptions) ?? [];
                BatchSizes.Add(items.Count);

                var reply = await handler(items).ConfigureAwait(false);
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, reply));
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var msg in resp.Messages)
            {
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        private void UpdateMax(int value)
        {
            while (true)
            {
                var cur = Volatile.Read(ref _maxConcurrent);
                if (value <= cur) return;
                if (Interlocked.CompareExchange(ref _maxConcurrent, value, cur) == cur) return;
            }
        }
    }

    private sealed record BatchInputItem(long Id, string Title);

    private sealed class LargeCompassStubProvider : IToolProvider
    {
        public string Kind => "mcp";

        public IReadOnlyList<ToolDescriptor> ListTools() =>
        [
            new(
                "mcp-compass",
                "get_compass_product_rank",
                "获取模拟榜单",
                """{"type":"object","properties":{"categoryId":{"type":"string"}}}""",
                RiskLevels.Read)
        ];

        public Task<ToolEnvelope> InvokeAsync(
            ToolDescriptor tool, JsonElement arguments, ToolContext context, CancellationToken cancellationToken)
        {
            var top = Enumerable.Range(1, 200).Select(i => new
            {
                rank = i,
                productId = $"product_{i:D3}",
                title = $"宠物秋冬加绒卫衣款_{i:D3}_舒适保暖",
                priceCents = 2000 + i * 50,
            }).ToArray();

            var data = JsonSerializer.SerializeToElement(new { total = 200, top }, ToolEnvelope.WireOptions);
            return Task.FromResult(new ToolEnvelope(true, data, new ToolUsageInfo("call", 1), null, null, context.TraceId, false));
        }
    }

    private sealed class InspectingChatClient(Func<List<ChatMessage>, ChatResponse> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(messages.ToList()));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var msg in response.Messages)
            {
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class CapturingAuditTrail : IAuditTrail
    {
        public List<AuditTrailEntry> Entries { get; } = [];

        public Task RecordAsync(AuditTrailEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingHttpHandler(Func<string, string> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var reply = responder(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class TrackingOpenAiWrapper(OpenAiCompatibleChatClient inner) : IChatClient
    {
        public bool Disposed { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

        public void Dispose()
        {
            Disposed = true;
            inner.Dispose();
        }
    }

    private static ChatResponse MakeToolCall(string callId, string functionName, string argsJson)
    {
        using var document = JsonDocument.Parse(argsJson);
        var arguments = new Dictionary<string, object?>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Null)
            {
                arguments[property.Name] = property.Value.Clone();
            }
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent(callId, functionName, arguments)]));
    }

    private sealed class ConfigHolder
    {
        public static IConfiguration Build(string writeMode) => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Governance:WriteMode"] = writeMode
            })
            .Build();
    }

    private sealed class HttpClientFactoryHolder : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
