using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using MonitorSwitch.Services;
using MonitorSwitch.Views;

namespace MonitorSwitch;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\DeskHoper-7f12d6c1-5f33-4c6d-9e48-5f16c20e4d31";
    private const string WakeEventName = "Local\\DeskHoper-Wake-7f12d6c1-5f33-4c6d-9e48-5f16c20e4d31";
    private const string WakeMessageName = "DeskHoper.WakeMainWindow-7f12d6c1";
    private static readonly uint WakeWindowMessage = RegisterWindowMessage(WakeMessageName);
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private Thread? _wakeThread;
    private MainWindow? _mainWindow;
    private bool _restorePending;
    private volatile bool _exiting;
    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            // 已经有一个在跑：藏到托盘时它没有任务栏按钮，光退出会让人以为双击没反应，
            // 所以通知已有实例在它自己的 WPF 线程里恢复窗口，而不是从外部直接 ShowWindow。
            WakeExistingInstance();
            Environment.Exit(0);
            return;
        }
        // 窗口长期隐藏后，部分显卡/虚拟显示驱动的硬件渲染表面无法正常恢复。
        // 本程序以文字和表单为主，使用进程级软件绘制，同时覆盖状态弹窗等辅助窗口。
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        base.OnStartup(e);
        StartWakeListener();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        _ = AppLogger.InfoAsync($"Configuration directory={AppPaths.ConfigDirectory}");
        _ = AppLogger.InfoAsync($"App start runtime={Environment.Version} os={Environment.OSVersion} processArchitecture={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        _ = AppLogger.InfoAsync($"UI rendering mode={System.Windows.Media.RenderOptions.ProcessRenderMode} tier={System.Windows.Media.RenderCapability.Tier >> 16}");
    }

    private void StartWakeListener()
    {
        try
        {
            var wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeEvent = wakeEvent;
            _wakeThread = new Thread(() =>
            {
                while (!_exiting)
                {
                    try
                    {
                        if (!wakeEvent.WaitOne(250)) continue;
                        if (!_exiting) RequestRestoreMainWindow();
                    }
                    catch (ObjectDisposedException) { return; }
                }
            }) { IsBackground = true, Name = "DeskHoper.Wake" };
            _wakeThread.Start();
        }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("Could not start external launch listener", ex); }
    }

    private void RequestRestoreMainWindow()
    {
        if (_exiting || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_exiting) return;
            if (_mainWindow is { } window)
            {
                _ = AppLogger.InfoAsync("External launch requested main window restore");
                window.BringToFrontFromExternalLaunch();
            }
            else _restorePending = true;
        }), DispatcherPriority.Normal);
    }

    internal void NotifyMainWindowReady(MainWindow window)
    {
        _mainWindow = window;
        if (!_restorePending) return;
        _restorePending = false;
        _ = AppLogger.InfoAsync("Delivering queued external launch restore");
        window.BringToFrontFromExternalLaunch();
    }

    internal void NotifyMainWindowClosing() => _mainWindow = null;

    private static void WakeExistingInstance()
    {
        try
        {
            var current = Process.GetCurrentProcess().Id;
            var existingPid = 0;
            var handle = IntPtr.Zero;
            foreach (var other in Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName))
            {
                if (other.Id == current) continue;
                if (existingPid == 0) existingPid = other.Id;
                var candidate = FindWindowOfProcess(other.Id);
                if (candidate == IntPtr.Zero) continue;
                existingPid = other.Id;
                handle = candidate;
                break;
            }
            if (existingPid == 0) return;
            AllowSetForegroundWindow(existingPid);
            var signaled = SignalWakeEvent();
            var posted = handle != IntPtr.Zero && PostMessage(handle, WakeWindowMessage, IntPtr.Zero, IntPtr.Zero);
            if (signaled || posted)
            {
                _ = AppLogger.InfoAsync($"External launch signaled running instance pid={existingPid} event={signaled} message={posted}");
                return;
            }
            // 兼容仍在使用旧版（没有唤醒事件）的实例。
            _ = AppLogger.InfoAsync($"External launch window fallback pid={existingPid} handle=0x{handle.ToInt64():X}");
            if (handle == IntPtr.Zero) return;
            ShowWindow(handle, SwRestore);
            SetForegroundWindow(handle);
        }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("Could not wake the running instance", ex); }
    }

    private static bool SignalWakeEvent()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var wake = EventWaitHandle.OpenExisting(WakeEventName);
                wake.Set();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(25); }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { Thread.Sleep(25); }
        }
        return false;
    }

    private static IntPtr FindWindowOfProcess(int pid)
    {
        var found = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var windowPid);
            if ((int)windowPid != pid) return true;
            var text = new StringBuilder(512);
            GetWindowText(handle, text, text.Capacity);
            if (text.ToString() != "DeskHoper") return true;
            found = handle;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private const int SwRestore = 9;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    protected override void OnExit(ExitEventArgs e)
    {
        _exiting = true;
        try { _wakeEvent?.Set(); } catch (ObjectDisposedException) { }
        _wakeEvent?.Dispose();
        _wakeEvent = null;
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) => _ = AppLogger.ErrorAsync("Dispatcher unhandled exception", e.Exception);
    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) => _ = AppLogger.ErrorAsync("Unobserved task exception", e.Exception);
    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e) => _ = AppLogger.ErrorAsync("AppDomain unhandled exception", e.ExceptionObject as Exception);
}
