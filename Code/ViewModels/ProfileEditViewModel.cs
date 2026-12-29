using MonitorSwitch.Models;

namespace MonitorSwitch.ViewModels;

public sealed record ProfileInputOption(string Label, InputSourceKind Kind, uint Input);
public sealed record ProfileProjectionOption(string Label, ProjectionMode? Mode);

public sealed class ProfileEditRow : ObservableObject
{
    private ProfileInputOption? _selectedOption;
    private readonly SwitchProfileMonitor? _savedTarget;
    public ProfileEditRow(MonitorViewModel monitor, SwitchProfileMonitor? savedTarget)
    {
        Monitor = monitor;
        _savedTarget = savedTarget;
        var options = new List<ProfileInputOption>();
        if (monitor.DisplayPortMapping != 0) options.Add(new("DisplayPort", InputSourceKind.DisplayPort, monitor.DisplayPortMapping));
        if (monitor.UsbCMapping != 0) options.Add(new("Type-C", InputSourceKind.UsbC, monitor.UsbCMapping));
        if (monitor.HdmiMapping is { } hdmi && hdmi > 0) options.Add(new("HDMI", InputSourceKind.Hdmi, hdmi));
        var savedOption = savedTarget is null ? null : options.FirstOrDefault(option => savedTarget.InputKind is { } kind && option.Kind == kind) ?? options.FirstOrDefault(option => option.Input == savedTarget.Input);
        if (savedTarget is not null && savedOption is null)
        {
            savedOption = new($"保留输入值 {savedTarget.Input}", savedTarget.InputKind ?? InputSourceKind.DisplayPort, savedTarget.Input);
            options.Add(savedOption);
        }
        Options = options;
        SelectedOption = savedTarget is not null ? savedOption : options.FirstOrDefault(option => option.Input == monitor.CurrentInputValue) ?? options.FirstOrDefault();
    }
    public ProfileEditRow(SwitchProfileMonitor offlineTarget)
    {
        _savedTarget = offlineTarget;
        Options = [new($"保留：{offlineTarget.InputKind?.ToString() ?? "VCP"} ({offlineTarget.Input})", offlineTarget.InputKind ?? InputSourceKind.DisplayPort, offlineTarget.Input)];
        SelectedOption = Options[0];
    }
    public MonitorViewModel? Monitor { get; }
    public bool IsOnline => Monitor is not null;
    public bool IsEditable => IsOnline;
    public string Title => Monitor is { } monitor
        ? $"#{monitor.DisplayNumber} · {monitor.DisplayTitle} · {monitor.Model}"
        : $"#{_savedTarget?.DisplayNumber?.ToString() ?? "?"} · {_savedTarget?.DisplayName ?? "离线显示器"} · {_savedTarget?.Model ?? "型号未知"}";
    public string Identity => Monitor?.StableId ?? _savedTarget?.TargetId ?? string.Empty;
    public string Availability => IsOnline ? "在线" : "离线，保留原输入配置";
    public IReadOnlyList<ProfileInputOption> Options { get; }
    public ProfileInputOption? SelectedOption { get => _selectedOption; set => SetProperty(ref _selectedOption, value); }
    public bool SelectCurrent(uint? current)
    {
        var option = current.HasValue ? Options.FirstOrDefault(option => option.Input == current.Value) : null;
        if (option is null) return false;
        SelectedOption = option;
        return true;
    }
    public void SelectCurrent() => SelectCurrent(Monitor?.CurrentInputValue);
    public SwitchProfileMonitor Build()
    {
        if (Monitor is null) return _savedTarget!;
        var option = SelectedOption!;
        // Retain legacy raw targets when the user has not changed their saved selection.
        var preserveRaw = _savedTarget?.InputKind is null && _savedTarget?.Input == option.Input;
        return new() { StableId = Monitor.StableId, MonitorId = _savedTarget?.MonitorId, DisplayName = Monitor.DisplayTitle, DisplayNumber = Monitor.DisplayNumber, Model = Monitor.Model, InputKind = preserveRaw ? null : option.Kind, Input = option.Input };
    }
}

