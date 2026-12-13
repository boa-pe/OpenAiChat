using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenAiChat;

/// <summary>
/// Persistent application settings stored in %AppData%\OpenAiChat\settings.json
/// </summary>
public class AppSettings
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:1234";
    public string Model { get; set; } = "";
    public string WorkingDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AgentFiles");

    /// <summary>
    /// What happens when the model accesses files (list_directory / read_file / write_file).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FileAccessPolicy FileAccess { get; set; } = FileAccessPolicy.Ask;

    /// <summary>
    /// What happens when the model asks to fetch the content of a web page (fetch_web_page).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public WebAccessPolicy WebAccess { get; set; } = WebAccessPolicy.Ask;

    /// <summary>True when the user checked "Always allow" in a confirmation dialog.</summary>
    [JsonIgnore]
    public bool AutoApproveFileCreation
    {
        get => FileAccess == FileAccessPolicy.AllowRW;
        set { if (value) FileAccess = FileAccessPolicy.AllowRW; }
    }

    /// <summary>True when the user checked "Always allow" in a confirmation dialog.</summary>
    [JsonIgnore]
    public bool AutoApproveWebFetch
    {
        get => WebAccess == WebAccessPolicy.Allow;
        set { if (value) WebAccess = WebAccessPolicy.Allow; }
    }

    /// <summary>UI theme: System (default), Light, or Dark. Follows Windows color mode.</summary>
    /// <remarks>
    /// Note the global:: qualifier: the instance property below is named <c>Theme</c>
    /// and would otherwise shadow the <c>Theme</c> type inside this initializer.
    /// </remarks>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Theme.ThemeMode Theme { get; set; } = global::OpenAiChat.Theme.ThemeMode.System;

    private static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenAiChat", "settings.json");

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

                Migrate(root);
                return root.Deserialize<AppSettings>() ?? new AppSettings();
            }
        }
        catch { /* corrupted settings -> defaults */ }
        return new AppSettings();
    }

    /// <summary>
    /// Bring an older / hand-edited settings file up to date, in place:
    ///  * the old boolean AutoApproveFileCreation (no FileAccess) -> AllowRW;
    ///  * the old "Allow" file policy (full auto-approve) -> AllowRW;
    ///  * unknown enum values are dropped (that setting falls back to its
    ///    default) instead of failing the whole load and resetting everything.
    /// </summary>
    private static void Migrate(JsonObject root)
    {
        var fileAccess = root["FileAccess"] is JsonValue fa && fa.TryGetValue<string>(out var f) ? f : null;
        if (fileAccess == null
            && root["AutoApproveFileCreation"] is JsonValue legacy
            && legacy.TryGetValue<bool>(out var auto) && auto)
        {
            root["FileAccess"] = nameof(FileAccessPolicy.AllowRW);
        }
        else if (string.Equals(fileAccess, "Allow", StringComparison.OrdinalIgnoreCase))
        {
            root["FileAccess"] = nameof(FileAccessPolicy.AllowRW);
        }
        root.Remove("AutoApproveFileCreation");
        root.Remove("AutoApproveWebFetch");

        DropIfInvalid<FileAccessPolicy>(root, "FileAccess");
        DropIfInvalid<WebAccessPolicy>(root, "WebAccess");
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

/// <summary>What the model is allowed to do with files in the working folder.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FileAccessPolicy
{
    /// <summary>Every file operation (read and write) shows a confirmation dialog first.</summary>
    Ask,

    /// <summary>Reads (list_directory, read_file) run without asking; writes still require confirmation.</summary>
    AllowRO,

    /// <summary>All file operations, including writes, run without asking.</summary>
    AllowRW,

    /// <summary>File access is refused; the model gets an "access denied" tool result.</summary>
    Deny
}

/// <summary>What the model is allowed to do with web pages (fetch_web_page tool).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WebAccessPolicy
{
    /// <summary>The model may fetch web pages without asking.</summary>
    Allow,

    /// <summary>Every fetch shows a confirmation dialog with the URL first.</summary>
    Ask,

    /// <summary>Web fetching is refused; the model gets an "access denied" tool result.</summary>
    Deny
}