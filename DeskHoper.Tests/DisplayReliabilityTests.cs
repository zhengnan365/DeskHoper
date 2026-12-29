using System.Reflection;
using MonitorSwitch.Models;
using MonitorSwitch.Services;
using MonitorSwitch.ViewModels;

static class DisplayReliabilityTests
{
    public static async Task RunAsync()
    {
        var vm = new MainViewModel();
        typeof(MainViewModel).GetField("_profileExecutionService", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(vm, new ProfileExecutionService(new FailedDdc(), new FailedProjection()));
        var target = new ProfileViewModel(new SwitchProfile { Name = "失败实验", Monitors = [new SwitchProfileMonitor { MonitorId = "fake", Input = 16 }], ProjectionMode = ProjectionMode.Extend }, _ => Task.CompletedTask);
        await vm.SwitchProfileCommand.ExecuteAsync(target);
        Check(!vm.Status.StartsWith("已切换") && vm.CurrentProfile is null, "全部失败不得显示已切换或高亮目标");
        vm.RequestShutdown();
        var projectionFailure = new ProfileExecutionResult(new Dictionary<string, DdcOperationResult>(), new ProjectionResult(false, null, "投影失败"));
        Check(!projectionFailure.Succeeded && !projectionFailure.HasAnySuccess, "空显示器集合不能掩盖投影失败");
        Check(!ProjectionService.VerifyProjection(ProjectionMode.Extend, ProjectionMode.Internal).Succeeded, "退出码成功但拓扑不匹配不能视为成功");
        Check(!ProjectionService.VerifyProjection(ProjectionMode.Extend, null).Succeeded, "未知模式不能误报成功");
        var expected = new[] { "AOC|left", "AOC|right" };
        var snapshot = new TopologySnapshot(ProjectionMode.Extend, 3);
        Check(ProjectionService.CanSkipProjection(ProjectionMode.Extend, snapshot, expected, expected), "完整拓扑已匹配时跳过投影");
        Check(!ProjectionService.CanSkipProjection(ProjectionMode.Extend, snapshot, expected, ["AOC|left", "other"]), "模式及数量相同但目标显示器缺失时不能跳过");
        var device = new MonitorDevice { Id = "fake", FriendlyName = "external", WindowsDisplayName = "fake", IsExternal = true, IsDdcSupported = true, CurrentInput = 16 };
        var monitor = new MonitorViewModel(device, new FailedDdc(), new MonitorInputMapping(), _ => { });
        monitor.UpdateFrom(device with { IsDdcSupported = false, CurrentInput = null }, new MonitorInputMapping());
        Check(monitor.IsExternal && monitor.IsOnline && monitor.IsDdcSupported && monitor.CurrentInputValue is null, "临时DDC失败保留连接、能力及卡片，当前值标为未知");
        var unseen = new MonitorViewModel(device with { IsDdcSupported = false, CurrentInput = null }, new FailedDdc(), new MonitorInputMapping(), _ => { });
        Check(unseen.IsExternal && !unseen.IsDdcSupported, "尚未证明DDC可用的外接显示器也保持外接身份");
        Console.WriteLine("Display operation reliability tests passed.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class FailedDdc : IDdcCiService
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<IReadOnlyList<MonitorDevice>> RefreshAsync(IProgress<MonitorDevice>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MonitorDevice>>([]);
        public Task<uint?> ReadInputAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<uint?>(null);
        public Task<DdcOperationResult> SetInputAsync(string id, uint value, CancellationToken cancellationToken = default) => Task.FromResult(new DdcOperationResult(false, 3, 123, TimeSpan.Zero));
    }
    private sealed class FailedProjection : IProjectionService
    {
        public ProjectionMode? CurrentMode => ProjectionMode.Extend;
        public Task<ProjectionMode?> RefreshCurrentModeAsync(CancellationToken cancellationToken = default) => Task.FromResult<ProjectionMode?>(CurrentMode);
        public Task<TopologySnapshot> GetTopologySnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TopologySnapshot(ProjectionMode.Extend, 3));
        public Task<ProjectionResult> ApplyAsync(ProjectionMode mode, CancellationToken cancellationToken = default) => Task.FromResult(new ProjectionResult(false, null, "模拟投影失败"));
    }
}
