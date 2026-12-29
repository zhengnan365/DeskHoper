using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using MonitorSwitch.Models;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

public sealed class ProjectionService : IProjectionService
{
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly MonitorIdentityService _identityService = new();
    public ProjectionMode? CurrentMode { get; private set; }

    public async Task<ProjectionMode?> RefreshCurrentModeAsync(CancellationToken cancellationToken = default)
    {
        CurrentMode = await Task.Run(() => TakeSnapshot(cancellationToken).Mode, cancellationToken);
        await AppLogger.InfoAsync($"QueryDisplayConfig topology={(CurrentMode?.ToString() ?? "Unknown")}");
        return CurrentMode;
    }

    public Task<TopologySnapshot> GetTopologySnapshotAsync(CancellationToken cancellationToken = default) => Task.Run(() => TakeSnapshot(cancellationToken), cancellationToken);

    // 投影按钮保留强制执行，用于恢复 Windows 未重新启用的显示路径。
    public Task<ProjectionResult> ApplyAsync(ProjectionMode mode, CancellationToken cancellationToken = default) => ApplyCoreAsync(mode, null, cancellationToken);

    public Task<ProjectionResult> ApplyIfNeededAsync(ProjectionMode mode, IReadOnlyCollection<string> expectedMonitorIds, CancellationToken cancellationToken = default) => ApplyCoreAsync(mode, expectedMonitorIds, cancellationToken);

    private async Task<ProjectionResult> ApplyCoreAsync(ProjectionMode mode, IReadOnlyCollection<string>? expectedMonitorIds, CancellationToken cancellationToken)
    {
        if (mode == ProjectionMode.Unchanged) return ProjectionResult.NoChange;
        var argument = GetDisplaySwitchArgument(mode)!;
        await _applyGate.WaitAsync(cancellationToken);
        try
        {
            if (expectedMonitorIds is not null)
            {
                var snapshot = await GetTopologySnapshotAsync(cancellationToken);
                var activeIds = await Task.Run(ReadActiveMonitorIds, cancellationToken);
                if (CanSkipProjection(mode, snapshot, expectedMonitorIds, activeIds))
                {
                    CurrentMode = snapshot.Mode;
                    await AppLogger.InfoAsync($"Projection already matches mode={mode} activePaths={snapshot.ActivePathCount}; skipped");
                    return new ProjectionResult(true, CurrentMode);
                }
            }
            await AppLogger.InfoAsync($"Projection request mode={mode} argument={argument}");
            var executable = Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe");
            using var process = Process.Start(new ProcessStartInfo(executable, argument) { UseShellExecute = false, CreateNoWindow = true });
            if (process is null) return new ProjectionResult(false, null, "无法启动 Windows 投影切换程序。");
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0)
            {
                await AppLogger.ErrorAsync($"Projection failed mode={mode} exitCode={process.ExitCode}");
                return new ProjectionResult(false, null, $"Windows 投影切换返回错误码 {process.ExitCode}。");
            }
            CurrentMode = await RefreshCurrentModeAsync(cancellationToken);
            for (var attempt = 0; attempt < 3 && CurrentMode != mode; attempt++)
            {
                await Task.Delay(200, cancellationToken);
                CurrentMode = await RefreshCurrentModeAsync(cancellationToken);
            }
            await AppLogger.InfoAsync($"Projection result requested={mode} detected={(CurrentMode?.ToString() ?? "Unknown")}");
            return VerifyProjection(mode, CurrentMode);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { await AppLogger.ErrorAsync($"Projection exception mode={mode}", ex); return new ProjectionResult(false, null, ex.Message); }
        finally { _applyGate.Release(); }
    }

    internal static bool CanSkipProjection(ProjectionMode mode, TopologySnapshot snapshot, IReadOnlyCollection<string> expectedMonitorIds, IReadOnlyCollection<string> activeIds)
    {
        if (snapshot.Mode != mode || snapshot.ActivePathCount == 0) return false;
        if (mode == ProjectionMode.Internal) return snapshot.ActivePathCount == 1;
        return expectedMonitorIds.Count > 0 && snapshot.ActivePathCount >= expectedMonitorIds.Distinct().Count()
            && expectedMonitorIds.All(id => activeIds.Contains(id, StringComparer.Ordinal));
    }

    internal static ProjectionResult VerifyProjection(ProjectionMode requested, ProjectionMode? detected) => detected == requested
        ? new ProjectionResult(true, detected)
        : new ProjectionResult(false, detected, detected is null ? "Windows 已收到请求，但当前投影模式暂时无法验证" : $"请求 {requested}，实际检测为 {detected}");

    private IReadOnlyCollection<string> ReadActiveMonitorIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        _identityService.BeginScan();
        User32.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new User32.MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<User32.MonitorInfoEx>(), szDevice = string.Empty };
            if (User32.GetMonitorInfo(monitor, ref info) && _identityService.TryGetIdentity(info.szDevice) is { } identity) ids.Add(identity.StableId);
            return true;
        }, 0);
        return ids;
    }

    public static string? GetDisplaySwitchArgument(ProjectionMode mode) => mode switch
    {
        ProjectionMode.Internal => "/internal",
        ProjectionMode.Duplicate => "/clone",
        ProjectionMode.Extend => "/extend",
        ProjectionMode.External => "/external",
        ProjectionMode.Unchanged => null,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static TopologySnapshot TakeSnapshot(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (DisplayConfig.GetDisplayConfigBufferSizes(DisplayConfig.QueryDatabaseCurrent, out var pathCount, out var modeCount) != 0) return TopologySnapshot.Unknown;
        var paths = new DisplayConfig.PathInfo[pathCount];
        var modes = new DisplayConfig.ModeInfo[modeCount];
        for (var index = 0; index < modeCount; index++) modes[index] = new DisplayConfig.ModeInfo { Details = new byte[48] };
        if (DisplayConfig.QueryDisplayConfig(DisplayConfig.QueryDatabaseCurrent, ref pathCount, paths, ref modeCount, modes, out var topologyId) != 0) return TopologySnapshot.Unknown;
        var mode = topologyId switch
        {
            1 => ProjectionMode.Internal,
            2 => ProjectionMode.Duplicate,
            4 => ProjectionMode.Extend,
            8 => ProjectionMode.External,
            _ => (ProjectionMode?)null
        };
        return new TopologySnapshot(mode, paths.Take((int)pathCount).Count(path => (path.Flags & DisplayConfig.PathIsActive) != 0));
    }
}
