using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenAiChat;

/// <summary>
/// Runs a shell command for the run_command tool (Windows cmd.exe), and
/// parses commands for the permission rules.
///
/// A rule is a command prefix stored as "run_command:&lt;program&gt; [args...]",
/// e.g. "run_command:git" (any git command) or "run_command:git log"
/// (git log with any further arguments). A rule matches a command when the
/// command's words start with the rule's words: whole words, case-insensitive,
/// program names normalized ("GIT.EXE" = "git"). "run_command:git log"
/// matches "git log --oneline" but not "git logx" or "git rm".
/// A last word "*" means "any further words" ("git *" = "git"), and
/// "run_command:*" alone matches any command.
/// </summary>
public static class CommandRunner
{
    /// <summary>Tool name, also the prefix of rule keys ("run_command:git log").</summary>
    public const string ToolName = "run_command";

    private const string RulePrefix = ToolName + ":";

    // cmd.exe characters that chain, pipe, redirect, group, escape or expand
    // variables. A command containing any of them is never auto-approved:
    // "git status & del /q *" must not ride on an "always allow git" rule.
    private static readonly char[] ShellOperators = { '&', '|', '<', '>', '^', '(', ')', '%', '!', '\r', '\n' };

    // Redirections that cannot hide a second command or write a file:
    // merging streams (2>&1, 1>&2, >&2) and discarding output (>nul, 2>nul,
    // >>nul). They are removed before the checks below, so "dotnet test 2>&1"
    // still counts as a simple command. "nul" must be the whole word:
    // ">nul.txt" or ">nullfile" stay redirections to a file.
    private static readonly Regex HarmlessRedirect = new(
        @"[0-9]?>&[12](?![0-9])|[0-9]?>>?[ \t]*nul(?=[ \t]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The command with harmless redirections removed (for permission checks only).</summary>
    private static string WithoutHarmlessRedirects(string command)
    {
        try { return HarmlessRedirect.Replace(command, " "); }
        catch (RegexMatchTimeoutException) { return command; }   // unchanged -> not simple
    }

    /// <summary>
    /// True when the command is one program with plain arguments (harmless
    /// redirections like 2&gt;&amp;1 and &gt;nul are allowed). Only such
    /// commands can be approved by an "always allow" rule.
    /// </summary>
    public static bool IsSimple(string command)
    {
        var cleaned = WithoutHarmlessRedirects(command);
        return cleaned.IndexOfAny(ShellOperators) < 0 && Segments(command).Count == 1;
    }

    /// <summary>
    /// The commands a command line runs (best effort: the parts between
    /// &amp;, &amp;&amp;, |, ||, parentheses and line breaks), each as normalized
    /// words: program name first (see <see cref="NormalizeProgram"/>), then
    /// the arguments in lower case. Used to match deny and allow rules.
    /// </summary>
    public static List<List<string>> Segments(string command)
    {
        var result = new List<List<string>>();
        foreach (var segment in WithoutHarmlessRedirects(command).Split(new[] { '&', '|', '\r', '\n', '(', ')' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var words = NormalizeWords(Tokenize(segment.TrimStart('@', ' ')));
            if (words.Count > 0) result.Add(words);
        }
        return result;
    }

    /// <summary>Normalized names of the programs a command line starts.</summary>
    public static List<string> Programs(string command) =>
        Segments(command).Select(s => s[0]).Distinct().ToList();

    /// <summary>
    /// Split into words at spaces/tabs; double quotes group words and are
    /// removed ("C:\Program Files\x.exe" is one word).
    /// </summary>
    public static List<string> Tokenize(string s)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false, inWord = false;
        foreach (var ch in s)
        {
            if (ch == '"') { inQuotes = !inQuotes; inWord = true; continue; }
            if (!inQuotes && (ch == ' ' || ch == '\t'))
            {
                if (inWord) { words.Add(current.ToString()); current.Clear(); inWord = false; }
                continue;
            }
            current.Append(ch);
            inWord = true;
        }
        if (inWord) words.Add(current.ToString());
        return words.Where(w => w.Length > 0).ToList();
    }

    /// <summary>Program normalized, arguments lower-cased.</summary>
    private static List<string> NormalizeWords(List<string> words)
    {
        if (words.Count == 0) return words;
        var result = new List<string>(words.Count) { NormalizeProgram(words[0]) };
        result.AddRange(words.Skip(1).Select(w => w.ToLowerInvariant()));
        return result[0].Length == 0 ? new List<string>() : result;
    }

    /// <summary>
    /// Lower-case; for bare names (no folder) the .exe/.com/.bat/.cmd
    /// extension is dropped, so "git" and "GIT.EXE" share one rule. A name
    /// with a path keeps it: "C:\x\git.exe" is not the same program as "git".
    /// </summary>
    public static string NormalizeProgram(string token)
    {
        var p = token.Trim().Trim('"').ToLowerInvariant();
        if (p.IndexOfAny(new[] { '\\', '/', ':' }) < 0)
        {
            foreach (var ext in new[] { ".exe", ".com", ".bat", ".cmd" })
            {
                if (p.EndsWith(ext, StringComparison.Ordinal) && p.Length > ext.Length)
                {
                    p = p[..^ext.Length];
                    break;
                }
            }
        }
        return p;
    }

    // ---------- rules ----------

    /// <summary>Rule key for normalized words, e.g. "run_command:git log" (words with spaces are quoted).</summary>
    public static string RuleKey(IEnumerable<string> words) =>
        RulePrefix + string.Join(" ", words.Select(w => w.Contains(' ') ? $"\"{w}\"" : w));

    /// <summary>Rule key from a typed command prefix ("GIT.EXE Log" -> "run_command:git log"), or null if empty.</summary>
    public static string? RuleKeyFromText(string commandPrefix)
    {
        var words = NormalizeWords(Tokenize(commandPrefix.Trim()));
        return words.Count == 0 ? null : RuleKey(words);
    }

    /// <summary>The normalized words of a rule key, or null when it is not a run_command rule.</summary>
    public static List<string>? RuleWords(string key)
    {
        if (!key.StartsWith(RulePrefix, StringComparison.Ordinal)) return null;
        var words = NormalizeWords(Tokenize(key[RulePrefix.Length..]));
        return words.Count == 0 ? null : words;
    }

    /// <summary>Canonical form of a rule key (hand-edited files); other keys unchanged.</summary>
    public static string CanonicalKey(string key) =>
        RuleWords(key) is { } words ? RuleKey(words) : key;

    /// <summary>The command part of a rule key ("run_command:git log" -> "git log").</summary>
    public static string RuleText(string key) =>
        key.StartsWith(RulePrefix, StringComparison.Ordinal) ? key[RulePrefix.Length..] : key;

    /// <summary>
    /// The first (most specific) rule among <paramref name="keys"/> whose
    /// words are a prefix of <paramref name="segment"/>, or null.
    /// </summary>
    public static string? FindRule(IEnumerable<string> keys, List<string> segment) =>
        keys.Select(k => (Key: k, Words: MatchWords(RuleWords(k))))
            .Where(r => r.Words != null && r.Words.Count <= segment.Count
                        && r.Words.Select((w, i) => w == segment[i]).All(eq => eq))
            .OrderByDescending(r => r.Words!.Count)
            .Select(r => r.Key)
            .FirstOrDefault();

    /// <summary>The words a rule must match: a trailing "*" (any further words) is dropped, so "*" alone matches everything.</summary>
    private static List<string>? MatchWords(List<string>? words) =>
        words is { Count: > 0 } && words[^1] == AccessRules.Wildcard ? words.Take(words.Count - 1).ToList() : words;

    /// <summary>True when '*' appears only as the last word (or not at all).</summary>
    public static bool WildcardOnlyLast(string commandPrefix)
    {
        var words = Tokenize(commandPrefix.Trim());
        return words.Take(Math.Max(0, words.Count - 1)).All(w => !w.Contains('*'))
               && (words.Count == 0 || words[^1] == AccessRules.Wildcard || !words[^1].Contains('*'));
    }

    /// <summary>
    /// Choices for what "Always allow / Always deny" should cover, from
    /// broadest to narrowest: the program, program + first argument, and the
    /// whole command. <paramref name="defaultIndex"/> is program + first
    /// argument when that argument looks like a subcommand (git log, dotnet
    /// build), otherwise the program alone.
    /// </summary>
    public static List<string> ScopeOptions(string command, out int defaultIndex)
    {
        defaultIndex = 0;
        var first = Segments(command).FirstOrDefault();
        if (first == null) return new List<string>();

        var options = new List<string> { RuleKey(first.Take(1)) };
        if (first.Count >= 2)
        {
            options.Add(RuleKey(first.Take(2)));
            var arg = first[1];
            if (!arg.StartsWith('-') && !arg.StartsWith('/')) defaultIndex = 1;
        }
        if (first.Count >= 3)
            options.Add(RuleKey(first));
        return options;
    }

    public sealed record Result(int? ExitCode, bool TimedOut, string Output, bool Truncated);

    /// <summary>
    /// Run <paramref name="command"/> with cmd.exe in <paramref name="workDir"/>.
    /// stdout and stderr are merged; stdin is closed at once so a command that
    /// waits for input ends instead of hanging. On timeout or cancellation the
    /// whole process tree is killed. Cancellation (Stop) is rethrown.
    /// </summary>
    public static async Task<Result> RunAsync(string command, string workDir, TimeSpan timeout,
        int maxOutputChars, CancellationToken ct)
    {
        // console programs write in the OEM code page when redirected
        Encoding encoding;
        try { encoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
        catch { encoding = Encoding.UTF8; }

        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comspec ? comspec : "cmd.exe",
            // /d: skip AutoRun scripts; /s /c "...": run the line exactly as given
            Arguments = $"/d /s /c \"{command}\"",
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        };

        var output = new StringBuilder();
        bool truncated = false;
        var gate = new object();
        void Append(string? line)
        {
            if (line == null) return;
            lock (gate)
            {
                if (output.Length + line.Length + 1 > maxOutputChars) { truncated = true; return; }
                output.AppendLine(line);
            }
        }

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);

        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            // WaitForExitAsync(token) returns before the async readers have
            // drained; the parameterless WaitForExit waits for EOF on both
            await Task.Run(() => process.WaitForExit(), CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* best effort */ }
            ct.ThrowIfCancellationRequested();   // user pressed Stop
            timedOut = true;
        }

        string text;
        lock (gate) text = output.ToString();
        int? exitCode = null;
        if (!timedOut)
        {
            try { exitCode = process.ExitCode; } catch { /* not available */ }
        }
        return new Result(exitCode, timedOut, text, truncated);
    }
}
