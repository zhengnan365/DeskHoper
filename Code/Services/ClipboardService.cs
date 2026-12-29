using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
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
        _coordinator = new ClipboardCoordinator(ReadLocal, GetClipboardSequenceNumber,
            text => Clipboard.SetText(text), paths =>
            {
                var collection = new StringCollection();
                collection.AddRange(paths.ToArray());
                Clipboard.SetFileDropList(collection);
            }, setImage: png => Clipboard.SetImage(DecodePng(png)));
        _coordinator.LocalTextChanged += text => LocalTextChanged?.Invoke(text);
        _coordinator.LocalImageChanged += png => LocalImageChanged?.Invoke(png);
        _coordinator.LocalFilesChanged += paths => LocalFilesChanged?.Invoke(paths);
        _coordinator.Rejected += text => TextRejected?.Invoke(text);
        source.AddHook(WndProc);
        User32.AddClipboardFormatListener(source.Handle);
    }

    public event Action<string>? LocalTextChanged;
    public event Action<byte[]>? LocalImageChanged;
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
    public void ApplyRemoteImage(byte[] png) => Observe(ApplyRemoteImageAsync(png));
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
    public Task ApplyRemoteImageAsync(byte[] png)
    {
        var session = RemoteSessionVersion;
        return OnDispatcher(() =>
        {
            lock (_remoteSessionGate)
                return session == RemoteSessionVersion ? _coordinator.ApplyRemoteImageAsync(png) : Task.CompletedTask;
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

    private static ClipboardRead ReadLocal()
    {
        try
        {
            IReadOnlyList<string> files = Array.Empty<string>();
            if (Clipboard.ContainsFileDropList())
                files = Clipboard.GetFileDropList().Cast<string>().Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
            if (files.Count > 0) return new(true, null, null, files);
            byte[]? image = null;
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } bitmap) image = EncodePng(bitmap);
            var text = image is null && Clipboard.ContainsText() ? Clipboard.GetText() : null;
            return new(true, text, image, files);
        }
        catch { return new(false, null, null, null); }
    }

    private static byte[] EncodePng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource DecodePng(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        frame.Freeze();
        return frame;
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
