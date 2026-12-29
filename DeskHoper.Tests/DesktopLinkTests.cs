using MonitorSwitch.Models;
using MonitorSwitch.Services;
using MonitorSwitch.ViewModels;

internal static class DesktopLinkTests
{
    public static async Task RunAsync()
    {
        await SuccessOrderTestAsync();
        await OfflinePrecheckTestAsync();
        await SwitchFailureTestAsync();
        await TakeoverFailureModesTestAsync();
        await CancelTestAsync();
        await ConcurrencyTestAsync();
        await PersistenceAndRenameTestAsync();
        Console.WriteLine("Desktop display/input linkage contract tests passed.");
    }

    private static async Task SuccessOrderTestAsync()
    {
        var steps = new List<string>();
        var coordinator = new ProfileLinkCoordinator();
        var result = await coordinator.ExecuteAsync(new ProfileLinkRequest(
            "笔记本",
            _ => { steps.Add("precheck"); return Task.FromResult(ProfileLinkPrecheckResult.Ready); },
            _ => { steps.Add("switch"); return Task.FromResult(ProfileLinkSwitchResult.Success); },
            _ => { steps.Add("takeover"); return Task.FromResult(ProfileLinkTakeoverResult.Accepted()); }));
        Check(result.Succeeded && result.Status == ProfileLinkStatus.Success, "联动成功必须返回 Success。");
        Check(result.DisplaySwitched && result.InputTakenOver, "成功时显示器已切换且键鼠已接管。");
        Check(steps.SequenceEqual(["precheck", "switch", "takeover"]), "联动顺序必须是预检 -> 切换显示器 -> 发起键鼠接管。");
        Check(result.Message == "已切换到笔记本，并已接管对端键鼠", $"成功提示不清晰：{result.Message}");
    }

