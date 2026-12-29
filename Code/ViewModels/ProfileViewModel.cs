using MonitorSwitch.Models;
using MonitorSwitch.Services;

namespace MonitorSwitch.ViewModels;

public sealed class ProfileViewModel : ObservableObject
{
    private readonly Func<SwitchProfile, Task> _execute;
    private readonly ProfileService? _profileService;
    private readonly Func<ProfileViewModel, Task>? _saveCurrent;
    private bool _isCurrent;
    private bool _isEditingName;
    private string _editableName;
    private string _lastSwitchResult = string.Empty;
    public ProfileViewModel(SwitchProfile profile, Func<SwitchProfile, Task> execute, ProfileService? profileService = null, Func<ProfileViewModel, Task>? saveCurrent = null) { Profile = profile; _execute = execute; _profileService = profileService; _saveCurrent = saveCurrent; _editableName = profile.Name; SwitchCommand = new AsyncRelayCommand(() => IsConfigured ? _execute(Profile) : Task.CompletedTask); SaveCurrentInputsCommand = new AsyncRelayCommand(() => _saveCurrent?.Invoke(this) ?? Task.CompletedTask); BeginRenameCommand = new AsyncRelayCommand(BeginRename); CommitRenameCommand = new AsyncRelayCommand(CommitRename); CancelRenameCommand = new AsyncRelayCommand(CancelRename); }
    public SwitchProfile Profile { get; private set; }
    public string Name => Profile.Name;
    public string DisplayName => Name;
    public bool HasTargets => Profile.Monitors.Count > 0;
    public bool IsConfigured => HasTargets;
    public bool LinkInput => Profile.LinkInput;
    public string LinkInputHint => Profile.LinkInput ? "切换后自动接管对端键鼠" : string.Empty;
    public string ConfigurationHint => IsConfigured ? (Profile.LinkInput ? $"{ConnectionSummary} · 切换后自动接管对端键鼠" : ConnectionSummary) : "尚未配置，请编辑选择显示器输入源";
    /// 老配置可能只存了 DDC 数值、没有 InputKind，这时按内置默认映射认，和切换时用的口径一致。
    public string ConnectionSummary => string.Join(" + ", Profile.Monitors.Select(item => (item.InputKind ?? KindFromInputValue(item.Input)) switch { InputSourceKind.DisplayPort => "DP", InputSourceKind.UsbC => "Type-C", InputSourceKind.Hdmi => "HDMI", _ => "未知" }));
    private static InputSourceKind? KindFromInputValue(uint input) => input switch { 15 => InputSourceKind.DisplayPort, 16 => InputSourceKind.UsbC, 17 => InputSourceKind.Hdmi, _ => null };
    public string EditableName { get => _editableName; set => SetProperty(ref _editableName, value); }
    public ProjectionMode? ProjectionMode => Profile.ProjectionMode;
    public string ShortcutDisplayText { get; init; } = "未设置";
    public bool IsCurrent { get => _isCurrent; internal set => SetProperty(ref _isCurrent, value); }
    public string LastSwitchResult { get => _lastSwitchResult; internal set => SetProperty(ref _lastSwitchResult, value); }
    public AsyncRelayCommand SwitchCommand { get; }
    public AsyncRelayCommand SaveCurrentInputsCommand { get; }
    public bool IsEditingName { get => _isEditingName; private set => SetProperty(ref _isEditingName, value); }
    public AsyncRelayCommand BeginRenameCommand { get; }
    public AsyncRelayCommand CommitRenameCommand { get; }
    public AsyncRelayCommand CancelRenameCommand { get; }
    private Task BeginRename() { EditableName = Name; IsEditingName = true; return Task.CompletedTask; }
    private async Task CommitRename() { if (!IsEditingName) return; var name = EditableName.Trim(); if (name.Length == 0) { EditableName = Name; IsEditingName = false; return; } var oldName = Profile.Name; Profile = new SwitchProfile { Id = Profile.Id, Name = name, Monitors = Profile.Monitors, ProjectionMode = Profile.ProjectionMode, LinkInput = Profile.LinkInput }; if (_profileService is not null) await _profileService.RenameAsync(oldName, Profile); IsEditingName = false; OnPropertyChanged(nameof(Name)); OnPropertyChanged(nameof(DisplayName)); }
    private Task CancelRename() { EditableName = Name; IsEditingName = false; return Task.CompletedTask; }
    internal void ReplaceProfile(SwitchProfile profile) { Profile = profile; OnPropertyChanged(nameof(ConnectionSummary)); OnPropertyChanged(nameof(HasTargets)); OnPropertyChanged(nameof(IsConfigured)); OnPropertyChanged(nameof(LinkInput)); OnPropertyChanged(nameof(LinkInputHint)); OnPropertyChanged(nameof(ConfigurationHint)); }
    internal void UpdateProfile(SwitchProfile profile) { Profile = profile; OnPropertyChanged(nameof(Name)); OnPropertyChanged(nameof(DisplayName)); OnPropertyChanged(nameof(ConnectionSummary)); OnPropertyChanged(nameof(HasTargets)); OnPropertyChanged(nameof(IsConfigured)); OnPropertyChanged(nameof(LinkInput)); OnPropertyChanged(nameof(LinkInputHint)); OnPropertyChanged(nameof(ConfigurationHint)); OnPropertyChanged(nameof(ProjectionMode)); }
}
