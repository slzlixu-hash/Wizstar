using System.Text.Json;
using Wizstar.Agents.Governance;
using Wizstar.Agents.Tools;
using Wizstar.Api.Tools;
using Wizstar.Contracts;

namespace Wizstar.Tests;

public class CompassCategoryServiceTests
{
    private sealed class LiveFakeCompassProvider(Func<bool, JsonElement> payloadFactory) : IToolProvider
    {
        public int Calls { get; private set; }
        public List<bool> ForceRefreshHistory { get; } = [];

        public IReadOnlyList<ToolDescriptor> ListTools() =>
        [
            new(
                CompassCategoryService.CompassServerId,
                CompassCategoryService.CategoriesToolName,
                "实时拉取类目树",
                """{"type":"object","properties":{"forceRefresh":{"type":"boolean"}}}""",
                RiskLevels.Read)
        ];

        public Task<ToolEnvelope> InvokeAsync(
            ToolDescriptor tool,
            JsonElement arguments,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            Calls++;
            var force = arguments.TryGetProperty("forceRefresh", out var fr) && fr.ValueKind == JsonValueKind.True;
            ForceRefreshHistory.Add(force);
            var data = payloadFactory(force);
            return Task.FromResult(new ToolEnvelope(
                true, data, new ToolUsageInfo("call", 1), null,
                new ToolServerInfo(CompassCategoryService.CompassServerId, "1.0.0", "1.0", 2),
                context.TraceId, false));
        }
    }

    private static JsonElement BuildSampleFlatTree(bool includeSeasonal = false)
    {
        var items = new List<object>
        {
            new { id = "100", name = "服饰内衣", parentId = (string?)null, depth = 0 },
            new { id = "101", name = "女装", parentId = "100", depth = 1 },
            new { id = "200", name = "母婴宠物", parentId = (string?)null, depth = 0 },
            new { id = "201", name = "宠物生活", parentId = "200", depth = 1 },
            new { id = "202", name = "宠物服饰及配件", parentId = "201", depth = 2 },
            new { id = "203", name = "宠物服装", parentId = "202", depth = 3 },
            new { id = "204", name = "宠物雨衣", parentId = "202", depth = 3 },
            new { id = "205", name = "宠物鞋子", parentId = "202", depth = 3 },
        };
        if (includeSeasonal)
        {
            items.Add(new { id = "206", name = "宠物冬装卫衣", parentId = "202", depth = 3 });
        }
        return JsonSerializer.SerializeToElement(new { items });
    }

    [Fact]
    public void BuildTree_SupportsFlatAndNestedShapes()
    {
        var flatTree = CompassCategoryService.BuildTree(BuildSampleFlatTree());
        Assert.Equal(2, flatTree.Roots.Count);
        Assert.Equal(8, flatTree.TotalNodes);
        Assert.Equal(4, flatTree.LeafCount);

        var petRoot = flatTree.Roots.Single(r => r.Id == "200");
        var leaf = petRoot.Children[0].Children[0].Children.Single(c => c.Id == "203");
        Assert.Equal("母婴宠物 / 宠物生活 / 宠物服饰及配件 / 宠物服装", leaf.Path);
        Assert.True(leaf.IsLeaf);
        Assert.False(petRoot.Children[0].Children[0].IsLeaf);

        var nestedJson = JsonSerializer.SerializeToElement(new
        {
            data = new
            {
                items = new[]
                {
                    new
                    {
                        cate_id = 300,
                        cate_name = "鞋靴箱包",
                        children = new[]
                        {
                            new { cate_id = 301, cate_name = "时尚女靴", children = Array.Empty<object>() }
                        }
                    }
                }
            }
        });
        var nestedTree = CompassCategoryService.BuildTree(nestedJson);
        var root = Assert.Single(nestedTree.Roots);
        Assert.Equal("300", root.Id);
        var child = Assert.Single(root.Children);
        Assert.Equal("鞋靴箱包 / 时尚女靴", child.Path);
        Assert.True(child.IsLeaf);
    }

    [Fact]
    public void FuzzySearch_MatchesPetClothesViaSynonymAndMarksConfirmationRequired()
    {
        var tree = CompassCategoryService.BuildTree(BuildSampleFlatTree());

        var result = CompassCategoryService.SearchTree(tree.Roots, "宠物衣服", 10);

        Assert.True(result.RequiresOperatorConfirmation);
        Assert.False(result.ExactLeafMatch);
        Assert.NotEmpty(result.Matches);
        var top = result.Matches[0];
        Assert.Equal("203", top.CategoryId);
        Assert.Equal("宠物服装", top.Name);
        Assert.Contains("宠物生活", top.Path);
        Assert.True(top.IsLeaf);
    }

    [Fact]
    public void ExactUniqueLeafMatch_SetsExactFlagAndSkipsConfirmation()
    {
        var tree = CompassCategoryService.BuildTree(BuildSampleFlatTree());

        var result = CompassCategoryService.SearchTree(tree.Roots, "宠物雨衣", 10);

        Assert.True(result.ExactLeafMatch);
        Assert.False(result.RequiresOperatorConfirmation);
        Assert.NotEmpty(result.Matches);
        Assert.Equal("204", result.Matches[0].CategoryId);
    }

    [Fact]
    public async Task SearchTool_FetchesLiveEveryCallWithoutLongStorageAndKeepsPayloadCompact()
    {
        var callCount = 0;
        var provider = new LiveFakeCompassProvider(_ =>
        {
            callCount++;
            return BuildSampleFlatTree(includeSeasonal: callCount > 1);
        });
        var svc = new CompassCategoryService(provider, LoggerFactoryHolder.Create<CompassCategoryService>());
        var tool = new CompassCategorySearchTool(svc);

        using var args1 = JsonDocument.Parse("""{"keyword":"宠物衣服"}""");
        var env1 = await tool.InvokeAsync(
            tool.Descriptor, args1.RootElement, new ToolContext("scout", "t1", "c1", false), CancellationToken.None);
        Assert.True(env1.Success);
        Assert.True(env1.ToJson().Length < 4000);
        Assert.Equal(1, provider.Calls);
        Assert.False(provider.ForceRefreshHistory[0]);

        using var args2 = JsonDocument.Parse("""{"keyword":"宠物衣服","forceRefresh":true}""");
        var env2 = await tool.InvokeAsync(
            tool.Descriptor, args2.RootElement, new ToolContext("scout", "t2", "c2", false), CancellationToken.None);
        Assert.True(env2.Success);
        Assert.Equal(2, provider.Calls);
        Assert.True(provider.ForceRefreshHistory[1]);
        // 第二次新增了"宠物冬装卫衣"，证明无陈旧缓存，实时反映店铺类目变化
        Assert.Contains("206", env2.Data!.Value.GetRawText());
    }
}
