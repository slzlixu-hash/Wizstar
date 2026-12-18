namespace Wizstar.Api.Pipelines;

/// <summary>服务重启时扫描到的未完成任务摘要，等待操作者决定是否恢复入队。</summary>
public sealed record RecoveryTaskItem(
    string Id,
    string Title,
    string? PipelineId,
    string? PipelineName,
    string? CurrentStage,
    string? CurrentStageName,
    string StageStatus,
    string? Category,
    DateTime UpdatedAt);

/// <summary>后台流水线 FIFO 队列实时快照。</summary>
public sealed record PipelineQueueSnapshot(
    string BootId,
    bool Paused,
    string? RunningProjectNo,
    IReadOnlyList<string> QueuedProjectNos,
    IReadOnlyList<RecoveryTaskItem> PendingRecovery);

/// <summary>
/// 流水线 FIFO 串行调度队列（并发度=1）：
/// - 新建或手动「加入队列」的任务按先进先出顺序排队；
/// - 暂停、终止、删除时自动从队列与待恢复列表移出；
/// - 服务重启时仅登记未完成旧任务到 <see cref="PendingRecovery"/>，等待前端操作者明确授权后才继续跑，绝不悄悄偷跑旧单。
/// </summary>
public sealed class PipelineTaskQueue
{
    private readonly object _sync = new();
    private readonly List<string> _queued = [];
    private readonly List<RecoveryTaskItem> _pendingRecovery = [];
    private readonly SemaphoreSlim _signal = new(0);
    private string? _running;
    private bool _paused;

    public string BootId { get; } = Guid.NewGuid().ToString("N")[..8];

    public bool Enqueue(string projectNo)
    {
        var id = (projectNo ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            return false;
        }

        lock (_sync)
        {
            _pendingRecovery.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(_running, id, StringComparison.OrdinalIgnoreCase)
                || _queued.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            _queued.Add(id);
        }

        _signal.Release();
        return true;
    }

    public void Remove(string projectNo)
    {
        var id = (projectNo ?? string.Empty).Trim();
        if (id.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            _queued.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            _pendingRecovery.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void SetPaused(bool paused)
    {
        var shouldSignal = false;
        lock (_sync)
        {
            _paused = paused;
            shouldSignal = !paused && _queued.Count > 0;
        }

        if (shouldSignal)
        {
            _signal.Release();
        }
    }

    public void RegisterPendingRecovery(IEnumerable<RecoveryTaskItem> items)
    {
        lock (_sync)
        {
            _pendingRecovery.Clear();
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.Id)
                    && !_queued.Any(q => string.Equals(q, item.Id, StringComparison.OrdinalIgnoreCase))
                    && !string.Equals(_running, item.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingRecovery.Add(item);
                }
            }
        }
    }

    public int ApplyRecovery(string action, IReadOnlyList<string>? projectNos)
    {
        var act = (action ?? string.Empty).Trim().ToLowerInvariant();
        List<string> toEnqueue = [];

        lock (_sync)
        {
            if (act is "resume_all" or "all")
            {
                toEnqueue.AddRange(_pendingRecovery.Select(r => r.Id));
            }
            else if (act is "resume_selected" or "selected")
            {
                var wanted = new HashSet<string>(
                    (projectNos ?? []).Select(x => (x ?? string.Empty).Trim()).Where(x => x.Length > 0),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var item in _pendingRecovery)
                {
                    if (wanted.Contains(item.Id))
                    {
                        toEnqueue.Add(item.Id);
                    }
                }
            }

            _pendingRecovery.Clear();

            var added = 0;
            foreach (var id in toEnqueue)
            {
                if (!string.Equals(_running, id, StringComparison.OrdinalIgnoreCase)
                    && !_queued.Any(q => string.Equals(q, id, StringComparison.OrdinalIgnoreCase)))
                {
                    _queued.Add(id);
                    added++;
                }
            }

            if (added > 0 && !_paused)
            {
                _signal.Release();
            }
            return added;
        }
    }

    public async Task<string> DequeueNextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_sync)
            {
                if (!_paused && _queued.Count > 0)
                {
                    var next = _queued[0];
                    _queued.RemoveAt(0);
                    _running = next;
                    return next;
                }
            }

            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public void MarkFinished(string projectNo)
    {
        lock (_sync)
        {
            if (string.Equals(_running, projectNo, StringComparison.OrdinalIgnoreCase))
            {
                _running = null;
            }
        }
    }

    public PipelineQueueSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new PipelineQueueSnapshot(
                BootId,
                _paused,
                _running,
                _queued.ToList(),
                _pendingRecovery.ToList());
        }
    }
}
