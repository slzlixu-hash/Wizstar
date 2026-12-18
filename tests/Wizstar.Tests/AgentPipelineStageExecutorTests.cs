using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Api.Pipelines;
using Wizstar.Contracts;

namespace Wizstar.Tests;

public class AgentPipelineStageExecutorTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-pipe-exec-{Guid.NewGuid():N}.db");
    private readonly List<string> _tempPaths = [];

    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
        try { File.Delete(_dbPath); } catch { }
    }

    private sealed class FakeCompassProvider : IToolProvider
    {
        public int Calls { get; private set; }
        public string? LastAgentKey { get; private set; }

        public IReadOnlyList<ToolDescriptor> ListTools() =>
        [
            new(
                "mcp-douyin-compass",
                "get_compass_product_rank",
                "拉取抖音罗盘商品榜",
                """{"type":"object","properties":{"category":{"type":"string"}}}""",
                RiskLevels.Read)
        ];

        public Task<ToolEnvelope> InvokeAsync(
            ToolDescriptor tool,
            JsonElement arguments,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastAgentKey = context.AgentKey;
            var data = JsonSerializer.SerializeToElement(new { rankCount = 10, topTitle = "冰丝防晒衣" });
            return Task.FromResult(new ToolEnvelope(
                true, data, new ToolUsageInfo("call", 1), null,
                new ToolServerInfo("mcp-douyin-compass", "1.0.0", "1.0", 3),
                context.TraceId, false));
        }
    }

    private (
        PipelineOrchestrator Orchestrator,
        InMemoryPipelineStore Store,
        FakeCompassProvider Compass,
        InMemoryApprovalStore Approvals,
        ScriptedChatClient Chat) BuildEnvironment(
        IChatClient chatClient,
        string pipelineYaml,
        string skillYaml,
        bool scoutEnabled = true,
        params IPipelineStageExecutor[] customExecutors)
    {
        var loggerFactory = LoggerFactoryHolder.CreateFactory();

        var agentsYaml = Path.Combine(Path.GetTempPath(), $"wizstar-pe-agents-{Guid.NewGuid():N}.yaml");
        _tempPaths.Add(agentsYaml);
        File.WriteAllText(agentsYaml, $"""
            agents:
              - key: scout
                name: scout
                displayName: 选品专家
                description: 罗盘选品
                systemPrompt: 你是选品专家。
                allowedTools:
                  - "mcp-douyin-compass.*"
                  - "builtin.*"
                maxSteps: 8
                enabled: {(scoutEnabled ? "true" : "false")}
            """);

        var skillDir = Path.Combine(Path.GetTempPath(), $"wizstar-pe-skills-{Guid.NewGuid():N}");
        Directory.CreateDirectory(skillDir);
        _tempPaths.Add(skillDir);
        if (!string.IsNullOrWhiteSpace(skillYaml))
        {
            File.WriteAllText(Path.Combine(skillDir, "auto_compass.yaml"), skillYaml);
        }

        var pipeDir = Path.Combine(Path.GetTempPath(), $"wizstar-pe-pipes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pipeDir);
        _tempPaths.Add(pipeDir);
        File.WriteAllText(Path.Combine(pipeDir, "flow.yaml"), pipelineYaml);

        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var skills = new SkillCatalog(skillDir, loggerFactory.CreateLogger<SkillCatalog>());
        var pipelines = new PipelineCatalog(pipeDir, loggerFactory.CreateLogger<PipelineCatalog>());
        var compass = new FakeCompassProvider();
        var registry = new ToolRegistry(
            [new BuiltinToolsProvider(), compass],
            loggerFactory.CreateLogger<ToolRegistry>());

        var approvals = new InMemoryApprovalStore();
        var ledger = new OperationLedger(_dbPath, loggerFactory.CreateLogger<OperationLedger>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Governance:WriteMode"] = "execute" })
            .Build();
        var invoker = new ToolInvoker(approvals, ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var chatProvider = new ChatClientProvider(
            new DummyHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chatClient);
        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(), null, skills);

        var agentStageExecutor = new AgentPipelineStageExecutor(
            catalog, runner, skills, loggerFactory.CreateLogger<AgentPipelineStageExecutor>(), null);
        var store = new InMemoryPipelineStore();
        var orchestrator = new PipelineOrchestrator(
            store, pipelines, customExecutors, loggerFactory.CreateLogger<PipelineOrchestrator>(),
            runControl: null, agentExecutor: agentStageExecutor);

        return (orchestrator, store, compass, approvals, (ScriptedChatClient)chatClient);
    }

    private const string TwoStageFlow = """
        pipeline_id: douyin_auto_test
        name: 选品自动接力测试流
        trigger_source: douyin_compass
        stages:
          - code: scout_ingest
            name: 选品落库
            type: auto
            agent: scout
            skill: auto_compass
            next: review_gate
          - code: review_gate
            name: 人工审核
            type: hitl_gate
            require_human: true
            next: null
        """;

    private const string AutoOnlySkill = """
        code: auto_compass
        name: 自动罗盘抓取
        agent: scout
        enabled: true
        trigger_mode: auto
        allowed_tools:
          - mcp-douyin-compass.get_compass_product_rank
        prompt: |
          按罗盘热销榜抓取出候选款。
        temperature: 0.2
        max_output_tokens: 1500
        retry: 1
        """;

    [Fact]
    public async Task AutoStageWithAgentAndAutoSkill_ExecutesToolAndAdvancesToHumanGate()
    {
        var chat = new ScriptedChatClient([
            () => MakeToolCall("mcp-douyin-compass__get_compass_product_rank", """{"category":"女装"}"""),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "已完成女装热销榜抓取，候选冰丝防晒衣 10 款。"))
        ]);

        var (orchestrator, store, compass, _, _) = BuildEnvironment(chat, TwoStageFlow, AutoOnlySkill);
        store.Save(new PipelineProjectSnapshot("SP-100", "douyin_compass", "douyin_auto_test", null, null, null));

        var state = await orchestrator.AdvanceAsync("SP-100");

        Assert.Equal(1, compass.Calls);
        Assert.Equal("scout", compass.LastAgentKey);
        Assert.Equal("review_gate", state.CurrentStage);
        Assert.Equal(PipelineStageStatus.WaitingHuman, state.StageStatus);
        Assert.Equal(PipelineStageStatus.Completed, state.Stages[0].Status);
        Assert.Contains("按罗盘热销榜抓取出候选款", chat.LastSystemMessages[0]);
    }

    [Fact]
    public async Task CustomStageExecutor_TakesPrecedenceOverAgentExecutor()
    {
        var chat = new ScriptedChatClient([
            () => MakeToolCall("mcp-douyin-compass__get_compass_product_rank", """{"category":"男装"}"""),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "不应该被调用"))
        ]);
        var custom = new FakeStageExecutor("scout_ingest");

        var (orchestrator, store, compass, _, _) = BuildEnvironment(chat, TwoStageFlow, AutoOnlySkill, true, custom);
        store.Save(new PipelineProjectSnapshot("SP-101", "douyin_compass", "douyin_auto_test", null, null, null));

        var state = await orchestrator.AdvanceAsync("SP-101");

        Assert.Equal(1, custom.Calls);
        Assert.Equal(0, compass.Calls);
        Assert.Equal("review_gate", state.CurrentStage);
    }

    [Fact]
    public async Task AgentStageHittingApproval_SetsBlockedAndDoesNotAdvance()
    {
        var chat = new ScriptedChatClient([
            () => MakeToolCall("builtin__publish_announcement", """{"title":"t","body":"b"}"""),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "需人工批准"))
        ]);
        var skillWithBuiltin = """
            code: auto_compass
            name: 自动操作
            agent: scout
            enabled: true
            trigger_mode: both
            allowed_tools:
              - builtin.*
            prompt: 执行测试操作。
            """;

        var (orchestrator, store, _, approvals, _) = BuildEnvironment(chat, TwoStageFlow, skillWithBuiltin);
        store.Save(new PipelineProjectSnapshot("SP-102", "douyin_compass", "douyin_auto_test", null, null, null));

        var state = await orchestrator.AdvanceAsync("SP-102");

        Assert.Equal("scout_ingest", state.CurrentStage);
        Assert.Equal(PipelineStageStatus.Blocked, state.StageStatus);
        var pending = Assert.Single(approvals.List());
        Assert.Contains(pending.Id.ToString(), state.StageNote);
    }

    [Fact]
    public async Task LegacySelectionAliasResolvesToScout_AndDisabledAgentFails()
    {
        const string legacyFlow = """
            pipeline_id: legacy_flow
            name: 兼容流
            trigger_source: douyin_compass
            stages:
              - code: scout_ingest
                name: 选品
                type: auto
                agent: selection
                next: null
            """;

        var chatOk = new ScriptedChatClient([
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "兼容 selection 完成选品"))
        ]);
        var (orchOk, storeOk, _, _, _) = BuildEnvironment(chatOk, legacyFlow, string.Empty, scoutEnabled: true);
        storeOk.Save(new PipelineProjectSnapshot("SP-103", "douyin_compass", "legacy_flow", null, null, null));

        var stateOk = await orchOk.AdvanceAsync("SP-103");
        Assert.True(stateOk.Completed);
        Assert.Contains("选品专家", stateOk.StageNote);

        var chatDisabled = new ScriptedChatClient([
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "skip"))
        ]);
        var (orchDisabled, storeDisabled, _, _, _) = BuildEnvironment(chatDisabled, legacyFlow, string.Empty, scoutEnabled: false);
        storeDisabled.Save(new PipelineProjectSnapshot("SP-104", "douyin_compass", "legacy_flow", null, null, null));

        var stateDisabled = await orchDisabled.AdvanceAsync("SP-104");
        Assert.Equal(PipelineStageStatus.Failed, stateDisabled.StageStatus);
        Assert.Contains("已停用", stateDisabled.StageNote);
    }

    private static ChatResponse MakeToolCall(string functionName, string argsJson)
    {
        using var document = JsonDocument.Parse(argsJson);
        var arguments = new Dictionary<string, object?>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent($"call-{Guid.NewGuid():N}", functionName, arguments)]));
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
