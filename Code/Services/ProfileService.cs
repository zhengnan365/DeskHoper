using MonitorSwitch.Models;
using System.Security.Cryptography;
using System.Text;

namespace MonitorSwitch.Services;

public sealed class ProfileService(string? filePath = null) : JsonFileService<List<SwitchProfile>>(filePath ?? AppPaths.ProfilesFile)
{
    public async Task<IReadOnlyList<SwitchProfile>> LoadAsync(CancellationToken cancellationToken = default) =>
        (await base.LoadAsync([], cancellationToken)).Select(Normalize).ToList();

    public Task SaveAsync(IEnumerable<SwitchProfile> profiles, CancellationToken cancellationToken = default) => base.SaveAsync(profiles.ToList(), cancellationToken);

    public async Task RenameAsync(string oldName, SwitchProfile renamed, CancellationToken cancellationToken = default)
    {
        await UpdateFileAsync([], items =>
        {
            var profiles = items.Select(Normalize).ToList();
            var index = profiles.FindIndex(item => renamed.Id is not null ? item.Id == renamed.Id : item.Name == oldName);
            if (index >= 0)
            {
                var current = profiles[index];
                profiles[index] = new SwitchProfile { Id = current.Id, Name = renamed.Name, Monitors = current.Monitors, ProjectionMode = current.ProjectionMode, LinkInput = current.LinkInput };
            }
            return profiles;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<SwitchProfile>> LoadOrCreateDefaultsAsync(IReadOnlyCollection<MonitorDevice> monitors, CancellationToken cancellationToken = default)
    {
        var ids = monitors.Where(m => m.IsExternal && !string.IsNullOrWhiteSpace(m.StableId)).Select(m => m.StableId!).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length == 0)
        {
            var existing = await LoadAsync(cancellationToken);
            return existing.Count > 0 ? existing : CreateDefaults(ids);
        }
        return await UpdateFileAsync([], items =>
        {
            var profiles = items.Select(Normalize).ToList();
            if (profiles.Count == 0) return CreateDefaults(ids, monitors);
            var defaults = CreateDefaults(ids, monitors);
            for (var index = 0; index < profiles.Count; index++)
            {
                var current = profiles[index];
                var template = defaults.FirstOrDefault(item => item.Id == current.Id && item.Name == current.Name);
                if (current.Monitors.Count == 0 && current.ProjectionMode == ProjectionMode.Extend && template is not null)
                    profiles[index] = new SwitchProfile { Id = template.Id, Name = template.Name, Monitors = template.Monitors, ProjectionMode = template.ProjectionMode, LinkInput = current.LinkInput };
            }
            return profiles;
        }, cancellationToken);
    }

    private static List<SwitchProfile> CreateDefaults(string[] ids, IReadOnlyCollection<MonitorDevice>? monitors = null)
    {
        SwitchProfileMonitor Target(string id, InputSourceKind kind, uint input)
        {
            var monitor = monitors?.FirstOrDefault(device => device.StableId == id);
            return new() { StableId = id, InputKind = kind, Input = input, DisplayName = monitor?.DisplayTitle, DisplayNumber = monitor?.DisplayNumber, Model = monitor?.Model };
        }
        return
        [
            new() { Id = "desktop", Name = "台式机", Monitors = ids.Select(id => Target(id, InputSourceKind.DisplayPort, 15)).ToList(), ProjectionMode = ProjectionMode.Extend },
            new() { Id = "laptop", Name = "笔记本", Monitors = ids.Select(id => Target(id, InputSourceKind.UsbC, 16)).ToList(), ProjectionMode = ProjectionMode.Extend }
        ];
    }

    public async Task UpdateAsync(SwitchProfile profile, CancellationToken cancellationToken = default)
    {
        await UpdateFileAsync([], items =>
        {
            var profiles = items.Select(Normalize).ToList();
            var index = profiles.FindIndex(item => item.Id == profile.Id);
            if (index >= 0) profiles[index] = profile;
            else profiles.Add(profile);
            return profiles;
        }, cancellationToken);
    }

    private static SwitchProfile Normalize(SwitchProfile profile) => new()
    {
        // Legacy profiles without IDs must retain their identity across uncached reads.
        Id = string.IsNullOrWhiteSpace(profile.Id) ? profile.Name switch { "台式机" => "desktop", "笔记本" => "laptop", _ => "legacy-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Name))) } : profile.Id,
        Name = profile.Name,
        ProjectionMode = profile.ProjectionMode,
        LinkInput = profile.LinkInput,
        Monitors = profile.Monitors.Select(target => new SwitchProfileMonitor { DisplayName = target.DisplayName, DisplayNumber = target.DisplayNumber, Model = target.Model, MonitorId = target.MonitorId, StableId = target.StableId ?? (LooksLikeStableId(target.MonitorId) ? target.MonitorId : null), Input = target.Input, InputKind = target.InputKind }).ToList()
    };
    private static bool LooksLikeStableId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Count(character => character == '|') >= 2;
}
