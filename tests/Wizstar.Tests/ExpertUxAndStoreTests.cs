using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Ledger;
using Wizstar.Agents.Profiles;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Skills;
using Wizstar.Agents.Tools;
using Wizstar.Api.Services;
using Wizstar.Api.Skills;
using Wizstar.Contracts;
using Wizstar.Mcp;

namespace Wizstar.Tests;

public sealed class ExpertUxAndStoreTests : IDisposable
{
    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static readonly string[] ExpectedLivePlugins = ["mcp-1688"];
    private static readonly string[] ExpectedLiveSkills = ["price-negotiation-sop"];

    private readonly List<string> _tempPaths = [];
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); } catch { }
            }
        }
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        GC.SuppressFinalize(this);
    }

    private string NewTempFile(string prefix, string ext)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}{ext}");
        _tempPaths.Add(path);
        return path;
    }

    private string NewTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    [Fact]
    public void AgentStore_CreateUpdateDelete_AndProtectsBuiltin()
    {
        var agentsYaml = NewTempFile("wizstar-exp-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: commander
                name: commander
                displayName: 指挥官
                description: 团队调度
                category: 团队调度
                style: 专业
                builtin: true
                systemPrompt: 你是指挥官。
                allowedTools: ["*"]
                maxSteps: 10
                enabled: true
            """);

        var catalog = new AgentCatalog(agentsYaml, LoggerFactoryHolder.Create<AgentCatalog>());
        var store = new AgentStore(catalog, LoggerFactoryHolder.Create<AgentStore>());

        var created = store.Create(new AgentCreateDraft(
            "sunscreen-scout",
            "防晒衣选品专家",
            "专攻夏季防晒服饰榜单分析",
            Category: "选品洞察",
            Style: "简洁",
            Tone: "cyan",
            Avatar: "scout",
            AutoLearnSkill: true));

        Assert.Equal("sunscreen-scout", created.Key);
        Assert.Equal("选品洞察", created.Category);
        Assert.Equal("简洁", created.Style);
        Assert.True(created.AutoLearnSkill);
        Assert.False(created.Builtin);

        var updated = store.Update("sunscreen-scout", new AgentUpdateDraft(
            DisplayName: "夏季防晒选品官",
            Style: "专家",
            MaxSteps: 12));
        Assert.Equal("夏季防晒选品官", updated.DisplayName);
        Assert.Equal("专家", updated.Style);
        Assert.Equal(12, updated.MaxSteps);

        Assert.Throws<ApiException>(() => store.Delete("commander"));
        Assert.True(store.Delete("sunscreen-scout"));
        Assert.Null(catalog.Find("sunscreen-scout"));
    }

    [Fact]
    public void PluginCatalogService_TogglesOnDemandMcpAndClearsBlockingSlice()
    {
        var agentsYaml = NewTempFile("wizstar-plugin-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: custom-pub
                name: custom-pub
                displayName: 上架助手
                description: 微信小店上架
                systemPrompt: 你是上架助手。
                allowedTools: ["builtin.get_workspace_status"]
                maxSteps: 8
                enabled: true
            """);

        var mcpCfg = NewTempFile("wizstar-plugin-mcp", ".json");
        File.WriteAllText(mcpCfg, """
            {
              "mcpServers": {
                "mcp-weixin-shop": {
                  "name": "微信小店",
                  "transport": "http",
                  "url": "http://127.0.0.1:5204",
                  "toolLoading": { "mode": "on_demand", "includeGeneric": true }
                },
                "mcp-1688": {
                  "name": "1688 采购",
                  "transport": "http",
                  "url": "http://127.0.0.1:5207"
                }
              }
            }
            """);

        var policyFile = NewTempFile("wizstar-plugin-policy", ".json");
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = mcpCfg })
            .Build();
        var mcpCatalog = new McpCatalog(cfg, new TestHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        mcpCatalog.GetOrAddState(mcpCatalog.GetConfig("mcp-weixin-shop")!);
        mcpCatalog.GetOrAddState(mcpCatalog.GetConfig("mcp-1688")!);

        var agentCatalog = new AgentCatalog(agentsYaml, LoggerFactoryHolder.Create<AgentCatalog>());
        var agentStore = new AgentStore(agentCatalog, LoggerFactoryHolder.Create<AgentStore>());
        var policyStore = new AgentMcpPolicyStore(policyFile, LoggerFactoryHolder.Create<AgentMcpPolicyStore>());
        policyStore.SetSlice("custom-pub", "mcp-weixin-shop", []);

        var service = new PluginCatalogService(
            mcpCatalog,
            [new BuiltinToolsProvider()],
            agentCatalog,
            agentStore,
            policyStore,
            LoggerFactoryHolder.Create<PluginCatalogService>());

        var updated = service.SetAgentPlugins("custom-pub", ["mcp-weixin-shop", "pack-scratch-note"]);
        Assert.True(updated.First(p => p.Id == "mcp-weixin-shop").Enabled);
        Assert.True(updated.First(p => p.Id == "pack-scratch-note").Enabled);

        var profile = agentCatalog.Find("custom-pub")!;
        Assert.Contains("mcp-weixin-shop.*", profile.AllowedTools);
        Assert.Contains("builtin.search_tools", profile.AllowedTools);
        Assert.Contains("builtin.load_tools", profile.AllowedTools);
        Assert.Contains("builtin.save_scratch_note", profile.AllowedTools);
        Assert.Null(policyStore.GetSlice("custom-pub", "mcp-weixin-shop"));

        var turnedOff = service.SetAgentPlugins("custom-pub", ["pack-scratch-note"]);
        Assert.False(turnedOff.First(p => p.Id == "mcp-weixin-shop").Enabled);
        profile = agentCatalog.Find("custom-pub")!;
        Assert.DoesNotContain("mcp-weixin-shop.*", profile.AllowedTools);
        Assert.DoesNotContain("builtin.search_tools", profile.AllowedTools);
    }

    [Fact]
    public async Task SkillStore_MultiAgentInstall_AllowsInstalledAgentAndRejectsUninstalled()
    {
        var agentsYaml = NewTempFile("wizstar-skill-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: scout
                name: scout
                displayName: 选品专家
                description: 选品
                style: 简洁
                systemPrompt: 你是选品专家。
                allowedTools: ["builtin.get_workspace_status"]
                maxSteps: 6
                enabled: true
              - key: analyst
                name: analyst
                displayName: 数据分析师
                description: 分析
                style: 专家
                systemPrompt: 你是数据分析师。
                allowedTools: ["builtin.get_workspace_status"]
                maxSteps: 6
                enabled: true
              - key: sourcing
                name: sourcing
                displayName: 供应链专家
                description: 找货
                systemPrompt: 你是供应链专家。
                allowedTools: ["builtin.get_workspace_status"]
                maxSteps: 6
                enabled: true
            """);

        var skillDir = NewTempDir("wizstar-skills");
        File.WriteAllText(Path.Combine(skillDir, "trend-test.yaml"), """
            code: trend-test
            name: 趋势选品 SOP
            description: 选品流程
            agent: scout
            category: 选品洞察
            enabled: true
            trigger_mode: chat
            allowed_tools:
              - builtin.get_workspace_status
            prompt: 按步骤输出趋势结论。
            """);

        var agentCatalog = new AgentCatalog(agentsYaml, LoggerFactoryHolder.Create<AgentCatalog>());
        var skillCatalog = new SkillCatalog(skillDir, LoggerFactoryHolder.Create<SkillCatalog>());
        var skillStore = new SkillStore(skillCatalog, agentCatalog, LoggerFactoryHolder.Create<SkillStore>());

        var installed = skillStore.InstallToAgent("trend-test", "analyst");
        Assert.True(SkillRules.AppliesToAgent(installed, "scout"));
        Assert.True(SkillRules.AppliesToAgent(installed, "analyst"));
        Assert.False(SkillRules.AppliesToAgent(installed, "sourcing"));

        var loggerFactory = LoggerFactoryHolder.CreateFactory();
        var scripted = new ScriptedChatClient([
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "已完成趋势分析。")),
            () => new ChatResponse(new ChatMessage(ChatRole.Assistant, "二次测试完成。"))
        ]);
        var dbPath = NewTempFile("wizstar-skill-ledger", ".db");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var runner = new AgentRunner(
            agentCatalog,
            new ToolRegistry([new BuiltinToolsProvider()], loggerFactory.CreateLogger<ToolRegistry>()),
            new ToolInvoker(new InMemoryApprovalStore(), new OperationLedger(dbPath, loggerFactory.CreateLogger<OperationLedger>()), config, loggerFactory.CreateLogger<ToolInvoker>()),
            new ChatClientProvider(new TestHttpClientFactory(), config, loggerFactory.CreateLogger<ChatClientProvider>(), scripted),
            new ConversationStore(),
            loggerFactory,
            loggerFactory.CreateLogger<AgentRunner>(),
            skillCatalog: skillCatalog);

        var okResult = await runner.RunAsync(new AgentRunOptions("analyst", "conv-skill-1", "分析女装趋势", SkillKey: "trend-test"));
        Assert.Equal("completed", okResult.Status);
        Assert.Contains("【沟通风格】请始终保持「专家」", scripted.LastSystemMessages[0], StringComparison.Ordinal);
        Assert.Contains("【当前 Skill SOP · 趋势选品 SOP（trend-test）】", scripted.LastSystemMessages[0], StringComparison.Ordinal);

        await Assert.ThrowsAsync<ApiException>(() =>
            runner.RunAsync(new AgentRunOptions("sourcing", "conv-skill-2", "分析女装趋势", SkillKey: "trend-test")));

        var uninstalled = skillStore.UninstallFromAgent("trend-test", "analyst");
        Assert.True(SkillRules.AppliesToAgent(uninstalled, "scout"));
        Assert.False(SkillRules.AppliesToAgent(uninstalled, "analyst"));
    }

    [Fact]
    public async Task ExpertArchitectService_DesignsBlueprintInLiveAndOfflineModes()
    {
        var agentsYaml = NewTempFile("wizstar-arch-agents", ".yaml");
        File.WriteAllText(agentsYaml, """
            agents:
              - key: sourcing
                name: sourcing
                displayName: 供应链专家
                description: 1688
                systemPrompt: 你是供应链专家。
                allowedTools: ["mcp-1688.*"]
            """);

        var mcpCfg = NewTempFile("wizstar-arch-mcp", ".json");
        File.WriteAllText(mcpCfg, """
            {
              "mcpServers": {
                "mcp-1688": { "name": "1688 采购", "transport": "http", "url": "http://127.0.0.1:5207" }
              }
            }
            """);

        var skillDir = NewTempDir("wizstar-arch-skills");
        File.WriteAllText(Path.Combine(skillDir, "price-negotiation-sop.yaml"), """
            code: price-negotiation-sop
            name: 寻源议价
            agent: sourcing
            category: 供应链与核价
            enabled: true
            prompt: 对比 1688 价格。
            """);

        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:ConfigPath"] = mcpCfg })
            .Build();
        var mcpCatalog = new McpCatalog(cfg, new TestHttpClientFactory(), LoggerFactoryHolder.Create<McpCatalog>());
        mcpCatalog.GetOrAddState(mcpCatalog.GetConfig("mcp-1688")!);
        var agentCatalog = new AgentCatalog(agentsYaml, LoggerFactoryHolder.Create<AgentCatalog>());
        var agentStore = new AgentStore(agentCatalog, LoggerFactoryHolder.Create<AgentStore>());
        var policyStore = new AgentMcpPolicyStore(NewTempFile("wizstar-arch-policy", ".json"), LoggerFactoryHolder.Create<AgentMcpPolicyStore>());
        var pluginCatalog = new PluginCatalogService(
            mcpCatalog,
            [new BuiltinToolsProvider()],
            agentCatalog,
            agentStore,
            policyStore,
            LoggerFactoryHolder.Create<PluginCatalogService>());
        var skillCatalog = new SkillCatalog(skillDir, LoggerFactoryHolder.Create<SkillCatalog>());

        // 1. 离线回退规则引擎
        var offlineChat = new ChatClientProvider(new TestHttpClientFactory(), cfg, LoggerFactoryHolder.Create<ChatClientProvider>());
        var offlineArchitect = new ExpertArchitectService(
            offlineChat, pluginCatalog, skillCatalog, LoggerFactoryHolder.Create<ExpertArchitectService>());

        var offlineRes = await offlineArchitect.DesignAsync(
            [new ArchitectMessage("user", "帮我建一个专注 1688 议价找货的采购专家，风格简洁")],
            null);
        Assert.Equal("offline", offlineRes.Mode);
        Assert.Equal("简洁", offlineRes.Blueprint.Style);
        Assert.Contains("mcp-1688", offlineRes.Blueprint.RecommendedPlugins);
        Assert.Contains("price-negotiation-sop", offlineRes.Blueprint.RecommendedSkills);

        // 2. 在线大模型结构化输出
        var jsonReply = JsonSerializer.Serialize(new
        {
            reply = "已按你的要求构建极速找货专员。",
            blueprint = new
            {
                key = "fast-1688-buyer",
                displayName = "极速找货专员",
                category = "供应链采购",
                style = "专家",
                tone = "green",
                avatar = "sourcing",
                description = "快速在 1688 筛选优质同款供应商。",
                systemPrompt = "你是极速找货专员。",
                recommendedPlugins = new[] { "mcp-1688", "non-existent-plugin" },
                recommendedSkills = new[] { "price-negotiation-sop", "missing-skill" },
                quickPrompts = new[] { "以图搜同款" }
            }
        });
        var liveChat = new ChatClientProvider(
            new TestHttpClientFactory(),
            cfg,
            LoggerFactoryHolder.Create<ChatClientProvider>(),
            new ScriptedChatClient([() => new ChatResponse(new ChatMessage(ChatRole.Assistant, jsonReply))]));
        var liveArchitect = new ExpertArchitectService(
            liveChat, pluginCatalog, skillCatalog, LoggerFactoryHolder.Create<ExpertArchitectService>());

        var liveRes = await liveArchitect.DesignAsync(
            [new ArchitectMessage("user", "建一个极速找货专员")],
            null);
        Assert.Equal("live", liveRes.Mode);
        Assert.Equal("fast-1688-buyer", liveRes.Blueprint.Key);
        Assert.Equal(ExpectedLivePlugins, liveRes.Blueprint.RecommendedPlugins);
        Assert.Equal(ExpectedLiveSkills, liveRes.Blueprint.RecommendedSkills);
    }
}
