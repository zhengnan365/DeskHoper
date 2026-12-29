using System.IO;
using MonitorSwitch.Models;
using MonitorSwitch.Services;

namespace MonitorSwitch.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim _clipboardFileSyncGate = new(1, 1);
    private bool _autoSyncClipboardFiles = true;

    public bool AutoSyncClipboardFiles
    {
        get => _autoSyncClipboardFiles;
        set
        {
            if (SetProperty(ref _autoSyncClipboardFiles, value)) _ = SaveAutoSyncClipboardFilesAsync(value);
        }
    }

    private void LoadClipboardFileSettings(PeerSettings settings)
    {
        _autoSyncClipboardFiles = settings.AutoSyncClipboardFiles;
        OnPropertyChanged(nameof(AutoSyncClipboardFiles));
    }

    private async Task SaveAutoSyncClipboardFilesAsync(bool enabled)
    {
        if (!await TryUpdatePeerSettingsAsync(current => current with { AutoSyncClipboardFiles = enabled }, "剪贴板文件同步设置")) return;
        await AppLogger.InfoAsync($"Clipboard file auto-sync {(enabled ? "enabled" : "disabled")}");
    }

    /// 本地文件剪贴板变化：已连接且开启自动同步时自动发送到对端。
    /// 文件夹属于 P1，这里跳过并提示；与拖放不同，自动同步失败只写状态和日志，不抛给界面。
    public async Task HandleLocalClipboardFilesChangedAsync(IReadOnlyList<string> paths)
    {
        try
        {
            if (!AutoSyncClipboardFiles) return;
            var selection = ClipboardFilePolicy.SelectLocalFiles(paths);
            if (selection.Files.Count == 0 && !selection.HasDirectories) return;
            await _clipboardFileSyncGate.WaitAsync();
            try
            {
                if (!AutoSyncClipboardFiles) return;
                var link = _peerLink;
                if (link is null || !link.IsConnected) return;
                var skipped = selection.HasDirectories ? DescribeSkippedDirectories(selection.Directories) : null;
                if (skipped is not null) ReportStatus($"文件夹暂不支持同步，已跳过：{skipped}");
                if (selection.Files.Count == 0) return;
                var sent = await link.SendClipboardFilesAsync(selection.Files);
                string message;
                if (sent)
                {
                    var megabytes = selection.Files.Where(File.Exists).Sum(path => new FileInfo(path).Length) / 1024.0 / 1024.0;
                    message = $"发送成功，{selection.Files.Count} 个文件 · {megabytes:0.##} MB";
                }
                else message = link.LastError ?? "文件发送失败";
                if (skipped is not null) message = $"{message}；文件夹暂不支持同步，已跳过：{skipped}";
                SendProgressText = message;
                Status = message;
                _transferStatusUntil = DateTime.Now + TransferStatusHold;
            }
            finally { _clipboardFileSyncGate.Release(); }
        }
        catch (Exception ex)
        {
            var message = $"剪贴板文件自动同步失败：{ex.Message}";
            SendProgressText = message;
            Status = message;
            _transferStatusUntil = DateTime.Now + TransferStatusHold;
            _ = AppLogger.ErrorAsync("Clipboard file auto-sync failed", ex);
        }
    }

    private static string DescribeSkippedDirectories(IReadOnlyList<string> directories) =>
        string.Join("、", directories.Select(directory =>
        {
            var name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrEmpty(name) ? directory : name;
        }));
}
