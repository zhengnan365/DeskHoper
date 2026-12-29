using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using MonitorSwitch.Models;
using MonitorSwitch.Services;

namespace MonitorSwitch.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly IDdcCiService? _ddc;
    private string _statusMessage = "只读诊断不会切换输入源或修改配置。";
    public ObservableCollection<MonitorDevice> Monitors { get; } = [];
    public ObservableCollection<SwitchProfile> Profiles { get; } = [];
    public string ConfigurationDirectory => AppPaths.ConfigDirectory;
    public bool CanTestDdc => _ddc is not null && Monitors.Any(monitor => monitor.IsExternal);
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public AsyncRelayCommand OpenLogsCommand { get; }
    public AsyncRelayCommand OpenConfigurationCommand { get; }
    public AsyncRelayCommand TestDdcCommand { get; }
    public SettingsViewModel(IDdcCiService? ddc = null) { _ddc = ddc; OpenLogsCommand = new AsyncRelayCommand(() => OpenDirectoryAsync(AppPaths.LogsDirectory)); OpenConfigurationCommand = new AsyncRelayCommand(() => OpenDirectoryAsync(AppPaths.ConfigDirectory)); TestDdcCommand = new AsyncRelayCommand(TestDdcAsync); }
    public Task LoadAsync(IReadOnlyCollection<MonitorDevice>? monitors = null, IReadOnlyCollection<SwitchProfile>? profiles = null)
    {
        if (monitors is not null) { Monitors.Clear(); foreach (var monitor in monitors) Monitors.Add(monitor); }
        if (profiles is not null) { Profiles.Clear(); foreach (var profile in profiles) Profiles.Add(profile); }
        OnPropertyChanged(nameof(CanTestDdc));
        return Task.CompletedTask;
    }
    private Task OpenDirectoryAsync(string path)
    {
        try { Directory.CreateDirectory(path); Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true }); }
        catch (Exception ex) { StatusMessage = $"无法打开目录：{ex.Message}"; }
        return Task.CompletedTask;
    }
    private async Task TestDdcAsync()
    {
        if (_ddc is null) { StatusMessage = "诊断未连接设备服务。"; return; }
        var devices = Monitors.Where(monitor => monitor.IsExternal).ToArray();
        if (devices.Length == 0) { StatusMessage = "尚未检测到外接显示器。"; return; }
        var results = new List<string>();
        for (var index = 0; index < devices.Length; index++)
        {
            var monitor = devices[index];
            StatusMessage = $"正在只读检测 {index + 1}/{devices.Length}：{monitor.DisplayTitle}";
            try
            {
                var value = await _ddc.ReadInputAsync(monitor.Id);
                results.Add($"#{monitor.DisplayNumber} {monitor.DisplayTitle}：{(value.HasValue ? $"VCP 0x60={value}" : "当前输入源读取失败")}");
            }
            catch (Exception ex) { results.Add($"#{monitor.DisplayNumber} {monitor.DisplayTitle}：读取失败（{ex.Message}）"); }
        }
        StatusMessage = string.Join(Environment.NewLine, results);
    }
}
