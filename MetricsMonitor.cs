using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace OpenAiChat;

/// <summary>
/// Compact live metrics panel shown to the left of the prompt input:
///  * a ring gauge with the context-window fill (tokens used / context size);
///  * small bars for generation speed, system RAM, GPU VRAM and GPU temperature.
/// Hovering shows a tooltip with the full breakdown (cached / prompt / answer
/// tokens, prompt and generation speed, GPU name and load).
///
/// Token figures come from the server (usage / llama.cpp timings) after each
/// reply; while a reply streams, the answer token count and speed are
/// estimated live from the number of streamed chunks. RAM / GPU values are
/// sampled from this machine every 2 s (GPU rows are hidden without an
/// NVIDIA driver). Colors resolve from Theme on every paint.
/// </summary>
public class MetricsMonitor : Control
{
    // ---------- context / generation state ----------

    private int? _ctxSize;          // context window of the selected model (null = unknown)
    private int _ctxUsed;           // tokens in the context after the last request
    private int _cached, _prompt, _answer;
    private double? _genTps, _promptTps;
    private double _peakTps;

    // live streaming estimate
    private bool _streaming;
    private int _streamBase;        // context used before the reply started
    private int _streamChunks;
    private DateTime _firstChunk;

    // ---------- system sampling ----------

    private SystemSample? _sys;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private bool _sampling;
    private readonly ToolTip _tip = new() { InitialDelay = 300, AutoPopDelay = 20000, ReshowDelay = 100 };
    private string _tipText = "";

    private static readonly Font RingFont = new("Segoe UI Semibold", 10F);
    private static readonly Font SmallFont = new("Segoe UI", 7F);
    private static readonly Font LabelFont = new("Segoe UI", 7F);
    private static readonly Font ValueFont = new("Segoe UI Semibold", 7F);

