using System;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace SmartPhoto.Platform;

/// <summary>
/// 界面线程的 SynchronizationContext：和 <see cref="DispatcherQueueSynchronizationContext"/> 一样，只是界面线程的队列
/// 关掉以后（窗口关了、正在退出）再来的回调直接丢掉。
/// 原来的会在线程池上抛「Failed to enqueue callback on DispatcherQueue」，进程按崩溃结束：后台循环（每 0.5 秒更新状态的那个）
/// 的 await 正好在关窗口时回来就会这样。这时已经没有界面要更新了，丢掉没有影响。
/// </summary>
internal sealed class UiSynchronizationContext : SynchronizationContext
{
    private readonly DispatcherQueueSynchronizationContext _inner;
    private volatile bool _shuttingDown;

    public UiSynchronizationContext(DispatcherQueue queue)
    {
        _inner = new DispatcherQueueSynchronizationContext(queue);
        queue.ShutdownStarting += (_, _) => _shuttingDown = true;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        try { _inner.Post(d, state); }
        catch (InvalidOperationException) when (_shuttingDown) { }
    }

    public override void Send(SendOrPostCallback d, object? state) => _inner.Send(d, state);

    public override SynchronizationContext CreateCopy() => this;
}
