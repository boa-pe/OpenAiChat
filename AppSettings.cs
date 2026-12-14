using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenAiChat;

/// <summary>
/// Persistent application settings stored in ~/.openaichat/settings.json
/// (%USERPROFILE%\.openaichat\settings.json)
/// </summary>
public class AppSettings
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:1234";
    public string Model { get; set; } = "";
    public string WorkingDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AgentFiles");

    /// <summary>
    /// Tools the pre-tool-permissions File/Web access policies auto-approved
    /// (read from an older settings.json). Only used to seed
    /// tool-permissions.json the first time; never saved here.
    /// </summary>
    [JsonIgnore]
    public List<string> LegacyAlwaysAllowedTools { get; private set; } = new();

    /// <summary>UI theme: System (default), Light, or Dark. Follows Windows color mode.</summary>
    /// <remarks>
    /// Note the global:: qualifier: the instance property below is named <c>Theme</c>
    /// and would otherwise shadow the <c>Theme</c> type inside this initializer.
    /// </remarks>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Theme.ThemeMode Theme { get; set; } = global::OpenAiChat.Theme.ThemeMode.System;

    private static string SettingsPath =>
        AppPaths.SettingsFile;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var root = JsonNode.Parse(json) as JsonObject;
                if (root == null) return new AppSettings();

                var legacy = ReadLegacyToolPolicies(root);
                Migrate(root);
                var settings = root.Deserialize<AppSettings>() ?? new AppSettings();
                settings.LegacyAlwaysAllowedTools = legacy;
                return settings;
            }
        }
        catch { /* corrupted settings -> defaults */ }
        return new AppSettings();
    }

    /// <summary>
    /// Map the old FileAccess / WebAccess policies (and the even older
    /// AutoApprove* booleans) to the tools they let run without asking.
    /// </summary>
    private static List<string> ReadLegacyToolPolicies(JsonObject root)
    {
        static string? Str(JsonObject o, string key) =>
            o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static bool Bool(JsonObject o, string key) =>
            o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        var tools = new List<string>();
        var file = Str(root, "FileAccess");
        if (file == null && Bool(root, "AutoApproveFileCreation")) file = "AllowRW";

        if (string.Equals(file, "AllowRO", StringComparison.OrdinalIgnoreCase))
            tools.AddRange(new[] { "list_directory", "read_file" });
        else if (string.Equals(file, "AllowRW", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(file, "Allow", StringComparison.OrdinalIgnoreCase))
            tools.AddRange(new[] { "list_directory", "read_file", "write_file" });

        if (string.Equals(Str(root, "WebAccess"), "Allow", StringComparison.OrdinalIgnoreCase)
            || Bool(root, "AutoApproveWebFetch"))
            tools.Add("fetch_web_page");
        return tools;
    }

    /// <summary>
    /// Bring an older / hand-edited settings file up to date, in place:
    ///  * the old tool policies are removed (they now live in tool-permissions.json);
    ///  * unknown enum values are dropped (that setting falls back to its
    ///    default) instead of failing the whole load and resetting everything.
    /// </summary>
    private static void Migrate(JsonObject root)
    {
        root.Remove("FileAccess");
        root.Remove("WebAccess");
        root.Remove("AutoApproveFileCreation");
        root.Remove("AutoApproveWebFetch");

        DropIfInvalid<global::OpenAiChat.Theme.ThemeMode>(root, "Theme");
    }

    private static void DropIfInvalid<TEnum>(JsonObject root, string property) where TEnum : struct, Enum
    {
        if (!root.ContainsKey(property)) return;
        var node = root[property];
        bool valid = node is JsonValue v
                     && ((v.TryGetValue<string>(out var name) && Enum.TryParse<TEnum>(name, ignoreCase: true, out _)
                                                               && !int.TryParse(name, out _))
                         || (v.TryGetValue<int>(out var number) && Enum.IsDefined(typeof(TEnum), number)));
        if (!valid) root.Remove(property);
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch (Exception ex)
        {
            MessageBox.Show("Failed to save settings: " + ex.Message, "Settings",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
