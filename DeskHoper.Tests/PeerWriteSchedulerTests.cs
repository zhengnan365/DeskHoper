using MonitorSwitch.Services;

internal static class PeerWriteSchedulerTests
{
    public static async Task RunAsync()
    {
        await FrameOrderAsync();
        await CancellationAsync();
        await FairnessAsync();
    }

    private static async Task FrameOrderAsync()
    {
        var scheduler = new PeerWriteScheduler();
        FrameType[] priority =
        [
            FrameType.Keyboard, FrameType.Mouse, FrameType.InputArm, FrameType.InputAck,
            FrameType.InputReject, FrameType.InputStop, FrameType.InputMode,
            (FrameType)27, (FrameType)28, (FrameType)29, FrameType.Ping, FrameType.Pong,
            FrameType.FileDone, FrameType.FileChunkAck, FrameType.FileCommitted
        ];
        var writes = new List<int>();
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task WriteAsync(FrameType type, int id)
        {
            await scheduler.WaitAsync(type);
            try
            {
                writes.Add(id); // 帧头
                if (id == 1) await finishFirst.Task;
                else await Task.Yield();
                writes.Add(-id); // 帧体
            }
            finally { scheduler.Release(); }
        }

        var first = WriteAsync(FrameType.FileChunk, 1);
        var second = WriteAsync(FrameType.FileChunk, 2);
        var third = WriteAsync(FrameType.FileChunk, 3);
        var urgent = priority.Select((type, i) => WriteAsync(type, i + 4)).ToArray();
        Check(writes.SequenceEqual([1]), "当前文件帧写完前，其他帧不能写入");
        finishFirst.SetResult();
        await Task.WhenAll([first, second, third, .. urgent]).WaitAsync(TimeSpan.FromSeconds(3));

        int[] order = [1, .. Enumerable.Range(4, priority.Length), 2, 3];
        Check(writes.SequenceEqual(order.SelectMany(id => new[] { id, -id })), "帧不能交错，优先帧应插队且同级 FIFO");
        var stats = scheduler.GetWaitStats();
        Check(stats.Priority.Waited == priority.Length && stats.Normal is { Granted: 3, Waited: 2, Pending: 0 },
            "等待统计应区分直接写入和排队写入");
    }

    private static async Task CancellationAsync()
    {
        var scheduler = new PeerWriteScheduler();
        using var cancel = new CancellationTokenSource();
        await scheduler.WaitAsync(FrameType.FileChunk);
        var input = scheduler.WaitAsync(FrameType.Keyboard, cancel.Token);
        var chunk = scheduler.WaitAsync(FrameType.FileChunk, cancel.Token);
        var next = scheduler.WaitAsync(FrameType.Mouse);
        cancel.Cancel();
        Check(input.IsCanceled && chunk.IsCanceled && !next.IsCompleted, "取消必须立即出队，不能释放当前写者");
        Check(scheduler.GetWaitStats().Normal.Pending == 0, "取消后不能残留文件帧");
        scheduler.Release();
        await next.WaitAsync(TimeSpan.FromSeconds(2));
        scheduler.Release();
        Check(scheduler.WaitAsync(FrameType.Ping, cancel.Token).IsCanceled, "已取消的请求不能占用空闲许可");
        await scheduler.WaitAsync(FrameType.FileChunk).WaitAsync(TimeSpan.FromSeconds(2));
        scheduler.Release();
    }

    private static async Task FairnessAsync()
    {
        var scheduler = new PeerWriteScheduler();
        await scheduler.WaitAsync(FrameType.Mouse);
        var chunk = scheduler.WaitAsync(FrameType.FileChunk);
        var inputs = Enumerable.Range(0, 64).Select(_ => scheduler.WaitAsync(FrameType.Mouse)).ToArray();
        scheduler.Release();
        var passed = 0;
        while (!chunk.IsCompleted && passed < inputs.Length)
        {
            await inputs[passed++].WaitAsync(TimeSpan.FromSeconds(2));
            scheduler.Release();
        }
        Check(chunk.IsCompletedSuccessfully && passed is > 0 and <= 16, "持续输入下文件帧最多让行 16 次");
        scheduler.Release();
        foreach (var input in inputs.Skip(passed))
        {
            await input.WaitAsync(TimeSpan.FromSeconds(2));
            scheduler.Release();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
