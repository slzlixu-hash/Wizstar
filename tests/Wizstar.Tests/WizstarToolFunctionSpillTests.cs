using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Wizstar.Agents.Runtime;
using Wizstar.Agents.Tools;
using Wizstar.Contracts;
using Wizstar.Data.Llm;

namespace Wizstar.Tests;

public class WizstarToolFunctionSpillTests
{
    [Fact]
    public async Task BelowDefault16000Threshold_ReturnsVerbatimWithoutSpilling()
    {
        using var store = new ResultSpillStore();
        var items = Enumerable.Range(1, 30)
            .Select(i => new { id = i, title = $"短结果商品_{i}" })
            .ToArray();
        var raw = EnvelopeJson.Ok(JsonSerializer.SerializeToElement(new { items }, ToolEnvelope.WireOptions), "tr-1");
        Assert.True(raw.Length < WizstarToolFunction.DefaultMaxResultChars);

        var fn = new WizstarToolFunction(
            "mcp-douyin-compass__get_compass_product_rank",
            "test",
            "{}",
            (_, _) => Task.FromResult(raw),
            WizstarToolFunction.DefaultMaxResultChars,
            store);

        var output = (await fn.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString();
        Assert.Equal(raw, output);
    }

    [Fact]
    public async Task AboveDefault16000Threshold_SpillsAndTruncatesStrictlyAtJsonArrayBoundary()
    {
        using var store = new ResultSpillStore();
        var top = Enumerable.Range(1, 200)
            .Select(i => new
            {
                rank = i,
                productId = $"370000{i:D4}",
                title = $"2026新款宠物秋冬保暖加绒棉衣防风背心第{i}款",
                priceCents = 2990 + i * 10,
                salesIndex = 10000 - i * 15
            })
            .ToArray();
        var envelopeJson = EnvelopeJson.Ok(
            JsonSerializer.SerializeToElement(new { total = 200, top }, ToolEnvelope.WireOptions),
            "tr-200",
            serverName: "mcp-douyin-compass");
        Assert.True(envelopeJson.Length > 16000);

        var fn = new WizstarToolFunction(
            "mcp-douyin-compass__get_compass_product_rank",
            "rank",
            "{}",
            (_, _) => Task.FromResult(envelopeJson),
            spillStore: store);

        var output = (await fn.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString();
        Assert.NotNull(output);
        Assert.True(output!.Length <= 16000, $"Spill envelope length {output.Length} exceeded 16000");

        using var doc = JsonDocument.Parse(output);
        var root = doc.RootElement;
        var resultRef = root.GetProperty("resultRef").GetString();
        Assert.Matches("^res_[0-9a-f]{12}$", resultRef);
        Assert.Equal(envelopeJson.Length, root.GetProperty("totalChars").GetInt32());
        Assert.Equal(200, root.GetProperty("totalItems").GetInt32());
        Assert.True(root.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(1800, root.GetProperty("ttlSeconds").GetInt32());

        var summary = root.GetProperty("summary");
        Assert.Equal("mcp-douyin-compass__get_compass_product_rank", summary.GetProperty("toolName").GetString());
        Assert.Equal("top", summary.GetProperty("itemsKey").GetString());

        var preview = root.GetProperty("preview");
        Assert.Equal(JsonValueKind.Array, preview.ValueKind);
        var previewCount = preview.GetArrayLength();
        Assert.True(previewCount > 0 && previewCount <= 25);
        Assert.Equal(previewCount, summary.GetProperty("previewCount").GetInt32());
        // 每个预览元素必须是完整对象（含所有字段）
        foreach (var item in preview.EnumerateArray())
        {
            Assert.True(item.TryGetProperty("productId", out _));
            Assert.True(item.TryGetProperty("title", out _));
            Assert.True(item.TryGetProperty("priceCents", out _));
        }

        // 完整数据可在 ResultSpillStore 中查回
        var lookup = await store.TryGetAsync(resultRef);
        Assert.Equal(SpillLookupStatus.Found, lookup.Status);
        Assert.Equal(200, lookup.Entry!.TotalItems);
    }

    [Fact]
    public async Task ConfigurableThreshold_RespectsCustomLimitAndChatClientProviderResolution()
    {
        using var store = new ResultSpillStore();
        var items = Enumerable.Range(1, 60)
            .Select(i => new { id = i, name = $"宠物服饰测试款_{i:D2}_加厚款" })
            .ToArray();
        var raw = JsonSerializer.Serialize(new { items }, ToolEnvelope.WireOptions);
        Assert.InRange(raw.Length, 1500, 16000);

        // 自定义阈值 1200：触发暂存且最终输出严格 <= 1200
        var fn = new WizstarToolFunction(
            "custom__list",
            "desc",
            "{}",
            (_, _) => Task.FromResult(raw),
            maxResultChars: 1200,
            spillStore: store);

        var output = (await fn.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString()!;
        Assert.True(output.Length <= 1200, $"Expected <= 1200, got {output.Length}");
        using var doc = JsonDocument.Parse(output);
        Assert.True(doc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(60, doc.RootElement.GetProperty("totalItems").GetInt32());

        // 验证 ChatClientProvider.GetEffectiveMaxResultChars 配置优先级与误配 <= 0 兜底
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LLM:MaxResultChars"] = "9500" })
            .Build();
        var providerFromConfig = new ChatClientProvider(
            new DummyHttpFactory(),
            cfg,
            LoggerFactoryHolder.Create<ChatClientProvider>());
        Assert.Equal(9500, providerFromConfig.GetEffectiveMaxResultChars());

        var providerFromSettings = new ChatClientProvider(
            new DummyHttpFactory(),
            cfg,
            LoggerFactoryHolder.Create<ChatClientProvider>(),
            runtimeSettings: new StubSettingsProvider(new LlmRuntimeSettings("deepseek", "https://example.invalid/v1", "m", null, MaxResultChars: 24000)));
        Assert.Equal(24000, providerFromSettings.GetEffectiveMaxResultChars("scout"));

        var providerInvalid = new ChatClientProvider(
            new DummyHttpFactory(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["LLM:MaxResultChars"] = "0" }).Build(),
            LoggerFactoryHolder.Create<ChatClientProvider>(),
            runtimeSettings: new StubSettingsProvider(new LlmRuntimeSettings("deepseek", "https://example.invalid/v1", "m", null, MaxResultChars: -10)));
        Assert.Equal(16000, providerInvalid.GetEffectiveMaxResultChars());
    }

    [Fact]
    public async Task NonArrayJsonAndPlainText_SpillSafelyAsValidJsonWithinBudget()
    {
        using var store = new ResultSpillStore();
        var plainText = string.Concat(Enumerable.Repeat("这是一段包含中文和\"引号\"以及\\斜杠的超长文本。\n", 120));
        var fn = new WizstarToolFunction(
            "plain__dump",
            "plain",
            "{}",
            (_, _) => Task.FromResult(plainText),
            maxResultChars: 900,
            spillStore: store);

        var output = (await fn.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString()!;
        Assert.True(output.Length <= 900, $"Expected <= 900, got {output.Length}");

        using var doc = JsonDocument.Parse(output);
        Assert.Equal(0, doc.RootElement.GetProperty("totalItems").GetInt32());
        Assert.False(doc.RootElement.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("preview").ValueKind);
        var refId = doc.RootElement.GetProperty("resultRef").GetString();
        Assert.False(string.IsNullOrWhiteSpace(refId));
        Assert.Equal(plainText, (await store.TryGetAsync(refId)).Entry!.RawContent);
    }

    [Fact]
    public async Task QueryResultFunction_DoesNotReSpill_WhenExceedingThreshold()
    {
        using var store = new ResultSpillStore();
        var largeQueryOutput = EnvelopeJson.Ok(
            JsonSerializer.SerializeToElement(new
            {
                resultRef = "res_existing1234",
                totalItems = 200,
                totalMatched = 50,
                offset = 0,
                limit = 50,
                hasMore = false,
                format = "json",
                items = Enumerable.Range(1, 50).Select(i => new { id = i, desc = new string('x', 80) }).ToArray()
            }, ToolEnvelope.WireOptions),
            "tr-q");
        Assert.True(largeQueryOutput.Length > 1500);

        var fn = new WizstarToolFunction(
            "builtin__query_result",
            "query",
            "{}",
            (_, _) => Task.FromResult(largeQueryOutput),
            maxResultChars: 1500,
            spillStore: store,
            disableSpill: true);

        var output = (await fn.InvokeAsync(new AIFunctionArguments(), CancellationToken.None))?.ToString()!;
        Assert.True(output.Length <= 1500, $"Expected <= 1500, got {output.Length}");

        using var doc = JsonDocument.Parse(output);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        var data = doc.RootElement.GetProperty("data");
        // 未二次生成新的 resultRef
        Assert.Equal("res_existing1234", data.GetProperty("resultRef").GetString());
        Assert.True(data.GetProperty("hasMore").GetBoolean());
        Assert.True(data.GetProperty("truncatedAtArrayBoundary").GetBoolean());
        Assert.True(data.GetProperty("items").GetArrayLength() < 50);
    }

    [Fact]
    public void LlmRuntimeDefaults_HasDefault16000_AndAcceptsCustomValue()
    {
        var d1 = new LlmRuntimeDefaults(0.7, 2048, 120);
        Assert.Equal(16000, d1.MaxResultChars);

        var d2 = new LlmRuntimeDefaults(0.5, 4096, 60, 32000);
        Assert.Equal(32000, d2.MaxResultChars);
    }

    private sealed class DummyHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubSettingsProvider(LlmRuntimeSettings? settings) : ILlmRuntimeSettingsProvider
    {
        public LlmRuntimeSettings? GetCurrent() => settings;
    }
}
