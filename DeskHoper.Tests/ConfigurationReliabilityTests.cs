using MonitorSwitch.Models;
using MonitorSwitch.Services;

internal static class ConfigurationReliabilityTests
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DeskHoper-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "peer.json");
            var first = new PeerSettingsService(path);
            var second = new PeerSettingsService(Path.Combine(directory, ".", "peer.json"));
            await first.SaveSettingsAsync(new PeerSettings { LocalName = "original" });
            // Prime both instances before concurrent updates; neither may publish stale cached data.
            await first.LoadAsync();
            await second.LoadAsync();
            await Task.WhenAll(Enumerable.Range(0, 24).Select(index => Task.Run(async () =>
            {
                var service = index % 2 == 0 ? first : second;
                await service.PinAsync("fingerprint-" + index, "peer-" + index);
            })).Append(Task.Run(() => second.UpdateAsync(current => current with { ReceiveDirectory = "received", ShareMouse = false }))));
            var peers = await first.LoadAsync();
            Check(peers.PinnedPeers.Count == 24 && peers.ReceiveDirectory == "received" && !peers.ShareMouse, "Concurrent updates across instances lost unrelated fields.");

            // Holding a read handle permits Load but blocks atomic replacement on Windows.
            await using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var failed = false;
                try { await first.SaveSettingsAsync(peers with { LocalName = "must not publish" }); }
                catch (IOException) { failed = true; }
                catch (UnauthorizedAccessException) { failed = true; }
                Check(failed, "The forced save failure did not occur.");
                Check((await first.LoadAsync()).LocalName == "original", "A failed save changed the service's visible state.");
            }

            var originalBytes = await File.ReadAllBytesAsync(path);
            using (var cancellation = new CancellationTokenSource())
            {
                var cancelled = false;
                try
                {
                    await second.UpdateAsync(current =>
                    {
                        cancellation.Cancel();
                        return current with { LocalName = "cancelled" };
                    }, cancellation.Token);
                }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled, "Cancelled update must propagate cancellation.");
                try { await first.LoadAsync(cancellation.Token); throw new InvalidOperationException("Cancelled load unexpectedly succeeded."); }
                catch (OperationCanceledException) { }
            }
            Check(originalBytes.SequenceEqual(await File.ReadAllBytesAsync(path)), "Cancellation changed persisted configuration.");
            Check(!File.Exists(path + ".corrupt") && !Directory.GetFiles(directory, "*.tmp").Any(), "Cancellation/failure left a corrupt backup or temporary file.");

            var settingsPath = Path.Combine(directory, "settings.json");
            await Task.WhenAll(
                Task.Run(() => new SettingsService(settingsPath).UpdateAsync(current => current with { KeepDisplayAwake = true })),
                Task.Run(() => new SettingsService(settingsPath).UpdateAsync(current => current with { StartMinimized = true })));
            var settings = await new SettingsService(settingsPath).LoadAsync();
            Check(settings.KeepDisplayAwake && settings.StartMinimized, "Settings updates lost an unrelated field.");

            var preferencesPath = Path.Combine(directory, "monitors.json");
            await Task.WhenAll(
                Task.Run(() => new MonitorPreferencesService(preferencesPath).RenameAsync("monitor", "Renamed")),
                Task.Run(() => new MonitorPreferencesService(preferencesPath).SetMappingAsync("monitor", new MonitorInputMapping { UsbC = 19 })));
            var preference = (await new MonitorPreferencesService(preferencesPath).LoadAsync()).Single();
            Check(preference.CustomName == "Renamed" && preference.InputMappings.UsbC == 19, "Concurrent name and mapping updates lost data.");

            var learned = await Task.WhenAll(
                Task.Run(() => new InputLearningService(new LearningDdc(18), new MonitorPreferencesService(preferencesPath)).LearnInputSourceAsync("learn", InputSourceKind.DisplayPort)),
                Task.Run(() => new InputLearningService(new LearningDdc(19), new MonitorPreferencesService(preferencesPath)).LearnInputSourceAsync("learn", InputSourceKind.UsbC)));
            var learnedMapping = (await new MonitorPreferencesService(preferencesPath).GetAsync("learn"))!.InputMappings;
            Check(learned.All(item => item.Success) && learnedMapping.DisplayPort == 18 && learnedMapping.UsbC == 19, "Concurrent learning lost a different input source's mapping.");
            var conflicting = await Task.WhenAll(
                Task.Run(() => new InputLearningService(new LearningDdc(20), new MonitorPreferencesService(preferencesPath)).LearnInputSourceAsync("conflict", InputSourceKind.DisplayPort)),
                Task.Run(() => new InputLearningService(new LearningDdc(20), new MonitorPreferencesService(preferencesPath)).LearnInputSourceAsync("conflict", InputSourceKind.UsbC)));
            Check(conflicting.Count(item => item.Success) == 1 && conflicting.Count(item => item.IsConflict) == 1, "Concurrent learning checked conflicts against stale mappings.");

            var profilesPath = Path.Combine(directory, "profiles.json");
            await File.WriteAllTextAsync(profilesPath, "[{\"name\":\"legacy\",\"monitors\":[]}]");
            var profilesService = new ProfileService(profilesPath);
            var legacy = (await profilesService.LoadAsync()).Single();
            await profilesService.RenameAsync("legacy", new SwitchProfile { Id = legacy.Id, Name = "New name" });
            Check((await new ProfileService(profilesPath).LoadAsync()).Single().Name == "New name", "Legacy profile identity changed between reads.");
            Console.WriteLine("Configuration concurrency, persistence failure and cancellation tests passed.");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class LearningDdc(uint value) : IDdcCiService
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<IReadOnlyList<MonitorDevice>> RefreshAsync(IProgress<MonitorDevice>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<uint?> ReadInputAsync(string monitorId, CancellationToken cancellationToken = default) { await Task.Yield(); return value; }
        public Task<DdcOperationResult> SetInputAsync(string monitorId, uint inputValue, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
