namespace MonitorSwitch.Services;

internal sealed class DisplayRefreshSchedule
{
    // 相对上一次扫描的间隔：插线后约 1、3、7、15、30 秒检测。
    private static readonly int[] DelaysSeconds = [1, 2, 4, 8, 15];
    private int _attempt;
    private DateTimeOffset? _nextScan;

    public void Request(DateTimeOffset now)
    {
        _attempt = 0;
        _nextScan = now.AddSeconds(DelaysSeconds[0]);
    }

    public bool TryTakeDue(DateTimeOffset now)
    {
        if (_nextScan is not { } due || now < due) return false;
        _attempt++;
        _nextScan = _attempt < DelaysSeconds.Length ? now.AddSeconds(DelaysSeconds[_attempt]) : null;
        return true;
    }
}
