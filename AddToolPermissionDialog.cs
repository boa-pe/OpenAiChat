namespace OpenAiChat;

/// <summary>
/// Small dialog used by Settings to add or edit an entry of the always-allow
/// or always-deny list: pick a tool and, optionally, what the rule is
/// limited to (see <see cref="AccessRules"/> and <see cref="CommandRunner"/>):
///  * file tools: a folder or file path   -> "read_file:C:\Projects\app"
///  * fetch_web_page: a domain            -> "fetch_web_page:example.com"
///  * run_command: a command prefix       -> "run_command:git log"
/// Left empty, the entry covers the whole tool ("read_file").
/// <see cref="Entry"/> holds the result after DialogResult.OK.
/// </summary>
public class AddToolPermissionDialog : Form
{
    private enum ArgKind { None, Path, Domain, Command }

    private readonly bool _isAllowList;
    private readonly string? _workingDirectory;
    private readonly ThemedComboBox _toolBox;
    private readonly Label _toolDescription;
    private readonly Label _lblArg;
    private readonly TextBox _argBox;
    private readonly RoundedButton _browseBtn;
    private readonly Label _argHint;
    private readonly RoundedButton _okBtn;
    private ArgKind _shownKind = ArgKind.None;

    /// <summary>The permission key to add, e.g. "read_file", "read_file:C:\x" or "run_command:git log".</summary>
    public string Entry { get; private set; } = "";

    /// <param name="isAllowList">
    /// True for the always-allow list. There a run_command entry needs a
    /// command: only command rules are honored, while a bare "run_command"
    /// in the deny list disables the whole tool.
    /// </param>
    /// <param name="existingEntry">An entry to edit (pre-fills the fields), or null to add a new one.</param>
    /// <param name="workingDirectory">Base for relative paths (they are stored as full paths).</param>
    public AddToolPermissionDialog(bool isAllowList, string? existingEntry = null, string? workingDirectory = null)
    {
        _isAllowList = isAllowList;
        _workingDirectory = workingDirectory;
        bool editing = !string.IsNullOrEmpty(existingEntry);

        Text = (editing ? "Edit " : "Add to ") + (isAllowList ? "always allowed" : "always denied");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowIcon = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Bg;
        Font = Theme.UiFont;
        ClientSize = new Size(460, 236);

        var lblTool = new Label { Text = "Tool:", AutoSize = true, Location = new Point(12, 18), ForeColor = Theme.Text };
        _toolBox = new ThemedComboBox
        {
            Bounds = new Rectangle(100, 12, 348, 30),
            Font = Theme.UiFont
        };

        // pre-fill when editing; a hand-added name that is not a known tool
        // stays selectable (as a whole entry, without an argument)
        var toolNames = ToolPermissions.KnownTools.Select(t => t.Name).ToList();
        string? initialTool = null, initialArg = null;
        if (editing)
        {
            var (tool, arg) = AccessRules.Split(existingEntry!);
            if (toolNames.Contains(tool))
            {
                initialTool = tool;
                initialArg = tool == CommandRunner.ToolName && arg != null ? CommandRunner.RuleText(existingEntry!) : arg;
            }
            else
            {
                initialTool = existingEntry;
                toolNames.Add(existingEntry!);
            }
        }
        _toolBox.SetItems(toolNames);

        _toolDescription = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            Bounds = new Rectangle(100, 46, 348, 20),
            ForeColor = Theme.TextMuted
        };

        _lblArg = new Label { AutoSize = true, Location = new Point(12, 82), ForeColor = Theme.Text };
        _argBox = new TextBox
        {
            Bounds = new Rectangle(100, 79, 348, 26),
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle
        };
        _browseBtn = new RoundedButton
        {
            Text = "Browse…",
            Bounds = new Rectangle(368, 78, 80, 28),
            BaseColor = Theme.AccentStatic,
            Visible = false
        };
        _browseBtn.Click += (_, _) =>
        {
            var start = AccessRules.NormalizePath(_argBox.Text, _workingDirectory) ?? _workingDirectory ?? "";
            using var dlg = new FolderBrowserDialog { SelectedPath = Directory.Exists(start) ? start : "" };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                _argBox.Text = dlg.SelectedPath;
        };

        _argHint = new Label
        {
            AutoSize = false,
            Bounds = new Rectangle(100, 110, 348, 72),
            UseMnemonic = false,   // the text contains '&'
            ForeColor = Theme.TextMuted,
            Font = new Font(Font.FontFamily, 8F)
        };

        _okBtn = new RoundedButton
        {
            Text = editing ? "Save" : "Add",
            Size = new Size(88, 30),
            Location = new Point(264, 194),
            BaseColor = Theme.AccentStatic
        };
        var cancelBtn = new RoundedButton
        {
            Text = "Cancel",
            Size = new Size(88, 30),
            Location = new Point(360, 194),
            BaseColor = ShapeUtils.Blend(Theme.AccentStatic, Theme.Bg, 0.35)
        };

