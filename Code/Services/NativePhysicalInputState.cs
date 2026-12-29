using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

/// GetAsyncKeyState 在 SendInput 后也会变为 down，因此另外观察未注入的真实按键。
/// 后台消息线程只观察，不拦截；进程结束时 Windows 自动移除这些钩子。
internal static class NativePhysicalInputState
{
    private static readonly ConcurrentDictionary<int, byte> Physical = new();
    private static readonly Lazy<bool> Started = new(Start);
    private static readonly UserInput.HookProc KeyProc = Keyboard;
    private static readonly UserInput.HookProc MouseProc = Mouse;
    private static nint _keyHook, _mouseHook;
    private static int _observing;

    internal static bool IsDown(int key, bool remotelyOwned)
    {
        if (!Started.Value || Volatile.Read(ref _observing) == 0) throw new InvalidOperationException("无法观察本机物理键鼠，已停止接收远端输入。");
        return Physical.ContainsKey(key) || (!remotelyOwned && (UserInput.GetAsyncKeyState(key) & 0x8000) != 0);
    }

    private static bool Start()
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var instance = UserInput.GetModuleHandle(null);
                _keyHook = UserInput.SetWindowsHookEx(UserInput.WhKeyboardLl, KeyProc, instance, 0);
                _mouseHook = UserInput.SetWindowsHookEx(UserInput.WhMouseLl, MouseProc, instance, 0);
                if (_keyHook == 0 || _mouseHook == 0) throw new InvalidOperationException("物理输入观察钩子安装失败。");
                Volatile.Write(ref _observing, 1);
                ready.TrySetResult(true);
                while (GetMessage(out var message, 0, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
            }
            catch (Exception ex) { _ = AppLogger.ErrorAsync("Physical input observer failed", ex); }
            finally
            {
                Volatile.Write(ref _observing, 0);
                try
                {
                    if (_keyHook != 0) UserInput.UnhookWindowsHookEx(_keyHook);
                    if (_mouseHook != 0) UserInput.UnhookWindowsHookEx(_mouseHook);
                }
                catch (Exception ex) { _ = AppLogger.ErrorAsync("Physical input observer cleanup failed", ex); }
                _keyHook = _mouseHook = 0;
                Physical.Clear();
                ready.TrySetResult(false);
            }
        }) { IsBackground = true, Name = "DeskHoper.PhysicalInputObserver" };
        try { thread.Start(); return ready.Task.GetAwaiter().GetResult(); }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("Physical input observer startup failed", ex); return false; }
    }

    private static nint Keyboard(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<UserInput.KeyboardLlHookStruct>(lParam);
            if ((data.flags & 0x10) == 0)
            {
                if ((int)wParam is UserInput.WmKeyDown or UserInput.WmSysKeyDown) Physical[(int)data.vkCode] = 0;
                else if ((int)wParam is UserInput.WmKeyUp or UserInput.WmSysKeyUp) Physical.TryRemove((int)data.vkCode, out _);
            }
        }
        return UserInput.CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    private static nint Mouse(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<UserInput.MouseLlHookStruct>(lParam);
            if ((data.flags & 1) == 0)
            {
                var (key, down) = (int)wParam switch
                {
                    UserInput.WmLButtonDown => (1, true), UserInput.WmLButtonUp => (1, false),
                    UserInput.WmRButtonDown => (2, true), UserInput.WmRButtonUp => (2, false),
                    UserInput.WmMButtonDown => (4, true), UserInput.WmMButtonUp => (4, false), _ => (0, false)
                };
                if (key != 0)
                {
                    if (down) Physical[key] = 0;
                    else Physical.TryRemove(key, out _);
                }
            }
        }
        return UserInput.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Hwnd; public uint Id; public nint WParam, LParam; public uint Time; public int X, Y; }
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Message message, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref Message message);
}
