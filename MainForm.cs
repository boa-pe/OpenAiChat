using System.Drawing.Imaging;
using System.Text.RegularExpressions;

namespace OpenAiChat;

/// <summary>
/// Main window: server/model bar, chat area, input box with clipboard and
/// drag-drop attachments, streaming chat loop, and the agent file tools
/// (list_directory / read_file / write_file) scoped to the working folder,
/// plus the fetch_web_page tool. Every tool call asks the user first
/// (Allow once / Always allow / Always deny / Reject) unless the tool is
/// listed as always allowed or always denied in tool-permissions.json
/// (see <see cref="ToolPermissions"/>).
/// </summary>
public class MainForm : Form
{
    // ---------- state ----------

    private readonly AppSettings _settings = AppSettings.Load();
    // the active permissions: the global file, or the working folder's own
    // .openaichat/tool-permissions.json (replaced by ReloadToolPermissions)
    private ToolPermissions _toolPermissions;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly HttpClient _webHttp = CreateWebFetchClient();   // fetch_web_page only
    private readonly OpenAiClient _client;
    private readonly List<ChatMessage> _history = new();
    private readonly List<Attachment> _attachments = new();
    private CancellationTokenSource? _cts;
    private System.Windows.Forms.Timer? _themeWatch;
    private bool _busy;
    private bool _connected;
    private string? _connectedUrl;

    // index of the selected working folder (files + folders, rendered into the
    // model's system context so it knows what already exists)
    private FolderIndex _folderIndex = FolderIndex.Build("");

    private sealed record Attachment(string FilePath, bool IsImage)
    {
        public string Name => System.IO.Path.GetFileName(FilePath);
    }

    // ---------- controls ----------

    private Panel _header = null!;
    private Label _lblStatus = null!;
    private Label _lblServer = null!;
    private TextBox _urlBox = null!;
    private RoundedButton _connectBtn = null!;
    private Label _lblModel = null!;
    private ThemedComboBox _models = null!;
    private RoundedButton _refreshBtn = null!;
    private RoundedButton _newChatBtn = null!;
    private RoundedButton _settingsBtn = null!;

    private Panel _bottom = null!;
    private FlowLayoutPanel _attachBar = null!;
    private ThemedInputBox _inputHost = null!;
    private TextBox _inputBox = null!;
    private RoundedButton _attachBtn = null!;
    private RoundedButton _sendBtn = null!;
    private MetricsMonitor _monitor = null!;

    private ChatPanel _chat = null!;

    private const int InputAreaHeight = 104;
    private const int MonitorWidth = 236;   // metrics card left of the prompt input

    // Fixed widths for the left side of the header (status dot + Server label).
    private const int ServerLabelWidth = 62;   // enough for "Server:" at any UI font
    private const int UrlBoxX = 108;
    private const int UrlBoxWidth = 190;
    private const int ConnectBtnX = UrlBoxX + UrlBoxWidth + 12;   // 310
    private const int ConnectBtnWidth = 100;                        // "Disconnect" + padding
    private const int ModelLabelX = ConnectBtnX + ConnectBtnWidth + 14; // 424

    // read_file limits (kept modest so a runaway tool loop can't blow up context)
    private const long MaxReadFileBytes = 512 * 1024;   // 512 KB
    private const int MaxReadFileChars = 200_000;       // ~200k chars sent back to the model

    // attachment limits (the whole file goes into the request and the history)
    private const long MaxTextAttachmentBytes = 1024 * 1024;        // 1 MB of text
    private const long MaxImageAttachmentBytes = 20 * 1024 * 1024;  // 20 MB image

    // fetch_web_page limits
    private static readonly TimeSpan WebFetchTimeout = TimeSpan.FromSeconds(30);
    private const int MaxWebFetchBytes = 2 * 1024 * 1024;   // 2 MB of HTML
    private const int MaxWebFetchChars = 100_000;           // ~100k chars sent back to the model
    private const int MaxWebRedirects = 5;                   // followed one by one (domain rules are checked per hop)

    // =========================================================
    //  Construction
    // =========================================================

    public MainForm()
    {
        _client = new OpenAiClient(_http);
        // global permissions until the window is shown; then OnShown switches
        // to the working folder's own file if it has one (that may ask the
        // user whether to trust it, which needs a visible owner window)
        _toolPermissions = ToolPermissions.Load(_settings.LegacyAlwaysAllowedTools);
        Theme.Mode = _settings.Theme;

        Text = "OpenAI Compatible Chat";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        MinimumSize = new Size(820, 540);
        Size = new Size(980, 720);
        StartPosition = FormStartPosition.CenterScreen;
        Font = Theme.UiFont;
        BackColor = Theme.Bg;
        AllowDrop = true;

        BuildHeader();
        BuildBottom();
        _chat = new ChatPanel { Bounds = new Rectangle(0, _header.Height, 0, 0) };
        Controls.Add(_chat);
        Controls.Add(_bottom);
        Controls.Add(_header);

        _urlBox.Text = _settings.BaseUrl;

        _ = RebuildFolderIndexAsync(notify: false);

        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;

        Theme.AccentChanged += () => SafeInvoke(RethemeAll);
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        // SystemEvents misses some theme switches; poll as a safety net.
        _themeWatch = new System.Windows.Forms.Timer { Interval = 5000 };
        _themeWatch.Tick += (_, _) => Theme.NotifySystemThemeChanged();
        _themeWatch.Start();

        // NOTE: no automatic connection on startup — the user clicks
        // "Connect" when they are ready (avoids slow startup and error
        // messages before the server is even started).

        FormClosing += OnFormClosing;

        RethemeAll();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ReloadToolPermissions();
    }

    /// <summary>
    /// Load the permissions for the current working folder: its own
    /// .openaichat/tool-permissions.json when present (and trusted), else the
    /// global file. Called at startup and whenever the working folder changes.
    /// </summary>
    private void ReloadToolPermissions()
    {
        if (IsDisposed) return;
        bool wasProject = _toolPermissions.IsProjectFile;
        var previousFile = _toolPermissions.FilePath;

        _toolPermissions = ToolPermissions.ForWorkingDirectory(_settings.WorkingDirectory,
            _settings.LegacyAlwaysAllowedTools, ConfirmProjectPermissions, out var notice);

        if (notice != null)
            _chat.AddSystemMessage("⚠ " + notice);
        if (_toolPermissions.IsProjectFile && !AppPaths.SamePath(previousFile, _toolPermissions.FilePath))
            _chat.AddSystemMessage($"🔐 Using the working folder's tool permissions: {_toolPermissions.FilePath}");
        else if (wasProject && !_toolPermissions.IsProjectFile)
            _chat.AddSystemMessage("🔐 Using your global tool permissions.");
    }

    /// <summary>
    /// Ask whether to trust a working folder's permissions file that allows
    /// tools without asking (it may come with a downloaded project, or have
    /// been written by a model). The answer for this exact content is
    /// remembered (ProjectTrust); a changed file asks again.
    /// </summary>
    private bool ConfirmProjectPermissions(ToolPermissions project)
    {
        const int maxShown = 15;
        var allowed = project.AlwaysAllow.Take(maxShown).Select(a => "   • " + a);
        var more = project.AlwaysAllow.Count > maxShown ? $"\n   … and {project.AlwaysAllow.Count - maxShown} more" : "";
        var text =
            "The working folder has its own tool permissions:\n" +
            $"{project.FilePath}\n\n" +
            "They let the model run these without asking you:\n" +
            string.Join("\n", allowed) + more + "\n\n" +
            "Use these permissions for this folder?\n\n" +
            "Choose No if you did not create this file yourself (for example, it came " +
            "with a downloaded project). Your own global permissions are used then.";
        return MessageBox.Show(this, text, "Trust the working folder's tool permissions?",
                   MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
               == DialogResult.Yes;
    }

    /// <summary>
    /// The native title bar is painted by Windows, not by us: it stays light
    /// unless the app opts into dark mode via DWM. Apply that here (handle
    /// exists from this point on) and re-apply on every theme change.
    /// </summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBarMode(this);
    }

