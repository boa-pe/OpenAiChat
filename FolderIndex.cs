using System.Text;

namespace OpenAiChat;

/// <summary>
/// Lightweight in-memory index of the selected working folder.
/// The folder is scanned recursively (with depth/entry limits) and rendered
/// as a compact text block that is injected into the model's system context,
/// so the model knows what files exist without probing blindly.
/// </summary>
public class FolderIndex
{
    public string Root { get; private set; } = "";
    public IReadOnlyList<IndexEntry> Entries { get; private set; } = Array.Empty<IndexEntry>();
    public DateTime BuiltAt { get; private set; }
    public bool Truncated { get; private set; }

    /// <summary>Whether the root existed at build time (avoids disk access when rendering).</summary>
    public bool RootExists { get; private set; }

    public sealed record IndexEntry(string RelativePath, long SizeBytes, DateTime Modified);

    private const int MaxFiles = 5000;
    private const int MaxDirectories = 2000;   // folders count too: empty trees must not walk forever
    private const int MaxDepth = 8;
    private const int MaxPromptChars = 8000;

    /// <summary>
    /// Scan the folder on a background thread (it can take seconds on big
    /// trees or network shares and must never block the UI). Never throws.
    /// </summary>
    public static Task<FolderIndex> BuildAsync(string root, CancellationToken ct = default) =>
        Task.Run(() => Build(root, ct), ct);

    /// <summary>Scan the folder. Never throws: inaccessible subfolders are skipped.</summary>
    public static FolderIndex Build(string root, CancellationToken ct = default)
    {
        var index = new FolderIndex { Root = root, BuiltAt = DateTime.Now };
        try
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return index;
            index.RootExists = true;
        }
        catch { return index; }

        var results = new List<IndexEntry>();
        var state = new WalkState();
        try { Walk(root, "", results, 0, state, ct); }
        catch { /* access denied / cancelled -> keep whatever we got */ }

        results.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        index.Entries = results;
        index.Truncated = state.Truncated;
        return index;
    }

    private sealed class WalkState
    {
        public int Directories;
        public bool Truncated;
    }

    private static readonly EnumerationOptions EnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        // skip junctions / symlinks: they can loop ("Application Data" in a
        // user profile points back at its parent) or lead outside the folder
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    private static void Walk(string dir, string relPrefix, List<IndexEntry> results, int depth,
        WalkState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth > MaxDepth) { state.Truncated = true; return; }
        if (results.Count >= MaxFiles || ++state.Directories > MaxDirectories)
        {
            state.Truncated = true;
            return;
        }

        var dirInfo = new DirectoryInfo(dir);

        // lazy enumeration: a folder with 100k files is not read in full
        try
        {
            foreach (var info in dirInfo.EnumerateFiles("*", EnumOptions))
            {
                if (results.Count >= MaxFiles) { state.Truncated = true; return; }
                try
                {
                    results.Add(new IndexEntry(
                        Combine(relPrefix, info.Name),
                        info.Length,
                        info.LastWriteTime));
                }
                catch { /* file vanished / locked */ }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { return; }

        List<DirectoryInfo> subDirs;
        try { subDirs = dirInfo.EnumerateDirectories("*", EnumOptions).Take(MaxDirectories).ToList(); }
        catch { return; }

        subDirs.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        foreach (var d in subDirs)
        {
            if (results.Count >= MaxFiles || state.Directories >= MaxDirectories)
            {
                state.Truncated = true;
                return;
            }
            Walk(d.FullName, Combine(relPrefix, d.Name), results, depth + 1, state, ct);
        }
    }

    private static string Combine(string prefix, string name) =>
        string.IsNullOrEmpty(prefix) ? name : prefix + "/" + name;

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"
    };

    /// <summary>Render the index as a compact text block for the system prompt.</summary>
    public string ToPromptText()
    {
        if (Entries.Count == 0)
            return Truncated ? "(the folder is too large to index)"
                 : RootExists ? "(the folder is empty)"
                 : "(folder does not exist yet)";

        var sb = new StringBuilder();
        int chars = 0, written = 0;
        foreach (var e in Entries)
        {
            var line = $"{e.RelativePath}  [{FormatSize(e.SizeBytes)}, modified {e.Modified:yyyy-MM-dd HH:mm}]";
            if (chars + line.Length + 1 > MaxPromptChars)
            {
                sb.AppendLine($"... ({Entries.Count - written} more entries omitted)");
                return sb.ToString().TrimEnd();
            }
            sb.AppendLine(line);
            chars += line.Length + 1;
            written++;
        }
        if (Truncated)
            sb.AppendLine($"... (index truncated: limit of {MaxFiles} files / {MaxDirectories} folders / depth {MaxDepth} reached)");
        return sb.ToString().TrimEnd();
    }
}