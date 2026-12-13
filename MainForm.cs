using System.Drawing.Imaging;
using System.Text.RegularExpressions;

namespace OpenAiChat;

/// <summary>
/// Main window: server/model bar, chat area, input box with clipboard and
/// drag-drop attachments, streaming chat loop, and the agent file tools
/// (list_directory / read_file / write_file) scoped to the working folder,
/// plus the fetch_web_page tool. File and web access are governed by the
/// FileAccess policy (Ask / AllowRO / AllowRW / Deny) and the WebAccess
/// policy (Allow / Ask / Deny).
/// </summary>
public class MainForm : Form
{
    // ---------- state ----------

    private readonly AppSettings _settings = AppSettings.Load();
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

    // =========================================================
    //  Construction
    // =========================================================

    public MainForm()
    {
        _client = new OpenAiClient(_http);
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

    private void OpenSettings()
    {
        // changing the working folder / policies mid-reply would apply to a
        // tool loop that already started with the old values
        if (_busy)
        {
            _chat.AddSystemMessage("A reply is still running. Press Stop first, then open Settings.");
            return;
        }
        using var dlg = new SettingsDialog(_settings)
        {
            StartPosition = FormStartPosition.CenterParent
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _settings.Save();
            Theme.Mode = _settings.Theme;
            RethemeAll();
            // working directory may have changed -> re-index it
            _ = RebuildFolderIndexAsync(notify: true);
        }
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

    // ---------- access policy helpers ----------

    /// <summary>Does the current policy let a READ operation (list/read) run without asking?</summary>
    private bool FileReadAutoApproved =>
        _settings.FileAccess == FileAccessPolicy.AllowRO || _settings.FileAccess == FileAccessPolicy.AllowRW;

    /// <summary>Does the current policy let a WRITE operation (write_file) run without asking?</summary>
    private bool FileWriteAutoApproved =>
        _settings.FileAccess == FileAccessPolicy.AllowRW;

    /// <summary>Human-readable form of the current policies for the system prompt.</summary>
    private string FileAccessDescription => _settings.FileAccess switch
    {
        FileAccessPolicy.AllowRW => "File access is fully allowed: reading and writing files need no confirmation.",
        FileAccessPolicy.AllowRO => "Reading files (list_directory, read_file) is allowed without asking, but every file creation/overwrite (write_file) must be confirmed by the user.",
        FileAccessPolicy.Deny    => "File access is currently DENIED by the user's settings. Do not call file tools; tell the user to enable file access in Settings (⚙).",
        _                        => "Every file operation will be shown to the user for confirmation. If the user rejects one, do not retry."
    };

    private string WebAccessDescription => _settings.WebAccess switch
    {
        WebAccessPolicy.Allow => "Web access is allowed (no confirmation needed).",
        WebAccessPolicy.Deny  => "Web access is currently DENIED by the user's settings. Do not call fetch_web_page; tell the user to enable web access in Settings (⚙).",
        _                      => "Every web fetch will be shown to the user for confirmation. If the user rejects one, do not retry."
    };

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
        sb.AppendLine("You have these tools: list_directory (explore a folder), read_file (read an existing text file), write_file (create or overwrite a file), and fetch_web_page (fetch the text content of a web page URL).");
        sb.AppendLine("Relative paths passed to the file tools are resolved inside the working folder. list_directory and read_file cannot access anything outside it; write_file may target another location, but the user must always confirm such writes.");
        sb.AppendLine(FileAccessDescription);
        sb.AppendLine(WebAccessDescription);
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
                    if (call.Name == "write_file" && result.StartsWith("File created"))
                        folderChanged = true;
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

    /// <summary>Tool-result text used when the user's file-access setting is Deny.</summary>
    private const string FileAccessDeniedResult =
        "Access denied: the user has disabled file access in the application settings. Do not retry file operations; tell the user to enable file access in Settings (⚙) if they want you to use files.";

    private async Task<string> HandleToolCallAsync(ToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return call.Name switch
            {
                "list_directory" => await HandleListDirectoryAsync(call, ct),
                "read_file" => await HandleReadFileAsync(call, ct),
                "write_file" => await HandleWriteFileAsync(call, ct),
                "fetch_web_page" => await HandleFetchWebPageAsync(call, ct),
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
        if (_settings.FileAccess == FileAccessPolicy.Deny)
            return FileAccessDeniedResult;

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

        // read-only policy levels let listing run without asking
        if (!FileReadAutoApproved
            && !ConfirmFileRead("Confirm file access",
                $"The model wants to list the folder:\n{resolved}",
                "List folder"))
        {
            return "The user rejected this operation. Do not retry; ask how you should proceed instead.";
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
        if (_settings.FileAccess == FileAccessPolicy.Deny)
            return FileAccessDeniedResult;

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

        // read-only policy levels let reading run without asking
        if (!FileReadAutoApproved
            && !ConfirmFileRead("Confirm file access",
                $"The model wants to read the file:\n{resolved}",
                "Read file"))
        {
            return "The user rejected this operation. Do not retry; ask how you should proceed instead.";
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
        if (_settings.FileAccess == FileAccessPolicy.Deny)
            return FileAccessDeniedResult;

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

        // Inside the working folder the policy decides. Outside it the user is
        // ALWAYS asked, even with "Allow read/write": auto-approving writes
        // anywhere on disk would let the model drop files into e.g. the
        // Startup folder without the user ever seeing it.
        bool approved = (FileWriteAutoApproved && !outsideWorkingFolder)
                        || ConfirmFileCreation(path, content, outsideWorkingFolder);

        if (!approved)
            return "The user rejected this file creation. Do not retry; ask how you should proceed instead.";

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
    /// Confirmation dialog for file READ operations (list/read), shown when
    /// the policy is Ask. The "Allow read-only" checkbox upgrades the policy
    /// to AllowRO (future reads auto-approved, writes still confirmed).
    /// NOTE: deliberately synchronous — ShowDialog is modal and must run on
    /// the UI thread, which the (UI-thread-bound) tool loop guarantees.
    /// </summary>
    private bool ConfirmFileRead(string title, string message, string actionLabel)
    {
        using var dlg = new Form
        {
            Text = title,
            Size = new Size(480, 230),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            MaximizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog
        };

        var lbl = new Label
        {
            Text = message,
            Dock = DockStyle.Top,
            Height = 76,
            ForeColor = Theme.Text,
            Padding = new Padding(10),
            TextAlign = ContentAlignment.TopLeft
        };

        var btnPanel = new Panel { Dock = DockStyle.Bottom, Height = 44 };

        var allowRO = new CheckBox
        {
            Text = "Allow read-only (writes still ask)",
            AutoSize = true,
            Dock = DockStyle.Left,
            ForeColor = Theme.TextMuted,
            Margin = new Padding(10, 12, 0, 0)
        };

        var rejectBtn = new RoundedButton
        {
            Text = "Reject",
            Width = 90,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = Theme.Danger
        };

        var approveBtn = new RoundedButton
        {
            Text = actionLabel,
            Width = 90,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = Theme.AccentStatic
        };

        bool result = false;
        approveBtn.Click += (_, _) =>
        {
            result = true;
            if (allowRO.Checked && _settings.FileAccess == FileAccessPolicy.Ask)
                _settings.FileAccess = FileAccessPolicy.AllowRO;
            _settings.Save();
            dlg.Close();
        };
        rejectBtn.Click += (_, _) => dlg.Close();

        btnPanel.Controls.Add(rejectBtn);
        btnPanel.Controls.Add(approveBtn);
        btnPanel.Controls.Add(allowRO);

        dlg.Controls.Add(lbl);
        dlg.Controls.Add(btnPanel);

        dlg.AcceptButton = approveBtn;
        dlg.CancelButton = rejectBtn;
        dlg.Shown += (_, _) => approveBtn.Focus();
        Theme.ApplyTitleBarMode(dlg);

        dlg.ShowDialog(this);
        return result;
    }

    /// <summary>
    /// Confirmation dialog for file WRITE operations (write_file) with a
    /// content preview. "Always allow file creation" switches the policy to
    /// AllowRW; "Allow read-only instead" switches it to AllowRO.
    /// For paths outside the working folder a warning is shown and the
    /// "remember" options are hidden (such writes always ask).
    /// </summary>
    private bool ConfirmFileCreation(string path, string content, bool outsideWorkingFolder)
    {
        using var dlg = new Form
        {
            Text = "Confirm file creation",
            Size = new Size(640, 520),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            MaximizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog
        };

        var lbl = new Label
        {
            Text = outsideWorkingFolder
                ? $"⚠ The model wants to create a file OUTSIDE the working folder:\n{path}"
                : $"The model wants to create:\n{path}",
            Dock = DockStyle.Top,
            Height = 52,
            ForeColor = outsideWorkingFolder ? Theme.Warning : Theme.Text,
            Padding = new Padding(10),
            AutoEllipsis = true
        };

        var preview = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Text = content,
            Font = new Font("Consolas", 9.5F),
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text
        };

        var btnPanel = new Panel { Dock = DockStyle.Bottom, Height = 44 };

        var alwaysRW = new CheckBox
        {
            Text = "Always allow file creation",
            AutoSize = true,
            Dock = DockStyle.Left,
            ForeColor = Theme.TextMuted,
            Margin = new Padding(10, 12, 0, 0)
        };

        var allowRO = new CheckBox
        {
            Text = "Allow read-only instead (writes still ask)",
            AutoSize = true,
            Dock = DockStyle.Left,
            ForeColor = Theme.TextMuted,
            Margin = new Padding(10, 12, 0, 0)
        };

        // the two "remember" options are mutually exclusive
        alwaysRW.CheckedChanged += (_, _) => { if (alwaysRW.Checked) allowRO.Checked = false; };
        allowRO.CheckedChanged += (_, _) => { if (allowRO.Checked) alwaysRW.Checked = false; };

        var rejectBtn = new RoundedButton
        {
            Text = "Reject",
            Width = 90,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = Theme.Danger
        };

        var createBtn = new RoundedButton
        {
            Text = "Create",
            Width = 90,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = Theme.AccentStatic
        };

        bool result = false;
        createBtn.Click += (_, _) =>
        {
            result = true;
            if (alwaysRW.Checked)
                _settings.FileAccess = FileAccessPolicy.AllowRW;
            else if (allowRO.Checked && _settings.FileAccess == FileAccessPolicy.Ask)
                _settings.FileAccess = FileAccessPolicy.AllowRO;
            _settings.Save();
            dlg.Close();
        };
        rejectBtn.Click += (_, _) => dlg.Close();

        btnPanel.Controls.Add(rejectBtn);
        btnPanel.Controls.Add(createBtn);
        if (!outsideWorkingFolder)
        {
            btnPanel.Controls.Add(allowRO);
            btnPanel.Controls.Add(alwaysRW);
        }

        dlg.Controls.Add(preview);
        dlg.Controls.Add(btnPanel);
        dlg.Controls.Add(lbl);

        dlg.AcceptButton = createBtn;
        dlg.CancelButton = rejectBtn;
        dlg.Shown += (_, _) => createBtn.Focus();

        // match the native title bar to the current theme (the dialog is not
        // re-themed live, but at least it starts out consistent)
        Theme.ApplyTitleBarMode(dlg);

        dlg.ShowDialog(this);
        return result;
    }

    // ---------- fetch_web_page ----------

    private async Task<string> HandleFetchWebPageAsync(ToolCall call, CancellationToken ct)
    {
        if (_settings.WebAccess == WebAccessPolicy.Deny)
            return "Access denied: the user has disabled web access in the application settings. Do not retry; tell the user to enable web access in Settings (⚙) if they want you to fetch web pages.";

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

        if (_settings.WebAccess == WebAccessPolicy.Ask && !ConfirmWebFetch(normalized))
        {
            return "The user rejected this web request. Do not retry; ask how you should proceed instead.";
        }

        try
        {
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(WebFetchTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Get, normalized);
            req.Headers.UserAgent.ParseAdd("OpenAiChat/1.0 (+desktop chat app)");

            // _webHttp (not _http): separate client that refuses connections to
            // local/private addresses, also after DNS resolution and redirects
            using var resp = await _webHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, fetchCts.Token);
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
            var finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? normalized;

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
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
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

    private bool ConfirmWebFetch(string url)
    {
        using var dlg = new Form
        {
            Text = "Confirm web access",
            Size = new Size(480, 230),
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Theme.Bg,
            Font = Theme.UiFont,
            MaximizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog
        };

        var lbl = new Label
        {
            Text = $"The model wants to fetch this web page:\n{url}",
            Dock = DockStyle.Top,
            Height = 76,
            ForeColor = Theme.Text,
            Padding = new Padding(10),
            TextAlign = ContentAlignment.TopLeft
        };

        var btnPanel = new Panel { Dock = DockStyle.Bottom, Height = 44 };

        var always = new CheckBox
        {
            Text = "Always allow web access",
            AutoSize = true,
            Dock = DockStyle.Left,
            ForeColor = Theme.TextMuted,
            Margin = new Padding(10, 12, 0, 0)
        };

        var rejectBtn = new RoundedButton
        {
            Text = "Reject",
            Width = 90,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = Theme.Danger
        };

        var fetchBtn = new RoundedButton
        {
            Text = "Fetch",
            Width = 90,
            Height = 30,
            Dock = DockStyle.Right,
            BaseColor = Theme.AccentStatic
        };

        bool result = false;
        fetchBtn.Click += (_, _) =>
        {
            result = true;
            if (always.Checked)
            {
                _settings.WebAccess = WebAccessPolicy.Allow;
                _settings.Save();
            }
            dlg.Close();
        };
        rejectBtn.Click += (_, _) => dlg.Close();

        btnPanel.Controls.Add(rejectBtn);
        btnPanel.Controls.Add(fetchBtn);
        btnPanel.Controls.Add(always);

        dlg.Controls.Add(lbl);
        dlg.Controls.Add(btnPanel);

        dlg.AcceptButton = fetchBtn;
        dlg.CancelButton = rejectBtn;
        dlg.Shown += (_, _) => fetchBtn.Focus();
        Theme.ApplyTitleBarMode(dlg);

        dlg.ShowDialog(this);
        return result;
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
/// Small settings dialog: working directory for agent-created files, the
/// file-access and web-access policies, and the UI theme.
/// </summary>
public class SettingsDialog : Form
{
    private readonly AppSettings _settings;
    private TextBox _workDirBox = null!;
    private ComboBox _fileAccessBox = null!;
    private ComboBox _webAccessBox = null!;
    private ComboBox _themeBox = null!;

    public SettingsDialog(AppSettings settings)
    {
        _settings = settings;

        Text = "Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 264);
        BackColor = Theme.Bg;
        Font = Theme.UiFont;

        var lblDir = new Label
        {
            Text = "Working directory (files the model can read/write):",
            AutoSize = true,
            Location = new Point(12, 16),
            ForeColor = Theme.Text
        };

        _workDirBox = new TextBox
        {
            Location = new Point(12, 38),
            Width = 330,
            Text = _settings.WorkingDirectory,
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text,
            BorderStyle = BorderStyle.FixedSingle
        };

        var browseBtn = new RoundedButton
        {
            Text = "Browse…",
            Location = new Point(352, 36),
            Size = new Size(90, 26),
            BaseColor = Theme.AccentStatic
        };
        browseBtn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                SelectedPath = Directory.Exists(_workDirBox.Text) ? _workDirBox.Text : ""
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                _workDirBox.Text = dlg.SelectedPath;
        };

        var lblFileAccess = new Label
        {
            Text = "File access:",
            AutoSize = true,
            Location = new Point(12, 76),
            ForeColor = Theme.Text
        };

        _fileAccessBox = MakePolicyCombo();
        _fileAccessBox.Location = new Point(120, 73);
        // IMPORTANT: item order must match the FileAccessPolicy enum values
        // (Ask=0, AllowRO=1, AllowRW=2, Deny=3) — the SelectedIndex cast
        // relies on that.
        _fileAccessBox.Items.AddRange(new object[] { "Ask", "Allow read-only", "Allow read/write", "Deny" });
        _fileAccessBox.SelectedIndex = (int)_settings.FileAccess;

        var lblFileHint = new Label
        {
            Text = "Ask = confirm all · RO = reads free, writes ask · RW = no questions · Deny = block",
            AutoSize = true,
            Location = new Point(12, 98),
            ForeColor = Theme.TextMuted,
            Font = new Font(Font.FontFamily, 8F)
        };

        var lblWebAccess = new Label
        {
            Text = "Web access:",
            AutoSize = true,
            Location = new Point(12, 124),
            ForeColor = Theme.Text
        };

        _webAccessBox = MakePolicyCombo();
        _webAccessBox.Location = new Point(120, 121);
        _webAccessBox.Items.AddRange(new object[] { "Allow", "Ask", "Deny" });
        _webAccessBox.SelectedIndex = (int)_settings.WebAccess;

        var lblWebHint = new Label
        {
            Text = "Controls whether the model may fetch web page content (fetch_web_page)",
            AutoSize = true,
            Location = new Point(12, 146),
            ForeColor = Theme.TextMuted,
            Font = new Font(Font.FontFamily, 8F)
        };

        var lblTheme = new Label
        {
            Text = "Theme:",
            AutoSize = true,
            Location = new Point(12, 176),
            ForeColor = Theme.Text
        };

        _themeBox = new ComboBox
        {
            Location = new Point(64, 173),
            Width = 140,
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = Theme.PanelLight,
            ForeColor = Theme.Text,
            FlatStyle = FlatStyle.Flat
        };
        _themeBox.Items.AddRange(new object[] { "System", "Light", "Dark" });
        _themeBox.SelectedIndex = (int)_settings.Theme;

        var okBtn = new RoundedButton
        {
            Text = "OK",
            Location = new Point(264, 220),
            Size = new Size(88, 30),
            BaseColor = Theme.AccentStatic
        };
        var cancelBtn = new RoundedButton
        {
            Text = "Cancel",
            Location = new Point(360, 220),
            Size = new Size(88, 30),
            BaseColor = ShapeUtils.Blend(Theme.AccentStatic, Theme.Bg, 0.35)
        };

        okBtn.Click += (_, _) =>
        {
            _settings.WorkingDirectory = _workDirBox.Text.Trim();
            _settings.FileAccess = (FileAccessPolicy)_fileAccessBox.SelectedIndex;
            _settings.WebAccess = (WebAccessPolicy)_webAccessBox.SelectedIndex;
            _settings.Theme = (Theme.ThemeMode)_themeBox.SelectedIndex;
            DialogResult = DialogResult.OK;
            Close();
        };
        cancelBtn.Click += (_, _) => Close();

        Controls.AddRange(new Control[]
        {
            lblDir, _workDirBox, browseBtn,
            lblFileAccess, _fileAccessBox, lblFileHint,
            lblWebAccess, _webAccessBox, lblWebHint,
            lblTheme, _themeBox, okBtn, cancelBtn
        });
        AcceptButton = okBtn;
        CancelButton = cancelBtn;
    }

    private ComboBox MakePolicyCombo() => new()
    {
        Width = 140,
        DropDownStyle = ComboBoxStyle.DropDownList,
        BackColor = Theme.PanelLight,
        ForeColor = Theme.Text,
        FlatStyle = FlatStyle.Flat
    };

    /// <summary>Match this dialog's native title bar to the current theme.</summary>
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBarMode(this);
    }
}