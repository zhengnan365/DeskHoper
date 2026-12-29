using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;
using MonitorSwitch.Services;
using MonitorSwitch.ViewModels;

namespace MonitorSwitch.Views;

public partial class MainWindow : Window
{
    public static readonly DependencyProperty DisplayStatusTextProperty = DependencyProperty.Register(nameof(DisplayStatusText), typeof(string), typeof(MainWindow), new PropertyMetadata(string.Empty));
    private readonly MainViewModel _viewModel;
    private HotkeyService? _hotkeys;
    private ClipboardService? _clipboard;
    private Point _monitorDragStart;
    private MonitorViewModel? _draggedMonitor;
    private bool _monitorTitleDoubleClick;
    private readonly List<string> _monitorOrder = [];
    private int _statusVersion;
    private readonly SettingsService _appSettings = new();
    private readonly MonitorPreferencesService _monitorPreferences = new();
    private TrayService? _tray;
    private bool _exitRequested;
    private bool _diagnosticsOpen;
    // 关闭行为在启动时读进内存：OnClosing 里绝对不能 await，
    // WPF 是在处理器同步返回后才看 e.Cancel 的，一 await 就等于放行了这次关闭。
    private bool _closeActionDecided;
    private bool _closeHidesToTray = true;
    private readonly DispatcherTimer _pairingTick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _inputStatsTick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _edgeTick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _transferTick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _inputProbeTick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private HwndSource? _displayEventSource;
    private static readonly uint WakeWindowMessage = RegisterWindowMessage("DeskHoper.WakeMainWindow-7f12d6c1");
    public string DisplayStatusText { get => (string)GetValue(DisplayStatusTextProperty); private set => SetValue(DisplayStatusTextProperty, value); }
    public MainWindow()
    {
        InitializeComponent();
        StatusDetailsPopup.CustomPopupPlacementCallback = (popupSize, targetSize, _) =>
            [new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width, targetSize.Height),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Vertical)];
        // Keep the two-monitor layout at a stable height; smaller work areas retain scrolling.
        Height = Math.Min(Height, Math.Max(420, SystemParameters.WorkArea.Height - 24));
        MinHeight = MaxHeight = Height;
        MaxWidth = Math.Max(480, SystemParameters.WorkArea.Width - 24);
        _viewModel = new MainViewModel(new MonitorIdentifyPresenter());
        DataContext = _viewModel;
        DisplayStatusText = _viewModel.CurrentStatusText;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Loaded += async (_, _) =>
        {
            (System.Windows.Application.Current as App)?.NotifyMainWindowReady(this);
            try
            {
                _monitorOrder.AddRange(await _monitorPreferences.GetOrderAsync());
                var app = await _appSettings.LoadAsync();
                _closeActionDecided = app.CloseActionDecided;
                _closeHidesToTray = app.MinimizeToTrayOnClose;
                _viewModel.ApplyKeepDisplayAwake(app.KeepDisplayAwake);
                _tray ??= new TrayService(ShowFromTray, ExitFromTray, () => _viewModel.DesktopSwitchCommand.Execute(null), () => _viewModel.LaptopSwitchCommand.Execute(null), () => RestoreFromTray(() => Diagnostics_Click(this, new RoutedEventArgs())));
                await _viewModel.RefreshAsync();
                ConfigureMonitorView();
                await _viewModel.LoadPeerStateAsync();
                await _viewModel.StartPeerIfNeededAsync();
            }
            catch (Exception ex) { _viewModel.ReportStatus($"初始化失败：{ex.Message}"); await AppLogger.ErrorAsync("Window initialization failed", ex); }
        };
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        PreviewMouseLeftButtonDown += (_, _) => _draggedMonitor = null;
    }
    private void StatusDetails_Opened(object? sender, EventArgs e)
    {
        if (StatusDetailsPopup.Child is UIElement content) content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void StatusDetails_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CurrentStatusButton.IsChecked = false;
        CurrentStatusButton.Focus();
        e.Handled = true;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        _displayEventSource = source;
        source.AddHook(DisplayEventHook);
        _hotkeys = new HotkeyService(source, _viewModel.Shortcuts, _viewModel.HandleShortcut);
        RegisterShortcuts();
        _clipboard = new ClipboardService(source);
        _clipboard.LocalTextChanged += text => _ = _viewModel.SendClipboardTextAsync(text);
        _clipboard.LocalFilesChanged += paths => _ = _viewModel.HandleLocalClipboardFilesChangedAsync(paths);
        _clipboard.LocalImageChanged += png => _ = _viewModel.SendClipboardImageAsync(png);
        _clipboard.TextRejected += message => _viewModel.ReportStatus(message);
        // 对端内容来自后台线程。这里不用 Progress<T>：它在 SourceInitialized 阶段抓到的同步上下文不可靠，
        // 实测回调会被静默丢掉；显式切回 Dispatcher 才保证在 UI 线程上执行。
        _viewModel.RemoteClipboardTextHandler = text => _clipboard?.ApplyRemoteText(text);
        _viewModel.RemoteClipboardImageHandler = png => _clipboard?.ApplyRemoteImage(png);
        _viewModel.RemoteClipboardFilesHandler = paths => _clipboard?.ApplyRemoteFiles(paths);
        _viewModel.PeerDisconnected += () => _clipboard?.CancelPendingRemoteWrites();
        _viewModel.PeersDiscoveredHandler = peers => _ = Dispatcher.InvokeAsync(() => _viewModel.ApplyDiscoveredPeers(peers));
        _viewModel.PeerOfferHandler = offer => Dispatcher.InvokeAsync(() => AskFileOffer(offer)).Task;
        _viewModel.PeerConnected += () => _clipboard.CaptureBaseline();
        _pairingTick.Tick += (_, _) => _viewModel.RefreshPairingCountdown();
        // 传输结果只在屏幕上停一小会儿，到点自己收回去；只有真有文案挂着才跑这一秒一跳。
        _transferTick.Tick += (_, _) => { _viewModel.RefreshTransferStatus(); if (!_viewModel.HasTransferStatus) _transferTick.Stop(); };
        // 只有停在这一页时才刷数字，离开就别白烧定时器。
        _inputStatsTick.Tick += (_, _) => { if (_viewModel.ActiveSection == AppSection.KeyboardMouse) _viewModel.RefreshInputStats(); };
        _inputStatsTick.Start();
        _edgeTick.Tick += (_, _) => _viewModel.PollInputEdge();
        // 每秒只检查是否到期；插线后的有限次数扫描及未知输入每十秒补读由 VM 调度。
        _inputProbeTick.Tick += (_, _) => { _ = _viewModel.AutoRefreshUnknownInputsAsync(); _viewModel.RefreshKeepDisplayAwake(); };
        _inputProbeTick.Start();
        _viewModel.ScheduleDisplayRefresh("startup");
    }

    private void RegisterShortcuts()
    {
        var failures = new List<string>();
        void Register(InputShortcut key, string label)
        {
            if (!_hotkeys!.RegisterShortcut(key)) failures.Add(label);
        }
        Register(InputShortcut.Desktop, "Ctrl+Alt+1");
        Register(InputShortcut.Laptop, "Ctrl+Alt+2");
        Register(InputShortcut.Release, "Ctrl+Alt+Q");
        Register(InputShortcut.Toggle, "Ctrl+Alt+Shift+Space");
        Register(InputShortcut.ForceLocal, "Ctrl+Alt+Shift+Esc");
        if (failures.Count == 0) return;
        var message = $"全局快捷键 {string.Join("、", failures)} 不可用，请用界面切换。";
        ShortcutWarning.Text = message;
        ShortcutWarning.Visibility = Visibility.Visible;
        _viewModel.ReportStatus(message);
        _ = AppLogger.InfoAsync(message);
    }

    private async void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsOpen) return;
        _diagnosticsOpen = true;
        try
        {
            await using var ddc = new DdcCiService();
            var settings = new SettingsViewModel(ddc);
            await ddc.RefreshAsync();
            await settings.LoadAsync(_viewModel.Monitors.Select(monitor => monitor.Snapshot).ToArray(), _viewModel.Profiles.Select(profile => profile.Profile).ToArray());
            new SettingsWindow { Owner = this, DataContext = settings }.ShowDialog();
        }
        catch (Exception ex) { _viewModel.ReportStatus($"诊断失败：{ex.Message}"); await AppLogger.ErrorAsync("Diagnostics failed", ex); }
        finally { _diagnosticsOpen = false; }
    }

    private void EditProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ProfileViewModel profile) ShowProfileEditor(profile);
    }

    private nint DisplayEventHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == (int)WakeWindowMessage)
        {
            BringToFrontFromExternalLaunch();
            handled = true;
            return nint.Zero;
        }
        // 只接收通知，不拦截系统消息，也不在消息回调里调用 DDC。
        if (msg == 0x007E) _viewModel.ScheduleDisplayRefresh("WM_DISPLAYCHANGE");
        else if (msg == 0x0219 && wParam == 0x0007) _viewModel.ScheduleDisplayRefresh("DBT_DEVNODES_CHANGED");
        else if (msg == 0x0218 && wParam == 0x0004) _viewModel.SuspendInput();
        else if (msg == 0x0218 && (wParam == 0x0007 || wParam == 0x0012)) _viewModel.ScheduleDisplayRefresh("resume");
        return 0;
    }
    private bool AskFileOffer(FileOffer offer)
    {
        if (offer.FromClipboard && _viewModel.AutoSyncClipboardFiles) return true;
        if (_viewModel.AutoAcceptFiles) return true;
        var editor = new FileOfferViewModel(offer, _viewModel.ReceiveDirectory, autoAcceptEnabled: true);
        if (new FileReceiveWindow { Owner = this, DataContext = editor }.ShowDialog() != true) return false;
        if (editor.AutoAcceptChosen) _viewModel.AutoAcceptFiles = true;
        return true;
    }
    private void SendFiles_DragOver(object sender, DragEventArgs e)
    {
        var canDrop = _viewModel.IsPeerConnected && e.Data.GetDataPresent(DataFormats.FileDrop);
        // 重新拖进来就把上一次的"发送成功/失败"清掉，拖放区回到提示文案
        if (canDrop) _viewModel.ClearTransferStatus();
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void SendFiles_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped) return;
        // 只发真实存在的文件：拖进来一个已经移走的项，对面会拿到打不开的东西。
        var paths = dropped.Where(File.Exists).ToList();
        if (paths.Count == 0) { _viewModel.ReportStatus("拖进来的不是本机现有的文件，没有发送。"); return; }
        await _viewModel.SendClipboardFilesAsync(paths);
    }

    private void ChooseReceiveDirectory_Click(object sender, RoutedEventArgs e)    {
        var dialog = new OpenFolderDialog { Title = "选择收到文件的存放文件夹", Multiselect = false, InitialDirectory = _viewModel.ReceiveDirectory };
        if (dialog.ShowDialog(this) != true) return;
        _ = _viewModel.SetReceiveDirectoryAsync(dialog.FolderName);
    }
    /// <summary>先结束托盘消息，再由WPF线程恢复窗口和安排重绘。</summary>
    private void ShowFromTray()
        => RestoreFromTray(null);

    private void RestoreFromTray(Action? afterRestore)
        => RestoreWindow("tray", afterRestore);

    internal void BringToFrontFromExternalLaunch()
    {
        if (_exitRequested || Dispatcher.HasShutdownStarted) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(BringToFrontFromExternalLaunch, DispatcherPriority.Normal);
            return;
        }
        RestoreWindow("external launch");
    }

    private void RestoreWindow(string reason, Action? afterRestore = null)
    {
        if (_exitRequested || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_exitRequested) return;
            var previousState = WindowState;
            CurrentStatusButton.IsChecked = false;
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            try
            {
                var handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero) SetForegroundWindow(handle);
            }
            catch { }
            afterRestore?.Invoke();
            _ = AppLogger.InfoAsync($"Window restore reason={reason} visible={IsVisible} previousState={previousState} state={WindowState}");
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (_exitRequested || !IsVisible) return;
                UpdateLayout();
                if (Content is UIElement content)
                {
                    content.InvalidateMeasure();
                    content.InvalidateArrange();
                    content.InvalidateVisual();
                }
                InvalidateVisual();
                _ = AppLogger.InfoAsync($"Window restore redraw requested reason={reason} size={ActualWidth:0}x{ActualHeight:0}");
            }, DispatcherPriority.Render);
        }, DispatcherPriority.Normal);
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        Close();
    }

    /// <summary>点关闭到底收托盘还是退出：没定过就问一次，选完记住。返回 false 表示这次关闭作废。</summary>
    private CloseChoiceAction ResolveCloseAction()
    {
        if (_closeActionDecided) return _closeHidesToTray ? CloseChoiceAction.Tray : CloseChoiceAction.Exit;
        var choice = new CloseChoiceWindow { Owner = this };
        choice.ShowDialog();
        if (choice.Action == CloseChoiceAction.Cancel) return CloseChoiceAction.Cancel;
        if (choice.Remember)
        {
            _closeActionDecided = true;
            _closeHidesToTray = choice.ChoseTray;
            _ = SaveCloseActionAsync(choice.ChoseTray);
        }
        return choice.Action;
    }

    private async Task SaveCloseActionAsync(bool hideToTray)
    {
        try { await _appSettings.UpdateAsync(settings => settings with { CloseActionDecided = true, MinimizeToTrayOnClose = hideToTray }); }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("Close action could not be saved", ex); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_exitRequested)
        {
            var action = ResolveCloseAction();
            if (action == CloseChoiceAction.Cancel) { e.Cancel = true; return; }
            if (action == CloseChoiceAction.Tray)
            {
                e.Cancel = true;
                CurrentStatusButton.IsChecked = false;
                Hide();
                _ = AppLogger.InfoAsync($"Tray hide state={WindowState}");
                return;
            }
        }
        _inputProbeTick.Stop();
        _pairingTick.Stop();
        _inputStatsTick.Stop();
        _edgeTick.Stop();
        _transferTick.Stop();
        _displayEventSource?.RemoveHook(DisplayEventHook);
        _displayEventSource = null;
        (System.Windows.Application.Current as App)?.NotifyMainWindowClosing();
        _tray?.Dispose();
        _tray = null;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        _ = AppLogger.ShutdownAsync("Closing entered", stopwatch.ElapsedMilliseconds);
        try { _viewModel.RequestShutdown(); _ = AppLogger.ShutdownAsync("cancel background tasks / close identify windows", stopwatch.ElapsedMilliseconds); }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("[Shutdown] request shutdown exception", ex); }
        try { _hotkeys?.Dispose(); _ = AppLogger.ShutdownAsync("unregister hotkeys", stopwatch.ElapsedMilliseconds); }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("[Shutdown] unregister hotkeys exception", ex); }
        try { _clipboard?.Dispose(); _clipboard = null; }
        catch (Exception ex) { _ = AppLogger.ErrorAsync("[Shutdown] remove clipboard listener exception", ex); }
        _ = AppLogger.ShutdownAsync("main window close allowed", stopwatch.ElapsedMilliseconds);
    }
    private async void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { await Dispatcher.InvokeAsync(() => ViewModel_PropertyChanged(sender, e)); return; }
        if (e.PropertyName is nameof(MainViewModel.HandoffEdgeIndex) or nameof(MainViewModel.IsPeerConnected) or nameof(MainViewModel.ShareMouse))
            _edgeTick.IsEnabled = !_exitRequested && _viewModel.IsPeerConnected && _viewModel.ShareMouse && _viewModel.HandoffEdgeIndex > 0;
        // DDC 从不可读恢复可读时，同一张卡片会被复用，需重新应用列表过滤。
        if (e.PropertyName == nameof(MainViewModel.IsRefreshing) && !_viewModel.IsRefreshing) ConfigureMonitorView();
        if (e.PropertyName == nameof(MainViewModel.IsPairingCodeShown))
        {
            // 只在配对码真的显示时才走这一秒一次的倒计时，码一过期就自动停下。
            if (_viewModel.IsPairingCodeShown) _pairingTick.Start(); else _pairingTick.Stop();
        }
        if (e.PropertyName == nameof(MainViewModel.HasTransferStatus) && _viewModel.HasTransferStatus) _transferTick.Start();
        if (e.PropertyName != nameof(MainViewModel.CurrentStatusText)) return;
        var version = ++_statusVersion;
        var status = _viewModel.CurrentStatusText;
        const string marker = "配置：";
        var markerIndex = status.IndexOf(marker, StringComparison.Ordinal);
        if (!status.StartsWith("已保存", StringComparison.Ordinal) || markerIndex < 0) { DisplayStatusText = status; return; }
        DisplayStatusText = $"已保存：{status[(markerIndex + marker.Length)..]}";
        await Task.Delay(TimeSpan.FromSeconds(1.8));
        if (version != _statusVersion) return;
        DisplayStatusText = _viewModel.CurrentProfile is { } profile ? $"当前：{profile.Name}" : _viewModel.IsMixedProfileState ? "当前：混合输入" : _viewModel.Monitors.Count > 0 ? $"检测到 {_viewModel.Monitors.Count} 台显示器" : "已就绪";
    }
    private void ProfileName_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement element || element.DataContext is not ProfileViewModel profile) return;
        ShowProfileEditor(profile);
        e.Handled = true;
    }
    private void ShowProfileEditor(ProfileViewModel profile)
    {
        var ordered = _viewModel.Monitors.OrderBy(monitor => { var index = _monitorOrder.IndexOf(monitor.StableId); return index < 0 ? int.MaxValue : index; }).ToArray();
        var editor = new ProfileEditViewModel(profile.Profile, ordered, () => _viewModel.IdentifyMonitorsCommand.ExecuteAsync());
        if (new ProfileEditWindow { Owner = this, DataContext = editor }.ShowDialog() != true) return;
        _ = _viewModel.SaveProfileAsync(editor.Build());
    }
    private void LocalName_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { _viewModel.BeginRenameLocalNameCommand.Execute(null); e.Handled = true; }
    }
    private void LocalNameRename_Click(object sender, RoutedEventArgs e) => _viewModel.BeginRenameLocalNameCommand.Execute(null);
    private void LocalNameEditor_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { _viewModel.CommitRenameLocalNameCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Escape) { _viewModel.CancelRenameLocalNameCommand.Execute(null); e.Handled = true; }
    }
    private void LocalNameEditor_LostFocus(object sender, RoutedEventArgs e) { if (Mouse.LeftButton != MouseButtonState.Pressed) _viewModel.CommitRenameLocalNameCommand.Execute(null); }
    private void InputMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: InputModeViewModel { IsEditingName: false } mode })
            _viewModel.SelectInputMode(mode);
    }
    private void InputModeName_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement element && element.DataContext is InputModeViewModel mode) { mode.BeginRenameCommand.Execute(null); e.Handled = true; }
    }
    private void InputModeRename_Click(object sender, RoutedEventArgs e)
    {
        // 和切换按钮卡片一样：菜单项的 DataContext 继承不可靠，一律从 PlacementTarget 拿。
        if ((sender as MenuItem)?.Parent is ContextMenu menu && menu.PlacementTarget is FrameworkElement target && target.DataContext is InputModeViewModel mode)
            mode.BeginRenameCommand.Execute(null);
    }
    private void InputModeNameEditor_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox editor || editor.DataContext is not InputModeViewModel mode) return;
        if (e.Key == Key.Enter) { mode.CommitRenameCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Escape) { mode.CancelRenameCommand.Execute(null); e.Handled = true; }
    }
    private void InputModeNameEditor_LostFocus(object sender, RoutedEventArgs e) { if (sender is TextBox editor && editor.DataContext is InputModeViewModel mode && Mouse.LeftButton != MouseButtonState.Pressed) mode.CommitRenameCommand.Execute(null); }
    private void MonitorName_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || sender is not FrameworkElement element || element.DataContext is not MonitorViewModel monitor)
        {
            if (e.ClickCount == 1) _monitorTitleDoubleClick = false;
            return;
        }
        _monitorTitleDoubleClick = true;
        monitor.BeginRenameCommand.Execute(null);
        e.Handled = true;
    }
    private void MonitorNameEditor_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox editor || editor.DataContext is not MonitorViewModel monitor) return;
        if (e.Key == Key.Enter) { monitor.CommitRenameCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Escape) { monitor.CancelRenameCommand.Execute(null); e.Handled = true; }
    }
    private void MonitorNameEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        _monitorTitleDoubleClick = false;
        if (sender is TextBox editor && editor.DataContext is MonitorViewModel monitor && Mouse.LeftButton != MouseButtonState.Pressed)
            monitor.CommitRenameCommand.Execute(null);
    }
    private void LearnInput_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is not null)
            new InputLearningWindow { Owner = this, DataContext = element.DataContext }.ShowDialog();
    }
    private void ExternalMonitorFilter(object sender, FilterEventArgs e)
    {
        e.Accepted = e.Item is MonitorViewModel monitor && monitor.IsExternal;
    }
    private void ConfigureMonitorView()
    {
        foreach (var monitor in _viewModel.Monitors.Where(monitor => monitor.IsExternal))
            if (!_monitorOrder.Contains(monitor.StableId, StringComparer.Ordinal)) _monitorOrder.Add(monitor.StableId);
        if (FindResource("ExternalMonitorsView") is CollectionViewSource source && source.View is ListCollectionView view)
            view.CustomSort = Comparer<object>.Create((left, right) => _monitorOrder.IndexOf(((MonitorViewModel)left).StableId).CompareTo(_monitorOrder.IndexOf(((MonitorViewModel)right).StableId)));
    }
    private void MonitorTitle_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        // 双击改名时手指一定会抖几像素，不拦的话拖拽排序会把这一下抢走，名字框就永远弹不出来。
        if (_monitorTitleDoubleClick) return;
        if (e.LeftButton != MouseButtonState.Pressed || sender is not FrameworkElement element || element.DataContext is not MonitorViewModel monitor) return;
        if (_draggedMonitor is null) { _draggedMonitor = monitor; _monitorDragStart = e.GetPosition(this); }
        var point = e.GetPosition(this);
        if (Math.Abs(point.X - _monitorDragStart.X) > SystemParameters.MinimumHorizontalDragDistance || Math.Abs(point.Y - _monitorDragStart.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            try { DragDrop.DoDragDrop(element, monitor, DragDropEffects.Move); }
            finally { _draggedMonitor = null; }
        }
    }
    private async void MonitorCard_Drop(object sender, DragEventArgs e)
    {
        var source = e.Data.GetData(typeof(MonitorViewModel)) as MonitorViewModel;
        try
        {
            if (source is null || sender is not FrameworkElement targetElement || targetElement.DataContext is not MonitorViewModel target || target == source) return;
            var from = _monitorOrder.IndexOf(source.StableId); var to = _monitorOrder.IndexOf(target.StableId);
            if (from >= 0 && to >= 0)
            {
                _monitorOrder.RemoveAt(from); _monitorOrder.Insert(to, source.StableId); ConfigureMonitorView();
                try { await _monitorPreferences.SaveOrderAsync(_monitorOrder); }
                catch (Exception ex) { _viewModel.ReportStatus($"显示器顺序未保存：{ex.Message}"); await AppLogger.ErrorAsync("Monitor order save failed", ex); }
            }
        }
        finally { _draggedMonitor = null; }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
}
