using System.Security.Cryptography;
using System.Text.Json;

namespace OpenAiChat;

/// <summary>
/// Remembers which project permission files (a working folder's
/// .openaichat\tool-permissions.json) the user trusts, by path and SHA-256
/// of the content, in ~/.openaichat/trusted-permissions.json. A file that
/// changes outside the app (a different hash) is no longer trusted, so a
/// downloaded project, or the model itself, cannot grant permissions
/// without the user seeing them. Saves made by the app re-trust the file.
/// </summary>
public static class ProjectTrust
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>True when the file's current content is the content the user trusted.</summary>
    public static bool IsTrusted(string file)
    {
        var hash = HashOf(file);
        return hash != null && Load().TryGetValue(KeyOf(file), out var trusted) && trusted == hash;
    }

    /// <summary>Trust the file's current content.</summary>
    public static void Trust(string file)
    {
        var hash = HashOf(file);
        if (hash == null) return;
        var all = Load();
        all[KeyOf(file)] = hash;
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            File.WriteAllText(AppPaths.TrustedPermissionsFile, JsonSerializer.Serialize(all, JsonOpts));
        }
        catch { /* not remembered -> the user is asked again next time */ }
    }

    private static string KeyOf(string file) => Path.GetFullPath(file).ToLowerInvariant();

    private static string? HashOf(string file)
    {
        try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))); }
        catch { return null; }
    }

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(AppPaths.TrustedPermissionsFile))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(
                           File.ReadAllText(AppPaths.TrustedPermissionsFile)) ?? new();
        }
        catch { /* corrupted -> nothing trusted */ }
        return new();
    }
}
