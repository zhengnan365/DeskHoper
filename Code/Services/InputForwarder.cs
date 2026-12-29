using System.Runtime.InteropServices;
using System.Threading.Channels;
using MonitorSwitch.Native;

namespace MonitorSwitch.Services;

/// 控制端：装低级钩子，把本机键鼠拦下来转发出去，并让本机不响应。
/// 三条铁律：
/// 1. 钩子回调里绝不能 await 网络。回调跑在专用线程的消息循环上，一卡住本机就是真的敲不动键盘，
///    所以只往 Channel 里塞，由另一个线程慢慢发。
/// 2. 按键的 up 不能丢。所有输入共用一个无界队列，只合并相邻的鼠标位移。
/// 3. 交回热键在钩子内直接停止拦截，再通知界面，不依赖 WM_HOTKEY 或网络。
public sealed class InputForwarder : IDisposable
{
    internal const int EscapeVirtualKey = (int)InputShortcut.Release;
    internal InputShortcutState Shortcuts { get; init; } = new();
    internal Action<InputShortcut>? SwitchProfile { get; init; }
    private const uint LlmhfInjected = 0x00000001;
    private const uint WmQuit = 0x0012;

    private readonly Func<KeyboardInput, Task> _sendKeyboard;
    private readonly Func<MouseInput, Task> _sendMouse;
    private readonly Action _escapePressed;
    private readonly Func<bool> _shareKeyboard;
    private readonly Func<bool> _shareMouse;
    // 计时器只排入快照标记（空帧），按键状态由唯一的发送者按出队顺序维护。
    private readonly record struct Frame(KeyboardInput? Key = null, MouseInput? Mouse = null);
    private readonly Channel<Frame> _frames = Channel.CreateUnbounded<Frame>(new() { SingleReader = true });
    internal Func<InputSnapshot, Task>? SendSnapshotAsync { get; init; }
    private readonly UserInput.HookProc _keyboardProc;
    private readonly UserInput.HookProc _mouseProc;
    private readonly UserInput.WndProc _rawProc;
    private const int RawBufferBytes = 512;
    private readonly string _rawClassName = $"DeskHoper.RawInput.{Guid.NewGuid():N}";
    private nint _rawWindow;
    private nint _rawBuffer;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<InputStartupResult> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _startGate = new();
    private readonly InputHookCallbacks? _testHooks;
    private readonly Dictionary<ushort, KeyboardInput> _forwardedKeys = new();
    private byte _forwardedButtons;
    private int _stopRequested;
    public Task Completion => _completion.Task;
    private nint _keyboardHook;
    private nint _mouseHook;
    private uint _win32ThreadId;
    private int _started;
    private int _running;
    public string? FailureReason { get; private set; }

    /// 发送委托要 await 回来：不等待的话泵会跑到网络前面，把帧堆在队列里，
    /// 一旦有次抖动就变成"攒一批再放出去"的橡皮筋手感。同时最多一帧在飞。
    public InputForwarder(Func<KeyboardInput, Task> sendKeyboard, Func<MouseInput, Task> sendMouse, Action escapePressed, Func<bool> shareKeyboard, Func<bool> shareMouse)
        : this(sendKeyboard, sendMouse, escapePressed, shareKeyboard, shareMouse, null) { }

    internal InputForwarder(Func<KeyboardInput, Task> sendKeyboard, Func<MouseInput, Task> sendMouse, Action escapePressed, Func<bool> shareKeyboard, Func<bool> shareMouse, InputHookCallbacks? testHooks)
    {
        _testHooks = testHooks;
        _sendKeyboard = sendKeyboard;
        _sendMouse = sendMouse;
        _escapePressed = escapePressed;
        _shareKeyboard = shareKeyboard;
        _shareMouse = shareMouse;
        // 委托必须被字段持有：非托管回调进来时托管侧要是已经把它 GC 掉，进程直接崩在回调里。
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
        _rawProc = RawWindowProc;
    }

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public void Start()
    {
        lock (_startGate)
        {
            if (_stopRequested != 0 || _started != 0) return;
            _started = 1;
            try
            {
                var thread = new Thread(Run) { IsBackground = true, Name = "DeskHoper.InputForwarder" };
                thread.Start();
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                _stopRequested = 1;
                _ready.TrySetResult(new(false, ex.Message));
                _completion.TrySetResult();
            }
        }
    }

