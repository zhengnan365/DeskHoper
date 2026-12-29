using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

public sealed class HotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _actions = [];
    private readonly Dispatcher? _observer;
    private readonly InputShortcutState? _shortcuts;
    private readonly Action<InputShortcut>? _handleShortcut;
    private int _nextId;
    public HotkeyService(HwndSource source) { _source = source; _source.AddHook(WndProc); }

    internal HotkeyService(HwndSource source, InputShortcutState shortcuts, Action<InputShortcut> handleShortcut) : this(source)
    {
        _shortcuts = shortcuts;
        _handleShortcut = handleShortcut;
        // Keep SendInput and the UI dispatcher independent of the physical key observer.
        var ready = new TaskCompletionSource<Dispatcher?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => ObserveKeyboard(shortcuts, ready))
            { IsBackground = true, Name = "DeskHoper.Shortcuts" };
        thread.Start();
        _observer = ready.Task.GetAwaiter().GetResult();
    }

    internal bool RegisterShortcut(InputShortcut shortcut)
    {
        if (_observer is null || _shortcuts is null || _handleShortcut is null) return false;
        var modifiers = ModifierKeys.Control | ModifierKeys.Alt;
        if (shortcut is InputShortcut.Toggle or InputShortcut.ForceLocal) modifiers |= ModifierKeys.Shift;
        return Register(modifiers, (uint)shortcut, () =>
        {
            if (_shortcuts.TakeRegisteredPress(shortcut)) _handleShortcut(shortcut);
        }, out _);
    }

    private void ObserveKeyboard(InputShortcutState shortcuts, TaskCompletionSource<Dispatcher?> ready)
    {
        nint hook = 0;
        UserInput.HookProc callback = (code, wParam, lParam) =>
        {
            var message = (int)wParam;
            var down = message is UserInput.WmKeyDown or UserInput.WmSysKeyDown;
            if (code >= 0 && (down || message is UserInput.WmKeyUp or UserInput.WmSysKeyUp))
            {
                var data = Marshal.PtrToStructure<UserInput.KeyboardLlHookStruct>(lParam);
                var injected = InputForwarder.IsInjectedKeyboard(data.flags, data.dwExtraInfo);
                var route = shortcuts.Process((ushort)data.vkCode, down, injected, forwarding: false, out var shortcut);
                if (shortcut != InputShortcut.None)
                    _ = _source.Dispatcher.InvokeAsync(() => _handleShortcut?.Invoke(shortcut));
                if (route == ShortcutKeyRoute.Suppress) return 1;
            }
            return UserInput.CallNextHookEx(hook, code, wParam, lParam);
        };
        try
        {
            hook = UserInput.SetWindowsHookEx(UserInput.WhKeyboardLl, callback, UserInput.GetModuleHandle(null), 0);
            if (hook == 0) throw new InvalidOperationException($"快捷键观察失败，错误码 {Marshal.GetLastWin32Error()}。");
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("Shortcut observer failed", ex); }
        finally
        {
            ready.TrySetResult(null);
            if (hook != 0) UserInput.UnhookWindowsHookEx(hook);
            GC.KeepAlive(callback);
        }
    }

    public bool Register(ModifierKeys modifiers, uint key, Action action, out int id)
    {
        id = ++_nextId;
        if (!RegisterHotKey(_source.Handle, id, (uint)modifiers | ModNoRepeat, key)) { id = 0; return false; }
        _actions[id] = action; return true;
    }
    public void Unregister(int id) { if (id == 0) return; UnregisterHotKey(_source.Handle, id); _actions.Remove(id); }
    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled) { if (msg == WmHotKey && _actions.TryGetValue((int)wParam, out var action)) { action(); handled = true; } return 0; }
    public void Dispose()
    {
        foreach (var id in _actions.Keys.ToArray()) Unregister(id);
        _source.RemoveHook(WndProc);
        _observer?.BeginInvokeShutdown(DispatcherPriority.Send);
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(nint hWnd, int id);
    [Flags] public enum ModifierKeys : uint { Alt = 1, Control = 2, Shift = 4, Win = 8 }
}
