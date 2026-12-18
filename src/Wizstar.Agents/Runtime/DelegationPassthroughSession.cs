using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Wizstar.Agents.Runtime;

/// <summary>单次直通委派的交付载荷。</summary>
public sealed record DelegationPassthroughPayload(
    string TargetAgentKey,
    string TargetDisplayName,
    string Output);

/// <summary>
/// 单次指挥官运行期内的直通委派会话（AsyncLocal 隔离）：
/// 当指挥官调用 <c>delegate__dispatch_agent(..., passthrough=true)</c> 且当轮仅触发这 1 次工具调用并成功产出文本时，
/// <see cref="DelegationPassthroughChatClient"/> 直接向模型调用方流式交付专员输出，省去指挥官二次复述的 LLM 往返。
/// </summary>
public sealed class DelegationPassthroughSession
{
    private static readonly AsyncLocal<DelegationPassthroughSession?> CurrentSession = new();

    private DelegationPassthroughPayload? _pendingHandoff;
    private int _callsInCurrentTurn;

    public static DelegationPassthroughSession? Current => CurrentSession.Value;

    public static IDisposable Push(DelegationPassthroughSession session)
    {
        var previous = CurrentSession.Value;
        CurrentSession.Value = session;
        return new Scope(previous);
    }

    /// <summary>记录当前工具轮次内发生了一次普通工具调用（或多工具混用时阻止直通短路）。</summary>
    public void RecordToolInvocation()
    {
        _callsInCurrentTurn++;
        if (_callsInCurrentTurn > 1)
        {
            _pendingHandoff = null;
        }
    }

    /// <summary>记录当轮唯一委派的直通结果；若同轮已有其它工具调用则不启用直通。</summary>
    public void RecordPassthrough(string targetAgentKey, string targetDisplayName, string output)
    {
        if (string.IsNullOrWhiteSpace(output) || _callsInCurrentTurn > 1)
        {
            return;
        }

        _pendingHandoff = new DelegationPassthroughPayload(targetAgentKey, targetDisplayName, output);
    }

    /// <summary>尝试消费本轮挂起的直通交付；无论成功与否均重置本轮计数。</summary>
    public bool TryConsumePendingHandoff(out DelegationPassthroughPayload? payload)
    {
        var singleCall = _callsInCurrentTurn <= 1;
        payload = singleCall ? _pendingHandoff : null;
        _pendingHandoff = null;
        _callsInCurrentTurn = 0;
        return payload is not null;
    }

    private sealed class Scope(DelegationPassthroughSession? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentSession.Value = previous;
        }
    }
}

/// <summary>
/// 委派直通客户端：在 <see cref="FunctionInvokingChatClient"/> 与下游客户端之间拦截，
/// 若上一工具轮次已通过 <c>passthrough=true</c> 完成单一专员交付，直接输出专员正文，跳过指挥官二次改写回合。
/// </summary>
public sealed class DelegationPassthroughChatClient(
    IChatClient innerClient,
    DelegationPassthroughSession session) : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (session.TryConsumePendingHandoff(out var payload) && payload is not null)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, payload.Output)));
        }

        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (session.TryConsumePendingHandoff(out var payload) && payload is not null)
        {
            return SingleMessageStreamAsync(payload.Output, cancellationToken);
        }

        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> SingleMessageStreamAsync(
        string text,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        await Task.CompletedTask;
    }

#pragma warning disable CA2215 // 底层 Client 由 ChatClientProvider 缓存并复用，此处绝不释放 InnerClient。
    protected override void Dispose(bool disposing)
    {
        // intentionally no-op
    }
#pragma warning restore CA2215
}
