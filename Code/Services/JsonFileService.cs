using System.Collections.Concurrent;
using System.Text.Json;
using System.IO;

namespace MonitorSwitch.Services;

// Non-generic registry: every service targeting the same path shares one lock.
internal static class ConfigurationFileLocks
{
    internal static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
}

public abstract class JsonFileService<T>(string filePath)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    protected string FilePath { get; } = Path.GetFullPath(filePath);
    private SemaphoreSlim Gate => ConfigurationFileLocks.Gates.GetOrAdd(FilePath, _ => new(1, 1));

    public async Task<T> LoadAsync(T fallback, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await LoadCoreAsync(fallback, cancellationToken); }
        finally { Gate.Release(); }
    }

    public async Task SaveAsync(T value, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { await SaveCoreAsync(value, cancellationToken); }
        finally { Gate.Release(); }
    }

    protected async Task<T> UpdateFileAsync(T fallback, Func<T, T> update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var current = await LoadCoreAsync(fallback, cancellationToken);
            var updated = update(current);
            await SaveCoreAsync(updated, cancellationToken);
            return updated;
        }
        finally { Gate.Release(); }
    }

    private async Task<T> LoadCoreAsync(T fallback, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(FilePath)) return fallback;
            await using var stream = File.OpenRead(FilePath);
            return await JsonSerializer.DeserializeAsync<T>(stream, Options, cancellationToken) ?? fallback;
        }
        catch (JsonException ex)
        {
            try { File.Copy(FilePath, FilePath + ".corrupt", true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            await AppLogger.ErrorAsync($"Configuration parse failed: {FilePath}", ex);
            return fallback;
        }
    }

    private async Task SaveCoreAsync(T value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
            {
                await JsonSerializer.SerializeAsync(stream, value, Options, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, FilePath, true);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
