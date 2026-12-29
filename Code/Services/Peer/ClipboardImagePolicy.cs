namespace MonitorSwitch.Services;

/// 剪贴板图片同步的纯逻辑判断：PNG 识别、大小上限和跨格式基线比较，方便脱离 WPF 单独测试。
public static class ClipboardImagePolicy
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const string TooLargeMessage = "剪贴板图片超过 8 MB，没有同步。";
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsValidPng(byte[]? data) => data is { Length: >= 8 } && data.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature);
    public static bool IsWithinLimit(int length) => length >= 0 && length <= MaxImageBytes;
    public static bool IsWithinLimit(byte[]? data) => data is not null && IsWithinLimit(data.Length);
    public static bool IsTooLarge(byte[]? data) => data is not null && data.Length > MaxImageBytes;
    public static bool CanSend(byte[]? data) => data is not null && IsValidPng(data) && IsWithinLimit(data.Length);
    public static bool HasImage(byte[]? image) => image is { Length: > 0 };
    public static bool HasImageChanged(byte[]? image, byte[]? lastKnown) => HasImage(image) && !BytesEqual(image, lastKnown);

    public static bool BytesEqual(byte[]? left, byte[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Length != right.Length) return false;
        return left.AsSpan().SequenceEqual(right);
    }
}
