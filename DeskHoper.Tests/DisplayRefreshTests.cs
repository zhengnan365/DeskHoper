using MonitorSwitch.Services;

static class DisplayRefreshTests
{
    public static void Run()
    {
        var schedule = new DisplayRefreshSchedule();
        var now = DateTimeOffset.UnixEpoch;
        Check(!schedule.TryTakeDue(now), "空闲时不得扫描显示器");
        schedule.Request(now);
        Check(!schedule.TryTakeDue(now.AddMilliseconds(999)), "插线后先等待设备稳定");
        Check(schedule.TryTakeDue(now.AddSeconds(1)), "插线一秒后自动发现显示器，包括尚无 DDC 读取结果的设备");
        Check(!schedule.TryTakeDue(now.AddSeconds(1)), "同一时刻不得重复扫描");
        foreach (var seconds in new[] { 3, 7, 15, 30 })
            Check(schedule.TryTakeDue(now.AddSeconds(seconds)), "设备尚未准备好时继续延迟重试");
        Check(!schedule.TryTakeDue(now.AddHours(1)), "重试结束后不得持续整表扫描");
        schedule.Request(now.AddHours(2));
        schedule.Request(now.AddHours(2).AddMilliseconds(500));
        Check(!schedule.TryTakeDue(now.AddHours(2).AddSeconds(1)), "连续设备事件应合并防抖");
        Check(schedule.TryTakeDue(now.AddHours(2).AddMilliseconds(1500)), "新插线事件应重新开启重试窗口");
        Console.WriteLine("Display connection refresh tests passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