    private void OnSystemPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.General)
            Theme.NotifySystemThemeChanged();
    }

    // ---------- header (absolute layout; reliable and predictable) ----------

    private void BuildHeader()
    {
        _header = new Panel
        {
            Bounds = new Rectangle(0, 0, 0, 56),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            BackColor = Theme.Panel
        };

        _lblStatus = new Label
        {
            Text = "●",
            AutoSize = false,
            Bounds = new Rectangle(12, 0, 18, 56),
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 11F),
            ForeColor = Theme.Danger
        };

        // AutoSize so the caption can never wrap or clip at any DPI/font.
        _lblServer = new Label
        {
            Text = "Server:",
            AutoSize = true,
            AutoEllipsis = false,
            Location = new Point(36, 20),
            ForeColor = Theme.TextMuted
        };

        _urlBox = new TextBox
        {
            Bounds = new Rectangle(UrlBoxX, 15, UrlBoxWidth, 26),
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text
        };

        // Enter in the URL box connects (same as clicking the button).
        _urlBox.KeyDown += async (_, args) =>
        {
            if (args.KeyCode == Keys.Enter && !_connected)
            {
                args.SuppressKeyPress = true;
                await OnConnectButtonClickedAsync();
            }
        };

        // Editing the URL invalidates the current connection state visually.
        _urlBox.TextChanged += (_, _) =>
        {
            if (_connected && NormalizeBaseUrl(_urlBox.Text) != _connectedUrl)
                SetConnectionState(false);
        };

        _connectBtn = new RoundedButton
        {
            Text = "Connect",
            Bounds = new Rectangle(ConnectBtnX, 13, ConnectBtnWidth, 30),
            BaseColor = Theme.AccentStatic
        };
        _connectBtn.Click += async (_, _) => await OnConnectButtonClickedAsync();

        _lblModel = new Label
        {
            Text = "Model:",
            AutoSize = true,
            AutoEllipsis = false,
            Location = new Point(ModelLabelX, 20),
            ForeColor = Theme.TextMuted
        };

        _refreshBtn = new RoundedButton
        {
            Text = "⟳",
            Bounds = new Rectangle(0, 13, 34, 30),
            BaseColor = Theme.AccentStatic,
            Font = new Font("Segoe UI", 11F)
        };
        _refreshBtn.Click += async (_, _) =>
        {
            if (_connecting || !_refreshBtn.Enabled) return;
            _refreshBtn.Enabled = false;
            try { await LoadModelsAsync(notify: true); }
            finally { if (!IsDisposed) _refreshBtn.Enabled = true; }
        };

        _newChatBtn = new RoundedButton
        {
            Text = "✕ New",
            Bounds = new Rectangle(0, 13, 72, 30),
            BaseColor = Theme.AccentStatic
        };
        _newChatBtn.Click += (_, _) => NewChat();

        _settingsBtn = new RoundedButton
        {
            Text = "⚙",
            Bounds = new Rectangle(0, 13, 34, 30),
            BaseColor = Theme.AccentStatic,
            Font = new Font("Segoe UI", 11F)
        };
        _settingsBtn.Click += (_, _) => OpenSettings();

        _models = new ThemedComboBox
        {
            Bounds = new Rectangle(ModelLabelX + 56, 13, 200, 30),
            Font = Theme.UiFont
        };
        _models.SelectedIndexChanged += (_, _) =>
        {
            if (!_models.HasSelection) return;
            _settings.Model = _models.SelectedText;
            _ = UpdateContextSizeAsync();
        };

        _header.Controls.AddRange(new Control[]
        {
            _lblStatus, _lblServer, _urlBox, _connectBtn, _lblModel,
            _models, _refreshBtn, _newChatBtn, _settingsBtn
        });
    }

    // ---------- bottom bar (absolute layout) ----------

    private void BuildBottom()
    {
        _bottom = new Panel
        {
            Bounds = new Rectangle(0, 0, 0, InputAreaHeight + 40),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            BackColor = Theme.Panel
        };

        _attachBar = new FlowLayoutPanel
        {
            Bounds = new Rectangle(12, 6, 0, 34),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            BackColor = Theme.Panel,
            AutoScroll = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0),
            Visible = false
        };

        _sendBtn = new RoundedButton
        {
            Text = "Send",
            Bounds = new Rectangle(0, 0, 84, 32),
            BaseColor = Theme.AccentStatic
        };
        // Send while idle; Stop (cancel the running request/tool loop) while busy.
        _sendBtn.Click += async (_, _) =>
        {
            if (_busy) { StopGeneration(); return; }
            await SendMessageAsync();
        };

        _attachBtn = new RoundedButton
        {
            Text = "Attach",
            Bounds = new Rectangle(0, 0, 84, 32),
            BaseColor = ShapeUtils.Blend(Theme.AccentStatic, Theme.Bg, 0.35)
        };
        _attachBtn.Click += (_, _) => AttachViaDialog();

        // themed host: same slim scrollbar as the chat instead of the stock one
        _inputHost = new ThemedInputBox();
        _inputBox = _inputHost.TextBox;
        _inputBox.KeyDown += OnInputKeyDown;

        // live metrics (context fill, speed, RAM, VRAM, GPU temp)
        _monitor = new MetricsMonitor();

        _bottom.Controls.Add(_monitor);
        _bottom.Controls.Add(_inputHost);
        _bottom.Controls.Add(_sendBtn);
        _bottom.Controls.Add(_attachBtn);
        _bottom.Controls.Add(_attachBar);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        LayoutChildren();
    }

    private void LayoutChildren()
    {
        if (_header == null || _bottom == null || _chat == null || _inputBox == null) return;

        int w = ClientSize.Width;

        // header (fixed height)
        _header.Width = w;
        int headerH = _header.Height;

        // captions: right-aligned to their fields, vertically centered.
        // AutoSize means they always fit their text (no wrapped ":").
        _lblServer.Top = (headerH - _lblServer.Height) / 2;
        _lblModel.Top = (headerH - _lblModel.Height) / 2;

        // right-aligned header buttons
        _settingsBtn.Left = w - 12 - _settingsBtn.Width;
        _newChatBtn.Left = _settingsBtn.Left - 8 - _newChatBtn.Width;
        _refreshBtn.Left = _newChatBtn.Left - 8 - _refreshBtn.Width;

        // model combo fills the space between the Model caption and ⟳
        _models.Bounds = new Rectangle(ModelLabelX + 56, _models.Top,
            _refreshBtn.Left - 8 - (ModelLabelX + 56), _models.Height);

        // bottom input area (anchored via bounds in OnLayout since Anchor on a
        // docked-style child of a manually sized panel is unreliable)
        int bottomH = InputAreaHeight + (_attachBar.Visible ? _attachBar.Height : 0) + 8;
        _bottom.Bounds = new Rectangle(0, headerH + Math.Max(0, ClientSize.Height - headerH - bottomH),
            w, bottomH);

        int attachOffset = _attachBar.Visible ? _attachBar.Height : 0;

        _attachBar.Width = _bottom.ClientSize.Width - 24;
        if (_attachBar.Visible)
            _attachBar.Top = 6;

        int inputTop = attachOffset + 10;
        int inputH = _bottom.ClientSize.Height - inputTop - 12;

        _sendBtn.Top = inputTop;
        _sendBtn.Left = _bottom.ClientSize.Width - 12 - 84;
        _attachBtn.Top = inputTop + 40;
        _attachBtn.Left = _sendBtn.Left;

        int inputBoxH = Math.Max(40, inputH - 8);
        _monitor.Bounds = new Rectangle(12, inputTop, MonitorWidth, inputBoxH);
        int inputLeft = _monitor.Right + 8;
        _inputHost.Bounds = new Rectangle(inputLeft, inputTop,
            _sendBtn.Left - 8 - inputLeft, inputBoxH);

        // chat fills the space between header and bottom bar
        int chatTop = headerH;
        int chatH = Math.Max(0, _bottom.Top - headerH);
        _chat.Bounds = new Rectangle(0, chatTop, w, chatH);
    }

    // =========================================================
    //  Theme
    // =========================================================

    private void RethemeAll()
    {
        BackColor = Theme.Bg;
        _header.BackColor = Theme.Panel;
        _bottom.BackColor = Theme.Panel;
        _attachBar.BackColor = Theme.Panel;

        _urlBox.BackColor = Theme.PanelLight;
        _urlBox.ForeColor = Theme.Text;
        _inputHost.Retheme();
        _monitor.Retheme();

        _lblServer.ForeColor = Theme.TextMuted;
        _lblModel.ForeColor = Theme.TextMuted;

        _connectBtn.BaseColor = _connected ? Theme.Danger : Theme.Accent;
        _sendBtn.BaseColor = _busy ? Theme.Danger : Theme.Accent;   // "Stop" while busy
        _refreshBtn.BaseColor = Theme.Accent;
        _newChatBtn.BaseColor = Theme.Accent;
        _settingsBtn.BaseColor = Theme.Accent;
        _attachBtn.BaseColor = ShapeUtils.Blend(Theme.Accent, Theme.Bg, 0.35);

        _models.Retheme();

        // ChatPanel bubbles resolve colors at paint time; Invalidate is enough.
        _chat.Retheme();
        _chat.Invalidate(true);

        foreach (Control c in _attachBar.Controls)
        {
            c.BackColor = Theme.PanelLight;
            foreach (Control cc in c.Controls)
            {
                if (cc is Label l) l.ForeColor = Theme.Text;
            }
        }

        // the native title bar is Windows-painted: re-apply its light/dark mode
        Theme.ApplyTitleBarMode(this);

        Invalidate(true);
    }

    private void SafeInvoke(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch { /* form closing */ }
        }
        else action();
    }

    // =========================================================
    //  Connection & models
    // =========================================================

    private static string NormalizeBaseUrl(string raw)
    {
        var url = raw.Trim().TrimEnd('/');
        if (url.Length == 0) return url;
        if (!url.Contains("://")) url = "http://" + url;
        return url;
    }

    /// <summary>Click handler: toggles between connecting and disconnecting.</summary>
    private async Task OnConnectButtonClickedAsync()
    {
        if (_connecting) return;   // a connect attempt is already running
        if (_connected)
        {
            Disconnect();
            return;
        }

        _connecting = true;
        _connectBtn.Enabled = false;
        _refreshBtn.Enabled = false;
        _connectBtn.Text = "Connecting…";
        try
        {
            await ConnectAsync(autoSendSystemNote: true);
        }
        catch (Exception ex)
        {
            if (!IsDisposed) _chat.AddSystemMessage("Connection failed: " + ex.Message);
        }
        finally
        {
            _connecting = false;
            if (!IsDisposed)
            {
                _connectBtn.Enabled = true;
                _refreshBtn.Enabled = true;
                _connectBtn.Text = _connected ? "Disconnect" : "Connect";
            }
        }
    }

    private bool _connecting;

    private async Task ConnectAsync(bool autoSendSystemNote)
    {
        var url = NormalizeBaseUrl(_urlBox.Text);
        if (url.Length == 0 || url == "http://")
        {
            _chat.AddSystemMessage("Enter a server address first (e.g. 127.0.0.1:1234).");
            return;
        }

        _settings.BaseUrl = url;
        _urlBox.Text = url;
        SetConnectionState(false);

        if (!await _client.PingAsync(url))
        {
            SetConnectionState(false);
            if (autoSendSystemNote)
                _chat.AddSystemMessage($"Cannot reach server at {url}. Check the address and that the server is running.");
            return;
        }

        _connectedUrl = url;
        SetConnectionState(true);
        await LoadModelsAsync(notify: autoSendSystemNote);
        if (autoSendSystemNote)
            _chat.AddSystemMessage($"Connected to {url}.");
    }

    private void Disconnect()
    {
        var url = _connectedUrl;
        _cts?.Cancel();
        _connectedUrl = null;
        _models.SetItems(new List<string>());
        _monitor.SetContextSize(null);
        SetConnectionState(false);
        _chat.AddSystemMessage(url != null
            ? $"Disconnected from {url}."
            : "Disconnected.");
    }

    private async Task LoadModelsAsync(bool notify)
    {
        var url = NormalizeBaseUrl(_urlBox.Text);
        try
        {
            var models = await _client.GetModelsAsync(url);
            _models.SetItems(models, preferred: _settings.Model);
            if (_models.HasSelection)
                _settings.Model = _models.SelectedText;
            _ = UpdateContextSizeAsync();
            if (notify)
                _chat.AddSystemMessage(models.Count > 0
                    ? $"{models.Count} model(s) available."
                    : "Server responded but listed no models.");
        }
        catch (Exception ex)
        {
            _chat.AddSystemMessage("Failed to load models: " + ex.Message);
        }
    }

    private int _ctxQuery;   // bumps per lookup so a slow, older answer is ignored

    /// <summary>Ask the server for the selected model's context window (for the metrics ring).</summary>
    private async Task UpdateContextSizeAsync()
    {
        int query = ++_ctxQuery;
        var model = _models.SelectedText;
        var url = NormalizeBaseUrl(_urlBox.Text);
        if (model.Length == 0 || url.Length == 0)
        {
            _monitor.SetContextSize(null);
            return;
        }
        var size = await _client.GetContextSizeAsync(url, model);
        if (query == _ctxQuery && !IsDisposed)
            _monitor.SetContextSize(size);
    }

    /// <summary>Update connection UI: status dot and Connect/Disconnect button (thread-safe).</summary>
    private void SetConnectionState(bool connected)
    {
        _connected = connected;
        SafeInvoke(() =>
        {
            _lblStatus.ForeColor = connected ? Theme.Success : Theme.Danger;
            _connectBtn.Text = connected ? "Disconnect" : "Connect";
            _connectBtn.BaseColor = connected ? Theme.Danger : Theme.Accent;
        });
    }

    // =========================================================
    //  Chat actions
    // =========================================================

    private void NewChat()
    {
        if (_busy)
        {
            _chat.AddSystemMessage("A reply is still running. Press Stop first, then start a new chat.");
            return;
        }
        _history.Clear();
        _chat.ClearChat();
        _monitor.ResetContext();
        _ = RebuildFolderIndexAsync(notify: false);
        _chat.AddSystemMessage("New chat started.");
    }

    // a working-folder change made in Settings while a reply was running;
    // applied when the reply finishes (see ApplyPendingWorkingDirectory)
    private string? _pendingWorkingDirectory;

    /// <summary>
    /// Settings can be opened at any time, also while the model is replying:
    ///  * tool permissions apply at once (the dialog only removes entries,
    ///    so an "Always allow" clicked in a tool prompt meanwhile is kept),
    ///    which also lets the user revoke a permission mid-run;
    ///  * the theme applies at once;
    ///  * the working folder is the exception: tool calls of the running
    ///    reply resolve paths against it and the model was told the old one,
    ///    so a change made while busy waits until the reply finishes.
    /// </summary>
    private void OpenSettings()
    {
        var oldDir = _settings.WorkingDirectory;
        using var dlg = new SettingsDialog(_settings, _toolPermissions)
        {
            StartPosition = FormStartPosition.CenterParent
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || IsDisposed)
            return;

        bool dirChanged = !string.Equals(_settings.WorkingDirectory, oldDir, StringComparison.Ordinal);
        if (dirChanged && _busy)
        {
            _pendingWorkingDirectory = _settings.WorkingDirectory;
            _settings.WorkingDirectory = oldDir;   // keep the running reply on the old folder
            _chat.AddSystemMessage($"The working folder will change to {_pendingWorkingDirectory} when the current reply finishes.");
        }
        else if (!dirChanged && _busy)
        {
            _pendingWorkingDirectory = null;       // dialog confirmed the current folder again
        }

        _settings.Save();          // a pending folder is saved when it is applied
        _toolPermissions.Save();
        Theme.Mode = _settings.Theme;
        RethemeAll();
        if (dirChanged && !_busy)
        {
            ReloadToolPermissions();   // the new folder may have its own permissions
            _ = RebuildFolderIndexAsync(notify: true);
        }
    }

    /// <summary>Apply a working-folder change deferred while a reply was running.</summary>
    private void ApplyPendingWorkingDirectory()
    {
        if (_pendingWorkingDirectory == null || IsDisposed) return;
        _settings.WorkingDirectory = _pendingWorkingDirectory;
        _pendingWorkingDirectory = null;
        _settings.Save();
        ReloadToolPermissions();
        _ = RebuildFolderIndexAsync(notify: true);
    }

    // the most recent background scan; the chat loop awaits it before building
    // the system prompt, so the model never sees a stale index
    private Task _folderIndexTask = Task.CompletedTask;
    private CancellationTokenSource? _indexCts;

    /// <summary>
    /// Scan the working folder on a background thread and store the result for
    /// the system prompt. A newer scan cancels an older one. Never throws.
    /// </summary>
    private Task RebuildFolderIndexAsync(bool notify)
    {
        _indexCts?.Cancel();
        var cts = new CancellationTokenSource();
        _indexCts = cts;
        var root = _settings.WorkingDirectory;

        async Task RunAsync()
        {
            FolderIndex index;
            try { index = await FolderIndex.BuildAsync(root, cts.Token); }
            catch (OperationCanceledException) { return; }
            if (cts.IsCancellationRequested || IsDisposed) return;   // superseded / closing

            _folderIndex = index;
            if (notify)
            {
                _chat.AddSystemMessage(index.Entries.Count > 0
                    ? $"Working folder indexed: {index.Entries.Count} file(s){(index.Truncated ? " (truncated)" : "")} in {root}"
                    : $"Working folder {root} is empty or does not exist.");
            }
        }

        _folderIndexTask = RunAsync();
        return _folderIndexTask;
    }

    // ---------- tool permission helpers ----------

    /// <summary>Human-readable form of the tool permissions for the system prompt.</summary>
    private string ToolPermissionDescription
    {
        get
        {
            // a file tool entry without a path covers the working folder only
            List<string> With(ToolPolicy policy) => ToolPermissions.KnownTools.Select(t => t.Name)
                .Where(n => _toolPermissions.GetPolicy(n) == policy)
                .Select(n => AccessRules.IsFileTool(n) && policy != ToolPolicy.Ask ? $"{n} (inside the working folder)" : n)
                .ToList();
            var allowed = With(ToolPolicy.Allow);
            var asked = With(ToolPolicy.Ask);
            var denied = With(ToolPolicy.Deny);
            var sb = new System.Text.StringBuilder();
            if (allowed.Count > 0)
                sb.Append($"These tools run without confirmation: {string.Join(", ", allowed)}. ");
            if (denied.Count > 0)
                sb.Append($"These tools are DISABLED by the user and will always be refused, so do not call them: {string.Join(", ", denied)}. If you need one, tell the user to allow it in Settings (⚙). ");
            if (asked.Count > 0)
                sb.Append($"Every call to {string.Join(", ", asked)} is shown to the user for confirmation. ");

            // path / domain rules of the file and web tools ("read_file:C:\x", "fetch_web_page:example.com")
            static bool IsArgRule(string k)
            {
                var (t, arg) = AccessRules.Split(k);
                return arg != null && (AccessRules.IsFileTool(t) || t == AccessRules.WebTool);
            }
            var allowedArgs = _toolPermissions.AlwaysAllow.Where(IsArgRule).ToList();
            var deniedArgs = _toolPermissions.AlwaysDeny.Where(IsArgRule).ToList();
            if (allowedArgs.Count > 0)
                sb.Append($"These tool:path / tool:domain rules run without confirmation (a path covers everything below it, a domain its subdomains; for paths the most specific rule decides): {string.Join("; ", allowedArgs)}. ");
            if (deniedArgs.Count > 0)
                sb.Append($"These tool:path / tool:domain rules are always refused, so do not access them: {string.Join("; ", deniedArgs)}. ");

            // run_command rules are command prefixes ("run_command:git log")
            var allowedCommands = _toolPermissions.AlwaysAllow.Where(k => CommandRunner.RuleWords(k) != null)
                .Select(CommandRunner.RuleText).ToList();
            var deniedCommands = _toolPermissions.AlwaysDeny.Where(k => CommandRunner.RuleWords(k) != null)
                .Select(CommandRunner.RuleText).ToList();
            if (allowedCommands.Count > 0)
                sb.Append($"run_command runs commands starting with these words without confirmation, as long as the command is a single program with no &, |, redirection or %variables%: {string.Join("; ", allowedCommands)}. ");
            if (deniedCommands.Count > 0)
                sb.Append($"run_command always refuses commands starting with these words, so do not run them: {string.Join("; ", deniedCommands)}. ");
            sb.Append("If the user rejects a tool call, do not retry it; ask how to proceed instead.");
            return sb.ToString();
        }
    }

    /// <summary>
    /// System prompt sent with every request: tells the model about its tools,
    /// the working folder, its current contents, and the active access policies.
    /// </summary>
    private string BuildSystemPrompt()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("You are a helpful assistant embedded in a Windows desktop chat application.");
        sb.AppendLine();
        sb.AppendLine($"The user's working folder is: {_settings.WorkingDirectory}");
        sb.AppendLine("You have these tools: list_directory (explore a folder), read_file (read an existing text file), write_file (create or overwrite a file), fetch_web_page (fetch the text content of a web page URL), and run_command (run a cmd.exe command line in the working folder).");
        sb.AppendLine("Relative paths passed to the file tools are resolved inside the working folder. list_directory and read_file cannot access anything outside it; write_file may target another location, but the user must always confirm such writes.");
        sb.AppendLine("When using run_command: send ONE simple command per call. To run in a subfolder, pass working_directory instead of \"cd folder && ...\". Do not add 2>&1 (stdout and stderr are already returned together). Avoid &, &&, |, ||, other redirections and %variables% unless really needed: such commands always need the user's confirmation, while a simple command of a program the user has always allowed runs without asking.");
        sb.AppendLine(ToolPermissionDescription);
        sb.AppendLine("Prefer the index below over list_directory when you only need to know which files exist.");
        sb.AppendLine();
        sb.AppendLine($"Folder contents (indexed {_folderIndex.BuiltAt:yyyy-MM-dd HH:mm}):");
        sb.AppendLine(_folderIndex.ToPromptText());
        return sb.ToString();
    }

    private async Task SendMessageAsync()
    {
        if (_busy) return;

        var text = _inputBox.Text.Trim();
        var attachments = _attachments.ToList();

        if (text.Length == 0 && attachments.Count == 0) return;

        var model = _models.SelectedText;
        if (model.Length == 0)
        {
            _chat.AddSystemMessage("Select a model first (use ⟳ to refresh the list).");
            return;
        }

        var url = NormalizeBaseUrl(_urlBox.Text);
        _inputBox.Clear();
        ClearAttachments();

        // Mark busy BEFORE awaiting attachment reads, so a second Enter/click
        // can't start a parallel chat loop. RunChatLoopAsync clears it.
        _busy = true;
        SetBusyUi(true);
        try
        {
            await SendPreparedMessageAsync(url, model, text, attachments);
        }
        catch (Exception ex)
        {
            // callers are fire-and-forget / async void: never let this escape
            if (!IsDisposed) _chat.AddSystemMessage("Error: " + ex.Message);
        }
        finally
        {
            // normally already cleared by RunChatLoopAsync; this covers failures before it
            if (_busy && _cts == null)
            {
                _busy = false;
                if (!IsDisposed) SetBusyUi(false);
                ApplyPendingWorkingDirectory();
            }
        }
    }

    private async Task SendPreparedMessageAsync(string url, string model, string text, List<Attachment> attachments)
    {
        // ---- build the user message (images -> data URIs, text files -> inlined) ----
        var images = new List<(ContentPartKind, string)>();
        var fileNotes = new List<string>();
        int attachedCount = 0;
        foreach (var att in attachments)
        {
            try
            {
                var size = new FileInfo(att.FilePath).Length;
                if (att.IsImage)
                {
                    if (size > MaxImageAttachmentBytes)
                    {
                        _chat.AddSystemMessage($"Could not attach {att.Name}: image is too large ({size / (1024 * 1024)} MB, limit {MaxImageAttachmentBytes / (1024 * 1024)} MB).");
                        continue;
                    }
                    var b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(att.FilePath));
                    var mime = GuessImageMime(att.FilePath);
                    images.Add((ContentPartKind.Image, $"data:{mime};base64,{b64}"));
                }
                else
                {
                    if (size > MaxTextAttachmentBytes)
                    {
                        _chat.AddSystemMessage($"Could not attach {att.Name}: file is too large ({size / 1024} KB, limit {MaxTextAttachmentBytes / 1024} KB for text files).");
                        continue;
                    }
                    var bytes = await File.ReadAllBytesAsync(att.FilePath);
                    if (LooksBinary(bytes))
                    {
                        _chat.AddSystemMessage($"Could not attach {att.Name}: it is not a text file (only text files and images can be attached).");
                        continue;
                    }
                    var content = DecodeText(bytes);
                    fileNotes.Add($"\n\n[Attached file: {att.Name}]\n```\n{content}\n```");
                }
                attachedCount++;
            }
            catch (Exception ex)
            {
                _chat.AddSystemMessage($"Could not attach {att.Name}: {ex.Message}");
            }
        }

        if (text.Length == 0 && attachedCount == 0)
            return;   // nothing left to send (all attachments were refused)

        // text typed by the user + inlined text files
        var fullText = text + string.Concat(fileNotes);

        ChatMessage userMsg;
        if (images.Count > 0)
        {
            var parts = new List<(ContentPartKind, string)>();
            if (fullText.Length > 0) parts.Add((ContentPartKind.Text, fullText));
            parts.AddRange(images);
            userMsg = ChatMessage.UserMulti(parts);
        }
        else
        {
            userMsg = ChatMessage.User(fullText);
        }

        _history.Add(userMsg);
        _chat.AddUserMessage(text.Length > 0
            ? text + (attachedCount > 0 ? $"\n\n📎 {attachedCount} file(s) attached" : "")
            : $"📎 {attachedCount} file(s) attached");

        await RunChatLoopAsync(url, model);
    }

    /// <summary>Cancel the running request / tool loop (Stop button).</summary>
    private void StopGeneration()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>Switch the Send button between "Send" and "Stop".</summary>
    private void SetBusyUi(bool busy)
    {
        _sendBtn.Text = busy ? "Stop" : "Send";
        _sendBtn.BaseColor = busy ? Theme.Danger : Theme.Accent;
        _sendBtn.Invalidate();
    }

    private const int MaxToolRounds = 10;

    private async Task RunChatLoopAsync(string url, string model)
    {
        _busy = true;
        SetBusyUi(true);
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        // History length before the current tool round. If the round fails or
        // is stopped half-way, the history is rolled back to this point: an
        // assistant "tool_calls" message without a matching "tool" result for
        // every call makes OpenAI-compatible servers reject every later request.
        int roundStart = -1;

        try
        {
            // tool-calling loop: the model may request list_directory, read_file,
            // write_file or fetch_web_page; we answer with tool results.
            bool finished = false;
            for (int round = 0; round < MaxToolRounds; round++)
            {
                // typing indicator stays visible until the first token arrives
                // (removed by ChatPanel when streamed text is flushed)
                _chat.ShowTyping();
                await _folderIndexTask;   // background scan in progress -> use its result
                _monitor.BeginGeneration();
                var reply = await _client.SendChatAsync(url, model, _history,
                    delta =>
                    {
                        _chat.AppendToLast(delta);
                        _monitor.OnStreamDelta();
                    }, ct,
                    systemPrompt: BuildSystemPrompt());
                _monitor.EndGeneration(reply.Usage);
                _chat.StopTyping();

                if (!reply.HasToolCalls)
                {
                    _history.Add(ChatMessage.Assistant(reply.Text));
                    if (string.IsNullOrWhiteSpace(reply.Text))
                        _chat.AddSystemMessage("The model returned an empty reply.");
                    finished = true;
                    break;
                }

                roundStart = _history.Count;
                _history.Add(ChatMessage.AssistantToolCalls(reply.ToolCalls, reply.Text));

                bool folderChanged = false;
                foreach (var call in reply.ToolCalls)
                {
                    var result = await HandleToolCallAsync(call, ct);
                    if ((call.Name == "write_file" && result.StartsWith("File created"))
                        || (call.Name == CommandRunner.ToolName && result.StartsWith(CommandRanPrefix)))
                        folderChanged = true;   // a command may have created or deleted files
                    _history.Add(ChatMessage.ToolResult(call.Id, result));
                }
                roundStart = -1;   // round complete: history is consistent again

                if (folderChanged)
                    await RebuildFolderIndexAsync(notify: false);
                // next round lets the model see the tool results
            }

            if (!finished)
                _chat.AddSystemMessage($"Stopped after {MaxToolRounds} tool rounds without a final answer. Send a message to let the model continue.");
        }
        catch (OperationCanceledException)
        {
            RollBackIncompleteRound(roundStart);
            _chat.AddSystemMessage("Generation stopped.");
        }
        catch (Exception ex)
        {
            RollBackIncompleteRound(roundStart);
            _chat.AddSystemMessage("Error: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
            _busy = false;
            if (!IsDisposed)
            {
                _monitor.EndGeneration(null);   // no-op unless a request was cut off
                _chat.StopTyping();
                SetBusyUi(false);
                _inputBox.Focus();
            }
            ApplyPendingWorkingDirectory();
        }
    }

    /// <summary>Drop a half-finished tool round (assistant tool_calls + partial results).</summary>
    private void RollBackIncompleteRound(int roundStart)
    {
        if (roundStart >= 0 && roundStart <= _history.Count)
            _history.RemoveRange(roundStart, _history.Count - roundStart);
    }

    // ---------- file tools ----------

    /// <summary>
    /// Resolve a model-supplied path against the working folder and make sure
    /// the result stays inside it (blocks ".." and other escapes).
    /// </summary>
    private string? ResolveWithinWorkingFolder(string path)
    {
        try
        {
            if (!Path.IsPathRooted(path))
                path = Path.Combine(_settings.WorkingDirectory, path);

            var root = Path.GetFullPath(_settings.WorkingDirectory);
            var full = Path.GetFullPath(path);

            bool inside = full.Equals(root, PathComparison)
                          || full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                                 + Path.DirectorySeparatorChar, PathComparison);
            return inside ? full : null;
        }
        catch
        {
            return null;   // invalid characters, too long, etc.
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Tool-result text used when the user rejects a tool call.</summary>
    private const string RejectedResult =
        "The user rejected this operation. Do not retry; ask how you should proceed instead.";

    /// <summary>Tool-result text used when the user has set a tool to always deny.</summary>
    private static string DeniedResult(string tool) =>
        $"Access denied: the user has disabled the '{tool}' tool. Do not retry it; tell the user to allow it in Settings (⚙) if they want you to use it.";

    private async Task<string> HandleToolCallAsync(ToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // always-denied tools are refused before anything else (no dialog,
        // no argument parsing, no file system access). Not the file tools:
        // for them a bare entry means "the working folder" only, which
        // CheckAccess decides per path.
        if (!AccessRules.IsFileTool(call.Name) && _toolPermissions.GetPolicy(call.Name) == ToolPolicy.Deny)
        {
            _chat.AddSystemMessage($"⛔ Refused '{call.Name}' (always denied).");
            return DeniedResult(call.Name);
        }
        try
        {
            return call.Name switch
            {
                "list_directory" => await HandleListDirectoryAsync(call, ct),
                "read_file" => await HandleReadFileAsync(call, ct),
                "write_file" => await HandleWriteFileAsync(call, ct),
                "fetch_web_page" => await HandleFetchWebPageAsync(call, ct),
                CommandRunner.ToolName => await HandleRunCommandAsync(call, ct),
                _ => $"Error: unsupported tool '{call.Name}'."
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // user pressed Stop -> the chat loop handles it
        }
        catch (Exception ex)
        {
            // An unexpected failure in one tool must not abort the whole loop:
            // report it to the model as the tool result instead.
            return $"Error: the tool '{call.Name}' failed: {ex.Message}";
        }
    }

    // ---------- list_directory ----------

    /// <summary>
    /// Async entry point kept so the tool dispatcher can await it uniformly.
    /// The work itself is synchronous (fast directory enumeration + a modal
    /// confirmation dialog that must run on the UI thread), so we execute it
    /// inline and return a completed task instead of using `async` without
    /// `await` (which triggers CS1998).
    /// </summary>
    private Task<string> HandleListDirectoryAsync(ToolCall call, CancellationToken ct)
        => Task.FromResult(HandleListDirectory(call));

    private string HandleListDirectory(ToolCall call)
    {
        string rawPath;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(call.Arguments);
            rawPath = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
        }
        catch
        {
            return "Error: the model sent malformed tool arguments (expected JSON with 'path').";
        }

        var resolved = ResolveWithinWorkingFolder(rawPath);
        if (resolved == null)
            return "Error: the requested path is outside the working folder and cannot be accessed.";

        if (CheckAccess(call.Name, resolved, "Confirm file access",
                $"The model wants to list the folder:\n{resolved}",
                PathScopes(call.Name, resolved, isFolder: true), "the folder") is { } refusal)
        {
            return refusal;
        }

        if (!Directory.Exists(resolved))
            return $"Error: folder not found: {resolved}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Contents of {resolved}:");
        try
        {
            foreach (var d in Directory.GetDirectories(resolved).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"[dir]  {Path.GetFileName(d)}/");
            foreach (var f in Directory.GetFiles(resolved).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(f);
                sb.AppendLine($"[file] {info.Name}  ({info.Length} bytes, modified {info.LastWriteTime:yyyy-MM-dd HH:mm})");
            }
        }
        catch (Exception ex)
        {
            return $"Error listing directory: {ex.Message}";
        }
        return sb.ToString();
    }

    // ---------- read_file ----------

    private async Task<string> HandleReadFileAsync(ToolCall call, CancellationToken ct)
    {
        string rawPath;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(call.Arguments);
            rawPath = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
        }
        catch
        {
            return "Error: the model sent malformed tool arguments (expected JSON with 'path').";
        }

        if (rawPath.Length == 0) return "Error: no file path was provided.";

        var resolved = ResolveWithinWorkingFolder(rawPath);
        if (resolved == null)
            return "Error: the requested path is outside the working folder and cannot be accessed.";

        if (!File.Exists(resolved))
            return $"Error: file not found: {resolved}";

        if (CheckAccess(call.Name, resolved, "Confirm file access",
                $"The model wants to read the file:\n{resolved}",
                PathScopes(call.Name, resolved, isFolder: false), "the file") is { } refusal)
        {
            return refusal;
        }

        try
        {
            var info = new FileInfo(resolved);
            if (info.Length > MaxReadFileBytes)
                return $"Error: file is too large to read ({info.Length} bytes, limit {MaxReadFileBytes}). Use list_directory to check its properties.";

            var bytes = await File.ReadAllBytesAsync(resolved, ct);
            if (LooksBinary(bytes))
                return "Error: the file appears to be binary and cannot be read as text.";

            var text = DecodeText(bytes);
            _chat.AddSystemMessage($"📖 Read file: {resolved}");

            if (text.Length > MaxReadFileChars)
                text = text[..MaxReadFileChars]
                     + $"\n... [truncated: file has more content, only the first {MaxReadFileChars} characters shown]";

            return $"Contents of {resolved}:\n\n{text}";
        }
        catch (Exception ex)
        {
            _chat.AddSystemMessage($"❌ Failed to read {resolved}: {ex.Message}");
            return $"Error reading file: {ex.Message}";
        }
    }

    private static bool LooksBinary(byte[] bytes)
    {
        // UTF-16/32 text contains NUL bytes but starts with a byte-order mark
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return false;
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return false;

        int check = Math.Min(bytes.Length, 8000);
        for (int i = 0; i < check; i++)
        {
            if (bytes[i] == 0) return true;   // NUL byte -> not text
        }
        return false;
    }

    /// <summary>Decode file bytes as text: honors a BOM (UTF-8/16/32), otherwise UTF-8.</summary>
    private static string DecodeText(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    // ---------- write_file ----------

    private async Task<string> HandleWriteFileAsync(ToolCall call, CancellationToken ct)
    {
        string path;
        string content;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(call.Arguments);
            var root = doc.RootElement;
            path = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            content = root.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        }
        catch
        {
            return "Error: the model sent malformed tool arguments (expected JSON with 'path' and 'content').";
        }

        if (path.Length == 0) return "Error: no file path was provided.";

        bool outsideWorkingFolder;
        try
        {
            // relative paths resolve inside the configured working directory
            if (!Path.IsPathRooted(path))
                path = Path.Combine(_settings.WorkingDirectory, path);

            path = Path.GetFullPath(path);
            outsideWorkingFolder = ResolveWithinWorkingFolder(path) == null;
        }
        catch (Exception ex)
        {
            return $"Error: invalid file path '{path}': {ex.Message}";
        }

        // Writing into a .openaichat config folder (the working folder's or the
        // global one) always asks: a permissions file written there could
        // grant the model permissions (project files are also hash-checked
        // on load, see ProjectTrust).
        bool configFolder = IsInConfigFolder(path);

        // Inside the working folder the rules decide. Outside it a bare
        // "write_file" allow does NOT count (only an explicit path rule does):
        // auto-approving writes anywhere on disk would let the model drop files
        // into e.g. the Startup folder without the user ever seeing it.
        if (CheckAccess(call.Name, path, "Confirm file creation",
                configFolder
                    ? $"⚠ The model wants to write into the app's settings folder:\n{path}"
                    : outsideWorkingFolder
                        ? $"⚠ The model wants to create a file OUTSIDE the working folder:\n{path}"
                        : $"The model wants to create:\n{path}",
                PathScopes(call.Name, path, isFolder: false), "the file",
                preview: content,
                outsideWorkingFolder: outsideWorkingFolder,
                alwaysAsk: configFolder,
                rejected: "The user rejected this file creation. Do not retry; ask how you should proceed instead.") is { } refusal)
        {
            return refusal;
        }

        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, ct);
            _chat.AddSystemMessage($"✅ Created file: {path}");

            // the working-folder index is rebuilt once by the chat loop after
            // this tool round (not here, so the folder isn't scanned twice)
            return $"File created successfully at {path}.";
        }
        catch (Exception ex)
        {
            _chat.AddSystemMessage($"❌ Failed to create {path}: {ex.Message}");
            return $"Error writing file: {ex.Message}";
        }
    }

    /// <summary>
    /// Permission check for the file and web tools with their path / domain
    /// rules (see <see cref="AccessRules"/>). Returns null when the call may
    /// run, otherwise the tool result to send back (denied / rejected).
    ///  * a matching deny rule refuses without asking (deny wins);
    ///  * a matching allow rule runs without asking, except with
    ///    <paramref name="outsideWorkingFolder"/>, where only an explicit path
    ///    rule counts (the bare "write_file" never approves writes elsewhere);
    ///  * otherwise the dialog asks, with "applies to" choices
    ///    <paramref name="scopes"/> (whole tool, folder, file / domain, host).
    /// </summary>
    private string? CheckAccess(string tool, string target, string title, string message,
        IReadOnlyList<(string Key, string Label)> scopes, string what,
        string? preview = null, bool outsideWorkingFolder = false, bool alwaysAsk = false,
        string rejected = RejectedResult)
    {
        var policy = _toolPermissions.Evaluate(tool, target, out bool specificAllow, out var rule,
            _settings.WorkingDirectory);
        if (policy == ToolPolicy.Deny)
        {
            _chat.AddSystemMessage($"⛔ Refused {tool} for {target} (always denied by '{rule}').");
            return $"Access denied: the user does not allow {tool} for {what} '{target}'. Do not retry it or work around it; tell the user to change this in Settings (⚙) if they want you to access it.";
        }
        if (policy == ToolPolicy.Allow && !alwaysAsk && (!outsideWorkingFolder || specificAllow))
            return null;

        return ApproveToolCall(tool, title, message,
                   preview: preview,
                   warning: outsideWorkingFolder || alwaysAsk,
                   alwaysAsk: outsideWorkingFolder || alwaysAsk,
                   scopes: scopes)
            ? null : rejected;
    }

    /// <summary>True when <paramref name="path"/> is inside the global or the working folder's .openaichat folder.</summary>
    private bool IsInConfigFolder(string path)
    {
        var project = AppPaths.ProjectToolPermissionsFile(_settings.WorkingDirectory);
        var projectDir = project != null ? Path.GetDirectoryName(project) : null;
        return AccessRules.PathMatches(AppPaths.ConfigDir, path)
               || (projectDir != null && AccessRules.PathMatches(projectDir, path));
    }

    /// <summary>
    /// Scopes for a file tool: the working folder (the bare tool entry, only
    /// offered when the path is inside it), the folder (and below), and the
    /// file itself.
    /// </summary>
    private List<(string Key, string Label)> PathScopes(string tool, string path, bool isFolder)
    {
        var scopes = new List<(string, string)>();
        var workDir = AccessRules.NormalizePath(_settings.WorkingDirectory);
        if (workDir != null && AccessRules.PathMatches(workDir, path))
            scopes.Add((tool, $"the working folder {workDir} (and below)"));
        var folder = isFolder ? path : Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder) && (workDir == null || !AppPaths.SamePath(folder, workDir)))   // no duplicate of the first
            scopes.Add((AccessRules.Key(tool, folder), $"folder {folder} (and below)"));
        if (!isFolder)
            scopes.Add((AccessRules.Key(tool, path), $"file {path}"));
        return scopes;
    }

    /// <summary>Scopes for fetch_web_page: any site, the domain with subdomains, the exact host.</summary>
    private static List<(string Key, string Label)> DomainScopes(string host)
    {
        var tool = AccessRules.WebTool;
        var scopes = new List<(string, string)> { (tool, $"{tool}: any site") };
        var domain = AccessRules.WithoutWww(host);
        scopes.Add((AccessRules.Key(tool, domain), $"{domain} (and subdomains)"));
        if (domain != host)
            scopes.Add((AccessRules.Key(tool, host), $"{host} (and subdomains)"));
        return scopes;
    }

    /// <summary>
    /// Permission gate for every tool call. Runs without asking when the tool
    /// is always allowed (and <paramref name="alwaysAsk"/> is false);
    /// otherwise shows the confirmation dialog. "Always allow" / "Always deny"
    /// there store the tool in tool-permissions.json. (Always-denied tools
    /// never get here: HandleToolCallAsync refuses them first.)
    /// With <paramref name="scopes"/> the caller has already checked the
    /// stored rules; the dialog lets the user pick which scope (rule key:
    /// the whole tool, a folder, a domain, a command prefix …) Always allow /
    /// Always deny store.
    /// </summary>
    private bool ApproveToolCall(string tool, string title, string message,
        string? preview = null, bool warning = false, bool alwaysAsk = false,
        IReadOnlyList<(string Key, string Label)>? scopes = null, int defaultScope = 0,
        string? scopeCaption = null)
    {
        if (scopes == null && !alwaysAsk && _toolPermissions.GetPolicy(tool) == ToolPolicy.Allow)
            return true;

        var (answer, scope) = ConfirmToolCall(tool, title, message, preview, warning,
            offerAlwaysAllow: !alwaysAsk, scopes, defaultScope, scopeCaption);
        var key = scope ?? tool;
        var shown = CommandRunner.RuleWords(key) != null ? CommandRunner.RuleText(key) : key;
        if (answer == ToolApproval.AlwaysAllow)
        {
            _toolPermissions.SetPolicy(key, ToolPolicy.Allow);
            _toolPermissions.Save();
            _chat.AddSystemMessage($"🔓 '{shown}' will now run without asking (change this in Settings ⚙).");
        }
        else if (answer == ToolApproval.AlwaysDeny)
        {
            _toolPermissions.SetPolicy(key, ToolPolicy.Deny);
            _toolPermissions.Save();
            _chat.AddSystemMessage($"⛔ '{shown}' will now always be refused (change this in Settings ⚙).");
        }
        return answer is ToolApproval.AllowOnce or ToolApproval.AlwaysAllow;
    }

    /// <summary>
    /// Confirmation dialog for a tool call: Allow once / Always allow /
    /// Always deny / Reject, with an optional read-only content preview
    /// (write_file, run_command) and an optional "Applies to" selector that
    /// picks the rule Always allow / Always deny store (run_command).
    /// NOTE: deliberately synchronous — ShowDialog is modal and must run on
    /// the UI thread, which the (UI-thread-bound) tool loop guarantees.
    /// </summary>
    private (ToolApproval Answer, string? Scope) ConfirmToolCall(string tool, string title, string message,
        string? preview, bool warning, bool offerAlwaysAllow,
        IReadOnlyList<(string Key, string Label)>? scopes = null, int defaultScope = 0,
        string? scopeCaption = null)
    {
        bool hasPreview = preview != null;
        using var dlg = new Form
        {
            Text = title,
            Size = hasPreview ? new Size(640, 520) : new Size(540, 230),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            MaximizeBox = false,
            MinimizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog
        };

        var lbl = new Label
        {
            Text = $"{message}\n\nTool: {tool}",
            Dock = DockStyle.Top,
            Height = Math.Min(24 + 18 * (message.Split('\n').Length + 2), 170),
            ForeColor = warning ? Theme.Warning : Theme.Text,
            Padding = new Padding(10),
            TextAlign = ContentAlignment.TopLeft,
            AutoEllipsis = true
        };

        var btnPanel = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(8, 7, 8, 7) };

        RoundedButton MakeButton(string text, Color color, int width) => new()
        {
            Text = text,
            Width = width,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = color
        };

        var rejectBtn = MakeButton("Reject", Theme.Danger, 90);
        var onceBtn = MakeButton("Allow once", Theme.AccentStatic, 100);
        var alwaysBtn = MakeButton("Always allow", ShapeUtils.Blend(Theme.AccentStatic, Theme.Bg, 0.35), 110);
        var denyBtn = MakeButton("Always deny", ShapeUtils.Blend(Theme.Danger, Theme.Bg, 0.35), 105);
        denyBtn.Dock = DockStyle.Left;   // kept apart from the allow buttons

        var result = ToolApproval.Reject;
        onceBtn.Click += (_, _) => { result = ToolApproval.AllowOnce; dlg.Close(); };
        alwaysBtn.Click += (_, _) => { result = ToolApproval.AlwaysAllow; dlg.Close(); };
        rejectBtn.Click += (_, _) => { result = ToolApproval.Reject; dlg.Close(); };
        denyBtn.Click += (_, _) => { result = ToolApproval.AlwaysDeny; dlg.Close(); };

        // DockStyle.Right: the first control added ends up rightmost
        btnPanel.Controls.Add(rejectBtn);
        btnPanel.Controls.Add(new Panel { Width = 6, Dock = DockStyle.Right });
        btnPanel.Controls.Add(onceBtn);
        if (offerAlwaysAllow)
        {
            btnPanel.Controls.Add(new Panel { Width = 6, Dock = DockStyle.Right });
            btnPanel.Controls.Add(alwaysBtn);
        }
        btnPanel.Controls.Add(denyBtn);   // offered even for writes outside the working folder

        if (hasPreview)
        {
            dlg.Controls.Add(new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Text = preview,
                Font = new Font("Consolas", 9.5F),
                BackColor = Theme.PanelLight,
                ForeColor = Theme.Text
            });
        }
        // "Applies to": which rule Always allow / Always deny store
        ThemedComboBox? scopeBox = null;
        if (scopes is { Count: > 0 })
        {
            var scopePanel = new Panel { Dock = DockStyle.Bottom, Height = 42, Padding = new Padding(10, 6, 8, 4) };
            scopeBox = new ThemedComboBox { Dock = DockStyle.Fill, Font = Theme.UiFont };
            scopeBox.SetItems(scopes.Select(sc => sc.Label));
            scopeBox.SelectIndex(Math.Clamp(defaultScope, 0, scopes.Count - 1));
            var scopeLabel = new Label
            {
                Text = scopeCaption ?? "Always allow / deny applies to:",
                AutoSize = false,
                Dock = DockStyle.Left,
                // as wide as the caption, so long paths keep room in the list
                Width = TextRenderer.MeasureText(scopeCaption ?? "Always allow / deny applies to:", Theme.UiFont).Width + 8,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Theme.TextMuted
            };
            scopePanel.Controls.Add(scopeBox);
            scopePanel.Controls.Add(scopeLabel);
            dlg.Controls.Add(scopePanel);
        }
        dlg.Controls.Add(btnPanel);
        dlg.Controls.Add(lbl);

        dlg.AcceptButton = onceBtn;
        dlg.CancelButton = rejectBtn;
        dlg.Shown += (_, _) => onceBtn.Focus();
        Theme.ApplyTitleBarMode(dlg);

        dlg.ShowDialog(this);
        string? scope = scopeBox != null && scopes != null && scopeBox.SelectedIndex >= 0
            ? scopes[scopeBox.SelectedIndex].Key : null;
        return (result, scope);
    }

    // ---------- run_command ----------

    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan MaxCommandTimeout = TimeSpan.FromSeconds(600);
    private const int MaxCommandOutputChars = 100_000;   // sent back to the model
    private const string CommandRanPrefix = "Command ran.";

    /// <summary>
    /// run_command: permissions are command-prefix rules, e.g.
    /// "run_command:git" (any git command) or "run_command:git log"
    /// (see <see cref="CommandRunner"/>).
    ///  * a deny rule matching any command in the line refuses the whole
    ///    line; deny always wins over allow ("git" allowed + "git rm" denied
    ///    = git log runs, git rm is refused);
    ///  * an allow rule runs the command without asking only when it is a
    ///    simple command (one program, no chaining/pipes/redirection/variables);
    ///  * everything else shows the confirmation dialog, where the user picks
    ///    what Always allow / Always deny cover (git, git log, whole command).
    /// "run_command" itself in the deny list disables the tool (checked in
    /// HandleToolCallAsync before we get here).
    /// </summary>
    private async Task<string> HandleRunCommandAsync(ToolCall call, CancellationToken ct)
    {
        string command, rawDir;
        int? timeoutSeconds = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(call.Arguments);
            var root = doc.RootElement;
            command = root.TryGetProperty("command", out var c) ? c.GetString() ?? "" : "";
            rawDir = root.TryGetProperty("working_directory", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.String
                ? d.GetString() ?? "" : "";
            if (root.TryGetProperty("timeout_seconds", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number
                && t.TryGetInt32(out var secs))
                timeoutSeconds = secs;
        }
        catch
        {
            return "Error: the model sent malformed tool arguments (expected JSON with 'command').";
        }

        command = command.Trim();
        if (command.Length == 0) return "Error: no command was provided.";

        var workDir = ResolveWithinWorkingFolder(rawDir);
        if (workDir == null)
            return "Error: working_directory is outside the working folder and cannot be used.";
        if (rawDir.Length == 0)
        {
            // the working folder itself may not exist yet (first use)
            try { Directory.CreateDirectory(workDir); } catch { /* reported below */ }
        }
        if (!Directory.Exists(workDir))
            return $"Error: folder not found: {workDir}";

        var timeout = timeoutSeconds is > 0
            ? TimeSpan.FromSeconds(Math.Min(timeoutSeconds.Value, MaxCommandTimeout.TotalSeconds))
            : DefaultCommandTimeout;

        var segments = CommandRunner.Segments(command);
        foreach (var segment in segments)
        {
            if (CommandRunner.FindRule(_toolPermissions.AlwaysDeny, segment) is { } denyRule)
            {
                var rule = CommandRunner.RuleText(denyRule);
                _chat.AddSystemMessage($"⛔ Refused command ('{rule}' is always denied): {command}");
                return $"Access denied: the user does not allow commands starting with '{rule}'. Do not retry it or work around it; tell the user to allow it in Settings (⚙) if they want you to run it.";
            }
        }

        bool simple = CommandRunner.IsSimple(command);
        bool autoApproved = simple && segments.Count == 1
                            && CommandRunner.FindRule(_toolPermissions.AlwaysAllow, segments[0]) != null;

        if (!autoApproved)
        {
            var message = $"The model wants to run this command in:\n{workDir}";
            if (!simple)
                message += "\n⚠ It chains, pipes or redirects commands, so it always asks.";

            var scopeKeys = CommandRunner.ScopeOptions(command, out int defaultScope);
            if (scopeKeys.Count == 0) scopeKeys.Add(CommandRunner.ToolName);   // no program found: whole tool

            if (!ApproveToolCall(CommandRunner.ToolName, "Confirm command", message,
                    preview: command,
                    warning: !simple,
                    alwaysAsk: !simple,
                    scopes: scopeKeys.Select(k => (k, CommandRunner.RuleText(k))).ToList(),
                    defaultScope: defaultScope,
                    scopeCaption: "Always allow / deny applies to commands starting with:"))
            {
                return RejectedResult;
            }
        }

        _chat.AddSystemMessage($"▶ Running: {command}");
        CommandRunner.Result run;
        try
        {
            run = await CommandRunner.RunAsync(command, workDir, timeout, MaxCommandOutputChars, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _chat.AddSystemMessage($"⏹ Command stopped: {command}");
            throw;
        }
        catch (Exception ex)
        {
            _chat.AddSystemMessage($"❌ Failed to start command: {ex.Message}");
            return $"Error: the command could not be started: {ex.Message}";
        }

        var status = run.TimedOut
            ? $"timed out after {timeout.TotalSeconds:0} s and was killed"
            : $"exit code {run.ExitCode?.ToString() ?? "unknown"}";
        _chat.AddSystemMessage($"{(run.TimedOut || run.ExitCode != 0 ? "⚠" : "✅")} Command finished ({status}): {command}");

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{CommandRanPrefix} {char.ToUpperInvariant(status[0])}{status[1..]}.");
        sb.AppendLine($"Working directory: {workDir}");
        sb.AppendLine("Output (stdout and stderr):");
        sb.AppendLine(run.Output.Length == 0 ? "(no output)" : run.Output.TrimEnd());
        if (run.Truncated)
            sb.AppendLine($"... [truncated: output exceeded {MaxCommandOutputChars} characters]");
        return sb.ToString();
    }

    // ---------- fetch_web_page ----------

    private async Task<string> HandleFetchWebPageAsync(ToolCall call, CancellationToken ct)
    {
        string url;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(call.Arguments);
            url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        }
        catch
        {
            return "Error: the model sent malformed tool arguments (expected JSON with 'url').";
        }

        if (!TryNormalizeFetchUrl(url, out var normalized))
            return "Error: the model sent an invalid URL. Only public http(s) URLs can be fetched.";

        var host = new Uri(normalized).IdnHost.ToLowerInvariant();
        // was the fetch approved only by a domain rule? then a redirect to a
        // host that rule does not cover is not covered by any approval
        bool approvedByDomainRule =
            _toolPermissions.Evaluate(call.Name, host, out bool specificAllow, out _) == ToolPolicy.Allow
            && specificAllow && !_toolPermissions.AlwaysAllow.Contains(call.Name);

        if (CheckAccess(call.Name, host, "Confirm web access",
                $"The model wants to fetch this web page:\n{normalized}",
                DomainScopes(host), "the site",
                rejected: "The user rejected this web request. Do not retry; ask how you should proceed instead.") is { } refusal)
        {
            return refusal;
        }

        try
        {
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(WebFetchTimeout);

            // _webHttp (not _http): separate client that refuses connections to
            // local/private addresses, also after DNS resolution. Redirects are
            // followed here, one hop at a time, so every host is checked
            // against the user's domain rules (deny wins on every hop).
            var current = new Uri(normalized);
            HttpResponseMessage resp;
            for (int hop = 0; ; hop++)
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, current))
                {
                    req.Headers.UserAgent.ParseAdd($"OpenAiChat/{AppInfo.Version} (+desktop chat app)");
                    resp = await _webHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, fetchCts.Token);
                }

                int code = (int)resp.StatusCode;
                var location = resp.Headers.Location;
                if (code is < 300 or > 399 || location == null)
                    break;   // final response
                resp.Dispose();

                if (hop >= MaxWebRedirects)
                    return $"Error: too many redirects (more than {MaxWebRedirects}).";

                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!TryNormalizeFetchUrl(next.ToString(), out var nextNormalized))
                    return $"Error: the page redirected to an address that cannot be fetched: {next}";
                next = new Uri(nextNormalized);

                var nextHost = next.IdnHost.ToLowerInvariant();
                if (nextHost != host)
                {
                    var policy = _toolPermissions.Evaluate(call.Name, nextHost, out bool nextSpecific, out var rule);
                    if (policy == ToolPolicy.Deny)
                    {
                        _chat.AddSystemMessage($"⛔ Refused redirect to {nextHost} (always denied by '{rule}').");
                        return $"Access denied: the page redirected to '{nextHost}', which the user does not allow. Do not retry it or work around it.";
                    }
                    if (approvedByDomainRule && policy != ToolPolicy.Allow)
                    {
                        // the domain rule that approved this fetch does not cover the new host
                        return $"The page redirected to {next}, which is outside the sites the user allowed without asking. Call fetch_web_page with that URL if you need it (the user will be asked).";
                    }
                }
                current = next;
            }
            using var respScope = resp;
            if (!resp.IsSuccessStatusCode)
                return $"Error: the server responded with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).";

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (mediaType.Length > 0 && !IsTextMediaType(mediaType))
                return $"Error: the URL returned '{mediaType}' content, which is not a text/HTML page.";

            // read at most MaxWebFetchBytes + 1 so we can detect oversize responses
            var buffer = new byte[MaxWebFetchBytes + 1];
            int total = 0;
            int read;
            await using var stream = await resp.Content.ReadAsStreamAsync(fetchCts.Token);
            while (total < buffer.Length
                   && (read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), fetchCts.Token)) > 0)
            {
                total += read;
            }

            if (total > MaxWebFetchBytes)
                return $"Error: the page is larger than the {MaxWebFetchBytes / (1024 * 1024)} MB limit and cannot be returned in full.";

            var encoding = GetEncodingOrUtf8(resp.Content.Headers.ContentType?.CharSet);
            var finalUrl = current.ToString();   // after redirects

            // HTML -> text can take a while on big pages: keep it off the UI thread
            var text = await Task.Run(() =>
            {
                var html = encoding.GetString(buffer, 0, total);
                return ExtractPageText(html, fetchCts.Token);
            }, fetchCts.Token);

            if (text.Length > MaxWebFetchChars)
                text = text[..MaxWebFetchChars]
                     + $"\n... [truncated: only the first {MaxWebFetchChars} characters shown]";

            _chat.AddSystemMessage($"🌐 Fetched web page: {finalUrl}");
            if (text.Length == 0)
                return $"Fetched {finalUrl}, but no readable text content could be extracted.";

            return $"Content of {finalUrl}:\n\n{text}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"Error: the request timed out after {WebFetchTimeout.TotalSeconds:0} seconds.";
        }
        catch (OperationCanceledException)
        {
            throw;   // user stopped generation -> let the chat loop handle it
        }
        catch (Exception ex)
        {
            var message = InnermostMessage(ex);
            _chat.AddSystemMessage($"❌ Failed to fetch {normalized}: {message}");
            return $"Error fetching web page: {message}";
        }
    }

    private static string InnermostMessage(Exception ex)
    {
        // HttpClient wraps connect failures (incl. our "blocked address" error)
        while (ex.InnerException != null) ex = ex.InnerException;
        return ex.Message;
    }

    private static bool IsTextMediaType(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
        || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)
        || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase);

    private static System.Text.Encoding GetEncodingOrUtf8(string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { return System.Text.Encoding.GetEncoding(charset.Trim('"', '\'', ' ')); }
            catch { /* unknown charset */ }
        }
        return System.Text.Encoding.UTF8;
    }

    /// <summary>
    /// HttpClient for fetch_web_page. Separate from the LLM client because:
    ///  * every connection checks the RESOLVED address and refuses loopback /
    ///    private / link-local targets (a public host name or a redirect can
    ///    otherwise point at 127.0.0.1 or the LAN, e.g. this app's own LLM server);
    ///  * no system proxy (the check must see the real destination);
    ///  * bounded redirects and connect timeout.
    /// </summary>
    private static HttpClient CreateWebFetchClient()
    {
        var handler = new System.Net.Http.SocketsHttpHandler
        {
            UseProxy = false,
            // redirects are followed by HandleFetchWebPageAsync, hop by hop,
            // so the user's domain rules are checked for every host
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (context, token) =>
            {
                var host = context.DnsEndPoint.Host;
                System.Net.IPAddress[] addresses =
                    System.Net.IPAddress.TryParse(host, out var literal)
                        ? new[] { literal }
                        : await System.Net.Dns.GetHostAddressesAsync(host, token);

                if (addresses.Length == 0 || addresses.Any(IsPrivateOrLocal))
                    throw new HttpRequestException(
                        $"Access to '{host}' is blocked: it resolves to a local or private network address.");

                var socket = new System.Net.Sockets.Socket(
                    System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }

    /// <summary>
    /// Validate and normalize a model-supplied URL: must be an absolute
    /// http(s) URL, and localhost / private network addresses are refused
    /// (prevents the model from using this tool to probe the user's local
    /// network or the app's own API server). Host names are checked again
    /// after DNS resolution by <see cref="CreateWebFetchClient"/>.
    /// </summary>
    private static bool TryNormalizeFetchUrl(string raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

        var host = uri.Host;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        // literal IP addresses: refuse loopback/private/link-local ranges
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IsPrivateOrLocal(ip))
            return false;

        normalized = uri.ToString();
        return true;
    }

    private static bool IsPrivateOrLocal(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip)) return true;

        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            // ::, link-local fe80::/10, site-local fec0::/10, unique-local fc00::/7, multicast
            if (ip.Equals(System.Net.IPAddress.IPv6Any) || ip.Equals(System.Net.IPAddress.IPv6None)) return true;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast) return true;
            var b6 = ip.GetAddressBytes();
            // IPv4-compatible / NAT64 well-known prefix 64:ff9b::/96 -> check the embedded IPv4
            if (b6[0] == 0x00 && b6[1] == 0x64 && b6[2] == 0xff && b6[3] == 0x9b)
                return IsPrivateOrLocal(new System.Net.IPAddress(b6[12..16]));
            return false;
        }

        var b = ip.GetAddressBytes();
        if (b.Length != 4) return true;   // unknown family -> refuse

        // 0/8, 10/8, 127/8, 169.254/16 (link-local), 172.16/12, 192.168/16,
        // 100.64/10 (CGNAT), 224/4 multicast and 240/4 reserved incl. broadcast
        if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 169 && b[1] == 254) return true;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;
        if (b[0] >= 224) return true;
        return false;
    }

    // tags whose content is not readable page text
    private static readonly string[] SkipContentTags = { "script", "style", "noscript", "template", "svg", "title" };

    // tags that end a line of text
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "p", "div", "li", "h1", "h2", "h3", "h4", "h5", "h6", "tr", "table",
        "section", "article", "header", "footer", "ul", "ol", "blockquote", "pre", "hr", "dt", "dd"
    };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex InlineWs = new(@"[ \t\r\f\v]+", RegexOptions.None, RegexTimeout);
    private static readonly Regex SpaceAroundNewline = new(@" ?\n ?", RegexOptions.None, RegexTimeout);
    private static readonly Regex ManyNewlines = new(@"\n{3,}", RegexOptions.None, RegexTimeout);

    /// <summary>
    /// Convert an HTML document to readable plain text: drop script/style and
    /// other non-content elements, unescape entities, collapse whitespace.
    /// Single linear pass (IndexOf-based) instead of backtracking regexes, so
    /// malformed pages (e.g. many unclosed &lt;script or &lt;!-- markers) cannot
    /// make it run for minutes.
    /// </summary>
    internal static string ExtractPageText(string html, CancellationToken ct = default)
    {
        var sb = new System.Text.StringBuilder(Math.Min(html.Length, 1 << 20));
        string title = "";
        int i = 0, n = html.Length, steps = 0;

        while (i < n)
        {
            if ((++steps & 0x3FF) == 0) ct.ThrowIfCancellationRequested();

            int lt = html.IndexOf('<', i);
            if (lt < 0) { sb.Append(html, i, n - i); break; }
            sb.Append(html, i, lt - i);

            // comment
            if (string.CompareOrdinal(html, lt, "<!--", 0, 4) == 0)
            {
                int end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                sb.Append(' ');
                continue;
            }

            int gt = html.IndexOf('>', lt + 1);
            if (gt < 0) break;   // unterminated tag: drop the rest

            int p = lt + 1;
            bool closing = p < gt && html[p] == '/';
            if (closing) p++;
            int nameStart = p;
            while (p < gt && char.IsLetterOrDigit(html[p])) p++;
            var name = html.Substring(nameStart, p - nameStart);
            i = gt + 1;

            var skip = !closing && html[gt - 1] != '/'
                ? Array.Find(SkipContentTags, t => t.Equals(name, StringComparison.OrdinalIgnoreCase))
                : null;
            if (skip != null)
            {
                int end = html.IndexOf("</" + skip, i, StringComparison.OrdinalIgnoreCase);
                if (skip == "title" && title.Length == 0)
                    title = html.Substring(i, (end < 0 ? n : end) - i);
                if (end < 0) { i = n; break; }
                int endGt = html.IndexOf('>', end);
                i = endGt < 0 ? n : endGt + 1;
                sb.Append(' ');
                continue;
            }

            sb.Append(BlockTags.Contains(name) ? '\n' : ' ');
        }

        var text = System.Net.WebUtility.HtmlDecode(sb.ToString());
        try
        {
            text = InlineWs.Replace(text, " ");               // collapse inline whitespace
            text = SpaceAroundNewline.Replace(text, "\n");
            text = ManyNewlines.Replace(text, "\n\n");
        }
        catch (RegexMatchTimeoutException) { /* keep the uncollapsed text */ }
        text = text.Trim();

        title = System.Net.WebUtility.HtmlDecode(title).Trim();
        return title.Length == 0 ? text : $"Title: {title}\n\n{text}";
    }

    // =========================================================
    //  Attachments (clipboard, drag&drop, dialog)
    // =========================================================

    private static readonly string[] ImageExtensions =
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };

    private static bool IsImageFile(string path) =>
        ImageExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    private static string GuessImageMime(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "image/png"
        };

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter)
        {
            // Shift+Enter (or Ctrl+Enter) inserts a newline; plain Enter sends.
            if (e.Shift || e.Control) return;

            e.SuppressKeyPress = true;
            _ = SendMessageAsync();
            return;
        }

        if (e.Control && e.KeyCode == Keys.V)
            TryPasteAttachment(e);
    }

    private void TryPasteAttachment(KeyEventArgs e)
    {
        try
        {
            // 1) image on the clipboard (screenshot, "copy image", …)
            if (Clipboard.ContainsImage())
            {
                using var img = Clipboard.GetImage();
                if (img != null)
                {
                    var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OpenAiChat");
                    Directory.CreateDirectory(tempDir);
                    var file = System.IO.Path.Combine(tempDir, $"paste_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                    img.Save(file, ImageFormat.Png);
                    AddAttachment(file, isImage: true);
                    e.SuppressKeyPress = true;
                    return;
                }
            }

            // 2) files copied in Explorer
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                bool any = false;
                foreach (var f in files)
                {
                    if (File.Exists(f))
                    {
                        AddAttachment(f, isImage: IsImageFile(f));
                        any = true;
                    }
                }
                if (any) e.SuppressKeyPress = true;
            }
        }
        catch
        {
            // clipboard busy / locked -> let the normal paste happen
        }
    }

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files) return;
        foreach (var f in files)
        {
            if (File.Exists(f))
                AddAttachment(f, isImage: IsImageFile(f));
        }
    }

    private void AttachViaDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Title = "Attach files (images or text)"
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            foreach (var f in dlg.FileNames)
                AddAttachment(f, isImage: IsImageFile(f));
        }
    }

    private void AddAttachment(string path, bool isImage)
    {
        if (_attachments.Any(a => a.FilePath == path)) return;
        var att = new Attachment(path, isImage);
        _attachments.Add(att);
        RenderAttachmentChip(att);
    }

    private void RenderAttachmentChip(Attachment att)
    {
        var chip = new Panel
        {
            Height = 28,
            Width = 30 + TextRenderer.MeasureText(att.Name, Font).Width,
            BackColor = Theme.PanelLight,
            Margin = new Padding(0, 2, 8, 0)
        };

        var lbl = new Label
        {
            Text = att.Name,
            AutoSize = false,
            Bounds = new Rectangle(8, 0, chip.Width - 34, chip.Height),
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Theme.Text,
            AutoEllipsis = true
        };

        var remove = new LinkLabel
        {
            Text = "✕",
            AutoSize = false,
            Bounds = new Rectangle(chip.Width - 24, 0, 20, chip.Height),
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand,
            LinkColor = Theme.TextMuted,
            ActiveLinkColor = Theme.Danger
        };
        remove.Click += (_, _) =>
        {
            _attachments.RemoveAll(a => a.FilePath == att.FilePath);
            _attachBar.Controls.Remove(chip);
            chip.Dispose();
            _attachBar.Visible = _attachBar.Controls.Count > 0;
            LayoutChildren();
        };

        chip.Controls.Add(lbl);
        chip.Controls.Add(remove);
        _attachBar.Controls.Add(chip);
        _attachBar.Visible = true;
        LayoutChildren();
    }

    private void ClearAttachments()
    {
        _attachments.Clear();
        foreach (Control c in _attachBar.Controls.Cast<Control>().ToList())
        {
            _attachBar.Controls.Remove(c);
            c.Dispose();
        }
        _attachBar.Visible = false;
    }

    // =========================================================
    //  Shutdown
    // =========================================================

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        _themeWatch?.Stop();

        _settings.BaseUrl = _urlBox.Text;
        _settings.Model = _models.SelectedText;
        // closed mid-reply after changing the folder in Settings: keep that choice
        if (_pendingWorkingDirectory != null)
            _settings.WorkingDirectory = _pendingWorkingDirectory;
        _settings.Save();

        _cts?.Cancel();
        _indexCts?.Cancel();
        _client.Dispose();   // also disposes _http
        _webHttp.Dispose();

        // clean up pasted temp images
        try
        {
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OpenAiChat");
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }
}

