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
using Wizstar.Data.Entities.Business;

namespace Wizstar.Tests;

public class PipelineQueueAndSliceTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"wizstar-pq-{Guid.NewGuid():N}.db");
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

    private const string FourStageRecipeYaml = """
        pipeline_id: composable_test
        name: 可拆可合测试流
        trigger_source: douyin_compass
        stages:
          - code: scout_ingest
            name: 罗盘选品
            type: auto
            agent: scout
            next: sourcing_1688
          - code: sourcing_1688
            name: 1688寻源
            type: auto
            agent: sourcing
            next: creative_media
          - code: creative_media
            name: 内容创作
            type: auto
            agent: creative
            next: publish_online
          - code: publish_online
            name: 正式上架
            type: auto
            agent: publisher
            next: null
        """;

    [Fact]
    public async Task SingleStepSlice_RunsOnlySelectedStageAndCompletes()
    {
        var pipeDir = Path.Combine(Path.GetTempPath(), $"wizstar-slice1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pipeDir);
        _tempPaths.Add(pipeDir);
        File.WriteAllText(Path.Combine(pipeDir, "flow.yaml"), FourStageRecipeYaml);

        var catalog = new PipelineCatalog(pipeDir, LoggerFactoryHolder.Create<PipelineCatalog>());
        var store = new InMemoryPipelineStore();
        store.Save(new PipelineProjectSnapshot(
            "T-SLICE-1", "douyin_compass", "composable_test", "scout_ingest",
            PipelineStageStatus.Pending, null, "assigned", """["scout_ingest"]"""));

        var scoutExec = new FakeStageExecutor("scout_ingest");
        var sourcingExec = new FakeStageExecutor("sourcing_1688");
        var orchestrator = new PipelineOrchestrator(
            store, catalog, [scoutExec, sourcingExec], LoggerFactoryHolder.Create<PipelineOrchestrator>());

        var state = await orchestrator.AdvanceAsync("T-SLICE-1");

        Assert.Equal(1, scoutExec.Calls);
        Assert.Equal(0, sourcingExec.Calls);
        Assert.True(state.Completed);
        Assert.Equal(1, state.StageTotal);
        Assert.Equal(PipelineStageStatus.Completed, state.StageStatus);
    }

    [Fact]
    public async Task ComboSlice_SkipsSourcingAndRunsCreativePlusPublish()
    {
        var pipeDir = Path.Combine(Path.GetTempPath(), $"wizstar-slice2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pipeDir);
        _tempPaths.Add(pipeDir);
        File.WriteAllText(Path.Combine(pipeDir, "flow.yaml"), FourStageRecipeYaml);

        var catalog = new PipelineCatalog(pipeDir, LoggerFactoryHolder.Create<PipelineCatalog>());
        var store = new InMemoryPipelineStore();
        store.Save(new PipelineProjectSnapshot(
            "T-SLICE-2", "douyin_compass", "composable_test", "creative_media",
            PipelineStageStatus.Pending, null, "assigned", """["creative_media","publish_online"]"""));

        var scoutExec = new FakeStageExecutor("scout_ingest");
        var sourcingExec = new FakeStageExecutor("sourcing_1688");
        var creativeExec = new FakeStageExecutor("creative_media");
        var publishExec = new FakeStageExecutor("publish_online");
        var orchestrator = new PipelineOrchestrator(
            store, catalog, [scoutExec, sourcingExec, creativeExec, publishExec],
            LoggerFactoryHolder.Create<PipelineOrchestrator>());

        var state = await orchestrator.AdvanceAsync("T-SLICE-2");

        Assert.Equal(0, scoutExec.Calls);
        Assert.Equal(0, sourcingExec.Calls);
        Assert.Equal(1, creativeExec.Calls);
        Assert.Equal(1, publishExec.Calls);
        Assert.True(state.Completed);
        Assert.Equal(2, state.StageTotal);
        Assert.Equal(["creative_media", "publish_online"], state.Stages.Select(s => s.Code).ToArray());
    }

    [Fact]
    public async Task AgentStageExecutor_InjectsTaskParamsParentAndTaskPrompt()
    {
        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var agentsYaml = Path.Combine(Path.GetTempPath(), $"wizstar-inj-agents-{Guid.NewGuid():N}.yaml");
        _tempPaths.Add(agentsYaml);
        File.WriteAllText(agentsYaml, """
            agents:
              - key: scout
                name: scout
                displayName: 选品专家
                description: 选品
                systemPrompt: 你是选品专家。
                allowedTools: ["builtin.*"]
                maxSteps: 4
                enabled: true
            """);

        var skillDir = Path.Combine(Path.GetTempPath(), $"wizstar-inj-skills-{Guid.NewGuid():N}");
        Directory.CreateDirectory(skillDir);
        _tempPaths.Add(skillDir);
        var pipeDir = Path.Combine(Path.GetTempPath(), $"wizstar-inj-pipes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pipeDir);
        _tempPaths.Add(pipeDir);
        File.WriteAllText(Path.Combine(pipeDir, "flow.yaml"), FourStageRecipeYaml);

        var chat = new ScriptedChatClient([
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "已按 categoryId=202 完成父级类目选品。"))
        ]);

        var catalog = new AgentCatalog(agentsYaml, loggerFactory.CreateLogger<AgentCatalog>());
        var skills = new SkillCatalog(skillDir, loggerFactory.CreateLogger<SkillCatalog>());
        var pipelines = new PipelineCatalog(pipeDir, loggerFactory.CreateLogger<PipelineCatalog>());
        var registry = new ToolRegistry([new BuiltinToolsProvider()], loggerFactory.CreateLogger<ToolRegistry>());
        var approvals = new InMemoryApprovalStore();
        var ledger = new OperationLedger(_dbPath, loggerFactory.CreateLogger<OperationLedger>());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Governance:WriteMode"] = "execute" })
            .Build();
        var invoker = new ToolInvoker(approvals, ledger, config, loggerFactory.CreateLogger<ToolInvoker>());
        var chatProvider = new ChatClientProvider(
            new DummyHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), chat);
        var runner = new AgentRunner(
            catalog, registry, invoker, chatProvider, new ConversationStore(),
            loggerFactory, loggerFactory.CreateLogger<AgentRunner>(), null, skills);

        var metaRow = new SkuProject
        {
            ProjectNo = "T-CTX-1",
            Title = "宠物服装选品任务",
            CategoryName = "母婴宠物 / 宠物生活 / 宠物服饰及配件",
            BatchId = "2026-W48",
            ParentProjectNo = "T-PARENT-0",
            TaskParamsJson = JsonSerializer.Serialize(new
            {
                categoryId = "202",
                categoryPath = "母婴宠物 / 宠物生活 / 宠物服饰及配件",
                categoryIsLeaf = false,
                brandFilter = "不限",
            }),
            TaskPrompt = "优先筛选高毛利防风宠物外套",
        };

        var executor = new AgentPipelineStageExecutor(
            catalog, runner, skills, loggerFactory.CreateLogger<AgentPipelineStageExecutor>(),
            db: null, projectLoader: no => no == "T-CTX-1" ? metaRow : null);

        var recipe = PipelineOrchestrator.ApplyStageSlice(pipelines.Get("composable_test")!, """["scout_ingest"]""");
        var res = await executor.ExecuteAsync(
            new PipelineStageContext(
                "T-CTX-1",
                new PipelineProjectSnapshot("T-CTX-1", "douyin_compass", "composable_test", "scout_ingest", "pending", null),
                recipe,
                recipe.FirstStage!),
            CancellationToken.None);

        Assert.True(res.Success);
        var sentPrompt = Assert.Single(chat.LastUserMessages);
        Assert.Contains("categoryId）：202", sentPrompt);
        Assert.Contains("父级类目（含下级子类目）", sentPrompt);
        Assert.Contains("T-PARENT-0", sentPrompt);
        Assert.Contains("优先筛选高毛利防风宠物外套", sentPrompt);
        Assert.Contains("brandFilter：不限", sentPrompt);
    }

    [Fact]
    public async Task Queue_PreservesFifo_Deduplicates_AndHandlesRestartRecoveryPrompt()
    {
        var queue = new PipelineTaskQueue();
        Assert.True(queue.Enqueue("T-1"));
        Assert.False(queue.Enqueue("T-1"));
        Assert.True(queue.Enqueue("T-2"));
        queue.Remove("T-2");
        Assert.True(queue.Enqueue("T-3"));

        var snapBefore = queue.GetSnapshot();
        Assert.Equal(["T-1", "T-3"], snapBefore.QueuedProjectNos);

        var first = await queue.DequeueNextAsync(CancellationToken.None);
        Assert.Equal("T-1", first);
        Assert.Equal("T-1", queue.GetSnapshot().RunningProjectNo);
        queue.MarkFinished("T-1");

        var second = await queue.DequeueNextAsync(CancellationToken.None);
        Assert.Equal("T-3", second);
        queue.MarkFinished("T-3");

        // 重启恢复挂起列表：未确认前不进入 QueuedProjectNos
        queue.RegisterPendingRecovery([
            new RecoveryTaskItem("T-OLD-1", "旧选品", "composable_test", "可拆可合", "scout_ingest", "罗盘选品", "pending", "女装", DateTime.Now),
            new RecoveryTaskItem("T-OLD-2", "旧上架", "composable_test", "可拆可合", "publish_online", "正式上架", "pending", "男装", DateTime.Now),
        ]);
        Assert.Equal(2, queue.GetSnapshot().PendingRecovery.Count);
        Assert.Empty(queue.GetSnapshot().QueuedProjectNos);

        var added = queue.ApplyRecovery("resume_selected", ["T-OLD-2"]);
        Assert.Equal(1, added);
        Assert.Empty(queue.GetSnapshot().PendingRecovery);
        Assert.Equal(["T-OLD-2"], queue.GetSnapshot().QueuedProjectNos);
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
