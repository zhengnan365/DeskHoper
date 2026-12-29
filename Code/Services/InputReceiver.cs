using System.Runtime.InteropServices;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

/// 接收端只拥有自己成功注入的 down；本机原先已按下的输入不属于远端。
public static class InputReceiver
{
    private static readonly InputOwnership Ownership = new(Send, NativePhysicalInputState.IsDown);
    public static bool Apply(KeyboardInput input) => Ownership.Apply(input);
    public static bool Apply(MouseInput input) => Ownership.Apply(input);
    public static void ReleaseAll() => Ownership.ReleaseAll();
    private static bool Send(UserInput.InputEvent input) =>
        UserInput.SendInput(1, [input], Marshal.SizeOf<UserInput.InputEvent>()) == 1;
}

/// 注入和物理状态查询可替换，回归测试不会触碰真实键鼠。
internal sealed class InputOwnership(Func<UserInput.InputEvent, bool> send, Func<int, bool, bool> locallyDown)
{
    private readonly object _gate = new();
    private readonly Dictionary<ushort, KeyboardInput> _keys = new();
    private readonly HashSet<int> _buttons = new();
    private static readonly (int Vk, uint Down, uint Up)[] Buttons =
    [ (1, UserInput.MouseEventfLeftDown, UserInput.MouseEventfLeftUp),
      (2, UserInput.MouseEventfRightDown, UserInput.MouseEventfRightUp),
      (4, UserInput.MouseEventfMiddleDown, UserInput.MouseEventfMiddleUp) ];

    public bool Apply(KeyboardInput input)
    {
        lock (_gate)
        {
            var owned = _keys.ContainsKey(input.VirtualKey);
            if (locallyDown(input.VirtualKey, owned))
            {
                if (!input.IsDown) _keys.Remove(input.VirtualKey);
                return true;
            }
            if (!input.IsDown && !owned) return true;
            var flags = (input.IsExtended ? UserInput.KeyboardEventfExtendedKey : 0u) | (input.IsDown ? 0u : 2u);
            if (!send(UserInput.InputEvent.Keyboard(input.VirtualKey, input.ScanCode, flags))) return false;
            if (input.IsDown) _keys[input.VirtualKey] = input;
            else _keys.Remove(input.VirtualKey);
            return true;
        }
    }

    public bool Apply(MouseInput input)
    {
        lock (_gate)
        {
            var flags = input.EventFlags;
            foreach (var button in Buttons)
            {
                var owned = _buttons.Contains(button.Vk);
                if (locallyDown(button.Vk, owned))
                {
                    flags &= ~(button.Down | button.Up);
                    if ((input.EventFlags & button.Up) != 0) _buttons.Remove(button.Vk);
                }
                else if (!owned) flags &= ~button.Up;
            }
            if (input.WheelDelta != 0) flags |= UserInput.MouseEventfWheel;
            if (flags == 0) return true;
            if (!send(UserInput.InputEvent.Mouse(input.DeltaX, input.DeltaY, flags, unchecked((uint)input.WheelDelta)))) return false;
            foreach (var button in Buttons)
            {
                if ((flags & button.Down) != 0) _buttons.Add(button.Vk);
                if ((flags & button.Up) != 0) _buttons.Remove(button.Vk);
            }
            return true;
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (var key in _keys.Values.ToArray())
            {
                if (locallyDown(key.VirtualKey, true) || send(UserInput.InputEvent.Keyboard(key.VirtualKey, key.ScanCode,
                    (key.IsExtended ? UserInput.KeyboardEventfExtendedKey : 0u) | 2u))) _keys.Remove(key.VirtualKey);
            }
            foreach (var button in Buttons)
                if (_buttons.Contains(button.Vk) && (locallyDown(button.Vk, true) ||
                    send(UserInput.InputEvent.Mouse(0, 0, button.Up, 0)))) _buttons.Remove(button.Vk);
        }
    }
}
