using System.Text.Json;

namespace OpenAiChat;

/// <summary>
/// Which agent tools the model may run without asking the user, and which
/// are refused outright. Every tool call asks by default; choosing "Always
/// allow" / "Always deny" in the confirmation dialog adds the tool here.
/// Persisted separately from the general settings in
/// ~/.openaichat/tool-permissions.json (%USERPROFILE%\.openaichat):
/// <code>{ "AlwaysAllow": [ "read_file" ], "AlwaysDeny": [ "fetch_web_page" ] }</code>
/// A tool listed in both is denied.
/// </summary>
public class ToolPermissions
{
    /// <summary>The tools the app offers, with a short description for the UI.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> KnownTools = new[]
    {
        ("list_directory", "List a folder in the working folder"),
        ("read_file",      "Read a text file in the working folder"),
        ("write_file",     "Create or overwrite a file"),
        ("fetch_web_page", "Fetch the text of a public web page"),
        ("run_command",    "Run a cmd.exe command line"),
    };

    /// <summary>
    /// Display order for list entries: by tool in KnownTools order (so the
    /// file tools list_directory / read_file / write_file stay on top), each
    /// tool followed by its path / domain / command rules alphabetically;
    /// unknown names last.
    /// </summary>
    public static readonly IComparer<string> DisplayOrder = Comparer<string>.Create((a, b) =>
    {
        var ra = Rank(a);
        var rb = Rank(b);
        if (ra.Group != rb.Group) return ra.Group.CompareTo(rb.Group);
        if (ra.Tool != rb.Tool) return ra.Tool.CompareTo(rb.Tool);
        if (ra.IsRule != rb.IsRule) return ra.IsRule.CompareTo(rb.IsRule);
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>
    /// Section of an entry in the Settings lists: 0 = file / web access
    /// (list_directory, read_file, write_file, fetch_web_page), 1 = tools
    /// (run_command, its command rules, unknown names). DisplayOrder keeps
    /// the sections together; the lists draw a separator between them.
    /// </summary>
    public static int AccessGroup(string entry)
    {
        var tool = AccessRules.Split(entry).Tool;
        return KnownTools.Any(t => t.Name == tool && t.Name != CommandRunner.ToolName) ? 0 : 1;
    }

    private static (int Group, int Tool, int IsRule) Rank(string entry)
    {
        var (tool, arg) = AccessRules.Split(entry);
        int index = 0;
        while (index < KnownTools.Count && KnownTools[index].Name != tool) index++;
        return (AccessGroup(entry), index, arg == null ? 0 : 1);   // unknown tool -> index = Count (last)
    }

    /// <summary>Tool names that run without a confirmation dialog.</summary>
    public List<string> AlwaysAllow { get; set; } = new();

    /// <summary>Tool names that are always refused without asking.</summary>
    public List<string> AlwaysDeny { get; set; } = new();

    /// <summary>
    /// The file these permissions were loaded from and are saved to: the
    /// global ~/.openaichat/tool-permissions.json, or a working folder's own
    /// .openaichat/tool-permissions.json (see <see cref="ForWorkingDirectory"/>).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FilePath { get; private set; } = AppPaths.ToolPermissionsFile;

    /// <summary>True when these permissions come from a working folder's own file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsProjectFile => !AppPaths.SamePath(FilePath, AppPaths.ToolPermissionsFile);

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public ToolPolicy GetPolicy(string tool) =>
        AlwaysDeny.Contains(tool, StringComparer.Ordinal) ? ToolPolicy.Deny
        : AlwaysAllow.Contains(tool, StringComparer.Ordinal) ? ToolPolicy.Allow
        : ToolPolicy.Ask;

    /// <summary>
    /// Decide a call of <paramref name="tool"/> on <paramref name="target"/>
    /// (a full path for the file tools, a host for fetch_web_page) from the
    /// bare tool entry and the tool's path / domain rules. File tools: the
    /// most specific rule wins (deny on a tie). Web: any matching deny wins.
    /// <paramref name="specificAllow"/> tells whether an allow came from a
    /// path / domain rule (not just the bare tool name).
    /// <paramref name="matchedRule"/> is the deciding entry, if any.
    /// Relative rule paths are resolved against <paramref name="workingDirectory"/>,
    /// and a file tool entry without a path ("read_file") covers the working
    /// folder only, not every path.
    /// </summary>
    public ToolPolicy Evaluate(string tool, string target, out bool specificAllow, out string? matchedRule,
        string? workingDirectory = null)
    {
        bool Covers(string key)
        {
            var (t, arg) = AccessRules.Split(key);
            if (t != tool) return false;
            if (arg != null) return AccessRules.ArgMatches(tool, arg, target, workingDirectory);
            // no path: a file tool entry means the working folder (and below)
            return !AccessRules.IsFileTool(tool)
                   || (!string.IsNullOrWhiteSpace(workingDirectory)
                       && AccessRules.PathMatches(workingDirectory, target));
        }

        specificAllow = false;
        matchedRule = null;

        if (AccessRules.IsFileTool(tool))
        {
            // file tools: the most specific rule wins (the deepest folder, or
            // the file itself). "deny D:\aaa" + "allow D:\aaa\test" -> files in
            // D:\aaa\test are allowed, the rest of D:\aaa is denied. A bare
            // entry counts as a rule for the working folder. Same path in
            // both lists -> deny.
            int Depth(string key)
            {
                var arg = AccessRules.Split(key).Arg;
                if (arg == null)   // bare entry = the working folder
                    return AccessRules.NormalizePath(workingDirectory ?? "")?.Length ?? 0;
                return AccessRules.PathRuleDepth(arg, workingDirectory);   // "*" = 0, least specific
            }

            var deny = AlwaysDeny.Where(Covers).OrderByDescending(Depth).FirstOrDefault();
            var allow = AlwaysAllow.Where(Covers).OrderByDescending(Depth).FirstOrDefault();
            if (deny == null && allow == null) return ToolPolicy.Ask;
            if (deny != null && (allow == null || Depth(deny) >= Depth(allow)))
            {
                matchedRule = deny;
                return ToolPolicy.Deny;
            }
            matchedRule = allow;
            specificAllow = allow != tool;
            return ToolPolicy.Allow;
        }

        // web and other tools: any matching deny wins
        matchedRule = AlwaysDeny.FirstOrDefault(Covers);
        if (matchedRule != null) return ToolPolicy.Deny;

        var allows = AlwaysAllow.Where(Covers).ToList();
        if (allows.Count == 0) return ToolPolicy.Ask;
        specificAllow = allows.Any(k => k != tool);
        matchedRule = allows.FirstOrDefault(k => k != tool) ?? tool;
        return ToolPolicy.Allow;
    }

    public void SetPolicy(string tool, ToolPolicy policy)
    {
        AlwaysAllow.RemoveAll(t => t == tool);
        AlwaysDeny.RemoveAll(t => t == tool);
        if (policy == ToolPolicy.Allow) AlwaysAllow.Add(tool);
        else if (policy == ToolPolicy.Deny) AlwaysDeny.Add(tool);
    }

    /// <summary>
    /// The permissions for a working folder. When the folder has its own
    /// .openaichat/tool-permissions.json, that file is used instead of the
    /// global one (and edits are saved to it), provided that:
    ///  * it only denies (nothing to trust), or
    ///  * its current content was trusted before (<see cref="ProjectTrust"/>), or
    ///  * <paramref name="confirmTrust"/> (shown the file's permissions) says yes.
    /// Otherwise, or when it cannot be read, the global file is used and
    /// <paramref name="notice"/> says why.
    /// </summary>
    public static ToolPermissions ForWorkingDirectory(string workingDirectory,
        IEnumerable<string>? legacyAllowed, Func<ToolPermissions, bool> confirmTrust, out string? notice)
    {
        notice = null;
        var projectFile = AppPaths.ProjectToolPermissionsFile(workingDirectory);
        if (projectFile != null && File.Exists(projectFile)
            && !AppPaths.SamePath(projectFile, AppPaths.ToolPermissionsFile))
        {
            var project = TryLoadFile(projectFile);
            if (project == null)
            {
                notice = $"The working folder's tool permissions ({projectFile}) could not be read; using your global permissions.";
            }
            else if (project.AlwaysAllow.Count == 0 || ProjectTrust.IsTrusted(projectFile))
            {
                return project;
            }
            else if (confirmTrust(project))
            {
                ProjectTrust.Trust(projectFile);
                return project;
            }
            else
            {
                notice = $"The working folder's tool permissions ({projectFile}) were not trusted; using your global permissions.";
            }
        }
        return Load(legacyAllowed);
    }

    /// <summary>
    /// Load the global permissions file. When it does not exist yet, start
    /// from <paramref name="legacyAllowed"/> (tools the old File/Web access
    /// policies in settings.json auto-approved) and write the file.
    /// </summary>
    public static ToolPermissions Load(IEnumerable<string>? legacyAllowed = null)
    {
        var path = AppPaths.ToolPermissionsFile;
        if (File.Exists(path))
            return TryLoadFile(path) ?? new ToolPermissions();   // corrupted file -> ask for everything

        var fresh = new ToolPermissions { AlwaysAllow = legacyAllowed?.ToList() ?? new() };
        fresh.Normalize();
        if (fresh.AlwaysAllow.Count > 0) fresh.Save();   // legacy policies only ever allowed
        return fresh;
    }

    /// <summary>Read one permissions file; null when it cannot be read or parsed.</summary>
    private static ToolPermissions? TryLoadFile(string path)
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<ToolPermissions>(File.ReadAllText(path));
            if (loaded == null) return null;
            loaded.FilePath = path;
            loaded.Normalize();
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Drop blanks and duplicates (hand-edited files). A tool in both lists
    /// stays only in AlwaysDeny, so the safer choice wins.
    /// </summary>
    private void Normalize()
    {
        static List<string> Clean(List<string>? list) => (list ?? new())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => AccessRules.CanonicalKey(t.Trim()))   // "run_command:GIT.EXE  Log" -> "run_command:git log", full paths, lower-case domains
            .Distinct(StringComparer.Ordinal)
            .ToList();

        AlwaysDeny = Clean(AlwaysDeny);
        AlwaysAllow = Clean(AlwaysAllow).Where(t => !AlwaysDeny.Contains(t, StringComparer.Ordinal)).ToList();
    }

    public void Save()
    {
        try
        {
            // same order as the Settings lists (file tools first)
            AlwaysAllow.Sort(DisplayOrder);
            AlwaysDeny.Sort(DisplayOrder);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
            // the user's own edits of a project file stay trusted
            if (IsProjectFile) ProjectTrust.Trust(FilePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Failed to save tool permissions: " + ex.Message, "Settings",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

/// <summary>The user's answer in a tool confirmation dialog.</summary>
public enum ToolApproval
{
    Reject,
    AllowOnce,
    AlwaysAllow,
    AlwaysDeny
}

/// <summary>Stored permission for one tool. Item order matches the Settings dropdown.</summary>
public enum ToolPolicy
{
    /// <summary>Show the confirmation dialog on every call (default).</summary>
    Ask,

    /// <summary>Run without asking.</summary>
    Allow,

    /// <summary>Refuse without asking; the model gets an "access denied" tool result.</summary>
    Deny
}
