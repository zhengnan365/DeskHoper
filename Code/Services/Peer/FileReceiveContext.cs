using System.IO;

namespace MonitorSwitch.Services;

public sealed record FileOfferFile(string Name, long Size);
public sealed record FileOffer(IReadOnlyList<FileOfferFile> Files, bool FromClipboard = false)
{
    public long TotalBytes => Files.Aggregate(0L, (total, file) => checked(total + file.Size));
}
internal sealed record FileOfferPayload(string TransferId, List<FileOfferItemPayload> Files, bool Clipboard = false);
internal sealed record FileOfferItemPayload(string Name, long Size);
internal sealed record FileDecisionPayload(string TransferId, bool Accepted);
internal sealed record FileEndPayload(string TransferId);

/// 整批文件先写临时文件，只有长度完整且收到匹配的 FileEnd 才提交。
internal sealed class FileReceiveContext : IDisposable
{
    private readonly List<(string Part, string Final, long Size)> _files = [];
    private FileStream? _stream;
    private long _remaining;
    private long _received;
    private int _index;
    private bool _committed;
    public FileReceiveContext(FileOffer offer, string directory)
    {
        if (offer.Files.Count == 0 || offer.Files.Any(f => f.Size < 0)) throw new InvalidDataException("文件大小或数量无效。");
        TotalBytes = offer.TotalBytes;
        Directory.CreateDirectory(directory);
        try
        {
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in offer.Files)
            {
                // Windows 目录默认不区分大小写；正式文件尚未提交时也必须预留名称。
                var name = FileNameSafety.Sanitize(file.Name).TrimEnd('.', ' ');
                if (name.Length == 0) name = "未命名文件";
                var stem = Path.GetFileNameWithoutExtension(name);
                var extension = Path.GetExtension(name);
                var final = Path.Combine(directory, name);
                for (var suffix = 1; File.Exists(final) || Directory.Exists(final) || reserved.Contains(final); suffix++)
                    final = Path.Combine(directory, $"{stem} ({suffix}){extension}");
                reserved.Add(final);
                _files.Add((final + "." + Guid.NewGuid().ToString("N") + ".part", final, file.Size));
            }
            OpenNext();
        }
        catch { Dispose(); throw; }
    }
    public IReadOnlyList<string> ReceivedPaths { get; private set; } = [];
    public int Percent => TotalBytes == 0 ? 100 : (int)(_received * 100 / TotalBytes);
    public long TotalBytes { get; }
    public long ReceivedBytes => _received;
    private void OpenNext()
    {
        while (_index < _files.Count)
        {
            var file = _files[_index];
            _stream = new FileStream(file.Part, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            _remaining = file.Size;
            if (_remaining != 0) return;
            _stream.Dispose(); _stream = null; _index++;
        }
    }
    public void Write(byte[] payload)
    {
        if (_committed || payload.LongLength > TotalBytes - _received) throw new InvalidDataException("收到超过声明长度的文件数据。");
        var offset = 0;
        while (offset < payload.Length)
        {
            if (_stream is null) throw new InvalidDataException("文件数据超出边界。");
            var take = (int)Math.Min(payload.Length - offset, _remaining);
            _stream.Write(payload, offset, take);
            _remaining -= take; _received += take; offset += take;
            if (_remaining != 0) continue;
            _stream.Flush(true); _stream.Dispose(); _stream = null; _index++; OpenNext();
        }
    }
    public IReadOnlyList<string> Complete(CancellationToken cancellationToken = default)
    {
        if (_committed) return ReceivedPaths;
        if (_received != TotalBytes || _index != _files.Count || _stream is not null)
            throw new InvalidDataException("文件未完整接收，未提交临时文件。");
        var moved = new List<string>();
        try
        {
            foreach (var file in _files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (new FileInfo(file.Part).Length != file.Size) throw new InvalidDataException("文件落盘大小与声明不一致。");
                File.Move(file.Part, file.Final, false); moved.Add(file.Final);
            }
            cancellationToken.ThrowIfCancellationRequested();
            ReceivedPaths = moved; _committed = true; return ReceivedPaths;
        }
        catch
        {
            foreach (var path in moved) { try { File.Delete(path); } catch { } }
            throw;
        }
    }
    public void Dispose()
    {
        _stream?.Dispose(); _stream = null;
        foreach (var file in _files) { try { File.Delete(file.Part); } catch { } }
    }
}