    private static async Task OfflinePrecheckTestAsync()
    {
        var switched = false;
        var tookOver = false;
        var coordinator = new ProfileLinkCoordinator();
        var result = await coordinator.ExecuteAsync(new ProfileLinkRequest(
            "笔记本",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Unavailable("对端未连接，未切换显示器")),
            _ => { switched = true; return Task.FromResult(ProfileLinkSwitchResult.Success); },
            _ => { tookOver = true; return Task.FromResult(ProfileLinkTakeoverResult.Accepted()); }));
        Check(result.Status == ProfileLinkStatus.PeerUnavailable && !result.Succeeded, "预检失败必须返回对端不可用。");
        Check(!result.DisplaySwitched && !result.InputTakenOver, "预检失败时不得切换显示器或接管键鼠。");
        Check(!switched && !tookOver, "预检失败时切换和接管委托都不得被调用。");
        Check(result.Message == "对端未连接，未切换显示器", $"预检失败提示不正确：{result.Message}");
    }

    private static async Task SwitchFailureTestAsync()
    {
        var tookOver = false;
        var coordinator = new ProfileLinkCoordinator();
        var result = await coordinator.ExecuteAsync(new ProfileLinkRequest(
            "笔记本",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
            _ => Task.FromResult(ProfileLinkSwitchResult.Failed("投影失败：Windows 未完成切换")),
            _ => { tookOver = true; return Task.FromResult(ProfileLinkTakeoverResult.Accepted()); }));
        Check(result.Status == ProfileLinkStatus.SwitchFailed && !result.Succeeded, "显示器切换失败必须返回 SwitchFailed。");
        Check(!result.DisplaySwitched && !result.InputTakenOver && !tookOver, "显示器切换失败时绝对不能接管键鼠。");
        Check(result.Message.Contains("显示器切换失败") && result.Message.Contains("未接管键鼠"), $"切换失败提示不清晰：{result.Message}");
    }

    private static async Task TakeoverFailureModesTestAsync()
    {
        var coordinator = new ProfileLinkCoordinator();
        ProfileLinkRequest Request(Func<ProfileLinkTakeoverResult> takeover) => new(
            "笔记本",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
            _ => Task.FromResult(ProfileLinkSwitchResult.Success),
            _ => Task.FromResult(takeover()));

        var rejected = await coordinator.ExecuteAsync(Request(() => ProfileLinkTakeoverResult.Rejected("这台没选「共用远端键鼠」")));
        Check(rejected.Status == ProfileLinkStatus.TakeoverRejected && rejected.DisplaySwitched && !rejected.InputTakenOver, "拒绝必须单独归类且显示器已切换。");
        Check(rejected.Message == "已切换到笔记本，但键鼠接管被拒：这台没选「共用远端键鼠」", $"拒绝提示不正确：{rejected.Message}");

        var timedOut = await coordinator.ExecuteAsync(Request(() => ProfileLinkTakeoverResult.TimedOut("对端未及时确认接管")));
        Check(timedOut.Status == ProfileLinkStatus.TakeoverTimeout && timedOut.DisplaySwitched && !timedOut.InputTakenOver, "超时必须单独归类。");
        Check(timedOut.Message.Contains("键鼠接管超时") && timedOut.Message.Contains("本机键鼠可用"), $"超时提示不正确：{timedOut.Message}");

        var disconnected = await coordinator.ExecuteAsync(Request(() => ProfileLinkTakeoverResult.Disconnected("对端已断线")));
        Check(disconnected.Status == ProfileLinkStatus.Disconnected && disconnected.DisplaySwitched && !disconnected.InputTakenOver, "断线必须单独归类。");
        Check(disconnected.Message.Contains("断线") && disconnected.Message.Contains("未接管键鼠"), $"断线提示不正确：{disconnected.Message}");

        var failed = await coordinator.ExecuteAsync(Request(() => ProfileLinkTakeoverResult.Failed("输入钩子启动失败")));
        Check(failed.Status == ProfileLinkStatus.TakeoverFailed && failed.DisplaySwitched && !failed.InputTakenOver, "接管启动失败必须归类为 TakeoverFailed。");
        Check(failed.Message.Contains("键鼠接管失败") && failed.Message.Contains("输入钩子启动失败"), $"失败提示不正确：{failed.Message}");
    }

    private static async Task CancelTestAsync()
    {
        var coordinator = new ProfileLinkCoordinator();
        using (var cancelledBefore = new CancellationTokenSource())
        {
            cancelledBefore.Cancel();
            var switched = false;
            var result = await coordinator.ExecuteAsync(new ProfileLinkRequest(
                "笔记本",
                _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
                _ => { switched = true; return Task.FromResult(ProfileLinkSwitchResult.Success); },
                _ => Task.FromResult(ProfileLinkTakeoverResult.Accepted())), cancelledBefore.Token);
            Check(result.Status == ProfileLinkStatus.Cancelled && !result.DisplaySwitched && !switched, "预检前取消不得切换显示器。");
        }

        using (var cancelledDuringTakeover = new CancellationTokenSource())
        {
            var takeoverStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = coordinator.ExecuteAsync(new ProfileLinkRequest(
                "笔记本",
                _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
                _ => Task.FromResult(ProfileLinkSwitchResult.Success),
                async token =>
                {
                    takeoverStarted.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return ProfileLinkTakeoverResult.Accepted();
                }), cancelledDuringTakeover.Token);
            await takeoverStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancelledDuringTakeover.Cancel();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(3));
            Check(result.Status == ProfileLinkStatus.Cancelled && result.DisplaySwitched && !result.InputTakenOver, "接管阶段取消必须保留已切换状态并报告未接管。");
            Check(result.Message.Contains("联动已取消") && result.Message.Contains("未接管键鼠"), $"取消提示不正确：{result.Message}");
        }

        var explicitCancel = await coordinator.ExecuteAsync(new ProfileLinkRequest(
            "笔记本",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
            _ => Task.FromResult(ProfileLinkSwitchResult.Success),
            _ => Task.FromResult(ProfileLinkTakeoverResult.Cancelled("键鼠联动已取消"))));
        Check(explicitCancel.Status == ProfileLinkStatus.Cancelled && explicitCancel.DisplaySwitched && !explicitCancel.InputTakenOver, "接管返回取消必须映射为 Cancelled。");
    }

    private static async Task ConcurrencyTestAsync()
    {
        var coordinator = new ProfileLinkCoordinator();
        var gate = new TaskCompletionSource<ProfileLinkSwitchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switchCount = 0;
        var first = coordinator.ExecuteAsync(new ProfileLinkRequest(
            "笔记本",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
            async _ =>
            {
                Interlocked.Increment(ref switchCount);
                firstStarted.TrySetResult();
                return await gate.Task;
            },
            _ => Task.FromResult(ProfileLinkTakeoverResult.Accepted())));
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = await coordinator.ExecuteAsync(new ProfileLinkRequest(
            "台式机",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
            _ => { Interlocked.Increment(ref switchCount); return Task.FromResult(ProfileLinkSwitchResult.Success); },
            _ => Task.FromResult(ProfileLinkTakeoverResult.Accepted())));
        Check(second.Status == ProfileLinkStatus.Busy && !second.Succeeded, "并发触发必须返回 Busy 并拒绝第二次切换。");
        Check(second.Message.Contains("已忽略"), $"并发拒绝提示不清晰：{second.Message}");
        Check(coordinator.IsBusy && Volatile.Read(ref switchCount) == 1, "并发触发时第二次不得进入显示器切换。");
        gate.TrySetResult(ProfileLinkSwitchResult.Success);
        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(3));
        Check(firstResult.Succeeded && Volatile.Read(ref switchCount) == 1, "第一次联动必须正常完成。");
        Check(!coordinator.IsBusy, "结束后必须释放并发锁。");
        var third = await coordinator.ExecuteAsync(new ProfileLinkRequest(
            "笔记本",
            _ => Task.FromResult(ProfileLinkPrecheckResult.Ready),
            _ => { Interlocked.Increment(ref switchCount); return Task.FromResult(ProfileLinkSwitchResult.Success); },
            _ => Task.FromResult(ProfileLinkTakeoverResult.Accepted())));
        Check(third.Succeeded && Volatile.Read(ref switchCount) == 2, "前一次完成后必须允许再次联动。");
    }

    private static async Task PersistenceAndRenameTestAsync()
    {
        Check(!new SwitchProfile { Name = "默认" }.LinkInput, "LinkInput 默认必须为 false。");
        var path = Path.Combine(Path.GetTempPath(), $"deskhoper-link-profile-{Guid.NewGuid():N}.json");
        try
        {
            var service = new ProfileService(path);
            var source = new SwitchProfile
            {
                Id = "laptop",
                Name = "笔记本",
                ProjectionMode = ProjectionMode.Extend,
                LinkInput = true,
                Monitors = [new SwitchProfileMonitor { StableId = "A", InputKind = InputSourceKind.UsbC, Input = 16 }]
            };
            await service.SaveAsync([source]);
            var loaded = (await service.LoadAsync()).Single();
            Check(loaded.LinkInput && loaded.Id == "laptop" && loaded.Monitors.Count == 1, "LinkInput=true 必须持久化并在 Normalize 后保留。");

            await service.RenameAsync("笔记本", new SwitchProfile { Id = "laptop", Name = "ThinkPad" });
            var renamed = (await service.LoadAsync()).Single();
            Check(renamed.LinkInput && renamed.Name == "ThinkPad", "ProfileService.RenameAsync 重命名后不得丢失 LinkInput。");

            await service.UpdateAsync(new SwitchProfile { Id = "laptop", Name = "ThinkPad", LinkInput = true, ProjectionMode = ProjectionMode.Duplicate, Monitors = source.Monitors });
            var updated = (await service.LoadAsync()).Single();
            Check(updated.LinkInput && updated.ProjectionMode == ProjectionMode.Duplicate, "ProfileService.UpdateAsync 必须保存 LinkInput。");

            var renameVm = new ProfileViewModel(updated, _ => Task.CompletedTask, service);
            await renameVm.BeginRenameCommand.ExecuteAsync();
            renameVm.EditableName = "工作机";
            await renameVm.CommitRenameCommand.ExecuteAsync();
            var afterVmRename = (await service.LoadAsync()).Single();
            Check(afterVmRename.Name == "工作机" && afterVmRename.LinkInput, "ProfileViewModel.CommitRename 重命名后不得丢失 LinkInput。");

            await File.WriteAllTextAsync(path, "[{\"name\":\"老配置\",\"monitors\":[{\"monitorId\":\"DISPLAY2\",\"input\":16}]}]");
            var legacy = (await service.LoadAsync()).Single();
            Check(!legacy.LinkInput && legacy.Id?.StartsWith("legacy-", StringComparison.Ordinal) == true, "旧 profiles.json 缺少 LinkInput 时必须兼容为 false。");

            await File.WriteAllTextAsync(path, "[{\"name\":\"custom\",\"linkInput\":true,\"monitors\":[]}]");
            var normalized = (await service.LoadAsync()).Single();
            Check(normalized.LinkInput, "Normalize 重建 SwitchProfile 时必须保留 LinkInput。");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