/// <summary>
/// Resizable settings dialog: working directory for agent-created files, the
/// always-allowed / always-denied tool lists (entries can be removed, which
/// puts the tool back to "ask"), and the UI theme. The lists take the extra
/// space when the dialog grows; positions are set in <see cref="LayoutControls"/>.
/// </summary>
public class SettingsDialog : Form
{
    private const int Margin_ = 12;   // outer margin and gap between columns
    private const int ButtonWidth = 88;

    private readonly AppSettings _settings;
    private readonly ToolPermissions _toolPermissions;
    private readonly List<string> _initialAllow;
    private readonly List<string> _initialDeny;

    private readonly Label _lblDir;
    private readonly TextBox _workDirBox;
    private readonly RoundedButton _browseBtn;
    private readonly Label _lblSource;
    private readonly ToolList _allow;
    private readonly ToolList _deny;
    private readonly Label _lblToolsHint;
    private readonly Label _lblTheme;
    private readonly Label _lblVersion;
    private readonly ComboBox _themeBox;
    private readonly RoundedButton _okBtn;
    private readonly RoundedButton _cancelBtn;

    /// <summary>One permission list: caption, themed list and its Add / Remove buttons.</summary>
    private sealed record ToolList(Label Caption, ThemedListBox Box, RoundedButton Add, RoundedButton Remove);

