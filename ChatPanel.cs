using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace OpenAiChat;

/// <summary>
/// Modern chat panel: rounded message bubbles, timestamps, typing indicator,
/// auto-scroll with smart stick-to-bottom. User messages align to the right
/// edge, assistant messages and system notes to the left edge (a custom layout
/// is used instead of a FlowLayoutPanel because FlowLayout cannot align
/// children left/right).
///
/// NOTE: this panel does NOT use the built-in Panel.AutoScroll. A custom,
/// theme-colored scrollbar (VScrollControl) renders the scroll track; the
/// stock WinForms scrollbar cannot be restyled and its wheel behavior over
/// child controls is unreliable. Scrolling works by offsetting child controls.
/// Colors resolve from Theme on every paint, so light/dark switches apply live.
///
/// NOTE: WM_MOUSEWHEEL is delivered to the control under the cursor and does
/// NOT bubble up in WinForms. Bubbles and system labels therefore forward
/// wheel events to this panel (see HandleChildMouseWheel / WheelForwardLabel),
/// otherwise the chat can only be scrolled over the empty background.
/// </summary>
public class ChatPanel : Panel
{
    private readonly List<ChatItem> _items = new();
    private BubbleControl? _typingBubble;
    private readonly VScrollControl _scrollbar = new();

    private int _maxBubbleWidth = 640;
    private const int SidePad = 12;    // horizontal breathing room on each side
    private const int Gap = 10;        // vertical gap between items
    private const int TopPad = 8;
    private const int BottomPad = 8;

    // Smart auto-scroll: stay pinned to the bottom while streaming, but if the
    // user deliberately scrolls up, stop following until they return to the
    // bottom or attach a new message.
    private bool _stickToBottom = true;

    private const int WM_VSCROLL = 0x0115;

    // Smooth wheel scrolling: a notch scrolls a fixed number of text lines.
    // The previous 120 px/notch jumped ~8-9 lines at once and felt choppy.
    // High-resolution deltas (precision touchpads send e.g. +/-30 per tick)
    // are accumulated so small ticks still produce movement.
    private const int WheelLinesPerNotch = 3;   // lines per full wheel notch
    private const double WheelDeltaPerLine = 120.0 / WheelLinesPerNotch; // delta units per line

    private double _wheelRemainder;   // fractional lines carried between events

    public ChatPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        Padding = new Padding(0);

