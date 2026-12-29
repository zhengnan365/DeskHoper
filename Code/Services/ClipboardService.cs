using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

/// WPF clipboard access stays on the STA dispatcher; retries yield the UI thread.
public sealed class ClipboardService : IDisposable
{
    private readonly HwndSource _source;
    private readonly ClipboardCoordinator _coordinator;
    private int _disposed;
    private long _remoteSessionVersion;
    private readonly object _remoteSessionGate = new();
    public long RemoteSessionVersion => Volatile.Read(ref _remoteSessionVersion);

    /// Callable from the network thread: invalidate retries and dispatcher callbacks from the old connection.
    public void CancelPendingRemoteWrites()
    {
        lock (_remoteSessionGate)
        {
            Interlocked.Increment(ref _remoteSessionVersion);
            _coordinator.CancelPendingOperations();
        }
    }

    public ClipboardService(HwndSource source)
    {
        _source = source;
        _coordinator = new ClipboardCoordinator(ReadClipboard, GetClipboardSequenceNumber,
            text => Clipboard.SetText(text), paths =>
            {
                var collection = new StringCollection();
                collection.AddRange(paths.ToArray());
                Clipboard.SetFileDropList(collection);
            });
        _coordinator.LocalTextChanged += text => LocalTextChanged?.Invoke(text);
        _coordinator.LocalFilesChanged += paths => LocalFilesChanged?.Invoke(paths);
        _coordinator.Rejected += text => TextRejected?.Invoke(text);
        source.AddHook(WndProc);
        User32.AddClipboardFormatListener(source.Handle);
    }

