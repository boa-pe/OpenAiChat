namespace OpenAiChat;

/// <summary>
/// Argument rules for the file and web tools, stored like run_command rules
/// as "&lt;tool&gt;:&lt;argument&gt;" in the allow / deny lists:
///  * file tools (list_directory, read_file, write_file): a folder or file
///    path, e.g. "read_file:C:\Projects\app". It covers that path and
///    everything below it (whole folder names: C:\app does not cover C:\apple).
///  * fetch_web_page: a domain, e.g. "fetch_web_page:example.com". It covers
///    that host and its subdomains (docs.example.com, not badexample.com).
/// A bare file tool name ("read_file") covers the working folder (and
/// everything in it); a bare "fetch_web_page" covers every site.
/// Wildcard '*', only as the last part: "*" alone matches any path / any
/// site; "D:\aaa\*" matches everything inside D:\aaa (not the folder itself).
/// File tools: the most specific rule wins (deny on a tie), so
/// "read_file:D:\aaa" denied + "read_file:D:\aaa\test" allowed keeps
/// D:\aaa\test readable. Web: any matching deny wins.
/// </summary>
public static class AccessRules
{
    public const string WebTool = "fetch_web_page";

    public static readonly IReadOnlyList<string> FileTools = new[] { "list_directory", "read_file", "write_file" };

    public static bool IsFileTool(string tool) => FileTools.Contains(tool);

    /// <summary>"read_file:C:\x" -> ("read_file", "C:\x"); "read_file" -> ("read_file", null). Splits at the first ':'.</summary>
    public static (string Tool, string? Arg) Split(string key)
    {
        int i = key.IndexOf(':');
        return i < 0 ? (key, null) : (key[..i], key[(i + 1)..]);
    }

    public static string Key(string tool, string arg) => $"{tool}:{arg}";

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // ---------- paths ----------

    /// <summary>
    /// Full path without a trailing separator (except for a drive root like
    /// C:\), or null when it is not a valid absolute path. A relative path is
    /// resolved against <paramref name="baseDir"/> when given.
    /// </summary>
    public static string? NormalizePath(string path, string? baseDir = null)
    {
        try
        {
            path = path.Trim().Trim('"');
            if (path.Length == 0) return null;
            if (!Path.IsPathRooted(path))
            {
                if (string.IsNullOrWhiteSpace(baseDir)) return null;
                path = Path.Combine(baseDir, path);
            }
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? "";
            return full.Length > root.Length
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }
        catch
        {
            return null;
        }
    }

    public const string Wildcard = "*";

    /// <summary>"*" alone: any path / any site / any command.</summary>
    public static bool IsAnyWildcard(string arg) => arg.Trim() == Wildcard;

    /// <summary>"D:\aaa\*" -> "D:\aaa" (the folder whose contents are meant); null when there is no trailing \*.</summary>
    private static string? WildcardFolder(string rulePath)
    {
        var p = rulePath.Trim().Trim('"');
        return p.Length > 2 && (p.EndsWith("\\*", StringComparison.Ordinal) || p.EndsWith("/*", StringComparison.Ordinal))
            ? p[..^2] : null;
    }

    /// <summary>
    /// Canonical form of a path rule argument, or null when invalid: "*",
    /// "&lt;full folder&gt;\*", or a full path. '*' is only allowed alone or as
    /// the whole last part. Relative paths are resolved against
    /// <paramref name="baseDir"/> when given, else kept as typed (they are
    /// resolved against the working folder when checked).
    /// </summary>
    public static string? NormalizePathRule(string arg, string? baseDir = null)
    {
        var a = arg.Trim().Trim('"');
        if (a.Length == 0) return null;
        if (IsAnyWildcard(a)) return Wildcard;

        var folder = WildcardFolder(a);
        var body = folder ?? a;
        if (body.Contains('*')) return null;   // '*' only as the last part

        if (baseDir == null && !Path.IsPathRooted(body))
            return a;   // relative, resolved when checked
        var full = NormalizePath(body, baseDir);
        if (full == null) return null;
        return folder == null ? full : full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar + Wildcard;
    }

