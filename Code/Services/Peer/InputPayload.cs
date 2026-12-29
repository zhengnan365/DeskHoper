using System.Buffers.Binary;
using System.IO;

namespace MonitorSwitch.Services;

public readonly record struct KeyboardInput(bool IsDown, bool IsExtended, ushort VirtualKey, ushort ScanCode);

/// 鼠标一律转成相对位移：两端分辨率和缩放不一样，绝对坐标映射只会带来对不上的光标。
public readonly record struct MouseInput(int DeltaX, int DeltaY, uint EventFlags, int WheelDelta);

/// 一次按键 / 一次鼠标变化的线上格式。定长小端——鼠标移动一秒能上百次，这里再走 JSON 就纯属浪费。
public static class InputPayload
{
    public const int KeyboardSize = 6;
    public const int MouseSize = 16;
    // 新版键鼠、快照和 Stop 共用前缀：[requestId 的 Guid 字节][本方向从 1 开始的 UInt64 小端序号]。
    internal const int SessionHeaderSize = 16 + sizeof(ulong);

    internal static Frame WithSession(FrameType type, Guid id, ulong sequence, ReadOnlySpan<byte> body)
    {
        var payload = new byte[SessionHeaderSize + body.Length];
        id.TryWriteBytes(payload);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(16), sequence);
        body.CopyTo(payload.AsSpan(SessionHeaderSize));
        return new Frame(type, payload);
    }

    internal static bool MatchesSession(ReadOnlySpan<byte> payload, Guid id, ulong sequence) =>
        payload.Length >= SessionHeaderSize && new Guid(payload[..16]) == id &&
        BinaryPrimitives.ReadUInt64LittleEndian(payload[16..]) == sequence;

    // 快照正文：[鼠标按钮掩码 1 字节][若干个小端 VK]。帧长度已经给出了 VK 数量。
    internal static byte[] Write(InputSnapshot snapshot)
    {
        if (snapshot.Buttons > 7 || snapshot.Keys.Length > 255) throw new InvalidDataException("输入快照越界。");
        var payload = new byte[1 + sizeof(ushort) * snapshot.Keys.Length];
        payload[0] = snapshot.Buttons;
        for (var i = 0; i < snapshot.Keys.Length; i++)
        {
            var key = snapshot.Keys[i];
            if (key is 0 or > 255) throw new InvalidDataException("快照虚拟键码越界。");
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(1 + i * sizeof(ushort)), key);
        }
        return payload;
    }

    internal static InputSnapshot ReadSnapshot(ReadOnlySpan<byte> payload)
    {
        if (payload.Length % 2 != 1 || payload.Length > 1 + 255 * sizeof(ushort) || payload[0] > 7)
            throw new InvalidDataException("输入快照格式错误。");
        var keys = new ushort[payload.Length / 2];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = BinaryPrimitives.ReadUInt16LittleEndian(payload[(1 + i * sizeof(ushort))..]);
            if (keys[i] is 0 or > 255) throw new InvalidDataException("快照虚拟键码越界。");
        }
        return new InputSnapshot(keys, payload[0]);
    }

    public static byte[] Write(KeyboardInput input)
    {
        var buffer = new byte[KeyboardSize];
        buffer[0] = (byte)(input.IsDown ? 1 : 0);
        buffer[1] = (byte)(input.IsExtended ? 1 : 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(2), input.VirtualKey);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), input.ScanCode);
        return buffer;
    }

    public static KeyboardInput ReadKeyboard(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < KeyboardSize) throw new InvalidDataException($"键盘帧长度不对：{payload.Length}");
        return new KeyboardInput(payload[0] != 0, payload[1] != 0, BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]), BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]));
    }

    public static byte[] Write(MouseInput input)
    {
        var buffer = new byte[MouseSize];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0), input.DeltaX);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), input.DeltaY);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), input.EventFlags);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(12), input.WheelDelta);
        return buffer;
    }

    public static MouseInput ReadMouse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < MouseSize) throw new InvalidDataException($"鼠标帧长度不对：{payload.Length}");
        return new MouseInput(BinaryPrimitives.ReadInt32LittleEndian(payload[0..]), BinaryPrimitives.ReadInt32LittleEndian(payload[4..]), BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]), BinaryPrimitives.ReadInt32LittleEndian(payload[12..]));
    }
}
