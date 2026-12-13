namespace OpenAiChat;

/// <summary>
/// Fully custom-drawn, non-editable dropdown (model picker).
///
/// Why a custom control instead of the stock ComboBox?
///  • The stock DropDown combo re-creates its native handle whenever
///    BackColor/ForeColor are reassigned (live theme switches), resetting to
///    system white and losing its text.
///  • Its dropdown list erases items with the system (white) background before
///    owner-draw paints them -> white blink on every mouse hover.
///  • Locating the native list window requires comctl32 v6 (GetComboBoxInfo),
///    which is not exported by comctl32 v5 -> EntryPointNotFoundException.
///
/// This control avoids all three: the box AND the popup list are painted by us
/// with live <see cref="Theme"/> colors on double-buffered surfaces, so there is
/// no native list to blink, no handle to re-create, and no comctl32 dependency.
/// It is intentionally NOT editable — only items from the list can be selected.
/// </summary>
public class ThemedComboBox : Control
{
    private const int ItemHeight = 26;
    private const int MaxPopupHeight = 320;

    private readonly List<string> _items = new();
    private int _selected = -1;
    private DropDownForm? _drop;
    private bool _borderHover;

    /// <summary>Raised when the user picks a different item.</summary>
    public event EventHandler? SelectedIndexChanged;

    /// <summary>Text of the selected item ("" when nothing is selected).</summary>
    public string SelectedText =>
        _selected >= 0 && _selected < _items.Count ? _items[_selected] : "";

    public bool HasSelection => SelectedText.Length > 0;

