using System.IO;

namespace MonitorSwitch.Services;

public static class AppPaths
{
    private static readonly Lazy<string> Configuration = new(() => InitializeConfigDirectory(
        AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    public static string ConfigDirectory => Configuration.Value;

    // Migrate once as a complete snapshot. Later executables must not import stale files
    // from their own directories over the current user's configuration.
    public static string InitializeConfigDirectory(string executableDirectory, string localApplicationData)
    {
        var destination = Path.Combine(localApplicationData, "DeskHoper", "DeskHoper-config");
        if (Directory.Exists(destination)) return destination;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var staging = destination + ".migration-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        var legacy = Path.Combine(executableDirectory, "DeskHoper-config");
        foreach (var name in new[] { "profiles.json", "monitors.json", "settings.json", "peer.json" })
        {
            var source = Path.Combine(legacy, name);
            if (File.Exists(source)) File.Copy(source, Path.Combine(staging, name));
        }
        try { Directory.Move(staging, destination); }
        catch (IOException) when (Directory.Exists(destination))
        {
            // Another initializer won; preserve its snapshot. The staging copy is
            // retained for inspection rather than risking any existing user data.
        }
        return destination;
    }

    public static string LogsDirectory => Path.Combine(ConfigDirectory, "logs");
    public static string ProfilesFile => Path.Combine(ConfigDirectory, "profiles.json");
    public static string MonitorsFile => Path.Combine(ConfigDirectory, "monitors.json");
    public static string PeerFile => Path.Combine(ConfigDirectory, "peer.json");
    public static string ReceivedFilesDirectory => Path.Combine(ConfigDirectory, "接收文件");
    public static string SettingsFile => Path.Combine(ConfigDirectory, "settings.json");
}