        _toolBox.SelectedIndexChanged += (_, _) => UpdateState();
        _argBox.TextChanged += (_, _) => UpdateState();
        _okBtn.Click += (_, _) =>
        {
            var entry = BuildEntry();
            if (entry == null) return;
            Entry = entry;
            DialogResult = DialogResult.OK;
            Close();
        };
        cancelBtn.Click += (_, _) => Close();

        Controls.AddRange(new Control[]
        {
            lblTool, _toolBox, _toolDescription,
            _lblArg, _argBox, _browseBtn, _argHint,
            _okBtn, cancelBtn
        });
        AcceptButton = _okBtn;
        CancelButton = cancelBtn;

        _toolBox.SelectIndex(Math.Max(0, initialTool == null ? 0 : toolNames.IndexOf(initialTool)));
        UpdateState();
        if (initialArg != null) _argBox.Text = initialArg;
    }

    private ArgKind Kind
    {
        get
        {
            var tool = _toolBox.SelectedText;
            if (tool == CommandRunner.ToolName) return ArgKind.Command;
            if (tool == AccessRules.WebTool) return ArgKind.Domain;
            if (AccessRules.IsFileTool(tool)) return ArgKind.Path;
            return ArgKind.None;
        }
    }

    private void UpdateState()
    {
        var tool = _toolBox.SelectedText;
        _toolDescription.Text = ToolPermissions.KnownTools.FirstOrDefault(t => t.Name == tool).Description ?? "";

        var kind = Kind;
        if (kind != _shownKind)
        {
            // a different kind of argument: the old text no longer fits
            if (_shownKind != ArgKind.None) _argBox.Text = "";
            _shownKind = kind;

            _lblArg.Text = kind switch
            {
                ArgKind.Path => "Path:",
                ArgKind.Domain => "Domain:",
                ArgKind.Command => "Command:",
                _ => "Limit to:"
            };
            _argBox.PlaceholderText = kind switch
            {
                ArgKind.Path => "empty = the working folder, * = any path",
                ArgKind.Domain => "empty or * = any site, e.g. example.com",
                ArgKind.Command => "e.g. git log, dotnet build, npm, * = any",
                _ => ""
            };
            _browseBtn.Visible = kind == ArgKind.Path;
            _argBox.Width = kind == ArgKind.Path ? _browseBtn.Left - 8 - _argBox.Left : 348;
        }

        _argBox.Enabled = kind != ArgKind.None;
        _lblArg.ForeColor = kind != ArgKind.None ? Theme.Text : Theme.TextMuted;
        _argHint.Text = (kind, _isAllowList) switch
        {
            (ArgKind.Path, true) => "Optional. Runs without asking only for this folder (and everything in it) or file; C:\\x\\* = only what is inside C:\\x, * = any path. A relative path is inside the working folder. Empty = the working folder.",
            (ArgKind.Path, false) => $"Optional. Refuses this folder (and everything in it) or file. The most specific rule wins: an allowed subfolder of a denied folder stays allowed. Empty = block {tool} in the working folder.",
            (ArgKind.Domain, true) => "Optional. Runs without asking only for this site and its subdomains (example.com covers docs.example.com). Empty = any site.",
            (ArgKind.Domain, false) => "Optional. Refuses this site and its subdomains (deny wins). Empty = block web access completely.",
            (ArgKind.Command, true) => "Required. Commands starting with these words run without asking, e.g. \"git log\" covers git log --oneline (commands with &, |, redirection or %variables% still ask).",
            (ArgKind.Command, false) => "Commands starting with these words are refused, e.g. \"git rm\" (deny wins over allow). Empty = disable run_command completely.",
            _ => "This entry has no options."
        };

        _okBtn.Enabled = BuildEntry() != null;
    }

    /// <summary>The permission key for the current input, or null when it is not valid.</summary>
    private string? BuildEntry()
    {
        var tool = _toolBox.SelectedText;
        if (tool.Length == 0) return null;

        var raw = _argBox.Text.Trim();
        switch (Kind)
        {
            case ArgKind.None:
                return tool;

            case ArgKind.Path:
                if (raw.Length == 0) return tool;
                // "*" alone or as the whole last part only (NormalizePathRule checks)
                return AccessRules.NormalizePathRule(raw, _workingDirectory ?? "") is { } path
                    ? AccessRules.Key(tool, path) : null;

            case ArgKind.Domain:
                if (raw.Length == 0) return tool;
                return AccessRules.NormalizeDomain(raw) is { } domain
                    ? AccessRules.Key(tool, domain) : null;

            default: // Command
                if (raw.Length == 0) return _isAllowList ? null : tool;
                // plain words only (quotes allowed to group a path with spaces,
                // e.g. "C:\Program Files\Git\bin\git.exe" log); nothing cmd.exe
                // would interpret, since a rule can never match such a command
                if (raw.IndexOfAny(new[] { '&', '|', '<', '>', '^', '(', ')', '%', '!', '\t', '\r', '\n' }) >= 0)
                    return null;
                if (raw.Count(c => c == '"') % 2 != 0)
                    return null;
                if (!CommandRunner.WildcardOnlyLast(raw))
                    return null;   // '*' only as the last word
                return CommandRunner.RuleKeyFromText(raw);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBarMode(this);
    }
}
