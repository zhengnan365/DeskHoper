using MonitorSwitch.Models;
using MonitorSwitch.Services;
using MonitorSwitch.ViewModels;

internal static class ProfileConfigurationTests
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DeskHoper-profile-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var profilesPath = Path.Combine(directory, "profiles.json");
            var service = new ProfileService(profilesPath);
            var empty = await service.LoadOrCreateDefaultsAsync([]);
            Check(empty.Count == 2 && empty.All(profile => profile.Monitors.Count == 0) && !File.Exists(profilesPath), "No-device templates must not be persisted as configured profiles.");
            var called = false;
            var templateVm = new ProfileViewModel(empty[0], _ => { called = true; return Task.CompletedTask; });
            await templateVm.SwitchCommand.ExecuteAsync();
            Check(!called && !templateVm.IsConfigured && !templateVm.HasTargets, "An empty template must not execute.");
            var internalDevice = Device("internal", false);
            await service.LoadOrCreateDefaultsAsync([internalDevice]);
            Check(!File.Exists(profilesPath), "Internal panel must not seed external-monitor defaults.");
            var external = Device("external", true);
            var defaults = await service.LoadOrCreateDefaultsAsync([internalDevice, external]);
            Check(defaults.All(profile => profile.Monitors.Count == 1 && profile.Monitors[0].TargetId == "external"), "Only true external monitors should seed default targets.");
            await service.SaveAsync([new SwitchProfile { Id = "desktop", Name = "台式机", ProjectionMode = ProjectionMode.Extend }, new SwitchProfile { Id = "laptop", Name = "Custom", ProjectionMode = ProjectionMode.Extend }]);
            var repaired = await service.LoadOrCreateDefaultsAsync([external]);
            Check(repaired[0].Monitors.Count == 1 && repaired[1].Monitors.Count == 0, "Repair must fill untouched empty defaults without overwriting renamed templates.");

            var ddc = new ReadOnlyDdc { Value = 19 };
            var online = new MonitorViewModel(external with { CurrentInput = 15, DisplayNumber = 2, CustomName = "Right", Model = "Panel" }, ddc, new MonitorInputMapping { UsbC = 19 }, _ => { });
            var offline = new SwitchProfileMonitor { StableId = "offline", DisplayName = "Left", DisplayNumber = 1, Model = "Other panel", Input = 16, InputKind = InputSourceKind.UsbC };
            var source = new SwitchProfile { Id = "desktop", Name = "Work", Monitors = [new SwitchProfileMonitor { StableId = "external", InputKind = InputSourceKind.DisplayPort, Input = 15 }, offline] };
            var identified = false;
            var editor = new ProfileEditViewModel(source, [online], () => { identified = true; return Task.CompletedTask; });
            Check(editor.Rows.Count == 2 && editor.Rows[1].IsOnline == false && editor.Rows[1].Title.Contains("Left"), "Editor must retain identifiable offline rows.");
            var notified = false;
            editor.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(ProfileEditViewModel.CanSave)) notified = true; };
            editor.Rows[0].SelectedOption = null;
            Check(!editor.CanSave && notified, "Selection changes must update CanSave.");
            await editor.UseCurrentInputsCommand.ExecuteAsync();
            Check(ddc.Reads == 1 && editor.Rows[0].SelectedOption?.Input == 19 && editor.CanSave, "Read-current must query hardware and select the new value.");
            var rebuilt = editor.Build();
            Check(rebuilt.Monitors.Count == 2 && ReferenceEquals(rebuilt.Monitors[1], offline), "Build must retain the exact offline target.");
            await editor.IdentifyMonitorsCommand.ExecuteAsync();
            Check(identified, "Identify callback was not invoked.");
            ddc.Value = null;
            await editor.UseCurrentInputsCommand.ExecuteAsync();
            Check(editor.Rows[0].SelectedOption?.Input == 19 && editor.StatusMessage.Contains("失败"), "Failed reads must report failure and retain the previous selection.");
            var diagnostics = new SettingsViewModel(ddc);
            await diagnostics.LoadAsync([external, internalDevice]);
            var previousReads = ddc.Reads;
            await diagnostics.TestDdcCommand.ExecuteAsync();
            Check(ddc.Reads == previousReads + 1 && ddc.Writes == 0 && diagnostics.StatusMessage.Contains("失败"), "Diagnostics must perform a real external-monitor read without writes.");

            var preferences = new MonitorPreferencesService(Path.Combine(directory, "monitors.json"));
            await preferences.RenameAsync("A", "Named");
            await preferences.SaveOrderAsync(["B", "A"]);
            await preferences.SetMappingAsync("A", new MonitorInputMapping { UsbC = 19 });
            await preferences.RenameAsync("B", "Second");
            Check((await preferences.GetOrderAsync()).SequenceEqual(["B", "A"]), "Mapping/name changes must retain saved display order.");
            Check((await preferences.GetAsync("A"))?.CustomName == "Named", "Saving order must retain the name.");
            Console.WriteLine("Profile templates, offline editor, read-only diagnostics and display-order tests passed.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    private static MonitorDevice Device(string id, bool external) => new() { Id = id, StableId = id, FriendlyName = id, WindowsDisplayName = id, IsExternal = external, IsDdcSupported = true };
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class ReadOnlyDdc : IDdcCiService
    {
        public uint? Value { get; set; }
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<IReadOnlyList<MonitorDevice>> RefreshAsync(IProgress<MonitorDevice>? progress = null, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MonitorDevice>>([]);
        public async Task<uint?> ReadInputAsync(string monitorId, CancellationToken cancellationToken = default) { Reads++; await Task.Yield(); return Value; }
        public Task<DdcOperationResult> SetInputAsync(string monitorId, uint inputValue, CancellationToken cancellationToken = default) { Writes++; return Task.FromResult(new DdcOperationResult(true, 1, 0, TimeSpan.Zero)); }
    }
}
