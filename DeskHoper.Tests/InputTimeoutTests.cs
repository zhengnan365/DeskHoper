using MonitorSwitch.Services;

internal static class InputTimeoutTests
{
    public static async Task RunAsync()
    {
        var clock = new ManualClock();
        var requests = new InputControlRequests(clock);
        var first = requests.Begin();
        clock.Advance(InputControlRequests.AckTimeout);
        Check(!requests.TryAccept(first.Id, out _), "迟到的确认不能抢在计时器回调之前接管");
        Check(await requests.WaitForTimeoutAsync(first.Generation, default) && !requests.HasPending, "超时后必须允许重新请求");
        var next = requests.Begin();
        Check(!await requests.WaitForTimeoutAsync(first.Generation, default), "旧超时不能撤销新请求");
        Check(requests.TryAccept(next.Id, out var active), "新请求收到及时确认后应生效");
        clock.Advance(InputControlRequests.AckTimeout);
        Check(!await requests.WaitForTimeoutAsync(active, default) && requests.IsCurrent(active), "确认后超时回调不能停止转发");

        var lease = new InputReceiveLease(clock);
        clock.Advance(InputReceiveLease.SilenceLimit / 2);
        Check(lease.Renew(), "快照应延长接收期限");
        clock.Advance(InputReceiveLease.SilenceLimit / 2);
        Check(lease.Renew(), "接收期限应从最新快照开始");
        clock.Advance(InputReceiveLease.SilenceLimit);
        Check(!lease.Renew(), "迟到的快照不能恢复已经失效的接管");
        Check(await lease.WaitForExpiryAsync(default), "静默超时必须触发释放");
        Check(!await lease.WaitForExpiryAsync(default), "接收端超时只能处理一次");
        var stopped = new InputReceiveLease(clock);
        stopped.End();
        clock.Advance(InputReceiveLease.SilenceLimit);
        Check(!stopped.Renew() && !await stopped.WaitForExpiryAsync(default), "显式交回后不能再次触发超时");
        Console.WriteLine("Input request and snapshot timeout tests passed.");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }
}
