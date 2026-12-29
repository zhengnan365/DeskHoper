using System.Diagnostics;

namespace MonitorSwitch.Services;

// 按队列累计获准写入的帧。Waited 只计排过队的帧，等待时间不含写入和落盘 ACK。
internal readonly record struct PeerWriteWaitStats(
    int Pending, long Granted, long Waited, TimeSpan TotalWait, TimeSpan MaxWait);

/// 一个许可覆盖完整一帧。只在普通帧等待时计优先帧的连续放行次数。
internal sealed class PeerWriteScheduler
{
    private const int MaxPriorityBurst = 16;
    private readonly object _sync = new();
    private readonly Lane _priority = new();
    private readonly Lane _normal = new();
    private bool _writing;
    private int _priorityBurst;

    // 输入协议占用 20–29，包括尚未命名的扩展控制帧。
    private static bool IsPriority(FrameType type) =>
        (byte)type is >= 20 and <= 29 ||
        type is FrameType.Ping or FrameType.Pong or FrameType.FileDone or FrameType.FileChunkAck or FrameType.FileCommitted;

    public Task WaitAsync(FrameType type, CancellationToken cancellationToken = default)
    {
        var lane = IsPriority(type) ? _priority : _normal;
        lock (_sync)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (_writing) return Enqueue(lane, cancellationToken);

            _writing = true;
            lane.Granted++;
            return Task.CompletedTask;
        }
    }

    private Task Enqueue(Lane lane, CancellationToken token)
    {
        var node = lane.Pending.AddLast(new Waiter());
        node.Value.Cancellation = token.Register(() =>
        {
            lock (_sync)
            {
                if (node.List is null) return; // 已交给写者，由写者负责释放。
                lane.Pending.Remove(node);
                if (_normal.Pending.Count == 0) _priorityBurst = 0;
                node.Value.Ready.SetCanceled(token);
            }
        });
        return node.Value.Ready.Task;
    }

    public void Release()
    {
        lock (_sync)
        {
            var preferPriority = _priority.Pending.Count > 0 &&
                (_normal.Pending.Count == 0 || _priorityBurst < MaxPriorityBurst);
            var lane = preferPriority ? _priority : _normal;
            if (lane.Pending.First is not { } next)
            {
                _writing = false;
                return;
            }

            // 直接把许可交给队首，避免新请求抢占。锁内不能等待正在执行的取消回调。
            lane.Pending.RemoveFirst();
            _priorityBurst = preferPriority && _normal.Pending.Count > 0 ? _priorityBurst + 1 : 0;
            var waiter = next.Value;
            waiter.Cancellation.Unregister();
            var elapsed = Stopwatch.GetElapsedTime(waiter.EnqueuedAt);
            lane.Granted++;
            lane.Waited++;
            lane.TotalWait += elapsed;
            if (elapsed > lane.MaxWait) lane.MaxWait = elapsed;
            waiter.Ready.SetResult();
        }
    }

    public (PeerWriteWaitStats Priority, PeerWriteWaitStats Normal) GetWaitStats()
    {
        lock (_sync) return (_priority.Snapshot(), _normal.Snapshot());
    }

    private sealed class Lane
    {
        public readonly LinkedList<Waiter> Pending = new();
        public long Granted;
        public long Waited;
        public TimeSpan TotalWait;
        public TimeSpan MaxWait;

        public PeerWriteWaitStats Snapshot() => new(Pending.Count, Granted, Waited, TotalWait, MaxWait);
    }

    private sealed class Waiter
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly long EnqueuedAt = Stopwatch.GetTimestamp();
        public CancellationTokenRegistration Cancellation;
    }
}
