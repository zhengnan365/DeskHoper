using MonitorSwitch.Services;

namespace MonitorSwitch.ViewModels;

public sealed partial class MainViewModel
{
    /// 对端推来的剪贴板图片（PNG 字节）。由界面赋值，实现自己负责切回 UI 线程。
    public Action<byte[]>? RemoteClipboardImageHandler { get; set; }

    public async Task SendClipboardImageAsync(byte[] png)
    {
        var link = _peerLink;
        if (link is null || !link.IsConnected) return;
        if (await link.SendClipboardImageAsync(png)) await AppLogger.InfoAsync($"Clipboard image synced to peer: {png.Length} bytes");
    }
}
