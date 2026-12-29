namespace MonitorSwitch.Services;

internal readonly record struct ClipboardRead(bool Success, string? Text, byte[]? Image = null);

/// UI-independent retry/state core. Tests supply an in-memory clipboard and a controllable delay.
internal sealed class ClipboardCoordinator : IDisposable
{
    private readonly Func<ClipboardRead> _read;
    private readonly Func<uint> _sequence;
    private readonly Action<string> _setText;
    private readonly Action<IReadOnlyList<string>> _setFiles;
    private readonly Action<byte[]>? _setImage;
    private readonly Func<CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _lifetime = new();
    private string? _lastKnownText;
    private byte[]? _lastKnownImage;
    private uint? _remoteImageSequence;
    private long _generation;
    private readonly object _writeGate = new();
    private bool _writingRemote;
    private int _disposed;
    private const int Attempts = 12;

    internal ClipboardCoordinator(Func<ClipboardRead> read, Func<uint> sequence, Action<string> setText,
        Action<IReadOnlyList<string>> setFiles, Func<CancellationToken, Task>? delay = null,
        Action<byte[]>? setImage = null)
    {
        _read = read; _sequence = sequence; _setText = setText; _setFiles = setFiles;
        _setImage = setImage;
        _delay = delay ?? (token => Task.Delay(80, token));
    }
    internal event Action<string>? LocalTextChanged;
    internal event Action<byte[]>? LocalImageChanged;
    internal event Action<string>? Rejected;
    private bool Current(long generation) => Volatile.Read(ref _disposed) == 0 && generation == Volatile.Read(ref _generation);
    internal void CancelPendingOperations() { lock (_writeGate) Interlocked.Increment(ref _generation); }

    internal async Task ReadLocalAsync(bool baseline)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // Clipboard APIs may pump Windows messages during a write. Defer its notification until
        // the successful write has established the echo-suppression baseline.
        if (_writingRemote) await Task.Yield();
        if (Volatile.Read(ref _disposed) != 0) return;
        var generation = Interlocked.Increment(ref _generation);
        var result = await ReadWithRetryAsync(generation);
        if (!Current(generation) || !result.Success) return;
        if (ClipboardImagePolicy.HasImage(result.Image))
        {
            var sequence = _sequence();
            var changed = ClipboardImagePolicy.HasImageChanged(result.Image, _lastKnownImage);
            // 远端写入的 PNG 经过解码再编码后字节可能不同；用写入后的剪贴板序号识别并抑制这次回声。
            var remoteEcho = _remoteImageSequence is { } remoteSequence && remoteSequence == sequence;
            _lastKnownImage = result.Image; // A successful image read always becomes the baseline.
            _lastKnownText = null;
            _remoteImageSequence = null;
            if (remoteEcho) return;
            if (baseline || !changed) return;
            if (ClipboardImagePolicy.IsTooLarge(result.Image))
            {
                Rejected?.Invoke(ClipboardImagePolicy.TooLargeMessage);
                return;
            }
            LocalImageChanged?.Invoke(result.Image!);
            return;
        }
        _lastKnownImage = null;
        _remoteImageSequence = null;
        var textChanged = ClipboardSyncPolicy.HasChanged(result.Text, _lastKnownText);
        _lastKnownText = result.Text; // A successful empty clipboard clears the baseline; a failed read never does.
        if (baseline || !textChanged) return;
        if (ClipboardSyncPolicy.IsTooLong(result.Text))
            Rejected?.Invoke($"剪贴板内容超过 {ClipboardSyncPolicy.MaxTextLength / 1024} KB，没有同步。");
        else LocalTextChanged?.Invoke(result.Text!);
    }

    internal Task ApplyRemoteTextAsync(string text) => WriteRemoteAsync(text, null, () => _setText(text));
    internal Task ApplyRemoteFilesAsync(IReadOnlyList<string> paths) => WriteRemoteAsync(null, null, () => _setFiles(paths));
    internal Task ApplyRemoteImageAsync(byte[] png)
    {
        if (_setImage is null) return Task.CompletedTask;
        if (!ClipboardImagePolicy.IsValidPng(png))
        {
            _ = AppLogger.InfoAsync("Remote clipboard image ignored: invalid PNG payload.");
            return Task.CompletedTask;
        }
        if (ClipboardImagePolicy.IsTooLarge(png))
        {
            Rejected?.Invoke(ClipboardImagePolicy.TooLargeMessage);
            return Task.CompletedTask;
        }
        return WriteRemoteAsync(null, png, () => _setImage(png));
    }

    private async Task WriteRemoteAsync(string? remoteText, byte[]? remoteImage, Action write)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var generation = Interlocked.Increment(ref _generation);
        var sequence = _sequence();
        // A local copy made while we wait for the clipboard lock takes precedence over this remote value.
        var existing = await ReadWithRetryAsync(generation);
        if (!Current(generation) || !existing.Success) return;
        if (_sequence() != sequence) { await ReadLocalAsync(false); return; }
        if (remoteText != null && string.Equals(existing.Text, remoteText, StringComparison.Ordinal))
        {
            _lastKnownText = remoteText;
            _lastKnownImage = null;
            _remoteImageSequence = null;
            return;
        }
        if (remoteImage != null && ClipboardImagePolicy.HasImage(existing.Image)
            && ClipboardImagePolicy.BytesEqual(existing.Image, remoteImage))
        {
            _lastKnownText = null;
            _lastKnownImage = remoteImage;
            _remoteImageSequence = _sequence();
            return;
        }
        for (var attempt = 0; attempt < Attempts && Current(generation); attempt++)
        {
            if (_sequence() != sequence) { await ReadLocalAsync(false); return; }
            try
            {
                lock (_writeGate)
                {
                    if (!Current(generation)) return;
                    _writingRemote = true;
                    try { write(); }
                    finally { _writingRemote = false; }
                    // Suppress the notification only after a successful write; clear the other format baseline.
                    _lastKnownText = remoteText;
                    _lastKnownImage = remoteImage;
                    _remoteImageSequence = remoteImage is null ? null : _sequence();
                }
                return;
            }
            catch (Exception ex)
            {
                if (attempt == Attempts - 1)
                {
                    _ = AppLogger.ErrorAsync("Clipboard write retries exhausted", ex);
                    Rejected?.Invoke("剪贴板正被其他程序占用，这次没有同步过去。");
                    return;
                }
            }
            if (!await DelayAsync()) return;
        }
    }

    private async Task<ClipboardRead> ReadWithRetryAsync(long generation)
    {
        for (var attempt = 0; attempt < Attempts && Current(generation); attempt++)
        {
            var result = _read();
            if (result.Success) return result;
            if (attempt < Attempts - 1 && !await DelayAsync()) return default;
        }
        if (Current(generation)) Rejected?.Invoke("剪贴板正被其他程序占用，暂时无法读取。");
        return default;
    }

    private async Task<bool> DelayAsync()
    {
        try { await _delay(_lifetime.Token); return !_lifetime.IsCancellationRequested; }
        catch (OperationCanceledException) { return false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Increment(ref _generation);
        _lifetime.Cancel();
        // Active retry continuations still inspect the token; CTS is reclaimed with this coordinator.
    }
}