    public event Action<string>? LocalTextChanged;
    public event Action<IReadOnlyList<string>>? LocalFilesChanged;
    public event Action<string>? TextRejected;
    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == User32.WmClipboardUpdate) HandleClipboardUpdate();
        return nint.Zero;
    }

    public void CaptureBaseline() => Observe(CaptureBaselineAsync());
    public void HandleClipboardUpdate() => Observe(HandleClipboardUpdateAsync());
    public void ApplyRemoteText(string text) => Observe(ApplyRemoteTextAsync(text));
    public void ApplyRemoteFiles(IReadOnlyList<string> paths) => Observe(ApplyRemoteFilesAsync(paths));
    public Task CaptureBaselineAsync() => OnDispatcher(() => _coordinator.ReadLocalAsync(true));
    public Task HandleClipboardUpdateAsync() => OnDispatcher(() => _coordinator.ReadLocalAsync(false));
    public Task ApplyRemoteTextAsync(string text)
    {
        var session = RemoteSessionVersion;
        return OnDispatcher(() =>
        {
            lock (_remoteSessionGate)
                return session == RemoteSessionVersion ? _coordinator.ApplyRemoteTextAsync(text) : Task.CompletedTask;
        });
    }
    public Task ApplyRemoteFilesAsync(IReadOnlyList<string> paths)
    {
        var session = RemoteSessionVersion;
        return OnDispatcher(() =>
        {
            lock (_remoteSessionGate)
                return session == RemoteSessionVersion ? _coordinator.ApplyRemoteFilesAsync(paths) : Task.CompletedTask;
        });
    }

    private Task OnDispatcher(Func<Task> operation)
    {
        if (Volatile.Read(ref _disposed) != 0 || _source.Dispatcher.HasShutdownStarted) return Task.CompletedTask;
        return _source.Dispatcher.CheckAccess() ? operation() : _source.Dispatcher.InvokeAsync(operation).Task.Unwrap();
    }

    private static async void Observe(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await AppLogger.ErrorAsync("Clipboard operation failed", ex); }
    }

    private static ClipboardRead ReadClipboard()
    {
        try
        {
            // 资源管理器复制文件时优先按文件列表处理，不再额外发送可能被系统合成的文本。
            IReadOnlyList<string> files = Array.Empty<string>();
            if (Clipboard.ContainsFileDropList())
                files = Clipboard.GetFileDropList().Cast<string>().Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
            var text = files.Count == 0 && Clipboard.ContainsText() ? Clipboard.GetText() : null;
            return new(true, text, files);
        }
        catch { return new(false, null); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Increment(ref _remoteSessionVersion);
        _coordinator.Dispose();
        void Remove()
        {
            User32.RemoveClipboardFormatListener(_source.Handle);
            _source.RemoveHook(WndProc);
        }
        if (_source.Dispatcher.CheckAccess()) Remove();
        else if (!_source.Dispatcher.HasShutdownStarted) _source.Dispatcher.Invoke(Remove);
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
}

internal readonly record struct ClipboardRead(bool Success, string? Text, IReadOnlyList<string>? Files = null);

/// UI-independent retry/state core. Tests supply an in-memory clipboard and a controllable delay.
internal sealed class ClipboardCoordinator : IDisposable
{
    private readonly Func<ClipboardRead> _read;
    private readonly Func<uint> _sequence;
    private readonly Action<string> _setText;
    private readonly Action<IReadOnlyList<string>> _setFiles;
    private readonly Func<CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _lifetime = new();
    private string? _lastKnownText;
    private string? _lastKnownFilesSignature;
    private long _generation;
    private readonly object _writeGate = new();
    private bool _writingRemote;
    private int _disposed;
    private const int Attempts = 12;

    internal ClipboardCoordinator(Func<ClipboardRead> read, Func<uint> sequence, Action<string> setText,
        Action<IReadOnlyList<string>> setFiles, Func<CancellationToken, Task>? delay = null)
    {
        _read = read; _sequence = sequence; _setText = setText; _setFiles = setFiles;
        _delay = delay ?? (token => Task.Delay(80, token));
    }
    internal event Action<string>? LocalTextChanged;
    internal event Action<IReadOnlyList<string>>? LocalFilesChanged;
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
        var changed = ClipboardSyncPolicy.HasChanged(result.Text, _lastKnownText);
        var files = result.Files ?? Array.Empty<string>();
        var filesChanged = ClipboardFilePolicy.HasChanged(files, _lastKnownFilesSignature);
        _lastKnownText = result.Text; // A successful empty clipboard clears the baseline; a failed read never does.
        _lastKnownFilesSignature = ClipboardFilePolicy.Signature(files);
        if (baseline) return;
        if (changed)
        {
            if (ClipboardSyncPolicy.IsTooLong(result.Text))
                Rejected?.Invoke($"剪贴板内容超过 {ClipboardSyncPolicy.MaxTextLength / 1024} KB，没有同步。");
            else LocalTextChanged?.Invoke(result.Text!);
        }
        if (filesChanged) LocalFilesChanged?.Invoke(files);
    }

    internal Task ApplyRemoteTextAsync(string text) => WriteRemoteAsync(text, null, () => _setText(text));
    internal Task ApplyRemoteFilesAsync(IReadOnlyList<string> paths) => WriteRemoteAsync(null, paths, () => _setFiles(paths));

    private async Task WriteRemoteAsync(string? remoteText, IReadOnlyList<string>? remoteFiles, Action write)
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
            _lastKnownFilesSignature = string.Empty;
            return;
        }
        if (remoteFiles is not null && string.Equals(ClipboardFilePolicy.Signature(existing.Files), ClipboardFilePolicy.Signature(remoteFiles), StringComparison.Ordinal))
        {
            _lastKnownText = existing.Text;
            _lastKnownFilesSignature = ClipboardFilePolicy.Signature(remoteFiles);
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
                    // Suppress the notification only after a successful write.
                    if (remoteFiles is null)
                    {
                        _lastKnownText = remoteText;
                        _lastKnownFilesSignature = string.Empty;
                    }
                    else
                    {
                        _lastKnownText = null;
                        _lastKnownFilesSignature = ClipboardFilePolicy.Signature(remoteFiles);
                    }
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
