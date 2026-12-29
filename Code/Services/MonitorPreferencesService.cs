using MonitorSwitch.Models;

namespace MonitorSwitch.Services;

public sealed class MonitorPreferencesService(string? filePath = null) : JsonFileService<List<MonitorPreferences>>(filePath ?? AppPaths.MonitorsFile)
{
    public async Task<IReadOnlyList<MonitorPreferences>> LoadAsync(CancellationToken cancellationToken = default) =>
        (await base.LoadAsync([], cancellationToken)).Where(item => !string.IsNullOrWhiteSpace(item.StableId)).ToArray();

    public Task SaveAsync(IEnumerable<MonitorPreferences> preferences, CancellationToken cancellationToken = default) =>
        base.SaveAsync(preferences.Where(item => !string.IsNullOrWhiteSpace(item.StableId)).ToList(), cancellationToken);

    public async Task<MonitorPreferences> GetOrCreateAsync(string stableId, string? manufacturer, string? model, CancellationToken cancellationToken = default)
    {
        var all = await UpdateFileAsync([], items =>
        {
            if (items.Any(item => item.StableId == stableId)) return items;
            return [.. items, new MonitorPreferences { StableId = stableId, InputMappings = DefaultMapping(model) }];
        }, cancellationToken);
        return all.First(item => item.StableId == stableId);
    }

    public async Task RenameAsync(string stableId, string? customName, CancellationToken cancellationToken = default)
    {
        await UpdateFileAsync([], items =>
        {
            var index = items.FindIndex(item => item.StableId == stableId);
            var current = index >= 0 ? items[index] : null;
            var replacement = new MonitorPreferences { StableId = stableId, CustomName = NormalizeName(customName), DisplayOrder = current?.DisplayOrder, InputMappings = current?.InputMappings ?? new() };
            if (index < 0) items.Add(replacement); else items[index] = replacement;
            return items;
        }, cancellationToken);
    }

    public async Task SetMappingAsync(string stableId, MonitorInputMapping mapping, CancellationToken cancellationToken = default)
        => await UpdateMappingAsync(stableId, _ => mapping, cancellationToken);

    public async Task<MonitorInputMapping> UpdateMappingAsync(string stableId, Func<MonitorInputMapping, MonitorInputMapping> update, CancellationToken cancellationToken = default)
    {
        var all = await UpdateFileAsync([], items =>
        {
            var index = items.FindIndex(item => item.StableId == stableId);
            var mapping = update(index >= 0 ? items[index].InputMappings : new());
            var replacement = new MonitorPreferences { StableId = stableId, CustomName = index >= 0 ? items[index].CustomName : null, DisplayOrder = index >= 0 ? items[index].DisplayOrder : null, InputMappings = mapping };
            if (index < 0) items.Add(replacement); else items[index] = replacement;
            return items;
        }, cancellationToken);
        return all.First(item => item.StableId == stableId).InputMappings;
    }

    public async Task<MonitorInputMapping> ResetMappingAsync(string stableId, string? model, CancellationToken cancellationToken = default)
    {
        var mapping = DefaultMapping(model);
        await SetMappingAsync(stableId, mapping, cancellationToken);
        return mapping;
    }

    public async Task<MonitorPreferences?> GetAsync(string stableId, CancellationToken cancellationToken = default) => (await LoadAsync(cancellationToken)).FirstOrDefault(item => item.StableId == stableId);
    public async Task<IReadOnlyList<string>> GetOrderAsync(CancellationToken cancellationToken = default) => (await LoadAsync(cancellationToken)).Where(item => item.DisplayOrder.HasValue).OrderBy(item => item.DisplayOrder).Select(item => item.StableId).ToArray();
    public async Task SaveOrderAsync(IEnumerable<string> stableIds, CancellationToken cancellationToken = default)
    {
        var order = stableIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        await UpdateFileAsync([], items =>
        {
            // Keep absent devices after the visible ones so reconnecting preserves their identity.
            var completeOrder = order.Concat(items.Where(item => item.DisplayOrder.HasValue).OrderBy(item => item.DisplayOrder).Select(item => item.StableId)).Distinct(StringComparer.Ordinal).ToArray();
            for (var rank = 0; rank < completeOrder.Length; rank++)
            {
                var id = completeOrder[rank];
                var index = items.FindIndex(item => item.StableId == id);
                var current = index >= 0 ? items[index] : null;
                var replacement = new MonitorPreferences { StableId = id, DisplayOrder = rank, CustomName = current?.CustomName, InputMappings = current?.InputMappings ?? new() };
                if (index < 0) items.Add(replacement); else items[index] = replacement;
            }
            return items;
        }, cancellationToken);
    }
    private static MonitorInputMapping DefaultMapping(string? model) => model?.Contains("Q27V5", StringComparison.OrdinalIgnoreCase) == true ? new() : new() { DisplayPort = 0, UsbC = 0, Hdmi = null };
    private static string? NormalizeName(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
