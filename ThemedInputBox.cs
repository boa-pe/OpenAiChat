using System.Runtime.InteropServices;

namespace OpenAiChat;

/// <summary>
/// Multiline text input with the same slim, theme-colored scrollbar as the
/// chat (VScrollControl). The stock Win32 edit scrollbar cannot be restyled,
/// so the inner TextBox runs without one and this host keeps a VScrollControl
/// in sync with the edit control's first visible line.
/// </summary>
public class ThemedInputBox : Control
{
    private readonly InnerTextBox _box;
    private readonly VScrollControl _scrollbar = new();
    private bool _syncing;

    /// <summary>The wrapped TextBox (text, focus, key events).</summary>
    public TextBox TextBox => _box;

    public ThemedInputBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        _box = new InnerTextBox
        {
            Multiline = true,
            AcceptsReturn = true,
            WordWrap = true,
            ScrollBars = ScrollBars.None,
            BorderStyle = BorderStyle.None
        };
        _box.ScrollStateChanged += SyncScrollbar;
        _box.WheelScroll += lines => ScrollLines(lines);

        _scrollbar.TrackColor = () => Theme.PanelLight;
        _scrollbar.Visible = false;
        _scrollbar.Scroll += value =>
        {
            int lineH = Math.Max(1, _box.LineHeight);
            ScrollToLine((int)Math.Round(value / (double)lineH));
        };

        Controls.Add(_box);
        Controls.Add(_scrollbar);
        Retheme();
    }

    public void Retheme()
    {
        BackColor = Theme.PanelLight;
        _box.BackColor = Theme.PanelLight;
        _box.ForeColor = Theme.Text;
        _scrollbar.Retheme();
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        _box.Focus();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _box.Focus();   // clicks on the padding still focus the text
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        const int pad = 4;
        int sbW = _scrollbar.Width;
        _scrollbar.Bounds = new Rectangle(ClientSize.Width - sbW - 1, 1, sbW, Math.Max(0, ClientSize.Height - 2));
        // text area always leaves room for the scrollbar so wrapping never
        // jumps when it appears/disappears
        _box.Bounds = new Rectangle(pad + 1, pad, Math.Max(1, ClientSize.Width - sbW - pad - 3),
            Math.Max(1, ClientSize.Height - pad * 2));
        SyncScrollbar();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.PanelLight);
        var border = _box.Focused
            ? ShapeUtils.Blend(Theme.PanelLight, Theme.Accent, 0.6)
            : ShapeUtils.Blend(Theme.PanelLight, Theme.Text, 0.18);
        using var pen = new Pen(border);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    // ---------- scroll sync ----------

    private void SyncScrollbar()
    {
        if (_syncing || !_box.IsHandleCreated) return;
        _syncing = true;
        try
        {
            int lineH = Math.Max(1, _box.LineHeight);
            int lines = _box.LineCountWrapped;
            int visible = _box.ClientSize.Height;
            int content = lines * lineH;

            bool needed = content > visible + lineH / 2;
            if (_scrollbar.Visible != needed) _scrollbar.Visible = needed;
            _scrollbar.SetRange(visible, content, visible);
            _scrollbar.ScrollTop = Math.Clamp(_box.FirstVisibleLine * lineH, 0, _scrollbar.Maximum);
            _scrollbar.Invalidate();
        }
        finally { _syncing = false; }
        Invalidate();   // focus border
    }

    private void ScrollLines(int delta)
    {
        ScrollToLine(_box.FirstVisibleLine + delta);
    }

    private void ScrollToLine(int target)
    {
        int lineH = Math.Max(1, _box.LineHeight);
        int maxFirst = Math.Max(0, _box.LineCountWrapped - _box.ClientSize.Height / lineH);
        target = Math.Clamp(target, 0, maxFirst);
        int delta = target - _box.FirstVisibleLine;
        if (delta != 0) _box.LineScroll(delta);
        SyncScrollbar();
    }

    /// <summary>
    /// TextBox that reports when its scroll position or line count may have
    /// changed (typing, caret moves, selection drags, resize, paste) and
    /// converts mouse wheel into line scrolls (an edit control without
    /// WS_VSCROLL ignores the wheel).
    /// </summary>
    private sealed class InnerTextBox : TextBox
    {
        private const int EM_GETFIRSTVISIBLELINE = 0x00CE;
        private const int EM_GETLINECOUNT = 0x00BA;
        private const int EM_LINESCROLL = 0x00B6;
        private const int WM_MOUSEWHEEL = 0x020A;
        private const int WM_PAINT = 0x000F;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_SETCURSOR = 0x0020;

        private const double WheelDeltaPerLine = 40.0;   // 3 lines per notch, like the chat
        private double _wheelRemainder;
        private bool _inQuery;
        private int _lastFirst = -1, _lastCount = -1;

        public event Action? ScrollStateChanged;
        public event Action<int>? WheelScroll;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public int LineHeight => Font.Height;

        public int FirstVisibleLine => Query(EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);

        public int LineCountWrapped => Math.Max(1, Query(EM_GETLINECOUNT, IntPtr.Zero, IntPtr.Zero));

        public void LineScroll(int lines) => Query(EM_LINESCROLL, IntPtr.Zero, (IntPtr)lines);

        private int Query(int msg, IntPtr w, IntPtr l)
        {
            if (!IsHandleCreated) return 0;
            bool prev = _inQuery;
            _inQuery = true;
            try { return (int)(long)SendMessage(Handle, msg, w, l); }
            finally { _inQuery = prev; }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = (short)((long)m.WParam >> 16);
                _wheelRemainder += -delta / WheelDeltaPerLine;
                int whole = (int)Math.Truncate(_wheelRemainder);
                if (whole != 0)
                {
                    _wheelRemainder -= whole;
                    WheelScroll?.Invoke(whole);
                }
                return;
            }

            base.WndProc(ref m);

            if (_inQuery || m.Msg == WM_PAINT || m.Msg == WM_NCHITTEST || m.Msg == WM_SETCURSOR) return;
            if (!IsHandleCreated) return;

            int first = FirstVisibleLine;
            int count = LineCountWrapped;
            if (first != _lastFirst || count != _lastCount)
            {
                _lastFirst = first;
                _lastCount = count;
                ScrollStateChanged?.Invoke();
            }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            _lastFirst = _lastCount = -1;   // visible range changed: force a sync
            ScrollStateChanged?.Invoke();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Parent?.Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Parent?.Invalidate(); }
    }
}