        _scrollbar.Scroll += ScrollbarScrolled;
        _scrollbar.ThumbDragStart += () => _stickToBottom = false;
        Controls.Add(_scrollbar);
        _scrollbar.BringToFront();
    }

    /// <summary>
    /// Paint the background explicitly. The panel is UserPaint with
    /// AllPaintingInWmPaint, so without this the client area could be left
    /// unpainted (black) on some systems, hiding the bubbles' surroundings.
    /// </summary>
    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        pevent.Graphics.Clear(Theme.Bg);
    }

    // ---------- item model ----------

    private abstract class ChatItem
    {
        public abstract Control Control { get; }
        public int X, Y;

        /// <summary>Measure and size the control for the given layout metrics.</summary>
        public abstract void UpdateSize(int maxBubbleWidth, int sidePad, int clientWidth);

        /// <summary>Detach from the parent and dispose the underlying control.</summary>
        public abstract void RemoveAndDispose();
    }

    private sealed class BubbleItem : ChatItem
    {
        public BubbleControl Bubble = null!;
        public BubbleAlignment Alignment;

        /// <summary>True when this bubble holds an assistant (model) message.</summary>
        public bool IsAssistant => Bubble.IsUser == false;

        public override Control Control => Bubble;

        public override void UpdateSize(int maxBubbleWidth, int sidePad, int clientWidth)
        {
            // Always force a full re-measure. (The old code only set MaxWidth,
            // whose setter is a no-op when the value did not change — bubbles
            // could then keep a stale default size and paint as empty slivers.)
            Bubble.MaxWidth = maxBubbleWidth;
            Bubble.RequestRelayout();
            Bubble.Width = Math.Min(Math.Max(Bubble.Width, 96), clientWidth - sidePad * 2);
        }

        public override void RemoveAndDispose()
        {
            Bubble.Parent?.Controls.Remove(Bubble);
            Bubble.Dispose();
        }
    }

    private sealed class SystemItem : ChatItem
    {
        public Label Label = null!;

        public override Control Control => Label;

        private int _measuredWidth = -1;

        public override void UpdateSize(int maxBubbleWidth, int sidePad, int clientWidth)
        {
            int labelWidth = Math.Max(100, clientWidth - sidePad * 2);
            if (labelWidth == _measuredWidth) return;   // text never changes: size is still valid
            _measuredWidth = labelWidth;
            Label.Width = labelWidth;
            Label.Height = Math.Max(26, TextRenderer.MeasureText(
                Label.Text, Label.Font,
                new Size(labelWidth, 0),
                TextFormatFlags.WordBreak).Height);
        }

        public override void RemoveAndDispose()
        {
            Label.Parent?.Controls.Remove(Label);
            Label.Dispose();
        }
    }

    // ---------- public API ----------

    /// <summary>Re-apply theme colors after a light/dark switch.</summary>
    public void Retheme()
    {
        BackColor = Theme.Bg;
        _scrollbar.Retheme();
        foreach (var item in _items)
        {
            if (item is BubbleItem b) b.Bubble.Invalidate();
            else if (item is SystemItem s) s.Label.ForeColor = Theme.TextMuted;
        }
        Invalidate(true);
    }

    public void AddUserMessage(string text)
    {
        FlushPending();
        StopTyping();
        var b = NewBubble(BubbleAlignment.Right);
        b.SetText(text, isUser: true);
        Attach(new BubbleItem { Bubble = b, Alignment = BubbleAlignment.Right });
    }

    public BubbleControl StartAssistantMessage()
    {
        FlushPending();
        StopTyping();
        var b = NewBubble(BubbleAlignment.Left);
        b.SetText(" ", isUser: false);
        Attach(new BubbleItem { Bubble = b, Alignment = BubbleAlignment.Left });
        return b;
    }

    // ---------- streaming (batched) ----------
    //
    // Servers can send hundreds of tiny deltas per second. Re-laying out the
    // chat for each one floods the UI thread, so deltas are buffered and
    // flushed at most ~30 times per second. Every other public operation
    // flushes first, so the order of messages is preserved.

    private readonly System.Text.StringBuilder _pendingDelta = new();
    private System.Windows.Forms.Timer? _flushTimer;
    private const int FlushIntervalMs = 33;

    /// <summary>Queue streamed text for the current assistant bubble (shown within ~33 ms).</summary>
    public void AppendToLast(string delta)
    {
        if (string.IsNullOrEmpty(delta) || IsDisposed) return;
        _pendingDelta.Append(delta);
        if (_flushTimer == null)
        {
            _flushTimer = new System.Windows.Forms.Timer { Interval = FlushIntervalMs };
            _flushTimer.Tick += (_, _) => FlushPending();
        }
        if (!_flushTimer.Enabled) _flushTimer.Start();
    }

    /// <summary>Write any buffered streamed text into the chat right now.</summary>
    public void FlushPending()
    {
        _flushTimer?.Stop();
        if (_pendingDelta.Length == 0 || IsDisposed) return;
        var delta = _pendingDelta.ToString();
        _pendingDelta.Clear();

        // first real content replaces the typing indicator
        StopTypingCore();

        var last = _items.LastOrDefault() as BubbleItem;

        // Only stream into an existing assistant bubble. If the last item is
        // the user's message (or anything else), start a fresh assistant
        // bubble on the left instead of appending into it.
        if (last == null || !last.IsAssistant)
        {
            StartAssistantMessage();
            last = _items[^1] as BubbleItem;
        }

        last!.Bubble.AppendText(delta);
        // the bubble may have grown -> reposition items below and resync scroll
        LayoutItems();
        SyncScroll();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _flushTimer?.Stop();
            _flushTimer?.Dispose();
            _flushTimer = null;
        }
        base.Dispose(disposing);
    }

    // shared: a new Font per system message was never disposed
    private static readonly Font SystemMessageFont = new("Segoe UI", 8.5F, FontStyle.Italic);

    public void AddSystemMessage(string text)
    {
        if (IsDisposed) return;
        FlushPending();
        StopTyping();
        var lbl = new WheelForwardLabel
        {
            Text = text,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Theme.TextMuted,
            BackColor = Color.Transparent,
            Font = SystemMessageFont,
            Padding = new Padding(0, 4, 0, 4)
        };
        Attach(new SystemItem { Label = lbl });
    }

    public void ShowTyping()
    {
        FlushPending();
        if (_typingBubble != null) return;
        _typingBubble = new BubbleControl { Alignment = BubbleAlignment.Left };
        _typingBubble.SetTyping();
        Attach(new BubbleItem { Bubble = _typingBubble, Alignment = BubbleAlignment.Left });
    }

    /// <summary>Flush buffered text, then remove the typing indicator (if shown).</summary>
    public void StopTyping()
    {
        FlushPending();
        StopTypingCore();
    }

    private void StopTypingCore()
    {
        if (_typingBubble == null) return;
        var t = _typingBubble;
        _typingBubble = null;
        var item = _items.FirstOrDefault(i => i is BubbleItem b && ReferenceEquals(b.Bubble, t));
        if (item != null)
        {
            _items.Remove(item);
            item.RemoveAndDispose();
        }
        LayoutItems();
        SyncScroll();
    }

    public void ClearChat()
    {
        _flushTimer?.Stop();
        _pendingDelta.Clear();
        StopTypingCore();
        foreach (var item in _items)
            item.RemoveAndDispose();
        _items.Clear();
        _stickToBottom = true;
        _wheelRemainder = 0;
        LayoutItems();
    }

    // ---------- internals ----------

    private BubbleControl NewBubble(BubbleAlignment align) => new()
    {
        Alignment = align,
        MaxWidth = _maxBubbleWidth
    };

    private void Attach(ChatItem item)
    {
        if (IsDisposed || Disposing)
        {
            item.Control.Dispose();
            return;
        }
        // add to the panel's child controls so it is actually visible
        Controls.Add(item.Control);
        item.Control.BringToFront();
        _scrollbar.BringToFront();   // scrollbar always on top of the bubbles

        // new content arrives -> follow along again
        _stickToBottom = true;

        _items.Add(item);
        LayoutItems();
        SyncScroll();
    }

    /// <summary>Total scrollable height produced by the last layout pass.</summary>
    private int _contentHeight;

    /// <summary>Follow the content while stick-to-bottom is active.</summary>
    private void SyncScroll()
    {
        if (_stickToBottom)
            SetScrollTop(_scrollbar.Maximum);
    }

    private void ScrollbarScrolled(int value)
    {
        // Manual scrolling releases the auto-follow; reaching the bottom re-arms it.
        _stickToBottom = value >= _scrollbar.Maximum;
        SetScrollTop(value);
    }

    private void SetScrollTop(int value)
    {
        if (IsDisposed || !IsHandleCreated) return;
        int clamped = Math.Clamp(value, 0, _scrollbar.Maximum);
        _scrollbar.ScrollTop = clamped;
        ApplyScrollOffset();
        _scrollbar.Invalidate();
    }

    /// <summary>Move all item controls by the current scroll offset.</summary>
    private void ApplyScrollOffset()
    {
        if (IsDisposed || !IsHandleCreated) return;
        int dy = _scrollbar.ScrollTop;
        foreach (var item in _items)
        {
            if (item is BubbleItem b)
                b.Bubble.Location = new Point(item.X, item.Y - dy);
            else if (item is SystemItem s)
                s.Label.Location = new Point(SidePad, item.Y - dy);
        }
    }

    /// <summary>
    /// Show the themed scrollbar only when the content is taller than the
    /// visible area, and keep its geometry in sync with the scroll range.
    /// </summary>
    private void UpdateScrollBar()
    {
        if (IsDisposed || !IsHandleCreated) return;
        bool needed = _contentHeight > ClientSize.Height;
        if (_scrollbar.Visible != needed)
            _scrollbar.Visible = needed;
        if (needed)
        {
            _scrollbar.Bounds = new Rectangle(
                ClientSize.Width - _scrollbar.Width - 2, 0,
                _scrollbar.Width, ClientSize.Height);
            _scrollbar.SetRange(ClientSize.Height, _contentHeight, ClientSize.Height);
            if (_scrollbar.ScrollTop > _scrollbar.Maximum)
                _scrollbar.ScrollTop = _scrollbar.Maximum;
        }
    }

    /// <summary>
    /// Recompute all item sizes and positions: bubbles align left/right,
    /// system labels span the width. The total height drives the scroll range.
    /// </summary>
    private void LayoutItems()
    {
        if (IsDisposed || !IsHandleCreated) return;

        SuspendLayout();
        try
        {
            _maxBubbleWidth = Math.Max(360, ClientSize.Width - 240);

            int y = TopPad;
            foreach (var item in _items)
            {
                item.UpdateSize(_maxBubbleWidth, SidePad, ClientSize.Width);
                item.X = item is BubbleItem b && b.Alignment == BubbleAlignment.Right
                    ? ClientSize.Width - SidePad - item.Control.Width
                    : SidePad;
                item.Y = y;
                y += item.Control.Height + Gap;
            }

            _contentHeight = y + BottomPad;
        }
        finally
        {
            ResumeLayout(true);
        }

        UpdateScrollBar();
        // keep the view pinned to the latest content whenever we follow
        if (_stickToBottom)
            _scrollbar.ScrollTop = _scrollbar.Maximum;
        ApplyScrollOffset();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        LayoutItems();
    }

    // ---------- input: mouse wheel + scrollbar thumb messages ----------

    /// <summary>
    /// Convert a wheel event into a smooth scroll offset. Fractional line
    /// amounts (high-resolution touchpad deltas) accumulate in
    /// <see cref="_wheelRemainder"/> so every tick produces some movement
    /// without jumping. Wheel toward the user (Delta &gt; 0) scrolls UP
    /// towards older messages.
    /// </summary>
    private void WheelScroll(MouseEventArgs e)
    {
        if (e.Delta == 0) return;

        double lines = -e.Delta / WheelDeltaPerLine;   // negative: wheel-up shows older content above
        _wheelRemainder += lines;

        int whole = (int)Math.Truncate(_wheelRemainder);
        if (whole == 0) return;                        // too small: accumulate and wait

        _wheelRemainder -= whole;
        ScrollBy(whole * VScrollControl.LineStep);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        WheelScroll(e);
    }

    /// <summary>
    /// Wheel events received by child controls (bubbles, system labels) are
    /// forwarded here — WM_MOUSEWHEEL does not bubble in WinForms, so without
    /// this the chat would only scroll over the empty background.
    /// </summary>
    internal void HandleChildMouseWheel(MouseEventArgs e)
    {
        WheelScroll(e);
    }

    /// <summary>
    /// The themed scrollbar is a child control: WM_VSCROLL (thumb drags sent by
    /// VScrollControl) arrives here, so handle it explicitly.
    /// </summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_VSCROLL && HandleVScroll(m))
            return;
        base.WndProc(ref m);
    }

    private bool HandleVScroll(Message m)
    {
        int code = unchecked((int)(short)((ulong)m.LParam.ToInt64() & 0xFFFF));
        switch (code)
        {
            case VScrollCodes.LineUp:     ScrollBy(-VScrollControl.LineStep); return true;
            case VScrollCodes.LineDown:   ScrollBy(VScrollControl.LineStep);  return true;
            case VScrollCodes.PageUp:     ScrollBy(-ClientSize.Height); return true;
            case VScrollCodes.PageDown:   ScrollBy(ClientSize.Height);  return true;
            case VScrollCodes.Top:        ScrollbarScrolled(0); return true;
            case VScrollCodes.Bottom:     ScrollbarScrolled(_scrollbar.Maximum); return true;
            case VScrollCodes.ThumbTrack:
                // wParam carries the thumb's pixel position; map it back to an offset
                int thumbTop = unchecked((int)(short)((ulong)m.WParam.ToInt64() & 0xFFFF));
                ScrollbarScrolled(_scrollbar.OffsetForThumbTop(thumbTop));
                return true;
        }
        return false;
    }

    private void ScrollBy(int dy)
    {
        ScrollbarScrolled(_scrollbar.ScrollTop + dy);
    }
}

