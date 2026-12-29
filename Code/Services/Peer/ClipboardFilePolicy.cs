using System.IO;

namespace MonitorSwitch.Services;

/// 文件剪贴板的签名、回声抑制和候选过滤。纯逻辑，不依赖 WPF，方便在 net8.0 测试。
public static class ClipboardFilePolicy
{
    /// 规范化后的文件列表签名：忽略顺序、重复和大小写差异，仅用于判断“是否变化”。
    public static string Signature(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0) return string.Empty;
        var normalized = paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizePath)
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => path.ToUpperInvariant());
        return string.Join("\n", normalized);
    }

    /// 与现有文本策略一致：空列表不算变化；相同签名不算变化（这也是防回声的依据）。
    public static bool HasChanged(IReadOnlyList<string>? paths, string? lastSignature)
    {
        var signature = Signature(paths);
        return signature.Length > 0 && !string.Equals(signature, lastSignature, StringComparison.Ordinal);
    }

    /// 只保留本机真实存在的文件；文件夹单独列出以便界面提示跳过，不存在或空路径直接忽略。
    public static ClipboardFileSelection SelectLocalFiles(IReadOnlyList<string>? paths,
        Func<string, bool>? fileExists = null, Func<string, bool>? directoryExists = null)
    {
        fileExists ??= File.Exists;
        directoryExists ??= Directory.Exists;
        var files = new List<string>();
        var directories = new List<string>();
        if (paths is null || paths.Count == 0) return new(files, directories);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var path = NormalizePath(raw);
            if (path.Length == 0) continue;
            if (directoryExists(path))
            {
                if (seenDirectories.Add(path)) directories.Add(path);
            }
            else if (fileExists(path))
            {
                if (seenFiles.Add(path)) files.Add(path);
            }
        }
        return new(files, directories);
    }

    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0) return string.Empty;
        try { return Path.GetFullPath(trimmed); }
        catch { return trimmed; }
    }
}

public sealed record ClipboardFileSelection(IReadOnlyList<string> Files, IReadOnlyList<string> Directories)
{
    public bool HasDirectories => Directories.Count > 0;
}