public sealed class ProfileEditViewModel : ObservableObject
{
    private string _name;
    private ProfileProjectionOption? _selectedProjection;
    private bool _isReading;
    private bool _linkInput;
    private string _statusMessage = string.Empty;
    public ProfileEditViewModel(SwitchProfile source, IReadOnlyList<MonitorViewModel> monitors, Func<Task>? identifyMonitors = null)
    {
        ProfileId = source.Id;
        _name = source.Name;
        _linkInput = source.LinkInput;
        ProjectionOptions = [new("不修改投影模式", null), new("仅电脑屏幕", ProjectionMode.Internal), new("复制", ProjectionMode.Duplicate), new("扩展", ProjectionMode.Extend), new("仅第二屏幕", ProjectionMode.External)];
        SelectedProjection = ProjectionOptions.FirstOrDefault(option => option.Mode == source.ProjectionMode) ?? ProjectionOptions[0];
        var online = monitors.Where(monitor => monitor.IsExternal && monitor.IsDdcSupported).ToList();
        var rows = online.Select(monitor => new ProfileEditRow(monitor, source.Monitors.FirstOrDefault(target => target.TargetId == monitor.StableId || target.TargetId == monitor.Id))).ToList();
        rows.AddRange(source.Monitors.Where(target => !online.Any(monitor => target.TargetId == monitor.StableId || target.TargetId == monitor.Id)).Select(target => new ProfileEditRow(target)));
        Rows = rows;
        foreach (var row in Rows) row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ProfileEditRow.SelectedOption)) OnPropertyChanged(nameof(CanSave)); };
        UseCurrentInputsCommand = new AsyncRelayCommand(ReadCurrentAsync);
        CanIdentify = identifyMonitors is not null;
        IdentifyMonitorsCommand = new AsyncRelayCommand(identifyMonitors ?? (() => Task.CompletedTask));
    }
    public AsyncRelayCommand UseCurrentInputsCommand { get; }
    public AsyncRelayCommand IdentifyMonitorsCommand { get; }
    public bool CanIdentify { get; }
    public bool IsReading { get => _isReading; private set { if (SetProperty(ref _isReading, value)) OnPropertyChanged(nameof(CanSave)); } }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public string? ProfileId { get; }
    public string WindowTitle => "编辑切换按钮";
    public string Name { get => _name; set { if (SetProperty(ref _name, value)) OnPropertyChanged(nameof(CanSave)); } }
    public bool LinkInput { get => _linkInput; set => SetProperty(ref _linkInput, value); }
    public IReadOnlyList<ProfileProjectionOption> ProjectionOptions { get; }
    public ProfileProjectionOption? SelectedProjection { get => _selectedProjection; set => SetProperty(ref _selectedProjection, value); }
    public IReadOnlyList<ProfileEditRow> Rows { get; }
    public bool CanSave => !IsReading && !string.IsNullOrWhiteSpace(Name) && Rows.Count > 0 && Rows.All(row => row.SelectedOption is not null);
    private async Task ReadCurrentAsync()
    {
        if (IsReading) return;
        IsReading = true;
        var failures = new List<string>();
        try
        {
            var online = Rows.Where(row => row.IsOnline).ToArray();
            for (var index = 0; index < online.Length; index++)
            {
                var row = online[index];
                StatusMessage = $"正在读取 {index + 1}/{online.Length}：{row.Title}";
                try { if (!row.SelectCurrent(await row.Monitor!.ReadCurrentInputValueAsync())) failures.Add(row.Title); }
                catch (Exception) { failures.Add(row.Title); }
            }
            StatusMessage = online.Length == 0 ? "没有在线显示器；离线配置已保留。" : failures.Count == 0 ? "当前输入源已读取；离线配置已保留。" : $"{failures.Count} 台读取失败或输入值未映射，原选择已保留：{string.Join("；", failures)}";
        }
        finally { IsReading = false; }
    }
    public SwitchProfile Build()
    {
        if (!CanSave) throw new InvalidOperationException("请填写名称并为显示器选择输入源。");
        return new() { Id = ProfileId ?? Guid.NewGuid().ToString("N"), Name = Name.Trim(), ProjectionMode = SelectedProjection?.Mode, LinkInput = LinkInput, Monitors = Rows.Select(row => row.Build()).ToList() };
    }
}