    public SettingsDialog(AppSettings settings, ToolPermissions toolPermissions)
    {
        _settings = settings;
        _toolPermissions = toolPermissions;

        SuspendLayout();
        Text = "Settings";
        FormBorderStyle = FormBorderStyle.Sizable;
        SizeGripStyle = SizeGripStyle.Show;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowIcon = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Bg;
        Font = Theme.UiFont;

        _lblDir = new Label
        {
            Text = "Working directory (files the model can read/write):",
            AutoSize = true,
            ForeColor = Theme.Text
        };

        _workDirBox = new TextBox
        {
            Text = _settings.WorkingDirectory,
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle
        };

        _browseBtn = new RoundedButton
        {
            Text = "Browse…",
            Size = new Size(90, 26),
            BaseColor = Theme.AccentStatic
        };
        _browseBtn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                SelectedPath = Directory.Exists(_workDirBox.Text) ? _workDirBox.Text : ""
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                _workDirBox.Text = dlg.SelectedPath;
        };

        // two lists, side by side: entries are added from the tool confirmation
        // dialog ("Always allow" / "Always deny") and can only be removed here
        // which file the lists come from and are saved to
        _lblSource = new Label
        {
            Text = _toolPermissions.IsProjectFile
                ? $"Tool permissions of the working folder: {_toolPermissions.FilePath}"
                : $"Tool permissions (global): {_toolPermissions.FilePath}",
            AutoSize = false,
            AutoEllipsis = true,
            ForeColor = _toolPermissions.IsProjectFile ? Theme.Warning : Theme.TextMuted,
            Font = new Font(Font.FontFamily, 8F)
        };

