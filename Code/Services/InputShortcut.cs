namespace MonitorSwitch.Services;

// Values are the terminal virtual keys used by both RegisterHotKey and WH_KEYBOARD_LL.
internal enum InputShortcut : ushort
{
    None,
    Desktop = 0x31,
    Laptop = 0x32,
    Release = 0x51,
    Toggle = 0x20,
    ForceLocal = 0x1B
}

internal enum ShortcutKeyRoute { Normal, Local, Suppress }

/// Tracks only shortcut keys. The local observer and the forwarding hook share the
/// physical edges so switching hooks mid-press never turns auto-repeat into a new press.
internal sealed class InputShortcutState
{
    private readonly Dictionary<ushort, ShortcutKeyRoute> _held = [];
    private readonly HashSet<InputShortcut> _pending = [];

    internal ShortcutKeyRoute Process(ushort key, bool down, bool injected, bool forwarding, out InputShortcut shortcut)
    {
        shortcut = InputShortcut.None;
        var terminal = (InputShortcut)key;
        var isTrigger = terminal is InputShortcut.Desktop or InputShortcut.Laptop or InputShortcut.Release
            or InputShortcut.Toggle or InputShortcut.ForceLocal;
        if (!isTrigger && key is not (0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5))
            return ShortcutKeyRoute.Normal;

        lock (_held)
        {
            // WM_HOTKEY alone cannot distinguish SendInput from a physical press.
            if (injected)
            {
                if (down) _pending.Remove(terminal);
                return ShortcutKeyRoute.Local;
            }
            if (!down)
                return _held.Remove(key, out var previous) ? previous : ShortcutKeyRoute.Normal;

            // A key passed through the forwarding hook is also seen by the local observer.
            if (_held.TryGetValue(key, out var route))
            {
                if (!forwarding && route == ShortcutKeyRoute.Normal) _held[key] = ShortcutKeyRoute.Local;
                return route;
            }

            route = forwarding ? ShortcutKeyRoute.Normal : ShortcutKeyRoute.Local;
            if (isTrigger)
            {
                _pending.Remove(terminal);
                if (Matches(terminal))
                {
                    // After release, a modifier whose down was sent to the peer is
                    // still physically held but invisible to RegisterHotKey.
                    if (forwarding || _held.ContainsValue(ShortcutKeyRoute.Normal))
                    {
                        shortcut = terminal;
                        route = ShortcutKeyRoute.Suppress;
                    }
                    else _pending.Add(terminal);
                }
            }
            _held.Add(key, route);
            return route;
        }
    }

    internal bool TakeRegisteredPress(InputShortcut shortcut)
    {
        lock (_held) return _pending.Remove(shortcut);
    }

    private bool Matches(InputShortcut shortcut)
    {
        var control = Held(0x11, 0xA2, 0xA3);
        var alt = Held(0x12, 0xA4, 0xA5);
        var shift = Held(0x10, 0xA0, 0xA1);
        return control && alt && !_held.ContainsKey(0x5B) && !_held.ContainsKey(0x5C)
            && shift == (shortcut is InputShortcut.Toggle or InputShortcut.ForceLocal);
    }

    private bool Held(ushort generic, ushort left, ushort right) =>
        _held.ContainsKey(generic) || _held.ContainsKey(left) || _held.ContainsKey(right);
}
