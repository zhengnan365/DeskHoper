using MonitorSwitch.Models;

namespace MonitorSwitch.Services;

public interface IProjectionService
{
    Task<ProjectionResult> ApplyIfNeededAsync(ProjectionMode mode, IReadOnlyCollection<string> expectedMonitorIds, CancellationToken cancellationToken = default) => ApplyAsync(mode, cancellationToken);
    ProjectionMode? CurrentMode { get; }
    Task<ProjectionMode?> RefreshCurrentModeAsync(CancellationToken cancellationToken = default);
    Task<TopologySnapshot> GetTopologySnapshotAsync(CancellationToken cancellationToken = default);
    Task<ProjectionResult> ApplyAsync(ProjectionMode mode, CancellationToken cancellationToken = default);
}