        _initialAllow = _toolPermissions.AlwaysAllow.ToList();
        _initialDeny = _toolPermissions.AlwaysDeny.ToList();
        _allow = MakeToolList("Always allowed (run without asking):", _initialAllow);
        _deny = MakeToolList("Always denied (refused without asking):", _initialDeny);
        _allow.Add.Click += (_, _) => AddEntry(_allow, _deny, isAllowList: true);
        _deny.Add.Click += (_, _) => AddEntry(_deny, _allow, isAllowList: false);
        WireEditing(_allow, _deny, isAllowList: true);
        WireEditing(_deny, _allow, isAllowList: false);

        _lblToolsHint = new Label
        {
            Text = "Double-click an entry to edit it. Removed tools go back to asking every time. Adding a\n" +
                   "tool already on the other list moves it. Writes outside the working folder always ask.",
            AutoSize = true,
            ForeColor = Theme.TextMuted,
            Font = new Font(Font.FontFamily, 8F)
        };

        _lblTheme = new Label
        {
            Text = "Theme:",
            AutoSize = true,
            ForeColor = Theme.Text
        };

        _themeBox = new ComboBox
        {
            Width = 140,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text,
            FlatStyle = FlatStyle.Flat
        };
        _themeBox.Items.AddRange(new object[] { "System", "Light", "Dark" });
        _themeBox.SelectedIndex = (int)_settings.Theme;

