using MonitorSwitch.Models;
using MonitorSwitch.Services;

internal static class EdgeHandoffTests
{
    internal static void Run()
    {
        var desktop = new DisplayBounds(-1920, -100, 3840, 1081);
        var edge = new EdgeHandoffService();
        ushort? Sample(int x, long at, bool held = false) => edge.Sample(InputEdge.Right, desktop, x, 440, held, at);
        Check(Sample(1919, 0) is null && Sample(1919, 500) is null, "启用时已经贴边不能触发");
        Sample(-500, 550);
        Check(Sample(-1, 600) is null && Sample(-1, 1000) is null, "本机屏幕接缝不能切换");
        Check(Sample(1919, 1100) is null && Sample(1919, 1300) is null, "短暂停留不能穿越");
        Check(Sample(1919, 1350) == 32768, "右边缘停留后应传递归一化的纵向中点");
        Check(Sample(1919, 1700) is null && Sample(1919, 2100) is null, "必须离开边缘后才能再次触发");
        Sample(0, 2200);
        Sample(1919, 2300);
        Check(Sample(1919, 2600, true) is null && Sample(1919, 3000) is null, "拖动及松开时不得交接");
        var other = new DisplayBounds(-1440, 0, 1440, 901);
        Check(EdgeHandoffService.EntryPoint(InputEdge.Left, other, 32768) == (-1428, 450), "跨分辨率交接应进入目标边缘内侧");
        Check(EdgeHandoffService.EntryPoint(InputEdge.Right, other, ushort.MaxValue) == (-13, 900), "最下端坐标必须在屏幕内");
        Console.WriteLine("Edge handoff tests passed.");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