    /// <summary>Selected item index, or -1 when nothing is selected.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => _selected;
        set => SelectIndex(value, notify: false);
    }

    public ThemedComboBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Size = new Size(Width, 28);
    }

    // ---------- data ----------

    /// <summary>
    /// Replaces the item list. Selection priority: <paramref name="preferred"/>
    /// if present, else keep the current selection if still present, else the
    /// first item (or none). Does NOT touch the server — call only where the
    /// list is actually (re)loaded (connect / manual refresh).
    /// </summary>
    public void SetItems(IEnumerable<string> items, string? preferred = null)
    {
        var current = SelectedText;
        _items.Clear();
        _items.AddRange(items);

        if (_items.Count == 0)
        {
            _selected = -1;
        }
        else if (preferred != null)
        {
            _selected = Math.Max(0, _items.FindIndex(i => i == preferred));
        }
        else if (current.Length > 0)
        {
            var idx = _items.FindIndex(i => i == current);
            _selected = idx >= 0 ? idx : 0;
        }
        else
        {
            _selected = 0;
        }

        CloseDropDown();
        Invalidate();
    }

    public void SelectIndex(int index, bool notify = true)
    {
        if (index < -1 || index >= _items.Count) return;
        if (index == _selected) return;
        _selected = index;
        Invalidate();
        if (notify) SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
    }

    internal IReadOnlyList<string> ItemsView => _items;
    internal int ItemH => ItemHeight;

    // ---------- painting (the box) ----------

    protected override void OnMouseEnter(EventArgs e) { _borderHover = true;  Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _borderHover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        // NOTE: brace-scoped using statements (not `using var`) — a using
        // declaration disposes at the END OF THE BLOCK, so `path` would not be
        // in scope for the second using block below.
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = ShapeUtils.Rounded(rect, 6))
        {
            using (var fill = new SolidBrush(
                _borderHover
                    ? ShapeUtils.Blend(Theme.PanelLight, Theme.Text, 0.06)
                    : Theme.PanelLight))
                g.FillPath(fill, path);

            using (var border = new Pen(ShapeUtils.Blend(Theme.PanelLight, Theme.Text,
                       _borderHover ? 0.45 : 0.28)))
                g.DrawPath(border, path);
        }

        // selected text
        var textRect = new Rectangle(10, 0, Width - 34, Height);
        if (HasSelection)
        {
            TextRenderer.DrawText(g, SelectedText, Font ?? Theme.UiFont, textRect, Theme.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
        else
        {
            TextRenderer.DrawText(g, "— no models —", Font ?? Theme.UiFont, textRect,
                Theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        // chevron arrow
        var cx = Width - 17;
        var cy = Height / 2f;
        using (var pen = new Pen(Theme.TextMuted, 1.6F))
        {
            pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
            pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.DrawLines(pen, new[]
            {
                new PointF(cx - 4, cy - 2),
                new PointF(cx, cy + 2.5F),
                new PointF(cx + 4, cy - 2)
            });
        }
    }

    // ---------- dropdown ----------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
            ToggleDropDown();
    }

    /// <summary>Theme change hook: colors resolve at paint time — just repaint.</summary>
    public void Retheme()
    {
        if (IsDisposed) return;
        Invalidate(true);
        if (_drop != null) _drop.RepaintList();
    }

    // When the list is open, a click on the box first deactivates the popup
    // (which closes it) and only then reaches OnMouseDown. Without this, that
    // same click would immediately re-open the list.
    private long _dropClosedAt;

    private void ToggleDropDown()
    {
        if (_drop != null) { CloseDropDown(); return; }
        if (Environment.TickCount64 - _dropClosedAt < 250) return;
        if (_items.Count == 0) return;

        var listHeight = Math.Min(_items.Count * ItemHeight + 8, MaxPopupHeight);

        _drop = new DropDownForm(this)
        {
            Width = Width,
            Height = listHeight,
            Location = PointToScreen(new Point(0, Height + 2))
        };
        _drop.FormClosed += (_, _) =>
        {
            _drop = null;
            _dropClosedAt = Environment.TickCount64;
            Invalidate();
        };
        _drop.Show(this);
    }

    private void CloseDropDown()
    {
        if (_drop == null) return;
        var d = _drop;
        _drop = null;
        d.Close();
        d.Dispose();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        CloseDropDown();
        base.OnHandleDestroyed(e);
    }

    // =========================================================
    //  Popup form + item list (all custom-painted)
    // =========================================================

    /// <summary>
    /// Borderless popup host. Closes on deactivation (click-away) — clicking
    /// anywhere else raises Deactivate, which dismisses the list.
    /// </summary>
    private sealed class DropDownForm : Form
    {
        private readonly ThemedComboBox _owner;
        private readonly ItemList _list;

        public DropDownForm(ThemedComboBox owner)
        {
            _owner = owner;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Bg;
            Padding = new Padding(4);

            _list = new ItemList(_owner) { Dock = DockStyle.Fill };
            _list.ItemPicked += index =>
            {
                _owner.SelectIndex(index);
                Close();
            };
            Controls.Add(_list);

            // Dismiss when the user clicks or tabs anywhere else.
            Deactivate += (_, _) => Close();
        }

        public void RepaintList() => _list.Invalidate(true);

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Bg);
            base.OnPaint(e);
        }
    }

    /// <summary>Scrollable, hover-highlighting, double-buffered item list.</summary>
    private sealed class ItemList : Control
    {
        private readonly ThemedComboBox _owner;
        private int _hover = -1;
        private int _scroll;

        public event Action<int>? ItemPicked;

        public ItemList(ThemedComboBox owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }

        private int MaxScroll =>
            Math.Max(0, _owner.ItemsView.Count * _owner.ItemH - ClientSize.Height);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            using (var b = new SolidBrush(Theme.Bg))
                g.FillRectangle(b, ClientRectangle);

            var items = _owner.ItemsView;
            var ih = _owner.ItemH;
            var y = -_scroll;
            var clientH = ClientSize.Height; // NOTE: WinForms has no ClientHeight (that's WPF)

            for (int i = 0; i < items.Count; i++, y += ih)
            {
                if (y >= clientH) break;
                if (y + ih <= 0) continue;

                var bounds = new Rectangle(4, y, ClientSize.Width - 8, ih - 2);

                bool hovered = i == _hover;
                bool selected = i == _owner.SelectedIndex;

                // Hovered item uses the accent; the selected item stays subtly
                // tinted so it remains identifiable when not hovered.
                Color bg = hovered
                    ? Theme.Accent
                    : (selected ? ShapeUtils.Blend(Theme.Bg, Theme.Accent, 0.18) : Theme.Bg);
                Color fg = hovered ? Color.White : (selected ? Theme.Accent : Theme.Text);

                using (var brush = new SolidBrush(bg))
                    g.FillRectangle(brush, bounds);

                TextRenderer.DrawText(g, items[i], Font ?? Theme.UiFont, bounds, fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.PreserveGraphicsClipping);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var idx = HitTest(e.Y);
            if (idx != _hover)
            {
                _hover = idx;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hover = -1;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            var idx = HitTest(e.Y);
            if (idx >= 0) ItemPicked?.Invoke(idx);
            base.OnMouseDown(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            _scroll = Math.Clamp(_scroll - Math.Sign(e.Delta) * _owner.ItemH, 0, MaxScroll);
            Invalidate();
            base.OnMouseWheel(e);
        }

        private int HitTest(int yPos)
        {
            var idx = (yPos + _scroll) / _owner.ItemH;
            return idx >= 0 && idx < _owner.ItemsView.Count ? idx : -1;
        }

        protected override void OnResize(EventArgs e)
        {
            _scroll = Math.Clamp(_scroll, 0, MaxScroll);
            base.OnResize(e);
        }
    }
}