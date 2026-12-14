namespace OpenAiChat;

/// <summary>
/// Where the app keeps its per-user configuration: ~/.openaichat
/// (%USERPROFILE%\.openaichat on Windows).
/// </summary>
public static class AppPaths
{
    public static string ConfigDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openaichat");

    public static string SettingsFile => Path.Combine(ConfigDir, "settings.json");
    public static string ToolPermissionsFile => Path.Combine(ConfigDir, "tool-permissions.json");

    /// <summary>Hashes of project permission files the user chose to trust.</summary>
    public static string TrustedPermissionsFile => Path.Combine(ConfigDir, "trusted-permissions.json");

    /// <summary>Name of the per-user / per-project configuration folder.</summary>
    public const string ConfigFolderName = ".openaichat";

    /// <summary>
    /// A working folder's own permissions file:
    /// &lt;working folder&gt;\.openaichat\tool-permissions.json, or null for an invalid folder.
    /// </summary>
    public static string? ProjectToolPermissionsFile(string workingDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
            return Path.GetFullPath(Path.Combine(workingDirectory, ConfigFolderName, "tool-permissions.json"));
        }
        catch
        {
            return null;
        }
    }

    public static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The folder older versions used (%AppData%\OpenAiChat).</summary>
    private static string LegacyConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenAiChat");

    /// <summary>
    /// Copy configuration files from the old %AppData%\OpenAiChat folder,
    /// once: a file is copied only when it does not exist in ~/.openaichat
    /// yet. The old files are left in place (an older build still finds
    /// them). Call at startup, before settings are loaded.
    /// </summary>
    public static void MigrateFromLegacyLocation()
    {
        foreach (var name in new[] { "settings.json", "tool-permissions.json" })
        {
            try
            {
                var oldPath = Path.Combine(LegacyConfigDir, name);
                var newPath = Path.Combine(ConfigDir, name);
                if (File.Exists(newPath) || !File.Exists(oldPath)) continue;
                Directory.CreateDirectory(ConfigDir);
                File.Copy(oldPath, newPath, overwrite: false);
            }
            catch { /* unreadable / locked -> start from defaults for that file */ }
        }
    }
}
