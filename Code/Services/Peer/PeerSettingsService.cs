using MonitorSwitch.Models;

namespace MonitorSwitch.Services;

public sealed class PeerSettingsService(string? filePath = null) : JsonFileService<PeerSettings>(filePath ?? AppPaths.PeerFile)
{
    public Task<PeerSettings> LoadAsync(CancellationToken cancellationToken = default) => base.LoadAsync(new PeerSettings(), cancellationToken);
    public Task SaveSettingsAsync(PeerSettings settings, CancellationToken cancellationToken = default) => base.SaveAsync(settings, cancellationToken);
    public Task<PeerSettings> UpdateAsync(Func<PeerSettings, PeerSettings> update, CancellationToken cancellationToken = default) => UpdateFileAsync(new PeerSettings(), update, cancellationToken);

    public async Task<bool> PinAsync(string fingerprint, string name, CancellationToken cancellationToken = default)
    {
        var added = false;
        await UpdateAsync(current =>
        {
            if (current.PinnedPeers.Any(peer => peer.Fingerprint == fingerprint)) return current;
            added = true;
            return current with { PinnedPeers = [.. current.PinnedPeers, new PinnedPeer(fingerprint, name, DateTimeOffset.Now)] };
        }, cancellationToken);
        return added;
    }

    public async Task UnpinAllAsync(CancellationToken cancellationToken = default) =>
        await UpdateAsync(current => current with { PinnedPeers = [] }, cancellationToken);
}