/// <summary>
/// Label that forwards mouse-wheel events to the nearest ChatPanel ancestor.
/// System-message labels cover large areas of the chat, and WM_MOUSEWHEEL is
/// delivered to the control under the cursor without bubbling to the parent,
/// so without this the wheel would stop working over them.
/// </summary>
internal class WheelForwardLabel : Label
{
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        for (Control? c = Parent; c != null; c = c.Parent)
        {
            if (c is ChatPanel panel)
            {
                panel.HandleChildMouseWheel(e);
                break;
            }
        }
    }
}

/// <summary>Standard Win32 vertical-scroll codes (for WM_VSCROLL lParam).</summary>
internal static class VScrollCodes
{
    public const int LineUp = 0;
    public const int LineDown = 1;
    public const int PageUp = 3;
    public const int PageDown = 4;
    public const int ThumbTrack = 5;
    public const int Top = 6;
    public const int Bottom = 7;
}

public enum BubbleAlignment { Left, Right }

/// <summary>
/// A single chat bubble: rounded background with a tail, sender name,
/// timestamp, and content. Assistant messages are rendered as Markdown
/// (headings, lists, quotes, tables, highlighted code blocks with a Copy
/// button); user messages are shown as plain text. Text can be selected
/// with the mouse and copied. Sizes itself to fit content.
/// </summary>
public class BubbleControl : Panel
{
    private string _text = "";
    private bool _isUser;
    private readonly DateTime _time = DateTime.Now;
    private bool _typing;
    private System.Windows.Forms.Timer? _typingTimer;
    private int _dotPhase;

