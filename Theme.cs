using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace OpenAiChat;

/// <summary>
/// Central color palette / typography, following the Windows system theme.
/// Colors resolve dynamically from the OS, so switching the Windows mode
/// (light/dark) at runtime is picked up by the UI (no restart needed).
/// </summary>
public static class Theme
{
    public enum ThemeMode { System, Light, Dark }

    private static readonly object Sync = new();
    private static ThemeMode _mode = ThemeMode.System;
    private static Color? _cachedAccent;

    // Cached Windows dark-mode flag. Colors are read many times per paint, so
    // the registry must NOT be hit on every access; the cache is refreshed only
    // in NotifySystemThemeChanged.
    private static bool? _cachedSystemDark;

    /// <summary>Theme source: follow Windows, or force light/dark (persisted in settings).</summary>
    public static ThemeMode Mode
    {
        get { lock (Sync) return _mode; }
        set
        {
            lock (Sync)
            {
                if (_mode == value) return;
                _mode = value;
                _cachedAccent = null; // accent may change with personalization
            }
            // raise outside the lock: handlers re-theme the whole UI
            AccentChanged?.Invoke();
        }
    }

    /// <summary>Raised when the theme source changes so windows can refresh.</summary>
    public static event Action? AccentChanged;

    /// <summary>
    /// Call when the OS may have changed its theme/accent (SystemEvents watcher
    /// or the polling timer): re-read the system values and notify subscribers
    /// only if something actually changed, so periodic polling does not force
    /// a full repaint of the window every few seconds.
    /// </summary>
    public static void NotifySystemThemeChanged()
    {
        var newDark = ReadRegistryDarkMode() ?? true;
        var newAccent = ReadSystemAccentColor();
        bool changed;
        lock (Sync)
        {
            changed = _cachedSystemDark != newDark
                      || _cachedAccent == null
                      || _cachedAccent.Value.ToArgb() != newAccent.ToArgb();
            _cachedSystemDark = newDark;
            _cachedAccent = newAccent;
        }
        if (changed)
            AccentChanged?.Invoke();
    }

    // ---------- dynamic colors (resolve on every access) ----------

    public static Color Bg          => ApplyMode(Color.FromArgb(23, 24, 31),  Color.FromArgb(244, 245, 249));
    public static Color Panel       => ApplyMode(Color.FromArgb(32, 34, 44),  Color.White);
    public static Color PanelLight  => ApplyMode(Color.FromArgb(43, 46, 59),  Color.FromArgb(238, 239, 244));
    public static Color Text        => ApplyMode(Color.FromArgb(233, 234, 240), Color.FromArgb(28, 30, 40));
    public static Color TextMuted   => ApplyMode(Color.FromArgb(139, 143, 161), Color.FromArgb(110, 115, 133));
    public static Color AiBubble    => ApplyMode(Color.FromArgb(42, 45, 58),  Color.FromArgb(233, 234, 240));
    public static Color UserBubble  => ApplyMode(Blend(Accent, Color.Black, 0.12), Accent);

    public static Color Success     => ApplyMode(Color.FromArgb(72, 199, 123),  Color.FromArgb(30, 150, 84));
    public static Color Warning     => ApplyMode(Color.FromArgb(240, 165, 70),  Color.FromArgb(191, 116, 22));
    public static Color Danger      => ApplyMode(Color.FromArgb(235, 90, 90),   Color.FromArgb(203, 45, 45));

    /// <summary>Accent color taken from the Windows personalization settings.</summary>
    public static Color Accent
    {
        get
        {
            lock (Sync)
            {
                return _cachedAccent ??= ReadSystemAccentColor();
            }
        }
    }

    /// <summary>Fixed default accent for control constructors (before settings load).</summary>
    public static Color AccentStatic => Color.FromArgb(122, 108, 240);

    /// <summary>Header text drawn on top of a user (accent) chat bubble.</summary>
    public static Color UserBubbleHeaderText => ApplyMode(
        Blend(Accent, Color.White, 0.82),
        Color.White);

    private static Color ApplyMode(Color dark, Color light) =>
        Mode == ThemeMode.System
            ? (IsSystemDarkMode() ? dark : light)
            : (Mode == ThemeMode.Dark ? dark : light);

    // ---------- system theme detection ----------

    /// <summary>True when Windows is in dark mode (per current Theme settings).</summary>
    public static bool IsSystemDarkMode()
    {
        // NOTE: explicit parentheses are required — "||" binds tighter than "??",
        // so without them this would parse as "(bool) ?? (bool?)" and fail to compile.
        return Mode == ThemeMode.Dark || SystemDark;
    }

    /// <summary>True when the app is currently rendered dark (honors forced Light/Dark).</summary>
    public static bool IsDark => Mode switch
    {
        ThemeMode.Dark => true,
        ThemeMode.Light => false,
        _ => SystemDark
    };