        _lblVersion = new Label
        {
            Text = $"{AppInfo.Name} {AppInfo.Version}",
            AutoSize = true,
            ForeColor = Theme.TextMuted,
            Font = new Font(Font.FontFamily, 8F)
        };

        _okBtn = new RoundedButton
        {
            Text = "OK",
            Size = new Size(ButtonWidth, 30),
            BaseColor = Theme.AccentStatic
        };
        _cancelBtn = new RoundedButton
        {
            Text = "Cancel",
            Size = new Size(ButtonWidth, 30),
            BaseColor = ShapeUtils.Blend(Theme.AccentStatic, Theme.Bg, 0.35)
        };

        _okBtn.Click += (_, _) =>
        {
            _settings.WorkingDirectory = _workDirBox.Text.Trim();
            // apply only what the user changed here: the dialog can be open
            // while a reply runs, and an "Always allow" / "Always deny" chosen
            // in a tool prompt meanwhile must not be overwritten by our snapshot
            ApplyChanges(_toolPermissions.AlwaysAllow, _initialAllow, _allow, _toolPermissions.AlwaysDeny);
            ApplyChanges(_toolPermissions.AlwaysDeny, _initialDeny, _deny, _toolPermissions.AlwaysAllow);
            _settings.Theme = (Theme.ThemeMode)_themeBox.SelectedIndex;
            DialogResult = DialogResult.OK;
            Close();
        };
        _cancelBtn.Click += (_, _) => Close();