    public event EventHandler? WidthChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public BubbleAlignment Alignment { get; init; } = BubbleAlignment.Left;

    /// <summary>True when this bubble holds a user message (set via SetText).</summary>
    public bool IsUser => _isUser;

    private int _maxWidth = 640;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MaxWidth
    {
        get => _maxWidth;
        set { if (_maxWidth != value) { _maxWidth = value; _sizeDirty = true; Relayout(); } }
    }

    /// <summary>True until the current text/max width has been measured with a live handle.</summary>
    private bool _sizeDirty = true;

    private const int PadH = 14;
    private const int PadV = 10;
    private const int HeaderH = 20;
    private const int MinHeight = 40;

    private static readonly Font HeaderFont = new("Segoe UI Semibold", 8F);

    // laid-out content (see Markdown.cs) and the inputs it was made from
    private DocLayout? _doc;
    private string? _docText;
    private bool _docUser;

    public BubbleControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        Margin = new Padding(0, 4, 0, 4);
        SetStyle(ControlStyles.Selectable, true);   // receives Ctrl+C / Ctrl+A
        TabStop = false;
        BuildContextMenu();
    }

    public void SetText(string text, bool isUser)
    {
        _isUser = isUser;
        _text = (text ?? "").Replace("\r", "");
        _selAnchor = _selCaret = 0;
        _sizeDirty = true;
        Relayout();
    }

    public void AppendText(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        _text += delta.Replace("\r", "");
        _sizeDirty = true;
        Relayout();
    }

    /// <summary>
    /// Called by the parent on every layout pass. Re-measures only when the
    /// text or max width changed since the last successful measure (or the
    /// handle did not exist yet), so idle bubbles cost nothing while another
    /// bubble is streaming.
    /// </summary>
    public void RequestRelayout()
    {
        if (_sizeDirty) Relayout();
    }

    public void SetTyping()
    {
        _typing = true;
        _typingTimer = new System.Windows.Forms.Timer { Interval = 60 };
        _typingTimer.Tick += (_, _) =>
        {
            _dotPhase = (_dotPhase + 1) % 30;
            Invalidate();
        };
        _typingTimer.Start();
        Size = new Size(96, MinHeight);
        Invalidate();
    }

    /// <summary>Paint the bubble background explicitly (UserPaint panel).</summary>
    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        pevent.Graphics.Clear(Theme.Bg);
    }

    // ---------- input ----------

    /// <summary>
    /// Bubbles cover most of the chat area, and WM_MOUSEWHEEL goes to the
    /// control under the cursor without bubbling — forward it to the panel.
    /// </summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        for (Control? c = Parent; c != null; c = c.Parent)
        {
            if (c is ChatPanel panel)
            {
                panel.HandleChildMouseWheel(e);
                break;
            }
        }
    }

    // ---------- layout ----------

    private int TextTop => HeaderH + PadV - 6;

    /// <summary>
    /// Lay the content out for a wrap width. Blocks are cached by source, so
    /// while a reply streams only the growing last block is measured again.
    /// </summary>
    private void EnsureLayout(int avail)
    {
        avail = Math.Max(40, avail);
        if (_doc != null && _doc.Width == avail && ReferenceEquals(_docText, _text) && _docUser == _isUser) return;
        _doc = MdLayoutEngine.LayoutDoc(_text, markdown: !_isUser, avail,
            _docUser == _isUser ? _doc : null);
        _docText = _text;
        _docUser = _isUser;
    }

    private void Relayout()
    {
        if (_typing) return;
        if (!IsHandleCreated) return;   // size applied by the parent on Attach (stays dirty)

        // Lay out once at the max inner width. The bubble width is the widest
        // content; greedy wrapping at that (narrower) width gives the same
        // lines, so paint reuses this layout.
        EnsureLayout(_maxWidth - PadH * 2);
        var doc = _doc!;
        int width = Math.Min(_maxWidth, Math.Max(96, doc.NaturalWidth + PadH * 2));
        int height = Math.Max(MinHeight, doc.Height + 4 + HeaderH + PadV * 2);
        _sizeDirty = false;

        if (Width != width || Height != height)
        {
            SuspendLayout();
            Size = new Size(width, height);
            ResumeLayout();
            WidthChanged?.Invoke(this, EventArgs.Empty);
        }
        Invalidate();
    }

    // ---------- painting ----------

    /// <summary>Colors resolved per paint so light/dark switches apply immediately.</summary>
    private sealed class Palette
    {
        public Color Bubble, Header, Body, Muted, Link, CodeBg, CodeHeader, CodeLabel, InlineCodeBg,
                     Border, HeaderCell, QuoteBar, Keyword, String, Comment, Number;
    }

    private Palette MakePalette()
    {
        bool dark = Theme.IsDark;
        var bubble = _isUser ? Theme.UserBubble : Theme.AiBubble;
        var body = _isUser
            ? (Theme.Mode == Theme.ThemeMode.System && !Theme.IsSystemDarkMode() ? Color.White : Theme.Text)
            : Theme.Text;
        return new Palette
        {
            Bubble = bubble,
            Header = _isUser ? Theme.UserBubbleHeaderText : Theme.TextMuted,
            Body = body,
            Muted = ShapeUtils.Blend(body, bubble, 0.25),
            Link = _isUser ? body : dark ? ShapeUtils.Blend(Theme.Accent, Color.White, 0.4) : ShapeUtils.Blend(Theme.Accent, Color.Black, 0.15),
            CodeBg = dark ? ShapeUtils.Blend(bubble, Color.Black, 0.35) : ShapeUtils.Blend(bubble, Color.White, 0.75),
            CodeHeader = dark ? ShapeUtils.Blend(bubble, Color.Black, 0.55) : ShapeUtils.Blend(bubble, Color.Black, 0.06),
            CodeLabel = Theme.TextMuted,
            InlineCodeBg = dark ? ShapeUtils.Blend(bubble, Color.White, 0.09) : ShapeUtils.Blend(bubble, Color.Black, 0.07),
            Border = ShapeUtils.Blend(bubble, body, 0.22),
            HeaderCell = ShapeUtils.Blend(bubble, body, 0.07),
            QuoteBar = ShapeUtils.Blend(Theme.Accent, bubble, 0.3),
            Keyword = dark ? Color.FromArgb(198, 146, 233) : Color.FromArgb(160, 40, 160),
            String = dark ? Color.FromArgb(152, 195, 121) : Color.FromArgb(40, 130, 50),
            Comment = dark ? Color.FromArgb(128, 134, 150) : Color.FromArgb(125, 130, 140),
            Number = dark ? Color.FromArgb(222, 165, 110) : Color.FromArgb(170, 95, 0),
        };
    }

    private Color FragColor(Frag f, VLine line, Palette p)
    {
        if (f.Kind == FragKind.Code)
            return f.Tok switch
            {
                TokKind.Keyword => p.Keyword,
                TokKind.String => p.String,
                TokKind.Comment => p.Comment,
                TokKind.Number => p.Number,
                _ => p.Body
            };
        if (f.Kind == FragKind.Link) return p.Link;
        if (f.Kind == FragKind.Marker) return p.Muted;
        return line.Muted ? p.Muted : p.Body;
    }

    // code block "Copy" buttons and areas from the last paint (for clicks / context menu)
    private readonly List<(Rectangle Button, Rectangle Block, string Code)> _codeBlocks = new();
    private string? _copiedCode;
    private System.Windows.Forms.Timer? _copiedTimer;

    private const TextFormatFlags DrawFlags =
        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var pal = MakePalette();

        // bubble background
        using (var path = ShapeUtils.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 14))
        using (var brush = new SolidBrush(pal.Bubble))
            g.FillPath(brush, path);

        // tail triangle near the bottom corner (drawn slightly overlapping the bubble)
        using (var tail = new GraphicsPath())
        {
            var tailY = Height - 18;
            if (Alignment == BubbleAlignment.Right)
                tail.AddPolygon(new[]
                {
                    new Point(Width - 8, tailY),
                    new Point(Width + 5, tailY + 9),
                    new Point(Width - 8, tailY + 15)
                });
            else
                tail.AddPolygon(new[]
                {
                    new Point(7, tailY),
                    new Point(-6, tailY + 9),
                    new Point(7, tailY + 15)
                });
            using var tb = new SolidBrush(pal.Bubble);
            g.FillPath(tb, tail);
        }

        if (_typing)
        {
            DrawTypingDots(g);
            return;
        }

        // header: sender + time
        var header = (_isUser ? "You" : "Assistant") + "   ·   " + _time.ToString("HH:mm");
        TextRenderer.DrawText(g, header, HeaderFont,
            new Rectangle(PadH, 3, Width - PadH * 2, HeaderH),
            pal.Header,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        // Content. The layout usually matches already; it is only redone when
        // the parent clamped the bubble narrower than its natural width.
        int inner = Width - PadH * 2;
        if (_doc == null || inner < _doc.NaturalWidth || inner > _doc.Width)
            EnsureLayout(inner);
        var doc = _doc!;

        int ox = PadH, oy = TextTop;
        var clip = e.ClipRectangle;
        int selStart = SelectionStart, selEnd = SelectionEnd;
        using var selBrush = new SolidBrush(Color.FromArgb(_isUser ? 110 : 90, _isUser ? Color.White : Theme.Accent));
        _codeBlocks.Clear();

        foreach (var pb in doc.Blocks)
        {
            int by = oy + pb.Y;
            if (by > clip.Bottom) break;
            if (by + pb.L.Height < clip.Top) continue;

            foreach (var d in pb.L.Decos)
                PaintDeco(g, d, ox, by, inner, pal);

            foreach (var line in pb.L.Lines)
            {
                int ly = by + line.Y;
                if (ly > clip.Bottom) break;
                if (ly + line.H < clip.Top) continue;

                foreach (var f in line.Frags)
                {
                    int fx = ox + f.X;
                    int fy = ly + (line.H - f.Font.Height) / 2;

                    if (f.Kind == FragKind.InlineCode)
                    {
                        using var cb = new SolidBrush(pal.InlineCodeBg);
                        using var cp = ShapeUtils.Rounded(new Rectangle(fx - 3, ly + 1, f.Width + 6, line.H - 2), 4);
                        g.FillPath(cb, cp);
                    }

                    // selection highlight behind the selected part of this fragment
                    int fs = pb.Disp + f.Disp, fe = fs + f.Text.Length;
                    int a = Math.Max(selStart, fs), b = Math.Min(selEnd, fe);
                    if (a < b)
                    {
                        int x1 = fx + PrefixWidth(f, a - fs);
                        int x2 = fx + PrefixWidth(f, b - fs);
                        g.FillRectangle(selBrush, x1, ly, Math.Max(1, x2 - x1), line.H);
                    }

                    TextRenderer.DrawText(g, f.Text, f.Font.F, new Point(fx, fy), FragColor(f, line, pal), DrawFlags);
                }

                // selection that continues past the end of this line: show the line break
                int lineEnd = pb.Disp + line.DispEnd;
                if (selEnd > lineEnd && selStart <= lineEnd && selEnd > selStart)
                    g.FillRectangle(selBrush, ox + line.Right, ly, 5, line.H);
            }
        }
    }

    private void PaintDeco(Graphics g, Deco d, int ox, int by, int inner, Palette pal)
    {
        var r = new Rectangle(ox + d.R.X, by + d.R.Y,
            d.FullWidth ? Math.Max(0, inner - d.R.X) : d.R.Width, d.R.Height);

        switch (d.Kind)
        {
            case DecoKind.CodeBlock:
            {
                using (var path = ShapeUtils.Rounded(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 8))
                {
                    using (var bg = new SolidBrush(pal.CodeBg)) g.FillPath(bg, path);
                    var state = g.Save();
                    g.SetClip(new Rectangle(r.X, r.Y, r.Width, MdLayoutEngine.CodeHeaderH));
                    using (var hb = new SolidBrush(pal.CodeHeader)) g.FillPath(hb, path);
                    g.Restore(state);
                }
                var small = MdFonts.Small.F;
                var lang = d.Lang.Length > 0 ? d.Lang : "code";
                TextRenderer.DrawText(g, lang, small,
                    new Rectangle(r.X + 10, r.Y, r.Width / 2, MdLayoutEngine.CodeHeaderH),
                    pal.CodeLabel, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

                bool copied = _copiedCode != null && _copiedCode == d.Code;
                var label = copied ? "✓ Copied" : "⧉ Copy";
                var size = TextRenderer.MeasureText(label, small);
                var btn = new Rectangle(r.Right - 10 - size.Width, r.Y + 2, size.Width + 6, MdLayoutEngine.CodeHeaderH - 4);
                TextRenderer.DrawText(g, label, small, btn,
                    copied ? Theme.Success : pal.CodeLabel,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                _codeBlocks.Add((btn, r, d.Code));
                break;
            }
            case DecoKind.QuoteBar:
                using (var qb = new SolidBrush(pal.QuoteBar)) g.FillRectangle(qb, r);
                break;
            case DecoKind.Rule:
                using (var rp = new Pen(pal.Border)) g.DrawLine(rp, r.X, r.Y, r.Right, r.Y);
                break;
            case DecoKind.TableHeaderCell:
            case DecoKind.TableCell:
                if (d.Kind == DecoKind.TableHeaderCell)
                    using (var hb = new SolidBrush(pal.HeaderCell)) g.FillRectangle(hb, r);
                using (var tp = new Pen(pal.Border)) g.DrawRectangle(tp, r.X, r.Y, r.Width, r.Height);
                break;
        }
    }

    private static int PrefixWidth(Frag f, int chars)
    {
        chars = Math.Clamp(chars, 0, f.Text.Length);
        if (chars == 0) return 0;
        if (chars == f.Text.Length) return f.Width;
        if (f.Kind == FragKind.Code) return f.Width * chars / f.Text.Length;   // monospace
        return MdMeasure.Raw(f.Font, f.Text[..chars]);
    }

    // ---------- text selection ----------
    //
    // Selection is per bubble and works on the rendered text (the layout's
    // display string): press-drag selects characters, double-click selects
    // a word, Ctrl+A / the context menu select the whole message. Copying
    // maps the selection back to the Markdown source; "Copy as plain text"
    // copies the rendered text instead.

    private static BubbleControl? s_selectedBubble;   // only one bubble shows a selection
    private int _selAnchor, _selCaret;
    private bool _selecting;
    private Point _downPoint;
    private string? _downLink;
    private ContextMenuStrip? _menu;
    private Point _menuPoint;

    private string Display => _doc?.Display ?? "";
    private int SelectionStart => Math.Min(Math.Min(_selAnchor, _selCaret), Display.Length);
    private int SelectionEnd => Math.Min(Display.Length, Math.Max(_selAnchor, _selCaret));
    public bool HasSelection => SelectionEnd > SelectionStart;
    public string SelectedText => HasSelection ? Display[SelectionStart..SelectionEnd] : "";

    /// <summary>
    /// Map a client point to the nearest display-text offset. 'hit' is the
    /// fragment directly under the point, if any (used for links).
    /// </summary>
    private int HitTest(Point p, out Frag? hit)
    {
        hit = null;
        if (_doc == null) return 0;
        int ox = PadH, oy = TextTop;

        PlacedBlock? bestBlock = null;
        VLine? best = null;
        long bestScore = long.MaxValue;
        bool exactRow = false;
        foreach (var pb in _doc.Blocks)
        {
            foreach (var line in pb.L.Lines)
            {
                int top = oy + pb.Y + line.Y, bottom = top + line.H;
                int left = ox + line.X, right = ox + Math.Max(line.Right, line.X + 1);
                long dy = p.Y < top ? top - p.Y : p.Y >= bottom ? p.Y - bottom + 1 : 0;
                long dx = p.X < left ? left - p.X : p.X > right ? p.X - right : 0;
                long score = dy * 100000 + dx;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = line;
                    bestBlock = pb;
                    exactRow = dy == 0;
                }
            }
        }
        if (best == null || bestBlock == null) return 0;

        int abs = bestBlock.Disp;
        int x = p.X - ox;
        foreach (var f in best.Frags)
        {
            if (x < f.X) return abs + f.Disp;
            if (x < f.X + f.Width)
            {
                if (exactRow) hit = f;
                int lo = 0, hi = f.Text.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    if (PrefixWidth(f, mid + 1) <= x - f.X) lo = mid + 1; else hi = mid;
                }
                int k = lo;
                if (k < f.Text.Length)
                {
                    int l = PrefixWidth(f, k), r = PrefixWidth(f, k + 1);
                    if (x - f.X > (l + r) / 2) k++;
                }
                return abs + f.Disp + k;
            }
        }
        return abs + best.DispEnd;
    }

    private void ClearOtherSelection()
    {
        if (s_selectedBubble != null && s_selectedBubble != this && !s_selectedBubble.IsDisposed)
            s_selectedBubble.ClearSelection();
        s_selectedBubble = this;
    }

    public void ClearSelection()
    {
        if (_selAnchor == _selCaret) return;
        _selAnchor = _selCaret = 0;
        Invalidate();
    }

    public void SelectAll()
    {
        ClearOtherSelection();
        _selAnchor = 0;
        _selCaret = Display.Length;
        Invalidate();
    }

    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text.Replace("\n", Environment.NewLine)); } catch { /* clipboard busy */ }
    }

    /// <summary>
    /// Copy the selection as its Markdown source (so it pastes into other
    /// Markdown documents unchanged); falls back to the rendered text.
    /// </summary>
    private void CopySelection()
    {
        if (!HasSelection) return;
        var source = _doc?.SourceFor(_docText ?? _text, SelectionStart, SelectionEnd);
        CopyToClipboard(source ?? SelectedText);
    }

    private void CopySelectionPlain() => CopyToClipboard(SelectedText);

    private void CopyCode(string code)
    {
        CopyToClipboard(code);
        _copiedCode = code;
        _copiedTimer ??= new System.Windows.Forms.Timer { Interval = 1500 };
        _copiedTimer.Stop();
        _copiedTimer.Tick -= CopiedTimerTick;
        _copiedTimer.Tick += CopiedTimerTick;
        _copiedTimer.Start();
        Invalidate();
    }

    private void CopiedTimerTick(object? sender, EventArgs e)
    {
        _copiedTimer?.Stop();
        _copiedCode = null;
        Invalidate();
    }

    private string? CodeAt(Point p)
    {
        foreach (var cb in _codeBlocks)
            if (cb.Block.Contains(p)) return cb.Code;
        return null;
    }

    private void BuildContextMenu()
    {
        _menu = new ContextMenuStrip();
        var copy = new ToolStripMenuItem("Copy", null, (_, _) => CopySelection()) { ShortcutKeyDisplayString = "Ctrl+C" };
        var copyPlain = new ToolStripMenuItem("Copy as plain text", null, (_, _) => CopySelectionPlain());
        var copyCode = new ToolStripMenuItem("Copy code block", null, (_, _) =>
        {
            var code = CodeAt(_menuPoint);
            if (code != null) CopyCode(code);
        });
        var copyAll = new ToolStripMenuItem("Copy message (Markdown)", null, (_, _) => CopyToClipboard(_text));
        var selAll = new ToolStripMenuItem("Select all", null, (_, _) => SelectAll()) { ShortcutKeyDisplayString = "Ctrl+A" };
        _menu.Items.AddRange(new ToolStripItem[] { copy, copyPlain, copyCode, copyAll, new ToolStripSeparator(), selAll });
        _menu.Opening += (_, e) =>
        {
            if (_typing || _text.Length == 0) { e.Cancel = true; return; }
            _menuPoint = PointToClient(Cursor.Position);
            copy.Enabled = HasSelection;
            copyPlain.Enabled = HasSelection;
            copyPlain.Visible = !_isUser;   // user messages are plain text already
            copyCode.Visible = CodeAt(_menuPoint) != null;
            copyAll.Text = _isUser ? "Copy message" : "Copy message (Markdown)";
        };
        ContextMenuStrip = _menu;
    }

    private bool IsWordChar(int i)
    {
        var d = Display;
        return i >= 0 && i < d.Length && (char.IsLetterOrDigit(d[i]) || d[i] == '_');
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_typing || e.Button != MouseButtons.Left) return;
        Focus();

        foreach (var cb in _codeBlocks)
        {
            if (cb.Button.Contains(e.Location))
            {
                CopyCode(cb.Code);
                return;
            }
        }

        ClearOtherSelection();
        int pos = HitTest(e.Location, out var hit);
        _downPoint = e.Location;
        _downLink = hit?.Url;
        if (e.Clicks == 2)
        {
            int a = pos, b = pos;
            if (!IsWordChar(a) && IsWordChar(a - 1)) a--;   // clicked just after a word
            if (IsWordChar(a))
            {
                while (IsWordChar(a - 1)) a--;
                b = a;
                while (IsWordChar(b)) b++;
            }
            _selAnchor = a; _selCaret = b;
            _selecting = false;
            _downLink = null;
        }
        else
        {
            if ((ModifierKeys & Keys.Shift) == 0) _selAnchor = pos;
            _selCaret = pos;
            _selecting = true;
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_typing) return;

        if (_selecting)
        {
            int pos = HitTest(e.Location, out _);
            if (pos != _selCaret)
            {
                _selCaret = pos;
                Invalidate();
            }
            return;
        }

        Cursor cursor = Cursors.Default;
        if (_codeBlocks.Any(cb => cb.Button.Contains(e.Location)))
            cursor = Cursors.Hand;
        else if (e.Y >= TextTop)
        {
            HitTest(e.Location, out var hit);
            cursor = hit?.Url != null ? Cursors.Hand : Cursors.IBeam;
        }
        if (Cursor != cursor) Cursor = cursor;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _selecting = false;
        if (e.Button != MouseButtons.Left || _downLink == null) return;

        // a click (no drag) on a link opens it
        var url = _downLink;
        _downLink = null;
        if (Math.Abs(e.X - _downPoint.X) > 3 || Math.Abs(e.Y - _downPoint.Y) > 3) return;
        HitTest(e.Location, out var hit);
        if (hit?.Url != url) return;
        _selAnchor = _selCaret;
        OpenLink(url);
    }

    private static void OpenLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeMailto) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { /* no handler */ }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.C) || keyData == (Keys.Control | Keys.Insert))
        {
            CopySelection();
            return true;
        }
        if (keyData == (Keys.Control | Keys.A))
        {
            SelectAll();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void DrawTypingDots(Graphics g)
    {
        var cy = Height / 2f;
        for (int i = 0; i < 3; i++)
        {
            var t = Math.Sin((_dotPhase - i * 5) * Math.PI / 15.0);
            var r = 3.5f + Math.Max(0, (float)t) * 2f;
            var alpha = Math.Min(255, (int)(110 + Math.Max(0, t) * 140));
            using var b = new SolidBrush(Color.FromArgb(alpha, Theme.Text));
            g.FillEllipse(b, 26 + i * 18 - r, cy - r, r * 2, r * 2);
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (s_selectedBubble == this) s_selectedBubble = null;
        _typingTimer?.Stop();
        _typingTimer?.Dispose();
        _typingTimer = null;
        _copiedTimer?.Stop();
        _copiedTimer?.Dispose();
        _copiedTimer = null;
        base.OnHandleDestroyed(e);
    }
}

/// <summary>
/// A slim, custom-painted vertical scrollbar that follows the app theme
/// (replaces the stock WinForms scrollbar, which cannot be restyled).
/// Supports dragging the thumb, page clicks above/below the thumb, and
/// reports the scroll position to its parent (ChatPanel) which offsets all
/// child controls itself.
/// </summary>
public class VScrollControl : Control
{
    private bool _dragging;
    private int _dragGrabOffset;   // distance from thumb top to mouse press point

    /// <summary>
    /// Pixel distance scrolled per wheel/text line. One full wheel notch
    /// scrolls WheelLinesPerNotch of these — matching the smooth feel of
    /// ChatPanel.WheelScroll (which shares this constant).
    /// </summary>
    public const int LineStep = 24;

    private const int WheelLinesPerNotch = 3;      // lines per full wheel notch
    private const double WheelDeltaPerLine = 120.0 / WheelLinesPerNotch;

    private double _wheelRemainder;   // fractional lines carried between events

    /// <summary>Raised with the new scroll offset when the user scrolls.</summary>
    public event Action<int>? Scroll;

    /// <summary>Raised when a thumb drag starts (used to disable auto-follow).</summary>
    public event Action? ThumbDragStart;

    /// <summary>Current scroll offset (set by the parent panel).</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ScrollTop { get; set; }

    /// <summary>Track color (resolved on paint so theme switches apply); the thumb is derived from it.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<Color> TrackColor { get; set; } = () => Theme.Bg;

    /// <summary>Maximum scroll offset (content height minus visible height).</summary>
    public int Maximum { get; private set; }

    /// <summary>Preferred thumb length in pixels (before proportional scaling).</summary>
    public int ThumbSize { get; private set; } = 60;

    public VScrollControl()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Width = 14;
        TabStop = false;
    }

    /// <summary>Update the scroll range from the visible/content sizes.</summary>
    public void SetRange(int visible, int content, int preferredThumb)
    {
        Maximum = Math.Max(0, content - visible);
        int minThumb = 40;
        ThumbSize = (Height <= 0 || content <= 0)
            ? Math.Max(0, Height)
            : Math.Clamp((int)((long)preferredThumb * Height / content), minThumb, Height);
        if (ScrollTop > Maximum) ScrollTop = Maximum;
        Invalidate();
    }

    /// <summary>Re-paint with current theme colors.</summary>
    public void Retheme() => Invalidate();

    /// <summary>Map a thumb pixel position back to a scroll offset.</summary>
    public int OffsetForThumbTop(int thumbTop)
    {
        int travel = Height - ThumbSize;
        if (Maximum <= 0 || travel <= 0) return 0;
        return (int)((long)thumbTop * Maximum / travel);
    }

    private Rectangle ThumbRect
    {
        get
        {
            int y = Maximum <= 0 || Height <= ThumbSize
                ? 0
                : (int)((long)ScrollTop * (Height - ThumbSize) / Maximum);
            return new Rectangle(2, y, Width - 4, Math.Min(ThumbSize, Height));
        }
    }

    /// <summary>
    /// Wheel over the scrollbar itself is delivered here (not to ChatPanel),
    /// so scroll directly through the Scroll event. Same smooth step logic as
    /// ChatPanel.WheelScroll, including high-resolution delta accumulation.
    /// Wheel toward the user (Delta &gt; 0) scrolls UP towards older messages.
    /// </summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Delta == 0 || Maximum <= 0) return;

        double lines = -e.Delta / WheelDeltaPerLine;
        _wheelRemainder += lines;

        int whole = (int)Math.Truncate(_wheelRemainder);
        if (whole == 0) return;                        // too small: accumulate

        _wheelRemainder -= whole;
        Scroll?.Invoke(Math.Clamp(ScrollTop + whole * LineStep, 0, Maximum));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (Maximum <= 0) return;

        var thumb = ThumbRect;
        if (thumb.Contains(e.Location))
        {
            _dragging = true;
            _dragGrabOffset = e.Y - thumb.Y;
            ThumbDragStart?.Invoke();
            Capture = true;
        }
        else if (e.Y < thumb.Y)
            Scroll?.Invoke(Math.Max(0, ScrollTop - Height));        // page up
        else
            Scroll?.Invoke(Math.Min(Maximum, ScrollTop + Height));  // page down
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging)
        {
            Cursor = ThumbRect.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
            return;
        }

        int thumbTop = Math.Clamp(e.Y - _dragGrabOffset, 0, Math.Max(0, Height - ThumbSize));
        Scroll?.Invoke(OffsetForThumbTop(thumbTop));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging)
        {
            _dragging = false;
            Capture = false;
        }
    }

    // ---------- painting ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // track: same color as the panel background so it blends in
        var track = TrackColor();
        using (var tb = new SolidBrush(track))
            g.FillRectangle(tb, ClientRectangle);

        if (Maximum <= 0 && ThumbSize >= Height) return;

        // thumb: lightened in dark mode / darkened in light mode; accent while dragging
        bool light = Theme.Mode == Theme.ThemeMode.Light ||
                     (Theme.Mode == Theme.ThemeMode.System && !Theme.IsSystemDarkMode());
        Color thumbColor = _dragging
            ? Theme.Accent
            : light
                ? ShapeUtils.Blend(track, Color.Black, 0.28)
                : ShapeUtils.Blend(track, Color.White, 0.35);

        var r = ThumbRect;
        if (r.Height > 2 && r.Width > 2)
        {
            using var path = ShapeUtils.Rounded(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), r.Width / 2);
            using var b = new SolidBrush(thumbColor);
            g.FillPath(b, path);
        }
    }
}