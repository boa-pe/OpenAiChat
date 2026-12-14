using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OpenAiChat;

/// <summary>
/// A list box that follows the app theme: theme background, a 1px border
/// (accent while focused), owner-drawn items with a themed selection, and
/// dark native scrollbars in dark mode. Shows <see cref="EmptyText"/> when
/// it has no items: call <see cref="UpdateEmptyState"/> after changing Items.
/// </summary>
public class ThemedListBox : Control
{
    private readonly ListBox _list;

    /// <summary>The wrapped ListBox (items, selection, key events).</summary>
    public ListBox ListBox => _list;

    /// <summary>Muted text shown while the list is empty.</summary>
    /// <summary>
    /// Optional section of an item. A separator line is drawn above an item
    /// whose section differs from the previous item's (items must be kept
    /// grouped by the caller).
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<object, int>? GroupOf { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string EmptyText { get; set; } = "(none)";

    public ThemedListBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        _list = new ListBox
        {
            BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed,
            IntegralHeight = false
        };
        _list.DrawItem += DrawItem;
        _list.HandleCreated += (_, _) => ApplyScrollbarTheme();
        _list.GotFocus += (_, _) => { Invalidate(); _list.Invalidate(); };
        _list.LostFocus += (_, _) => { Invalidate(); _list.Invalidate(); };
        Controls.Add(_list);

        ApplyTheme();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        _list.Font = Font;
        _list.ItemHeight = Font.Height + 8;
    }

    /// <summary>Re-read the theme colors (e.g. after a light/dark switch).</summary>
    public void ApplyTheme()
    {
        BackColor = Theme.PanelLight;
        _list.BackColor = Theme.PanelLight;
        _list.ForeColor = Theme.Text;
        ApplyScrollbarTheme();
        Invalidate();
        _list.Invalidate();
    }

    /// <summary>Hide the list (showing <see cref="EmptyText"/>) when it has no items.</summary>
    public void UpdateEmptyState()
    {
        _list.Visible = _list.Items.Count > 0;
        Invalidate();
        _list.Invalidate();   // separators depend on the neighbours of changed items
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        // inside the 1px border, with a little room so items don't touch it
        _list.Bounds = new Rectangle(2, 2, Math.Max(0, Width - 4), Math.Max(0, Height - 4));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.PanelLight);

        if (!_list.Visible && EmptyText.Length > 0)
        {
            TextRenderer.DrawText(e.Graphics, EmptyText, Font,
                new Rectangle(8, 6, Width - 16, Font.Height + 4), Theme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        var border = _list.Focused ? Theme.Accent : ShapeUtils.Blend(Theme.TextMuted, Theme.PanelLight, 0.55);
        using var pen = new Pen(border);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    private void DrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _list.Items.Count) return;

        bool selected = (e.State & DrawItemState.Selected) != 0;
        var bg = selected
            ? ShapeUtils.Blend(Theme.Accent, Theme.PanelLight, _list.Focused ? 0.35 : 0.65)
            : Theme.PanelLight;
        var fg = selected && _list.Focused ? Color.White : Theme.Text;

        using (var brush = new SolidBrush(bg))
            e.Graphics.FillRectangle(brush, e.Bounds);

        // section separator: a line along the top of the first item of a new section
        if (GroupOf != null && e.Index > 0
            && GroupOf(_list.Items[e.Index]) != GroupOf(_list.Items[e.Index - 1]))
        {
            using var pen = new Pen(ShapeUtils.Blend(Theme.TextMuted, Theme.PanelLight, 0.35));
            e.Graphics.DrawLine(pen, e.Bounds.Left + 4, e.Bounds.Top, e.Bounds.Right - 5, e.Bounds.Top);
        }

        var text = _list.GetItemText(_list.Items[e.Index]);
        var textRect = new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 12, e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, text, _list.Font, textRect, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }

    /// <summary>Dark native scrollbars in dark mode (Windows 10 1809+; ignored elsewhere).</summary>
    private void ApplyScrollbarTheme()
    {
        if (!_list.IsHandleCreated) return;
        try { SetWindowTheme(_list.Handle, Theme.IsDark ? "DarkMode_Explorer" : "Explorer", null); }
        catch { /* uxtheme unavailable -> default scrollbars */ }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? appName, string? idList);
}