        Controls.AddRange(new Control[]
        {
            _lblDir, _workDirBox, _browseBtn, _lblSource,
            _allow.Caption, _allow.Box, _allow.Add, _allow.Remove,
            _deny.Caption, _deny.Box, _deny.Add, _deny.Remove,
            _lblToolsHint, _lblTheme, _themeBox, _lblVersion, _okBtn, _cancelBtn
        });
        AcceptButton = _okBtn;
        CancelButton = _cancelBtn;

        ClientSize = new Size(560, 476);
        ResumeLayout(false);
        // the hint label must fit, and each list must keep a few rows
        MinimumSize = SizeFromClientSize(new Size(
            Math.Max(460, _lblToolsHint.PreferredWidth + 2 * Margin_), 416));
        LayoutControls();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        LayoutControls();
    }

    /// <summary>
    /// Place everything for the current client size: the top row stretches
    /// horizontally, the two lists share the width and take all the extra
    /// height, the hint/theme/buttons stay anchored to the bottom.
    /// </summary>
    private void LayoutControls()
    {
        // OnLayout also runs from the base constructor, before the fields exist
        if (_okBtn == null) return;

        int w = ClientSize.Width, h = ClientSize.Height;
        const int m = Margin_;

        // top: working directory
        _lblDir.Location = new Point(m, 16);
        _browseBtn.Location = new Point(w - m - _browseBtn.Width, 36);
        _workDirBox.SetBounds(m, 38, Math.Max(60, _browseBtn.Left - 10 - m), _workDirBox.Height);

        // bottom-up: OK/Cancel, theme row, hint
        int buttonsY = h - m - _okBtn.Height;
        _cancelBtn.Location = new Point(w - m - _cancelBtn.Width, buttonsY);
        _okBtn.Location = new Point(_cancelBtn.Left - 8 - _okBtn.Width, buttonsY);

        // version in the bottom-left corner, level with OK / Cancel
        _lblVersion.Location = new Point(m, buttonsY + (_okBtn.Height - _lblVersion.Height) / 2);

        int themeY = buttonsY - 12 - _themeBox.Height;
        _lblTheme.Location = new Point(m, themeY + 3);
        _themeBox.Location = new Point(_lblTheme.Right + 6, themeY);

        int hintY = themeY - 12 - _lblToolsHint.Height;
        _lblToolsHint.Location = new Point(m, hintY);

        // middle: two equal columns, lists fill the remaining height
        int colW = (w - 3 * m) / 2;
        _lblSource.SetBounds(m, 72, w - 2 * m, 18);
        int captionY = 94;
        int listY = captionY + 22;
        int removeY = hintY - 10 - _allow.Remove.Height;
        int listH = Math.Max(40, removeY - 6 - listY);

        PlaceToolList(_allow, m, colW, captionY, listY, listH, removeY);
        PlaceToolList(_deny, 2 * m + colW, colW, captionY, listY, listH, removeY);
    }

    /// <summary>
    /// Apply the edits made in one list: entries shown at open but no longer
    /// listed are removed from <paramref name="target"/>; entries added here
    /// are added to it and taken out of <paramref name="other"/> (a tool is
    /// either always allowed or always denied, never both).
    /// </summary>
    private static void ApplyChanges(List<string> target, List<string> initial, ToolList list, List<string> other)
    {
        var now = list.Box.ListBox.Items.Cast<string>().ToHashSet(StringComparer.Ordinal);
        var removed = initial.Where(t => !now.Contains(t)).ToHashSet(StringComparer.Ordinal);
        target.RemoveAll(removed.Contains);

        foreach (var added in now.Where(t => !initial.Contains(t, StringComparer.Ordinal)))
        {
            other.RemoveAll(t => t == added);
            if (!target.Contains(added, StringComparer.Ordinal)) target.Add(added);
        }
    }

    /// <summary>
    /// "Add…": ask for an entry and put it in <paramref name="list"/>, taking
    /// it out of <paramref name="other"/> if it was there (so it moves).
    /// </summary>
    private void AddEntry(ToolList list, ToolList other, bool isAllowList)
    {
        using var dlg = new AddToolPermissionDialog(isAllowList, workingDirectory: _workDirBox.Text.Trim());
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Entry.Length == 0) return;
        InsertEntry(list, other, dlg.Entry);
    }

    /// <summary>Double-click or F2 on an entry opens it in the editor (Enter: see ProcessDialogKey).</summary>
    private void WireEditing(ToolList list, ToolList other, bool isAllowList)
    {
        var lb = list.Box.ListBox;
        lb.MouseDoubleClick += (_, e) =>
        {
            int index = lb.IndexFromPoint(e.Location);
            if (index >= 0) EditEntry(list, other, isAllowList, index);
        };
        lb.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F2 && lb.SelectedIndices.Count == 1)
            {
                EditEntry(list, other, isAllowList, lb.SelectedIndex);
                e.Handled = true;
            }
        };
    }

    /// <summary>
    /// Edit one entry: the edited value replaces it (kept sorted); if it now
    /// equals an entry of the other list, that one is removed (it moves).
    /// Like Add and Remove, this only changes the lists; OK applies them.
    /// </summary>
    private void EditEntry(ToolList list, ToolList other, bool isAllowList, int index)
    {
        var items = list.Box.ListBox.Items;
        var old = (string)items[index]!;
        using var dlg = new AddToolPermissionDialog(isAllowList, old, _workDirBox.Text.Trim());
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Entry.Length == 0 || dlg.Entry == old) return;

        items.RemoveAt(index);
        InsertEntry(list, other, dlg.Entry);
    }

    /// <summary>Put <paramref name="entry"/> in <paramref name="list"/> (sorted, no duplicates), out of <paramref name="other"/>, and select it.</summary>
    private static void InsertEntry(ToolList list, ToolList other, string entry)
    {
        var otherItems = other.Box.ListBox.Items;
        if (otherItems.Contains(entry))
        {
            otherItems.Remove(entry);
            other.Box.UpdateEmptyState();
        }

        var items = list.Box.ListBox.Items;
        if (!items.Contains(entry))
        {
            // keep the display order (file tools on top, see ToolPermissions.DisplayOrder)
            int at = 0;
            while (at < items.Count && ToolPermissions.DisplayOrder.Compare((string)items[at]!, entry) < 0) at++;
            items.Insert(at, entry);
        }
        list.Box.UpdateEmptyState();
        list.Box.ListBox.ClearSelected();
        list.Box.ListBox.SelectedItem = entry;
        list.Box.ListBox.Focus();
    }

    private static void PlaceToolList(ToolList t, int x, int width, int captionY, int listY, int listH, int removeY)
    {
        t.Caption.SetBounds(x, captionY, width, 20);
        t.Box.SetBounds(x, listY, width, listH);
        t.Remove.Location = new Point(x + width - t.Remove.Width, removeY);
        t.Add.Location = new Point(t.Remove.Left - 8 - t.Add.Width, removeY);
    }

    /// <summary>
    /// One tool list: caption, themed multi-select list, an Add… button (wired
    /// by the caller, which knows the other list) and a Remove button
    /// (enabled while something is selected; the Delete key works too).
    /// Edits only the list; the permissions are updated on OK.
    /// </summary>
    private ToolList MakeToolList(string caption, IEnumerable<string> tools)
    {
        var lbl = new Label
        {
            Text = caption,
            AutoSize = false,
            AutoEllipsis = true,
            ForeColor = Theme.Text
        };

        var box = new ThemedListBox
        {
            Font = Font,
            // line between file/web access entries and tool (run_command) entries
            GroupOf = item => ToolPermissions.AccessGroup((string)item)
        };
        var list = box.ListBox;
        list.SelectionMode = SelectionMode.MultiExtended;
        list.Items.AddRange(tools.OrderBy(t => t, ToolPermissions.DisplayOrder).Cast<object>().ToArray());
        box.UpdateEmptyState();

        var remove = new RoundedButton
        {
            Text = "Remove",
            Size = new Size(ButtonWidth, 28),
            BaseColor = Theme.Danger,
            Enabled = false
        };

        void RemoveSelected()
        {
            if (list.SelectedIndices.Count == 0) return;
            int first = list.SelectedIndices[0];
            foreach (var item in list.SelectedItems.Cast<object>().ToList())
                list.Items.Remove(item);
            // keep a selection so repeated Delete presses keep working
            if (list.Items.Count > 0)
                list.SelectedIndex = Math.Min(first, list.Items.Count - 1);
            remove.Enabled = list.SelectedIndices.Count > 0;
            box.UpdateEmptyState();
        }

        var add = new RoundedButton
        {
            Text = "Add…",
            Size = new Size(ButtonWidth, 28),
            BaseColor = Theme.AccentStatic
        };

        list.SelectedIndexChanged += (_, _) => remove.Enabled = list.SelectedIndices.Count > 0;
        list.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) { RemoveSelected(); e.Handled = true; }
        };
        remove.Click += (_, _) => RemoveSelected();

        return new ToolList(lbl, box, add, remove);
    }

    /// <summary>
    /// Enter on a single selected list entry edits it. The dialog sees Enter
    /// before the list does (it would press OK), so it is handled here.
    /// </summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Enter && _okBtn != null)
        {
            foreach (var (list, other, isAllow) in new[] { (_allow, _deny, true), (_deny, _allow, false) })
            {
                var lb = list.Box.ListBox;
                if (lb.Focused && lb.SelectedIndices.Count == 1)
                {
                    EditEntry(list, other, isAllow, lb.SelectedIndex);
                    return true;
                }
            }
        }
        return base.ProcessDialogKey(keyData);
    }

    /// <summary>Match this dialog's native title bar to the current theme.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBarMode(this);
    }
}
