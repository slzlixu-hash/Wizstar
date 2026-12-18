using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Audit;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;

namespace Wizstar.Tests;

public class BuiltinQueryResultAndAgentTests : IDisposable
{
    private readonly List<string> _tempPaths = [];

    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { }
            }
        }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void BuiltinToolsProvider_ExposesQueryResult_AsReadTool()
    {
        var provider = new BuiltinToolsProvider();
        var descriptor = Assert.Single(provider.ListTools(), t => t.Name == BuiltinToolsProvider.QueryResultToolName);

        Assert.Equal(BuiltinToolsProvider.ServerId, descriptor.ServerId);
        Assert.Equal(RiskLevels.Read, descriptor.DeclaredRisk);
        Assert.Equal(RiskLevels.Read, RiskClassifier.Classify(descriptor));
        Assert.Equal("builtin__query_result", ToolRegistry.ModelFunctionName(descriptor.ServerId, descriptor.Name));
    }

    [Fact]
    public async Task BuiltinQueryResult_InvalidOrMissingRef_ReturnsValidationError40001_WithoutHitl()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-bqr-ledger-{Guid.NewGuid():N}.db");
        _tempPaths.Add(dbPath);

        using var spillStore = new ResultSpillStore();
        var builtin = new BuiltinToolsProvider(spillStore);
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var registry = new ToolRegistry([builtin], loggerFactory.CreateLogger<ToolRegistry>());
        var tool = Assert.Single(
            registry.ResolveForAgent(new AgentProfile("scout", "scout", "Scout", "", "p", ["builtin.query_result"], 4, true)),
            t => t.Descriptor.Name == BuiltinToolsProvider.QueryResultToolName);

        using var ledger = new OperationLedger(dbPath, loggerFactory.CreateLogger<OperationLedger>());
        var approvals = new InMemoryApprovalStore();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Governance:WriteMode"] = "execute" }).Build();
        var invoker = new ToolInvoker(approvals, ledger, config, loggerFactory.CreateLogger<ToolInvoker>());

        using var argsDoc = JsonDocument.Parse("""{"ref":"res_notfound1234"}""");
        var resultJson = await invoker.InvokeAsync(
            tool, argsDoc.RootElement, new ToolContext("scout", "tr-1", "conv-1", false), 1, CancellationToken.None);

        var env = ToolEnvelope.FromJson(resultJson)!;
        Assert.False(env.Success);
        Assert.NotNull(env.Error);
        Assert.Equal(ErrorCodes.ValidationError, env.Error!.Code);
        Assert.Empty(approvals.List());
    }

    [Fact]
    public async Task AgentRunner_EndToEnd_LargeToolOutputSpills_ThenQueryResultPaginates_WhileAuditKeepsFullRaw()
    {
        var ledgerPath = Path.Combine(Path.GetTempPath(), $"wizstar-e2e-ledger-{Guid.NewGuid():N}.db");
        var spillDbPath = Path.Combine(Path.GetTempPath(), $"wizstar-e2e-spill-{Guid.NewGuid():N}.db");
        var agentsPath = Path.Combine(Path.GetTempPath(), $"wizstar-e2e-agents-{Guid.NewGuid():N}.yaml");
        _tempPaths.Add(ledgerPath);
        _tempPaths.Add(spillDbPath);
        _tempPaths.Add(agentsPath);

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
                  - "builtin.query_result"
                maxSteps: 6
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
                ["LLM:MaxResultChars"] = "16000"
            })
            .Build();
        var invoker = new ToolInvoker(new InMemoryApprovalStore(), ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var auditTrail = new CapturingAuditTrail();

        string? capturedRef = null;
        string? firstToolMessage = null;
        string? secondToolMessage = null;

        var chat = new InspectingChatClient(messages =>
        {
            var toolMessages = messages.Where(m => m.Role == ChatRole.Tool).ToList();
            if (toolMessages.Count == 0)
            {
                return MakeToolCall("mcp-compass__get_compass_product_rank", """{"categoryId":"202"}""");
            }

            if (toolMessages.Count == 1)
            {
                firstToolMessage = ExtractFunctionResultText(toolMessages[0]);
                using var doc = JsonDocument.Parse(firstToolMessage!);
                capturedRef = doc.RootElement.GetProperty("resultRef").GetString();
                return MakeToolCall("builtin__query_result", JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["ref"] = capturedRef,
                    ["keyword"] = "防水",
                    ["sortBy"] = "priceCents",
                    ["sortDir"] = "desc",
                    ["offset"] = 0,
                    ["limit"] = 5,
                    ["format"] = "markdown"
                }));
            }

            secondToolMessage = ExtractFunctionResultText(toolMessages[1]);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, $"已通过 {capturedRef} 完成分页检索。"));
        });

        var chatProvider = new ChatClientProvider(
            new DummyHttpFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(),
            auditTrail: auditTrail, spillStore: spillStore);

        var run = await runner.RunAsync(new AgentRunOptions("scout", "conv-spill-e2e", "拉取宠物衣服榜并筛选防水款"));

        Assert.Equal("completed", run.Status);
        Assert.Equal(2, run.Trace.Count);
        Assert.NotNull(capturedRef);
        Assert.NotNull(firstToolMessage);
        Assert.True(firstToolMessage!.Length <= 16000);

        using (var spillDoc = JsonDocument.Parse(firstToolMessage))
        {
            Assert.Equal(200, spillDoc.RootElement.GetProperty("totalItems").GetInt32());
            Assert.True(spillDoc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        }

        // 第二轮 query_result 返回紧凑 Markdown 表格
        Assert.NotNull(secondToolMessage);
        var queryEnv = ToolEnvelope.FromJson(secondToolMessage!)!;
        Assert.True(queryEnv.Success);
        Assert.Equal("markdown", queryEnv.Data!.Value.GetProperty("format").GetString());
        Assert.Equal(40, queryEnv.Data!.Value.GetProperty("totalMatched").GetInt32()); // 200 条中每 5 条 1 个防水款 = 40 条
        Assert.True(queryEnv.Data!.Value.GetProperty("hasMore").GetBoolean());
        var table = queryEnv.Data!.Value.GetProperty("table").GetString();
        Assert.Contains("防水", table);

        // IAuditTrail 保留第一次工具调用的完整原始 JSON（> 16000 字符），未受损
        Assert.Equal(2, auditTrail.Entries.Count);
        var firstAudit = auditTrail.Entries[0];
        Assert.Equal("get_compass_product_rank", firstAudit.Action);
        Assert.True(firstAudit.ResultJson!.Length > 16000);
        Assert.Contains("product_200", firstAudit.ResultJson);
    }

    [Fact]
    public void RepoAgentsYaml_AndSkillsYaml_AuthorizeBuiltinQueryResult()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var agentsYaml = Path.Combine(repoRoot, "src", "Wizstar.Api", "config", "agents.yaml");
        var skillsDir = Path.Combine(repoRoot, "skills");
        var policyPath = Path.Combine(repoRoot, "src", "Wizstar.Api", "config", "agent-mcp-policies.json");

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var mcpPolicy = new AgentMcpPolicyStore(policyPath, loggerFactory.CreateLogger<AgentMcpPolicyStore>());
        var registry = new ToolRegistry([new BuiltinToolsProvider()], loggerFactory.CreateLogger<ToolRegistry>());

        foreach (var agentKey in new[] { "commander", "scout", "sourcing", "creative", "publisher", "analyst" })
        {
            var profile = catalog.Find(agentKey)!;
            var tools = registry.ResolveForAgent(profile)
                .Where(t => !mcpPolicy.HasAgentPolicy(profile.Key)
                    || mcpPolicy.Allows(profile.Key, t.Descriptor.ServerId, t.Descriptor.Name))
                .ToList();
            Assert.Contains(tools, t => t.Descriptor.ServerId == "builtin" && t.Descriptor.Name == "query_result");
        }

        var skills = new SkillCatalog(skillsDir, loggerFactory.CreateLogger<SkillCatalog>());
        foreach (var skillCode in new[]
        {
            "compass-nine-rank-sop",
            "trend-spotting-sop",
            "margin-risk-assessment",
            "price-negotiation-sop",
            "supplier-qualification-check",
            "task-decomposer",
            "pipeline-orchestrator"
        })
        {
            var skill = skills.Get(skillCode);
            Assert.NotNull(skill);
            Assert.Contains("builtin.query_result", skill!.AllowedTools);
        }
    }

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
                title = i % 5 == 0 ? $"宠物防水雨衣冲锋衣款_{i:D3}_加厚透气" : $"宠物秋冬加绒卫衣款_{i:D3}_舒适保暖",
                priceCents = 2000 + i * 50,
                gmv = 100000 - i * 100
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

    private static string? ExtractFunctionResultText(ChatMessage message) =>
        message.Contents.OfType<FunctionResultContent>().FirstOrDefault()?.Result?.ToString();

    private static ChatResponse MakeToolCall(string functionName, string argsJson)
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
            [new FunctionCallContent($"call-{Guid.NewGuid():N}", functionName, arguments)]));
    }

    private sealed class DummyHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
