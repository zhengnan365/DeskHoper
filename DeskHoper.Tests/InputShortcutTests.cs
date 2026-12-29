using MonitorSwitch.Native;
using MonitorSwitch.Services;

internal static class InputShortcutTests
{
    public static Task RunAsync()
    {
        const ushort space = 0x20, escape = 0x1B, q = 0x51;
        var keys = new InputShortcutState();
        ShortcutKeyRoute Press(ushort key, InputShortcut expected = InputShortcut.None, bool forwarding = true,
            bool injected = false, bool down = true)
        {
            var route = keys.Process(key, down, injected, forwarding, out var shortcut);
            Check(shortcut == expected, $"Key {key:X2} fired {shortcut}, expected {expected}");
            if (expected != InputShortcut.None) Check(route == ShortcutKeyRoute.Suppress, "Shortcut leaked to peer or WM_HOTKEY");
            return route;
        }

        // A global press may still be held when the ACK installs the forwarding hook.
        Press(0xA2, forwarding: false);
        Press(0xA5, forwarding: false);
        Press(0xA1, forwarding: false);
        Press(space, forwarding: false);
        Check(keys.TakeRegisteredPress(InputShortcut.Toggle), "Local chord should authorize WM_HOTKEY");
        Press(space, forwarding: false);
        Check(!keys.TakeRegisteredPress(InputShortcut.Toggle), "Repeat or duplicate WM_HOTKEY toggled twice");
        Check(Press(space) == ShortcutKeyRoute.Local, "Held Space must not reach the peer on startup");
        Check(Press(space, down: false) == ShortcutKeyRoute.Local, "Initial Space up must go to the local system");
        Press(space, InputShortcut.Toggle);
        Check(!keys.TakeRegisteredPress(InputShortcut.Toggle), "The hook and WM_HOTKEY cannot both own a press");
        Check(Press(space, forwarding: false) == ShortcutKeyRoute.Suppress, "Repeat after stopping would re-arm");
        Press(space, forwarding: false, down: false);
        Check(Press(0xA1, down: false) == ShortcutKeyRoute.Local, "Local Shift would stick after activation");

        keys = new InputShortcutState();
        Press(0xA3);
        Press(0xA2);
        Press(0xA3, down: false);
        Press(0xA4);
        Press(0x31, InputShortcut.Desktop);
        Press(0x31);
        Press(0x31, down: false);
        Press(0x32, InputShortcut.Laptop);
        Press(q, InputShortcut.Release);
        Check(Press(escape) == ShortcutKeyRoute.Normal, "Ctrl+Alt+Esc without Shift must pass through");
        Press(0x10);
        Check(Press(escape) == ShortcutKeyRoute.Normal, "Adding Shift while Esc repeats cannot trigger release");
        Press(escape, down: false);
        Press(escape, InputShortcut.ForceLocal);
        Press(0x10, down: false);
        Check(Press(escape, down: false) == ShortcutKeyRoute.Suppress, "An intercepted down needs an intercepted up");

        keys = new InputShortcutState();
        Press(0x11);
        Press(0x12, injected: true);
        Press(0x10);
        Check(Press(space) == ShortcutKeyRoute.Normal, "Injected Alt completed a physical chord");
        Press(space, down: false);
        Press(0x12);
        Press(0x10, injected: true, down: false);
        Press(space, forwarding: false, injected: true);
        Check(!keys.TakeRegisteredPress(InputShortcut.Toggle), "Injected Space authorized WM_HOTKEY");
        Press(space, InputShortcut.Toggle);
        Press(space, forwarding: false, down: false);
        Press(space, InputShortcut.Toggle, forwarding: false);
        Check(!keys.TakeRegisteredPress(InputShortcut.Toggle), "Held, forwarded modifiers would toggle twice after release");
        Check(InputForwarder.IsInjectedKeyboard(0, UserInput.InputEvent.InjectTag)
            && InputForwarder.IsInjectedKeyboard(0x12, 0) && !InputForwarder.IsInjectedKeyboard(1, 0),
            "SendInput and DeskHoper-tagged events must bypass the forwarding hook");
        return Task.CompletedTask;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