    public Task<InputStartupResult> StartAsync() { Start(); return _ready.Task; }

    private void Run()
    {
        var instance = nint.Zero;
        var initializationAttempted = false;
        Task pump = Task.CompletedTask;
        try
        {
            if (Volatile.Read(ref _stopRequested) != 0) return;
            if (_testHooks is not null) { initializationAttempted = true; _testHooks.Initialize(); }
            else
            {
                _win32ThreadId = GetCurrentThreadId();
                PeekMessage(out _, nint.Zero, 0, 0, 0);
                instance = UserInput.GetModuleHandle(null);
                _rawBuffer = Marshal.AllocHGlobal(RawBufferBytes);
                StartRawMouse(instance); // Throw before installing blocking hooks if mouse motion cannot be read.
                _keyboardHook = UserInput.SetWindowsHookEx(UserInput.WhKeyboardLl, _keyboardProc, instance, 0);
                if (_keyboardHook == 0) throw new InvalidOperationException($"键盘钩子安装失败，错误码 {Marshal.GetLastWin32Error()}。");
                _mouseHook = UserInput.SetWindowsHookEx(UserInput.WhMouseLl, _mouseProc, instance, 0);
                if (_mouseHook == 0) throw new InvalidOperationException($"鼠标钩子安装失败，错误码 {Marshal.GetLastWin32Error()}。");
            }
            if (Volatile.Read(ref _stopRequested) != 0) return;
            Volatile.Write(ref _running, 1);
            pump = Task.Run(PumpAsync);
            _ready.TrySetResult(new(true, null));
            if (_testHooks is not null) _testHooks.MessageLoop();
            else while (Volatile.Read(ref _stopRequested) == 0)
            {
                var result = GetMessage(out var message, nint.Zero, 0, 0);
                if (result == 0) break;
                if (result < 0) throw new InvalidOperationException($"输入消息循环失败，错误码 {Marshal.GetLastWin32Error()}。");
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            _ = AppLogger.ErrorAsync("Input forwarding failed", ex);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            Interlocked.Exchange(ref _stopRequested, 1);
            try
            {
                if (_testHooks is not null) { if (initializationAttempted) _testHooks.Cleanup(); }
                else
                {
                    if (_keyboardHook != 0) UserInput.UnhookWindowsHookEx(_keyboardHook);
                    if (_mouseHook != 0) UserInput.UnhookWindowsHookEx(_mouseHook);
                    if (_rawWindow != 0) UserInput.DestroyWindow(_rawWindow);
                    if (instance != 0) UnregisterClass(_rawClassName, instance);
                }
            }
            catch (Exception ex) { FailureReason ??= ex.Message; _ = AppLogger.ErrorAsync("Input hook cleanup failed", ex); }
            finally
            {
                _keyboardHook = _mouseHook = _rawWindow = 0;
                if (_rawBuffer != 0) Marshal.FreeHGlobal(_rawBuffer);
                _rawBuffer = 0;
                // Every intercepted down gets an up, including input held during stop/share toggles.
                foreach (var key in _forwardedKeys.Values) _frames.Writer.TryWrite(new(Key: key with { IsDown = false }));
                foreach (var button in InputButtons.All)
                    if ((_forwardedButtons & button.Vk) != 0)
                        _frames.Writer.TryWrite(new(Mouse: new MouseInput(0, 0, button.Up, 0)));
                _forwardedKeys.Clear();
                _forwardedButtons = 0;
                _frames.Writer.TryComplete();
                _ready.TrySetResult(new(false, FailureReason ?? "输入接管已取消。"));
                _ = FinishAsync(pump);
            }
        }
    }

    private async Task FinishAsync(Task pump)
    {
        try { await pump.ConfigureAwait(false); _completion.TrySetResult(); }
        catch (Exception ex) { _completion.TrySetException(ex); }
    }

    /// 鼠标位移改由原始输入提供。注册到一块消息窗口上，RIDEV_INPUTSINK 保证程序在后台也收得到。
    private void StartRawMouse(nint instance)
    {
        var className = _rawClassName;
        var classEx = new UserInput.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<UserInput.WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_rawProc),
            hInstance = instance,
            lpszClassName = className,
        };
        if (UserInput.RegisterClassEx(ref classEx) == 0 && Marshal.GetLastWin32Error() != 1410)   // 1410 = 类已注册过
            throw new InvalidOperationException($"原始鼠标窗口类注册失败，错误码 {Marshal.GetLastWin32Error()}。");
        _rawWindow = UserInput.CreateWindowEx(0, className, null, 0, 0, 0, 0, 0, UserInput.HwndMessage, nint.Zero, instance, nint.Zero);
        if (_rawWindow == nint.Zero)
            throw new InvalidOperationException($"原始鼠标窗口创建失败，错误码 {Marshal.GetLastWin32Error()}。");
        var device = new UserInput.RawInputDevice
        {
            usagePage = UserInput.UsagePageGeneric,
            usage = UserInput.UsageMouse,
            flags = UserInput.RidevInputsink,
            window = _rawWindow,
        };
        if (!UserInput.RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<UserInput.RawInputDevice>()))
            throw new InvalidOperationException($"原始鼠标注册失败，错误码 {Marshal.GetLastWin32Error()}。");
    }

    private nint RawWindowProc(nint hwnd, uint message, nint wParam, nint lParam)
        => message == UserInput.WmInput ? ReadRawMouse(lParam) : UserInput.DefWindowProc(hwnd, message, wParam, lParam);

    private nint ReadRawMouse(nint header)
    {
        if (!IsRunning || Volatile.Read(ref _stopRequested) != 0) return 0;
        uint size = 0;
        if (UserInput.GetRawInputData(header, UserInput.RidInput, nint.Zero, ref size, UserInput.RawInputHeaderSize) == 0xFFFFFFFF) return 0;
        // 比预想的大就当没看见：平板、触摸板、摇杆的载荷结构不一样，硬解析会读到别的东西上去。
        if (size < UserInput.RawMouseExtraInfoOffset + sizeof(uint) || size > RawBufferBytes) return 0;
        if (UserInput.GetRawInputData(header, UserInput.RidInput, _rawBuffer, ref size, UserInput.RawInputHeaderSize) == 0xFFFFFFFF) return 0;
        if (Marshal.ReadInt32(_rawBuffer, 0) != 0) return 0;   // RAWINPUTHEADER.type，0 才是鼠标
        // 本机注入出去的移动同样会变成原始输入。两台实例同机跑、或者哪台两边都开了转发时，
        // 不认这个标记就会把自己发的再发一遍，光标直接失控。
        if (Marshal.ReadInt32(_rawBuffer, UserInput.RawMouseExtraInfoOffset) == UserInput.InputEvent.InjectTag) return 0;
        if (((ushort)Marshal.ReadInt16(_rawBuffer, UserInput.RawMouseFlagsOffset) & UserInput.MouseMoveAbsolute) != 0) return 0;   // 远程桌面/平板给的是绝对坐标，不是设备位移
        var dx = Marshal.ReadInt32(_rawBuffer, UserInput.RawMouseLastXOffset);
        var dy = Marshal.ReadInt32(_rawBuffer, UserInput.RawMouseLastYOffset);
        if (dx != 0 || dy != 0) TryForward(new MouseInput(dx, dy, UserInput.MouseEventfMove, 0));
        return 0;
    }

    private async Task PumpAsync()
    {
        try
        {
            await SendFramesAsync();
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            Dispose();
            _ = AppLogger.ErrorAsync("Input forwarding stopped after send failure", ex);
        }

        if (SendSnapshotAsync is null) return;
        try { await SendSnapshotAsync(new InputSnapshot([], 0)); }
        catch (Exception ex)
        {
            FailureReason ??= ex.Message;
            _ = AppLogger.ErrorAsync("Final input snapshot failed", ex);
        }
    }

    internal void QueueSnapshot()
    {
        if (IsRunning && SendSnapshotAsync is not null) _frames.Writer.TryWrite(default);
    }

    private async Task SendFramesAsync()
    {
        const int snapshotIntervalMs = 350;
        var sendSnapshot = SendSnapshotAsync;
        var sentKeys = sendSnapshot is null ? null : new HashSet<ushort>();
        byte sentButtons = 0;
        await using var timer = sendSnapshot is null ? null
            : new Timer(_ => QueueSnapshot(), null, snapshotIntervalMs, snapshotIntervalMs);
        await foreach (var frame in _frames.Reader.ReadAllAsync())
        {
            if (frame.Key is { } key)
            {
                await _sendKeyboard(key);
                if (key.IsDown) sentKeys?.Add(key.VirtualKey);
                else sentKeys?.Remove(key.VirtualKey);
            }
            else if (frame.Mouse is { EventFlags: UserInput.MouseEventfMove } move)
            {
                int dx = move.DeltaX, dy = move.DeltaY;
                while (_frames.Reader.TryPeek(out var next) && next.Mouse is { EventFlags: UserInput.MouseEventfMove } adjacent)
                {
                    _frames.Reader.TryRead(out _);
                    dx += adjacent.DeltaX;
                    dy += adjacent.DeltaY;
                }
                if (dx != 0 || dy != 0) await _sendMouse(move with { DeltaX = dx, DeltaY = dy });
            }
            else if (frame.Mouse is { } mouse)
            {
                await _sendMouse(mouse);
                if (sendSnapshot is not null) sentButtons = InputButtons.Update(sentButtons, mouse.EventFlags);
            }
            else if (sendSnapshot is not null && sentKeys is not null)
                await sendSnapshot(new InputSnapshot(sentKeys.ToArray(), sentButtons));
        }
    }

    private nint KeyboardCallback(int code, nint wParam, nint lParam)
    {
        if (code < 0 || !IsRunning || Volatile.Read(ref _stopRequested) != 0) return UserInput.CallNextHookEx(_keyboardHook, code, wParam, lParam);
        var data = Marshal.PtrToStructure<UserInput.KeyboardLlHookStruct>(lParam);
        if (IsInjectedKeyboard(data.flags, data.dwExtraInfo)) return UserInput.CallNextHookEx(_keyboardHook, code, wParam, lParam);
        var message = (int)wParam;
        var isDown = message is UserInput.WmKeyDown or UserInput.WmSysKeyDown;
        var isUp = message is UserInput.WmKeyUp or UserInput.WmSysKeyUp;
        if (!isDown && !isUp) return UserInput.CallNextHookEx(_keyboardHook, code, wParam, lParam);
        var vk = (ushort)data.vkCode;
        // 只共享鼠标时也要能交回。接管前本机按下的修饰键必须在本机抬起。
        var route = Shortcuts.Process(vk, isDown, injected: false, forwarding: true, out var shortcut);
        if (route == ShortcutKeyRoute.Local) return UserInput.CallNextHookEx(_keyboardHook, code, wParam, lParam);
        if (route == ShortcutKeyRoute.Suppress)
        {
            if (shortcut is InputShortcut.Desktop or InputShortcut.Laptop) SwitchProfile?.Invoke(shortcut);
            else if (shortcut is InputShortcut.Release or InputShortcut.Toggle or InputShortcut.ForceLocal)
            {
                Dispose();
                _escapePressed();
            }
            return 1;
        }
        if (!_shareKeyboard() && !_forwardedKeys.ContainsKey(vk)) return UserInput.CallNextHookEx(_keyboardHook, code, wParam, lParam);
        var key = new KeyboardInput(isDown, (data.flags & UserInput.LlwkhfExtended) != 0, vk, (ushort)data.scanCode);
        return TryForward(key) ? 1 : UserInput.CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    // 两个 TryForward 都由钩子线程调用；发送线程不读取这里的集合。
    internal bool TryForward(KeyboardInput key)
    {
        if (!_frames.Writer.TryWrite(new(Key: key))) return false;
        if (key.IsDown) _forwardedKeys[key.VirtualKey] = key;
        else _forwardedKeys.Remove(key.VirtualKey);
        return true;
    }

    private nint MouseCallback(int code, nint wParam, nint lParam)
    {
        if (code < 0 || !IsRunning || Volatile.Read(ref _stopRequested) != 0) return UserInput.CallNextHookEx(_mouseHook, code, wParam, lParam);
        var data = Marshal.PtrToStructure<MouseHookData>(lParam);
        // 被控端注入回来的输入钩子同样看得见。同机跑两个实例时不认这个标记就会无限回环。
        if ((data.flags & LlmhfInjected) != 0) return UserInput.CallNextHookEx(_mouseHook, code, wParam, lParam);
        // 和键盘同理：没勾"共享鼠标"就不拦也不发。
        var message = (int)wParam;
        // 只负责把本机的移动吞掉，让控制端光标停在原地；真正的位移由原始输入给。
        if (message == UserInput.WmMouseMove)
            return _shareMouse() ? 1 : UserInput.CallNextHookEx(_mouseHook, code, wParam, lParam);
        var mouse = message == UserInput.WmMouseWheel
            ? new MouseInput(0, 0, UserInput.MouseEventfWheel, unchecked((short)(data.mouseData >> 16)))
            : new MouseInput(0, 0, ButtonFlags(message), 0);
        if (mouse.EventFlags != 0 && TryForward(mouse)) return 1;
        return UserInput.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    internal bool TryForward(MouseInput mouse)
    {
        var flags = mouse.EventFlags;
        if (flags is UserInput.MouseEventfMove or UserInput.MouseEventfWheel)
            return _shareMouse() && _frames.Writer.TryWrite(new(Mouse: mouse));
        var updated = InputButtons.Update(_forwardedButtons, flags);
        // 关闭共享后只转发能清除已按下位的 up。
        if (!_shareMouse() && (_forwardedButtons & ~updated) == 0) return false;
        if (!_frames.Writer.TryWrite(new(Mouse: mouse))) return false;
        _forwardedButtons = updated;
        return true;
    }

    private static uint ButtonFlags(int message) => message switch
    {
        UserInput.WmLButtonDown => UserInput.MouseEventfLeftDown,
        UserInput.WmLButtonUp => UserInput.MouseEventfLeftUp,
        UserInput.WmRButtonDown => UserInput.MouseEventfRightDown,
        UserInput.WmRButtonUp => UserInput.MouseEventfRightUp,
        UserInput.WmMButtonDown => UserInput.MouseEventfMiddleDown,
        UserInput.WmMButtonUp => UserInput.MouseEventfMiddleUp,
        _ => 0
    };

    internal static bool IsInjectedKeyboard(uint flags) => (flags & 0x12) != 0;
    internal static bool IsInjectedKeyboard(uint flags, nint extraInfo) =>
        IsInjectedKeyboard(flags) || extraInfo == UserInput.InputEvent.InjectTag;

    public Task StopAsync()
    {
        Dispose();
        return Completion;
    }

    public void Dispose()
    {
        lock (_startGate)
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
            if (_started == 0)
            {
                _frames.Writer.TryComplete();
                _ready.TrySetResult(new(false, "输入接管已取消。"));
                _completion.TrySetResult();
            }
        }
        if (_testHooks is not null) _testHooks.RequestStop?.Invoke();
        else if (_win32ThreadId != 0) PostThreadMessage(_win32ThreadId, WmQuit, 0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        public int ptX;
        public int ptY;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, nint instance);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    private static extern bool PeekMessage(out Msg message, nint hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out Msg message, nint hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessage(ref Msg message);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, int wParam, int lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}

public readonly record struct InputStartupResult(bool Success, string? Error);
internal sealed record InputHookCallbacks(Action Initialize, Action MessageLoop, Action Cleanup, Action? RequestStop = null);