    public MetricsMonitor()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        _timer.Tick += async (_, _) => await SampleAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _timer.Start();
        _ = SampleAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            _tip.Dispose();
        }
        base.Dispose(disposing);
    }

    private async Task SampleAsync()
    {
        if (_sampling || IsDisposed) return;
        _sampling = true;
        try
        {
            // first NVML init can take a moment: keep it off the UI thread
            var s = await Task.Run(SystemMetrics.Sample);
            if (IsDisposed) return;
            _sys = s;
            Refresh2();
        }
        catch { /* sampling is best effort */ }
        finally { _sampling = false; }
    }

    // ---------- public API (UI thread) ----------

    /// <summary>Context window of the current model; null when the server does not report it.</summary>
    public void SetContextSize(int? size)
    {
        _ctxSize = size is > 0 ? size : null;
        Refresh2();
    }

    /// <summary>New chat: the context is empty again.</summary>
    public void ResetContext()
    {
        _streaming = false;
        _ctxUsed = _cached = _prompt = _answer = 0;
        _genTps = _promptTps = null;
        Refresh2();
    }

    /// <summary>A request is about to be sent.</summary>
    public void BeginGeneration()
    {
        _streaming = true;
        _streamBase = _ctxUsed;
        _streamChunks = 0;
        _answer = 0;
    }

    /// <summary>One streamed content chunk arrived (≈ one token on most servers).</summary>
    public void OnStreamDelta()
    {
        if (!_streaming) return;
        if (_streamChunks == 0) _firstChunk = DateTime.UtcNow;
        _streamChunks++;
        _answer = _streamChunks;
        _ctxUsed = _streamBase + _streamChunks;
        var secs = (DateTime.UtcNow - _firstChunk).TotalSeconds;
        if (_streamChunks > 4 && secs > 0.25)
            _genTps = (_streamChunks - 1) / secs;
        // repaint at most ~10x/s while streaming
        if (_streamChunks % 3 == 0) Refresh2();
    }

    /// <summary>A request finished: apply the server-reported usage when available.</summary>
    public void EndGeneration(ChatUsage? usage)
    {
        if (!_streaming && usage == null) return;   // already finished
        _streaming = false;
        if (usage != null)
        {
            if (usage.PromptTokens is int p)
            {
                _prompt = p - (usage.CachedTokens ?? 0);
                _cached = usage.CachedTokens ?? 0;
                _answer = usage.CompletionTokens ?? _answer;
                _ctxUsed = p + (usage.CompletionTokens ?? _answer);
            }
            else if (usage.CompletionTokens is int c)
            {
                _answer = c;
                _ctxUsed = _streamBase + c;
            }
            if (usage.GenTokensPerSec is double g) _genTps = g;
            if (usage.PromptTokensPerSec is double pp) _promptTps = pp;
        }
        if (_genTps is double t) _peakTps = Math.Max(_peakTps, t);
        Refresh2();
    }

    public void Retheme() => Invalidate();

    private void Refresh2()
    {
        if (IsDisposed) return;
        Invalidate();
        UpdateTooltip();
    }

    // ---------- formatting ----------

    private static string Tok(int n) => n switch
    {
        < 1000 => n.ToString(),
        < 10_000 => (n / 1000.0).ToString("0.0") + "k",
        < 1_000_000 => (n / 1000) + "k",
        _ => (n / 1_000_000.0).ToString("0.0#") + "M"
    };

    private static string Gb(ulong bytes) => (bytes / 1073741824.0).ToString("0.0");

    private static Color LevelColor(double frac) =>
        frac < 0.75 ? Theme.Success : frac < 0.9 ? Theme.Warning : Theme.Danger;

    private void UpdateTooltip()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("Context: ").Append(Tok(_ctxUsed));
        if (_ctxSize is int size)
            sb.Append(" / ").Append(Tok(size)).Append($"  ({100.0 * _ctxUsed / size:0.0}%)");
        else
            sb.Append("  (context size unknown)");
        sb.AppendLine();
        sb.AppendLine($"   Cached: {_cached:N0}   Prompt: {_prompt:N0}   Answer: {_answer:N0}");
        if (_promptTps is double pt) sb.AppendLine($"Prompt processing: {pt:0.0} tok/s");
        if (_genTps is double gt) sb.AppendLine($"Generation: {gt:0.0} tok/s{(_streaming ? " (live estimate)" : "")}");

        if (_sys is { } s)
        {
            if (s.RamTotal > 0) sb.AppendLine($"System RAM: {Gb(s.RamUsed)} / {Gb(s.RamTotal)} GB");
            if (s.VramTotal is ulong vt) sb.AppendLine($"VRAM: {Gb(s.VramUsed ?? 0)} / {Gb(vt)} GB");
            if (s.GpuTempC is int tc) sb.Append($"GPU: {tc} °C");
            if (s.GpuUtilPct is int u) sb.Append($", load {u}%");
            if (s.GpuTempC != null || s.GpuUtilPct != null) sb.AppendLine();
            if (s.GpuName != null) sb.AppendLine(s.GpuName);
        }
        sb.Append("RAM / GPU values are from this computer.");

        var text = sb.ToString();
        if (text != _tipText)
        {
            _tipText = text;
            _tip.SetToolTip(this, text);
        }
    }

    // ---------- painting ----------

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Theme.Panel);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var cardColor = Theme.PanelLight;
        using (var card = ShapeUtils.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 10))
        using (var cb = new SolidBrush(cardColor))
            g.FillPath(cb, card);

        var track = Theme.IsDark
            ? ShapeUtils.Blend(cardColor, Color.White, 0.10)
            : ShapeUtils.Blend(cardColor, Color.Black, 0.10);

        // ---- ring: context fill ----
        int d = Math.Min(Height - 12, 60);
        var ring = new Rectangle(8, (Height - d) / 2, d, d);
        const float stroke = 5f;
        var arc = RectangleF.Inflate(ring, -stroke / 2, -stroke / 2);
        const float start = 135f, sweep = 270f;   // open at the bottom
        using (var tp = new Pen(track, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(tp, arc, start, sweep);

        string center, caption;
        if (_ctxSize is int size)
        {
            double frac = Math.Clamp((double)_ctxUsed / size, 0, 1);
            if (frac > 0)
            {
                using var fp = new Pen(LevelColor(frac), stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(fp, arc, start, Math.Max(1f, (float)(sweep * frac)));
            }
            double pct = 100.0 * _ctxUsed / size;
            center = pct > 0 && pct < 10 ? pct.ToString("0.0") + "%" : pct.ToString("0") + "%";
            caption = $"{Tok(_ctxUsed)}/{Tok(size)}";
        }
        else
        {
            center = Tok(_ctxUsed);
            caption = "ctx ?";
        }

        var text = Theme.Text;
        var muted = Theme.TextMuted;
        TextRenderer.DrawText(g, center, RingFont,
            new Rectangle(ring.X - 4, ring.Y + d / 2 - 12, d + 8, 20), text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, caption, SmallFont,
            new Rectangle(ring.X - 8, ring.Bottom - 15, d + 16, 14), muted,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        // ---- bars ----
        var rows = new List<(string Label, string Value, double Frac, Color Color)>();
        double peak = Math.Max(_peakTps, _genTps ?? 0);
        rows.Add(("Speed",
            _genTps is double tps ? $"{tps:0.0} tok/s" : "–",
            peak > 0 && _genTps is double t2 ? t2 / peak : 0,
            Theme.Accent));

        if (_sys is { } s)
        {
            if (s.RamTotal > 0)
            {
                double f = (double)s.RamUsed / s.RamTotal;
                rows.Add(("RAM", $"{Gb(s.RamUsed)}/{Gb(s.RamTotal)} GB", f, LevelColor(f)));
            }
            if (s.VramTotal is ulong vt && vt > 0)
            {
                double f = (double)(s.VramUsed ?? 0) / vt;
                rows.Add(("VRAM", $"{Gb(s.VramUsed ?? 0)}/{Gb(vt)} GB", f, LevelColor(f)));
            }
            if (s.GpuTempC is int c)
            {
                var col = c < 70 ? Theme.Success : c < 83 ? Theme.Warning : Theme.Danger;
                var label = s.GpuUtilPct is int u ? $"GPU {u}%" : "GPU";
                rows.Add((label, $"{c} °C", Math.Clamp(c / 100.0, 0, 1), col));
            }
        }

        int x = ring.Right + 10, right = Width - 10;
        int top = 5, avail = Height - 10;
        int rowH = avail / Math.Max(rows.Count, 3);
        int y = top + (avail - rowH * rows.Count) / 2;
        foreach (var r in rows)
        {
            int textH = rowH - 4;
            TextRenderer.DrawText(g, r.Label, LabelFont, new Rectangle(x, y, right - x, textH), muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, r.Value, ValueFont, new Rectangle(x, y, right - x, textH), text,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

            var bar = new Rectangle(x, y + textH, right - x, 3);
            using (var tb = new SolidBrush(track)) FillPill(g, tb, bar);
            int w = (int)Math.Round(bar.Width * Math.Clamp(r.Frac, 0, 1));
            if (w > 0)
                using (var fb = new SolidBrush(r.Color)) FillPill(g, fb, new Rectangle(bar.X, bar.Y, Math.Max(w, 3), bar.Height));
            y += rowH;
        }
    }

    private static void FillPill(Graphics g, Brush b, Rectangle r)
    {
        using var p = ShapeUtils.Rounded(r, r.Height / 2);
        g.FillPath(b, p);
    }
}
