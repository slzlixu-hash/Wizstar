using System.Collections.Concurrent;

namespace Wizstar.Mcp;

public sealed record McpGateMetrics(
    int ActiveCalls,
    int QueuedCalls,
    int MaxConcurrency,
    int MinIntervalMs);

public sealed record McpGateAcquireResult(
    bool Acquired,
    McpGateLease? Lease,
    string? RejectReason)
{
    public static McpGateAcquireResult Ok(McpGateLease lease) => new(true, lease, null);

    public static McpGateAcquireResult Rejected(string reason) => new(false, null, reason);
}

public sealed class McpGateLease : IAsyncDisposable
{
    private readonly Action _onRelease;
    private int _released;

    internal McpGateLease(Action onRelease)
    {
        _onRelease = onRelease;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _onRelease();
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// 平台级 MCP 并发与冷却门控（按 serverId 隔离）：
///  - 多个 Agent（或批处理任务）并发调用同一个 MCP 服务时，按 MaxConcurrency 平滑排队；
///  - 支持 MinIntervalMs 冷却节拍（如 mcp-1688 / mcp-douyin-compass 防止抢 Tab 或触发滑块风控）；
///  - 支持 MaxQueueDepth 与 QueueTimeoutMs 保护，避免雪崩阻塞。
/// </summary>
public sealed class McpExecutionGate : IDisposable
{
    private sealed class ServerGateSlot : IDisposable
    {
        private readonly object _configLock = new();
        private readonly SemaphoreSlim _pacingLock = new(1, 1);
        private SemaphoreSlim _concurrencySem;
        private McpConcurrencyConfig _config;
        private long _lastFinishedUtcMs;
        private int _activeCalls;
        private int _queuedCalls;

        public ServerGateSlot(McpConcurrencyConfig config)
        {
            _config = config.Normalize();
            _concurrencySem = new SemaphoreSlim(_config.MaxConcurrency, _config.MaxConcurrency);
        }

        public McpConcurrencyConfig Config
        {
            get { lock (_configLock) { return _config; } }
        }

        public McpGateMetrics SnapshotMetrics()
        {
            var cfg = Config;
            return new McpGateMetrics(
                Math.Max(0, Volatile.Read(ref _activeCalls)),
                Math.Max(0, Volatile.Read(ref _queuedCalls)),
                cfg.MaxConcurrency,
                cfg.MinIntervalMs);
        }

        public void EnsureConfig(McpConcurrencyConfig? desired)
        {
            var normalized = (desired ?? new McpConcurrencyConfig()).Normalize();
            SemaphoreSlim? oldSem = null;
            lock (_configLock)
            {
                if (_config.MaxConcurrency == normalized.MaxConcurrency
                    && _config.MinIntervalMs == normalized.MinIntervalMs
                    && _config.QueueTimeoutMs == normalized.QueueTimeoutMs
                    && _config.MaxQueueDepth == normalized.MaxQueueDepth)
                {
                    return;
                }

                if (_config.MaxConcurrency != normalized.MaxConcurrency)
                {
                    oldSem = _concurrencySem;
                    _concurrencySem = new SemaphoreSlim(normalized.MaxConcurrency, normalized.MaxConcurrency);
                }
                _config = normalized;
            }

            if (oldSem is not null)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    try { oldSem.Dispose(); } catch { }
                });
            }
        }

        public async Task<McpGateAcquireResult> TryAcquireAsync(string serverId, CancellationToken ct)
        {
            var cfg = Config;
            SemaphoreSlim sem;
            lock (_configLock)
            {
                sem = _concurrencySem;
            }

            var queued = Interlocked.Increment(ref _queuedCalls);
            if (queued > cfg.MaxQueueDepth)
            {
                Interlocked.Decrement(ref _queuedCalls);
                return McpGateAcquireResult.Rejected(
                    $"服务 {serverId} 当前排队请求过多（队列上限 {cfg.MaxQueueDepth}），请稍后重试");
            }

            var acquiredSem = false;
            try
            {
                acquiredSem = await sem.WaitAsync(cfg.QueueTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Interlocked.Decrement(ref _queuedCalls);
                throw;
            }
            catch (ObjectDisposedException)
            {
                Interlocked.Decrement(ref _queuedCalls);
                return McpGateAcquireResult.Rejected($"服务 {serverId} 并发配额正在刷新，请重试");
            }

            Interlocked.Decrement(ref _queuedCalls);
            if (!acquiredSem)
            {
                return McpGateAcquireResult.Rejected(
                    $"服务 {serverId} 排队等待超过 {cfg.QueueTimeoutMs}ms（最大并发 {cfg.MaxConcurrency}），请稍后重试");
            }

            if (cfg.MinIntervalMs > 0)
            {
                try
                {
                    await _pacingLock.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var lastMs = Interlocked.Read(ref _lastFinishedUtcMs);
                        if (lastMs > 0)
                        {
                            var elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lastMs;
                            var waitMs = cfg.MinIntervalMs - elapsed;
                            if (waitMs > 0)
                            {
                                await Task.Delay((int)waitMs, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        _pacingLock.Release();
                    }
                }
                catch
                {
                    try { sem.Release(); } catch { }
                    throw;
                }
            }

            Interlocked.Increment(ref _activeCalls);
            return McpGateAcquireResult.Ok(new McpGateLease(() =>
            {
                Interlocked.Exchange(ref _lastFinishedUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                Interlocked.Decrement(ref _activeCalls);
                try { sem.Release(); } catch { }
            }));
        }

        public void Dispose()
        {
            try { _concurrencySem.Dispose(); } catch { }
            try { _pacingLock.Dispose(); } catch { }
        }
    }

    private readonly ConcurrentDictionary<string, ServerGateSlot> _slots = new(StringComparer.Ordinal);

    public Task<McpGateAcquireResult> TryAcquireAsync(
        string serverId,
        McpConcurrencyConfig? config,
        CancellationToken ct = default)
    {
        var key = McpCatalog.NormalizeId(serverId);
        var slot = _slots.GetOrAdd(key, _ => new ServerGateSlot(config ?? new McpConcurrencyConfig()));
        slot.EnsureConfig(config);
        return slot.TryAcquireAsync(key, ct);
    }

    public McpGateMetrics GetMetrics(string serverId, McpConcurrencyConfig? config = null)
    {
        var key = McpCatalog.NormalizeId(serverId);
        if (_slots.TryGetValue(key, out var slot))
        {
            if (config is not null) slot.EnsureConfig(config);
            return slot.SnapshotMetrics();
        }

        var normalized = (config ?? new McpConcurrencyConfig()).Normalize();
        return new McpGateMetrics(0, 0, normalized.MaxConcurrency, normalized.MinIntervalMs);
    }

    public void Dispose()
    {
        foreach (var slot in _slots.Values)
        {
            slot.Dispose();
        }
        _slots.Clear();
    }
}
