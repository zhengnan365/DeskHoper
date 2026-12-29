using System.Runtime.InteropServices;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

/// 接收端只拥有自己成功注入的 down；本机原先已按下的输入不属于远端。
public static class InputReceiver
{
    private static readonly InputOwnership Ownership = new(Send, NativePhysicalInputState.IsDown);
    public static bool Apply(KeyboardInput input) => Ownership.Apply(input);
    public static bool Apply(MouseInput input) => Ownership.Apply(input);
    internal static bool Reconcile(InputSnapshot snapshot) => Ownership.Reconcile(snapshot);
    public static void ReleaseAll() => Ownership.ReleaseAll();
    private static bool Send(UserInput.InputEvent input) =>
        UserInput.SendInput(1, [input], Marshal.SizeOf<UserInput.InputEvent>()) == 1;
}

/// 注入和物理状态查询可替换，回归测试不会触碰真实键鼠。
internal sealed class InputOwnership(Func<UserInput.InputEvent, bool> send, Func<int, bool, bool> locallyDown)
{
    private readonly object _gate = new();
    private readonly Dictionary<ushort, KeyboardInput> _keys = new();
    private byte _buttons;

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
            foreach (var button in InputButtons.All)
            {
                var owned = (_buttons & button.Vk) != 0;
                if (locallyDown(button.Vk, owned))
                {
                    flags &= ~(button.Down | button.Up);
                    if ((input.EventFlags & button.Up) != 0) _buttons = (byte)(_buttons & ~button.Vk);
                }
                else if (!owned) flags &= ~button.Up;
            }
            if (input.WheelDelta != 0) flags |= UserInput.MouseEventfWheel;
            if (flags == 0) return true;
            if (!send(UserInput.InputEvent.Mouse(input.DeltaX, input.DeltaY, flags, unchecked((uint)input.WheelDelta)))) return false;
            _buttons = InputButtons.Update(_buttons, flags);
            return true;
        }
    }

    public void ReleaseAll() => Reconcile(new InputSnapshot([], 0));

    internal bool Reconcile(InputSnapshot snapshot)
    {
        lock (_gate)
        {
            var success = true;
            foreach (var key in _keys.Values.ToArray())
            {
                if (snapshot.Keys.Contains(key.VirtualKey)) continue;
                var flags = (key.IsExtended ? UserInput.KeyboardEventfExtendedKey : 0u) | 2u;
                if (locallyDown(key.VirtualKey, true) || send(UserInput.InputEvent.Keyboard(key.VirtualKey, key.ScanCode, flags)))
                    _keys.Remove(key.VirtualKey);
                else success = false;
            }
            foreach (var button in InputButtons.All)
            {
                if ((snapshot.Buttons & button.Vk) != 0 || (_buttons & button.Vk) == 0) continue;
                if (locallyDown(button.Vk, true) || send(UserInput.InputEvent.Mouse(0, 0, button.Up, 0)))
                    _buttons = (byte)(_buttons & ~button.Vk);
                else success = false;
            }
            return success;
        }
    }
}