    /// <summary>
    /// How specific a path rule is, for "the most specific rule wins": "*"
    /// is 0 (least), otherwise the length of its full path ("D:\aaa\*" one
    /// more than "D:\aaa", as it names only what is inside). Every rule that
    /// matches a target contains it, so longer means deeper.
    /// </summary>
    public static int PathRuleDepth(string rulePath, string? baseDir)
    {
        if (IsAnyWildcard(rulePath)) return 0;
        var folder = WildcardFolder(rulePath);
        var full = NormalizePath(folder ?? rulePath, baseDir);
        return full == null ? 0 : full.Length + (folder != null ? 1 : 0);
    }

    /// <summary>
    /// True when <paramref name="target"/> is <paramref name="rulePath"/> or
    /// inside it ("*": any path; "D:\aaa\*": inside D:\aaa only). A relative rule path ("secret", handy in a project's own
    /// permissions file) is resolved against <paramref name="baseDir"/>,
    /// the working folder.
    /// </summary>
    public static bool PathMatches(string rulePath, string target, string? baseDir = null)
    {
        if (IsAnyWildcard(rulePath)) return NormalizePath(target) != null;
        if (WildcardFolder(rulePath) is { } folder)
        {
            // inside the folder, not the folder itself
            var f = NormalizePath(folder, baseDir);
            return f != null && PathMatches(f, target) && !AppPaths.SamePath(f, target);
        }

        var rule = NormalizePath(rulePath, baseDir);
        var full = NormalizePath(target);
        if (rule == null || full == null) return false;
        if (full.Equals(rule, PathComparison)) return true;
        var prefix = rule.EndsWith(Path.DirectorySeparatorChar) ? rule : rule + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, PathComparison);
    }

    // ---------- domains ----------

    /// <summary>
    /// Lower-case host name from a domain or URL ("https://Docs.Example.com/x"
    /// -> "docs.example.com", "*.example.com" -> "example.com"), or null when
    /// it is not a valid host name.
    /// </summary>
    public static string? NormalizeDomain(string input)
    {
        var s = input.Trim();
        if (s.Length == 0) return null;
        if (s == Wildcard) return Wildcard;   // any site (rule argument only)
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
            s = uri.Host;
        }
        else
        {
            int cut = s.IndexOfAny(new[] { '/', '?', '#' });
            if (cut >= 0) s = s[..cut];
            int colon = s.LastIndexOf(':');
            if (colon > 0 && s.IndexOf(':') == colon) s = s[..colon];   // drop :port
        }
        if (s.StartsWith("*.", StringComparison.Ordinal)) s = s[2..];
        s = s.TrimEnd('.').ToLowerInvariant();
        return s.Length > 0 && Uri.CheckHostName(s) != UriHostNameType.Unknown ? s : null;
    }

    /// <summary>True when <paramref name="host"/> is <paramref name="ruleDomain"/> or one of its subdomains.</summary>
    public static bool DomainMatches(string ruleDomain, string host)
    {
        if (IsAnyWildcard(ruleDomain)) return NormalizeDomain(host) != null;
        var rule = NormalizeDomain(ruleDomain);
        var h = NormalizeDomain(host);
        if (rule == null || h == null) return false;
        return h == rule || h.EndsWith("." + rule, StringComparison.Ordinal);
    }

    /// <summary>"www.example.com" -> "example.com"; other hosts unchanged.</summary>
    public static string WithoutWww(string host) =>
        host.StartsWith("www.", StringComparison.Ordinal) && host.Length > 4 ? host[4..] : host;

    // ---------- keys ----------

    /// <summary>True when the argument of a rule for <paramref name="tool"/> covers <paramref name="target"/>.</summary>
    public static bool ArgMatches(string tool, string arg, string target, string? baseDir = null) =>
        tool == WebTool ? DomainMatches(arg, target)
        : IsFileTool(tool) && PathMatches(arg, target, baseDir);

    /// <summary>
    /// Canonical form of any list entry (hand-edited files): absolute file
    /// paths tidied (relative ones are kept: they are resolved against the
    /// working folder when checked), domains lower-cased, run_command rules
    /// normalized; others unchanged.
    /// </summary>
    public static string CanonicalKey(string key)
    {
        var (tool, arg) = Split(key);
        if (arg == null) return key;
        if (tool == CommandRunner.ToolName) return CommandRunner.CanonicalKey(key);
        if (IsFileTool(tool) && NormalizePathRule(arg) is { } path) return Key(tool, path);
        if (tool == WebTool && NormalizeDomain(arg) is { } domain) return Key(tool, domain);
        return key;
    }
}
