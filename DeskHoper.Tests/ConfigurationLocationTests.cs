using MonitorSwitch.Services;

internal static class ConfigurationLocationTests
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "DeskHoper-location-" + Guid.NewGuid().ToString("N"));
        var oldApp = Path.Combine(root, "version1");
        var newApp = Path.Combine(root, "version2");
        var user = Path.Combine(root, "user");
        Directory.CreateDirectory(Path.Combine(oldApp, "DeskHoper-config"));
        Directory.CreateDirectory(Path.Combine(newApp, "DeskHoper-config"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(oldApp, "DeskHoper-config", "profiles.json"), "saved profile");
            await File.WriteAllTextAsync(Path.Combine(oldApp, "DeskHoper-config", "monitors.json"), "saved names");
            var first = AppPaths.InitializeConfigDirectory(oldApp, user);
            Check(await File.ReadAllTextAsync(Path.Combine(first, "profiles.json")) == "saved profile", "Migration lost profiles");
            Check(await File.ReadAllTextAsync(Path.Combine(first, "monitors.json")) == "saved names", "Migration lost monitor names");
            await File.WriteAllTextAsync(Path.Combine(first, "profiles.json"), "edited after restart");
            await File.WriteAllTextAsync(Path.Combine(newApp, "DeskHoper-config", "profiles.json"), "stale defaults");
            var second = AppPaths.InitializeConfigDirectory(newApp, user);
            Check(first == second && await File.ReadAllTextAsync(Path.Combine(second, "profiles.json")) == "edited after restart", "Changing executable directories reset profiles");
            Check(File.Exists(Path.Combine(oldApp, "DeskHoper-config", "profiles.json")), "Migration removed original files");
            Console.WriteLine("Configuration location and migration tests passed.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
