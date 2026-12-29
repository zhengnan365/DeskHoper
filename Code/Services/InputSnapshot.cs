using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

/// Keys 是当前按下的虚拟键码，Buttons 的左、右、中键位分别为 1、2、4。
internal sealed record InputSnapshot(ushort[] Keys, byte Buttons);

internal static class InputButtons
{
    // 这三个鼠标键的 VK 恰好也是快照中的位掩码。
    internal static readonly (byte Vk, uint Down, uint Up)[] All =
    [
        (1, UserInput.MouseEventfLeftDown, UserInput.MouseEventfLeftUp),
        (2, UserInput.MouseEventfRightDown, UserInput.MouseEventfRightUp),
        (4, UserInput.MouseEventfMiddleDown, UserInput.MouseEventfMiddleUp)
    ];

    internal static byte Update(byte buttons, uint flags)
    {
        foreach (var button in All)
        {
            if ((flags & button.Down) != 0) buttons |= button.Vk;
            if ((flags & button.Up) != 0) buttons = (byte)(buttons & ~button.Vk);
        }
        return buttons;
    }
}