    /// <summary>Cached Windows "apps use dark theme" flag (registry read once, refreshed on change).</summary>
    private static bool SystemDark
    {
        get
        {
            lock (Sync)
            {
                return _cachedSystemDark ??= ReadRegistryDarkMode() ?? true;
            }
        }
    }

    private static bool? ReadRegistryDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey
                (@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("AppsUseLightTheme");
            if (v is int i) return i == 0;
        }
        catch { /* registry unreadable -> assume dark for safety */ }
        return null;
    }

    // ---------- accent color via DWM api ----------

    private static Color ReadSystemAccentColor()
    {
        try
        {
            // returns HRESULT: 0 (S_OK) on success. opaqueColor != 0 means the
            // user picked an opaque accent -> keep our own default instead.
            if (DwmGetColorizationColor(out var color, out var opaque) == 0 && opaque == 0)
                return Color.FromArgb(unchecked((int)(uint)(color & 0x00FFFFFF)));
            // accent is opaque/custom -> use a sensible default
        }
        catch { }
        return AccentStatic;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetColorizationColor(out int colorizationColor, out int opaqueColor);

    // ---------- dark title bar (DWMWA_USE_IMMERSIVE_DARK_MODE) ----------

    // The native (non-client) title bar is painted by Windows, so app colors
    // never affect it. On Windows 10 2004+ / 11 it follows the app's theme
    // only if the app opts in via DwmSetWindowAttribute — otherwise it stays
    // light even while the client area is dark.
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19; // pre-20H1 builds
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;     // 20H1 and newer

    /// <summary>
    /// Make a form's title bar (and min/max/close buttons) light or dark to
    /// match the current theme. Safe to call repeatedly; requires the form to
    /// have a window handle (call from OnHandleCreated / OnLoad).
    /// </summary>
    public static void ApplyTitleBarMode(Form form)
    {
        if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
        try
        {
            int useDark = IsDark ? 1 : 0;
            int value = useDark;
            // try the modern attribute first, fall back to the old one on older builds
            if (DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE,
                    ref value, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD,
                    ref value, sizeof(int));
            }
        }
        catch { /* DWM unavailable / older Windows -> keep the default caption */ }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr,
        ref int attrValue, int attrSize);

    // ---------- fonts ----------

    // Shared instances: these used to create a new Font on every access and
    // none of them was ever disposed. Never dispose these.
    public static Font UiFont { get; } = new("Segoe UI", 9.5F);
    public static Font TitleFont { get; } = new("Segoe UI Semibold", 14F);

    // ---------- color math ----------

    /// <summary>Linear blend between two colors (t = 0..1).</summary>
    public static Color Blend(Color a, Color b, double t) => Color.FromArgb(
        Math.Clamp((int)(a.R + (b.R - a.R) * t), 0, 255),
        Math.Clamp((int)(a.G + (b.G - a.G) * t), 0, 255),
        Math.Clamp((int)(a.B + (b.B - a.B) * t), 0, 255));
}

internal static class ShapeUtils
{
    /// <summary>Linear blend between two colors (t = 0..1). Delegates to <see cref="Theme"/>.</summary>
    public static Color Blend(Color a, Color b, double t) => Theme.Blend(a, b, t);

    public static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        if (d <= 0 || r.Width <= 0 || r.Height <= 0)
        {
            path.AddRectangle(r);
            path.CloseFigure();
            return path;
        }
        d = Math.Min(d, Math.Min(r.Width, r.Height));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>
/// Flat, rounded button with hover/press states and a color base.
/// </summary>
public class RoundedButton : Button
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius { get; set; } = 9;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BaseColor { get; set; } = Theme.AccentStatic;

    private bool _hover;
    private bool _down;

    public RoundedButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseOverBackColor = Color.Transparent;
        FlatAppearance.MouseDownBackColor = Color.Transparent;
        ForeColor = Color.White;
        BackColor = Theme.AccentStatic;
        Cursor = Cursors.Hand;
        Font = Theme.UiFont;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true;  Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateRegion();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        Color fill;
        if (!Enabled)
            fill = ShapeUtils.Blend(BaseColor, Theme.Bg, 0.55);
        else if (_down)
            fill = ShapeUtils.Blend(BaseColor, Color.Black, 0.18);
        else if (_hover)
            fill = ShapeUtils.Blend(BaseColor, Color.White, 0.14);
        else
            fill = BaseColor;

        using (var path = ShapeUtils.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), CornerRadius))
        using (var brush = new SolidBrush(fill))
            g.FillPath(brush, path);

        TextRenderer.DrawText(g, Text, Font, ClientRectangle,
            Enabled ? ForeColor : ShapeUtils.Blend(ForeColor, Theme.Bg, 0.45),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }

    private void UpdateRegion()
    {
        if (Width <= 0 || Height <= 0) return;
        using var path = ShapeUtils.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), CornerRadius);
        var old = Region;
        Region = new Region(path);
        old?.Dispose();
    }
}
