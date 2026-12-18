using System.Collections.Concurrent;

namespace Wizstar.Mcp;

/// <summary>
/// MCP 客户端共享连接池：
///  - 按 serverId 复用同一个 McpJsonRpcClient，跨 Agent 共享 Mcp-Session-Id，避免每次 tools/call 重复握手；
///  - 配置指纹变化时平滑替换旧实例并在延后窗口内释放；
///  - 服务停用/离线/移出清单时立即失效并清理旧会话。
/// </summary>
public sealed class McpClientPool(IHttpClientFactory httpFactory, ILogger<McpClientPool> logger) : IDisposable
{
    private sealed record PooledEntry(string Fingerprint, McpJsonRpcClient Client);

    private readonly ConcurrentDictionary<string, PooledEntry> _entries = new(StringComparer.Ordinal);
    private readonly object _replaceLock = new();
    private int _disposed;

    public McpJsonRpcClient GetOrCreate(McpServiceConfig config)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var fingerprint = config.Fingerprint();

        if (_entries.TryGetValue(config.Id, out var existing)
            && string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return existing.Client;
        }

        McpJsonRpcClient? replaced = null;
        McpJsonRpcClient current;
        lock (_replaceLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_entries.TryGetValue(config.Id, out existing)
                && string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return existing.Client;
            }

            current = new McpJsonRpcClient(config.Id, config, httpFactory.CreateClient("mcp"), logger);
            if (_entries.TryGetValue(config.Id, out var old))
            {
                replaced = old.Client;
            }
            _entries[config.Id] = new PooledEntry(fingerprint, current);
        }

        if (replaced is not null)
        {
            ScheduleSafeDispose(replaced);
        }

        return current;
    }

    public void Invalidate(string serverId)
    {
        var key = McpCatalog.NormalizeId(serverId);
        if (key.Length == 0)
        {
            return;
        }

        McpJsonRpcClient? removed = null;
        lock (_replaceLock)
        {
            if (_entries.TryRemove(key, out var entry))
            {
                removed = entry.Client;
            }
        }

        if (removed is not null)
        {
            ScheduleSafeDispose(removed);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<McpJsonRpcClient> all;
        lock (_replaceLock)
        {
            all = _entries.Values.Select(e => e.Client).ToList();
            _entries.Clear();
        }

        foreach (var client in all)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
            }
        }
    }

    private static void ScheduleSafeDispose(McpJsonRpcClient client)
    {
        // 给在途请求短暂缓冲窗口后再释放，避免配置热更新瞬间切断正在执行的 HTTP 调用
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                client.Dispose();
            }
            catch
            {
            }
        });
    }
}
