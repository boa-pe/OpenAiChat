using System.Text;
using System.Text.RegularExpressions;

namespace OpenAiChat;

// Lightweight Markdown rendering for chat bubbles:
//  * MarkdownParser  - block structure (paragraphs, headings, lists, quotes,
//                      fenced code, rules, GFM tables)
//  * InlineParser    - emphasis, strikethrough, inline code, links, autolinks
//  * Highlighter     - small generic syntax highlighter for code blocks
//  * MdLayoutEngine  - wraps everything into positioned lines/fragments that
//                      BubbleControl paints and hit-tests (for selection).
//
// Every block is laid out independently and cached by its source text, so
// while a reply streams only the last (growing) block is laid out again.
// The layout also builds a plain "display" string (what the user sees);
// text selection works on offsets into that string. Every display char
// keeps its offset in the Markdown source (SrcText), so a copied selection
// can be turned back into the original Markdown (DocLayout.SourceFor).

// =====================================================================
//  Source-mapped text
// =====================================================================

/// <summary>
/// A string plus, for every char, its offset in the original message.
/// Everything the parser produces is sliced from these, so each rendered
/// character can be traced back to the Markdown source (copying a
/// selection copies the source, not the rendered text).
/// </summary>
internal readonly struct SrcText
{
    public readonly string Text;
    public readonly int[] Map;
    public readonly int Pos;   // source offset of the start (valid also when empty)

    public SrcText(string text, int[] map, int pos)
    {
        Text = text;
        Map = map;
        Pos = pos;
    }

    public int Length => Text.Length;

    /// <summary>Source offset just past the last char.</summary>
    public int End => Map.Length > 0 ? Map[^1] + 1 : Pos;

    public static SrcText Of(string src, int start, int length)
    {
        var map = new int[length];
        for (int k = 0; k < length; k++) map[k] = start + k;
        return new SrcText(src.Substring(start, length), map, start);
    }

    public SrcText Slice(int start, int length)
    {
        int pos = start < Map.Length ? Map[start] : End;
        var m = new int[length];
        Array.Copy(Map, start, m, 0, length);
        return new SrcText(Text.Substring(start, length), m, pos);
    }

    public SrcText Slice(int start) => Slice(start, Length - start);

    public SrcText Trim()
    {
        int a = 0, b = Length;
        while (a < b && char.IsWhiteSpace(Text[a])) a++;
        while (b > a && char.IsWhiteSpace(Text[b - 1])) b--;
        return Slice(a, b - a);
    }

    public SrcText TrimStart()
    {
        int a = 0;
        while (a < Length && char.IsWhiteSpace(Text[a])) a++;
        return Slice(a);
    }

    /// <summary>Tabs become 4 spaces (all mapped to the tab's source offset).</summary>
    public SrcText ExpandTabs()
    {
        if (Text.IndexOf('\t') < 0) return this;
        var sb = new StringBuilder();
        var m = new List<int>();
        for (int k = 0; k < Length; k++)
        {
            if (Text[k] == '\t')
            {
                sb.Append("    ");
                for (int r = 0; r < 4; r++) m.Add(Map[k]);
            }
            else
            {
                sb.Append(Text[k]);
                m.Add(Map[k]);
            }
        }
        return new SrcText(sb.ToString(), m.ToArray(), Pos);
    }
}

// =====================================================================
//  Block model + parser
// =====================================================================

internal enum MdBlockKind { Paragraph, Heading, ListItem, Quote, Code, Rule, Table }

internal sealed class MdBlock
{
    public MdBlockKind Kind;
    public string Raw = "";                      // cache key (kind + exact source)
    public int SrcStart, SrcEnd;                 // source range of the whole block
    public readonly List<SrcText> Lines = new(); // paragraph / list / code lines
    public bool Plain;                           // paragraph without inline markdown
    public int Level;                            // heading level or list nesting
    public SrcText Marker;                       // list marker as written ("-", "1.")
    public bool Ordered;
    public bool? Task;                           // task list checkbox
    public string Lang = "";                     // code fence info
    public List<MdBlock> Children = new();       // quote content
    public readonly List<List<SrcText>> Rows = new();         // table, row 0 = header
    public readonly List<HorizontalAlignment> Align = new();
}

internal sealed class MarkdownParser
{
    private static readonly TimeSpan Rt = TimeSpan.FromMilliseconds(250);
    private static readonly Regex HeadingRx = new(@"^(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$", RegexOptions.None, Rt);
    private static readonly Regex RuleRx = new(@"^([-*_])([ \t]*\1){2,}[ \t]*$", RegexOptions.None, Rt);
    private static readonly Regex ListRx = new(@"^([ \t]*)([-*+]|\d{1,9}[.)])(?:[ \t]+(.*))?$", RegexOptions.None, Rt);
    private static readonly Regex TableSepRx = new(@"^[ \t]*\|?[ \t]*:?-+:?[ \t]*(\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.None, Rt);

    private readonly string _src;

    private MarkdownParser(string src) => _src = src;

    public static List<MdBlock> Parse(string text, bool markdown)
    {
        var lines = new List<SrcText>();
        int start = 0;
        while (true)
        {
            int nl = text.IndexOf('\n', start);
            if (nl < 0) { lines.Add(SrcText.Of(text, start, text.Length - start)); break; }
            lines.Add(SrcText.Of(text, start, nl - start));
            start = nl + 1;
        }

        var blocks = new List<MdBlock>();
        if (!markdown)
        {
            // plain text: one paragraph, every line kept (including blank ones)
            var b = new MdBlock { Kind = MdBlockKind.Paragraph, Plain = true, SrcStart = 0, SrcEnd = text.Length, Raw = "p" + text };
            b.Lines.AddRange(lines);
            blocks.Add(b);
            return blocks;
        }
        new MarkdownParser(text).ParseLines(lines, blocks);
        return blocks;
    }

    /// <summary>Set the block's source range and cache key from lines[first..end).</summary>
    private void Finish(MdBlock b, List<SrcText> lines, int first, int end, string prefix, List<MdBlock> blocks)
    {
        b.SrcStart = lines[first].Pos;
        b.SrcEnd = Math.Max(b.SrcStart, lines[end - 1].End);
        b.Raw = prefix + _src.Substring(b.SrcStart, b.SrcEnd - b.SrcStart);
        blocks.Add(b);
    }

    private void ParseLines(List<SrcText> lines, List<MdBlock> blocks)
    {
        var listIndents = new Stack<int>();
        int i = 0;
        while (i < lines.Count)
        {
            var line = lines[i];
            var t = line.Trim();
            if (t.Length == 0) { i++; continue; }

            if (IsFence(t.Text, out char fc, out int flen, out string lang))
            {
                listIndents.Clear();
                i = ParseCode(lines, i, fc, flen, lang, blocks);
                continue;
            }

            var lm = RuleRx.IsMatch(t.Text) ? null : ListRx.Match(line.Text);
            if (lm != null && lm.Success)
            {
                i = ParseListItem(lines, i, lm, listIndents, blocks);
                continue;
            }
            listIndents.Clear();

            var hm = HeadingRx.Match(t.Text);
            if (hm.Success)
            {
                var b = new MdBlock { Kind = MdBlockKind.Heading, Level = hm.Groups[1].Length };
                b.Lines.Add(t.Slice(hm.Groups[2].Index, hm.Groups[2].Length));
                Finish(b, lines, i, i + 1, "H", blocks);
                i++;
                continue;
            }
            if (RuleRx.IsMatch(t.Text))
            {
                Finish(new MdBlock { Kind = MdBlockKind.Rule }, lines, i, i + 1, "R", blocks);
                i++;
                continue;
            }
            if (IsTableStart(lines, i)) { i = ParseTable(lines, i, blocks); continue; }
            if (t.Text[0] == '>') { i = ParseQuote(lines, i, blocks); continue; }

            i = ParseParagraph(lines, i, blocks);
        }
    }

    // ---------- fenced code ----------

    private static bool IsFence(string t, out char fc, out int len, out string lang)
    {
        fc = '\0'; len = 0; lang = "";
        if (t.Length < 3 || (t[0] != '`' && t[0] != '~')) return false;
        char c = t[0];
        int n = 0;
        while (n < t.Length && t[n] == c) n++;
        if (n < 3) return false;
        var info = t[n..].Trim();
        if (c == '`' && info.Contains('`')) return false;
        fc = c; len = n;
        int sp = info.IndexOfAny(new[] { ' ', '\t', '{' });
        lang = (sp >= 0 ? info[..sp] : info).Trim();
        return true;
    }

    private static bool IsClosingFence(string t, char fc, int len)
    {
        if (t.Length < len) return false;
        foreach (var ch in t) if (ch != fc) return false;
        return true;
    }

    private int ParseCode(List<SrcText> lines, int i, char fc, int flen, string lang, List<MdBlock> blocks)
    {
        int indent = LeadingWidth(lines[i].Text);
        var b = new MdBlock { Kind = MdBlockKind.Code, Lang = lang };
        int j = i + 1;
        bool closed = false;
        while (j < lines.Count)
        {
            var l = lines[j];
            j++;
            if (IsClosingFence(l.Text.Trim(), fc, flen)) { closed = true; break; }
            b.Lines.Add(StripIndent(l, indent));
        }
        // a reply that is still streaming may end with an empty line
        if (!closed && b.Lines.Count > 0 && b.Lines[^1].Length == 0)
            b.Lines.RemoveAt(b.Lines.Count - 1);
        if (b.Lines.Count == 0) b.Lines.Add(lines[i].Slice(lines[i].Length));
        Finish(b, lines, i, j, "C", blocks);
        return j;
    }

    private static int LeadingWidth(string l)
    {
        int w = 0;
        foreach (var ch in l)
        {
            if (ch == ' ') w++;
            else if (ch == '\t') w += 4;
            else break;
        }
        return w;
    }

    private static SrcText StripIndent(SrcText l, int indent)
    {
        int k = 0;
        while (k < l.Length && k < indent && l.Text[k] == ' ') k++;
        return l.Slice(k);
    }

    // ---------- lists ----------

    private int ParseListItem(List<SrcText> lines, int i, Match lm, Stack<int> indents, List<MdBlock> blocks)
    {
        var line = lines[i];
        int indent = LeadingWidth(lm.Groups[1].Value);
        while (indents.Count > 0 && indents.Peek() > indent) indents.Pop();
        if (indents.Count == 0 || indents.Peek() < indent) indents.Push(indent);

        var g2 = lm.Groups[2];
        var g3 = lm.Groups[3];
        var marker = line.Slice(g2.Index, g2.Length);
        var content = g3.Success ? line.Slice(g3.Index, g3.Length) : line.Slice(line.Length);
        var b = new MdBlock
        {
            Kind = MdBlockKind.ListItem,
            Level = Math.Min(indents.Count - 1, 6),
            Ordered = char.IsDigit(marker.Text[0]),
            Marker = marker
        };
        var ct = content.Text;
        if (ct.StartsWith("[ ]") && (ct.Length == 3 || ct[3] == ' '))
        { b.Task = false; content = content.Slice(Math.Min(4, ct.Length)); }
        else if ((ct.StartsWith("[x]") || ct.StartsWith("[X]")) && (ct.Length == 3 || ct[3] == ' '))
        { b.Task = true; content = content.Slice(Math.Min(4, ct.Length)); }
        b.Lines.Add(content.Trim());

        // continuation lines: indented deeper than the marker, not a new block
        int j = i + 1;
        while (j < lines.Count)
        {
            var l = lines[j];
            if (l.Text.Trim().Length == 0 || IsBlockStart(lines, j) || LeadingWidth(l.Text) <= indent) break;
            b.Lines.Add(l.Trim());
            j++;
        }
        Finish(b, lines, i, j, "L" + b.Level + "|", blocks);
        return j;
    }

    // ---------- tables ----------

    private static bool IsTableStart(List<SrcText> lines, int i) =>
        i + 1 < lines.Count && lines[i].Text.Contains('|') && lines[i + 1].Text.Contains('|') &&
        lines[i + 1].Text.Contains('-') && TableSepRx.IsMatch(lines[i + 1].Text);

    private int ParseTable(List<SrcText> lines, int i, List<MdBlock> blocks)
    {
        var b = new MdBlock { Kind = MdBlockKind.Table };
        var header = SplitRow(lines[i]);
        b.Rows.Add(header);
        foreach (var cell in SplitRow(lines[i + 1]))
        {
            var s = cell.Text;
            bool l = s.StartsWith(':'), r = s.EndsWith(':');
            b.Align.Add(l && r ? HorizontalAlignment.Center : r ? HorizontalAlignment.Right : HorizontalAlignment.Left);
        }
        int j = i + 2;
        while (j < lines.Count && lines[j].Text.Contains('|') && lines[j].Text.Trim().Length > 0)
        {
            b.Rows.Add(SplitRow(lines[j]));
            j++;
        }
        int cols = header.Count;
        foreach (var row in b.Rows)
        {
            while (row.Count < cols) row.Add(lines[i].Slice(lines[i].Length));
            if (row.Count > cols) row.RemoveRange(cols, row.Count - cols);
        }
        while (b.Align.Count < cols) b.Align.Add(HorizontalAlignment.Left);
        Finish(b, lines, i, j, "T", blocks);
        return j;
    }

    private static List<SrcText> SplitRow(SrcText line)
    {
        var t = line.Trim();
        if (t.Text.StartsWith('|')) t = t.Slice(1);
        if (t.Text.EndsWith('|') && !t.Text.EndsWith("\\|")) t = t.Slice(0, t.Length - 1);

        var cells = new List<SrcText>();
        var sb = new StringBuilder();
        var map = new List<int>();
        int cellPos = t.Pos;
        void Cell(int nextPos)
        {
            cells.Add(new SrcText(sb.ToString(), map.ToArray(), cellPos).Trim());
            sb.Clear();
            map.Clear();
            cellPos = nextPos;
        }

        bool inCode = false;
        for (int k = 0; k < t.Length; k++)
        {
            char c = t.Text[k];
            if (c == '\\' && k + 1 < t.Length && t.Text[k + 1] == '|')
            {
                sb.Append('|');
                map.Add(t.Map[k + 1]);
                k++;
                continue;
            }
            if (c == '`') inCode = !inCode;
            if (c == '|' && !inCode) { Cell(t.Map[k] + 1); continue; }
            sb.Append(c);
            map.Add(t.Map[k]);
        }
        Cell(t.End);
        return cells;
    }

    // ---------- quotes / paragraphs ----------

    private int ParseQuote(List<SrcText> lines, int i, List<MdBlock> blocks)
    {
        var inner = new List<SrcText>();
        int j = i;
        while (j < lines.Count)
        {
            var t = lines[j].TrimStart();
            if (!t.Text.StartsWith('>')) break;
            var s = t.Slice(1);
            if (s.Text.StartsWith(' ')) s = s.Slice(1);
            inner.Add(s);
            j++;
        }
        var b = new MdBlock { Kind = MdBlockKind.Quote };
        ParseLines(inner, b.Children);
        Finish(b, lines, i, j, "Q", blocks);
        return j;
    }

    private int ParseParagraph(List<SrcText> lines, int i, List<MdBlock> blocks)
    {
        var b = new MdBlock { Kind = MdBlockKind.Paragraph };
        b.Lines.Add(lines[i].Trim());
        int j = i + 1;
        while (j < lines.Count && lines[j].Text.Trim().Length > 0 && !IsBlockStart(lines, j))
        {
            b.Lines.Add(lines[j].Trim());   // every newline is a hard break (chat style)
            j++;
        }
        Finish(b, lines, i, j, "P", blocks);
        return j;
    }

    private static bool IsBlockStart(List<SrcText> lines, int j)
    {
        var t = lines[j].Text.Trim();
        if (t.Length == 0) return false;
        return IsFence(t, out _, out _, out _) || t[0] == '>' || HeadingRx.IsMatch(t) ||
               RuleRx.IsMatch(t) || ListRx.IsMatch(lines[j].Text) || IsTableStart(lines, j);
    }
}

// =====================================================================
//  Inline parser
// =====================================================================

[Flags]
internal enum MdStyle { None = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8 }

/// <summary>Styled text; Src holds the source offset of every char.</summary>
internal readonly record struct MdRun(string Text, int[] Src, MdStyle Style, string? Url);

internal static class InlineParser
{
    public static List<MdRun> Parse(SrcText s, MdStyle baseStyle = MdStyle.None)
    {
        var o = new List<MdRun>();
        ParseInto(s.ExpandTabs(), baseStyle, null, o, 0);
        return o;
    }

    private static void ParseInto(SrcText src, MdStyle st, string? url, List<MdRun> o, int depth)
    {
        var s = src.Text;
        var sb = new StringBuilder();
        var sm = new List<int>();
        void Flush()
        {
            if (sb.Length == 0) return;
            o.Add(new MdRun(sb.ToString(), sm.ToArray(), st, url));
            sb.Clear();
            sm.Clear();
        }
        void Lit(int from, int count)
        {
            sb.Append(s, from, count);
            for (int k = 0; k < count; k++) sm.Add(src.Map[from + k]);
        }
        void Emit(SrcText piece, MdStyle style, string? u)
        {
            Flush();
            if (piece.Length > 0) o.Add(new MdRun(piece.Text, piece.Map, style, u));
        }

        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];

            // backslash escape: show the escaped char (mapped to its own source)
            if (c == '\\' && i + 1 < s.Length && (char.IsPunctuation(s[i + 1]) || char.IsSymbol(s[i + 1])))
            {
                Lit(i + 1, 1);
                i += 2;
                continue;
            }

            // inline code: `code` / ``code with ` inside``
            if (c == '`')
            {
                int n = RunLength(s, i, '`');
                int close = FindExactRun(s, i + n, '`', n);
                if (close >= 0)
                {
                    var code = src.Slice(i + n, close - i - n);
                    if (code.Length >= 2 && code.Text[0] == ' ' && code.Text[^1] == ' ' && code.Text.Trim().Length > 0)
                        code = code.Slice(1, code.Length - 2);
                    Emit(code, st | MdStyle.Code, url);
                    i = close + n;
                    continue;
                }
                Lit(i, n);
                i += n;
                continue;
            }

            // emphasis / strikethrough
            if ((c == '*' || c == '_' || c == '~') && depth < 8)
            {
                int n = RunLength(s, i, c);
                int use = c == '~' ? 2 : n;
                bool canOpen = use <= 3 && (c != '~' || n == 2) &&
                               i + n < s.Length && !char.IsWhiteSpace(s[i + n]) &&
                               (c != '_' || i == 0 || !char.IsLetterOrDigit(s[i - 1]));
                if (canOpen)
                {
                    int close = FindCloser(s, i + n, c, use);
                    if (close > i + n)
                    {
                        Flush();
                        var style = c == '~' ? MdStyle.Strike
                            : use == 1 ? MdStyle.Italic
                            : use == 2 ? MdStyle.Bold
                            : MdStyle.Bold | MdStyle.Italic;
                        ParseInto(src.Slice(i + n, close - i - n), st | style, url, o, depth + 1);
                        i = close + use;
                        continue;
                    }
                }
                Lit(i, n);
                i += n;
                continue;
            }

            // [text](url) and ![alt](url)
            if ((c == '[' || (c == '!' && i + 1 < s.Length && s[i + 1] == '[')) && url == null)
            {
                int start = c == '!' ? i + 1 : i;
                if (TryLink(s, start, out int textEnd, out int end, out string href))
                {
                    Flush();
                    var label = src.Slice(start + 1, textEnd - start - 1);
                    if (label.Length == 0)
                    {
                        // empty label: show the URL itself
                        int hrefAt = s.IndexOf(href, textEnd, StringComparison.Ordinal);
                        label = hrefAt >= 0 ? src.Slice(hrefAt, href.Length) : label;
                    }
                    ParseInto(label, st, href, o, depth + 1);
                    i = end;
                    continue;
                }
            }

            // <https://...> and bare http(s):// / www. autolinks
            if (url == null)
            {
                if (c == '<' && (Starts(s, i + 1, "http://") || Starts(s, i + 1, "https://")))
                {
                    int gt = s.IndexOf('>', i + 1);
                    if (gt > 0 && s.IndexOf(' ', i + 1, gt - i - 1) < 0)
                    {
                        var u = src.Slice(i + 1, gt - i - 1);
                        Emit(u, st, u.Text);
                        i = gt + 1;
                        continue;
                    }
                }
                if ((i == 0 || !char.IsLetterOrDigit(s[i - 1])) &&
                    (Starts(s, i, "http://") || Starts(s, i, "https://") || Starts(s, i, "www.")))
                {
                    int e = i;
                    while (e < s.Length && !char.IsWhiteSpace(s[e]) && s[e] != '<' && s[e] != '>' && s[e] != '"') e++;
                    // trim trailing punctuation; keep a ')' only when it closes a '(' in the URL
                    while (e > i)
                    {
                        char last = s[e - 1];
                        if (".,;:!?'*_~".IndexOf(last) >= 0) { e--; continue; }
                        if (last == ')' && s.Substring(i, e - i).Count(ch => ch == '(') <
                                           s.Substring(i, e - i).Count(ch => ch == ')')) { e--; continue; }
                        break;
                    }
                    var u = src.Slice(i, e - i);
                    if (u.Length > 8)
                    {
                        Emit(u, st, u.Text.StartsWith("www.") ? "https://" + u.Text : u.Text);
                        i = e;
                        continue;
                    }
                }
            }

            // HTML line breaks some models emit inside tables
            if (c == '<' && (Starts(s, i, "<br>") || Starts(s, i, "<br/>") || Starts(s, i, "<br />")))
            {
                sb.Append(' ');
                sm.Add(src.Map[i]);
                i = s.IndexOf('>', i) + 1;
                continue;
            }

            Lit(i, 1);
            i++;
        }
        Flush();
    }

    private static bool Starts(string s, int i, string p) =>
        i >= 0 && i + p.Length <= s.Length && string.CompareOrdinal(s, i, p, 0, p.Length) == 0;

    private static int RunLength(string s, int i, char c)
    {
        int n = 0;
        while (i + n < s.Length && s[i + n] == c) n++;
        return n;
    }

    /// <summary>Next run of exactly n backticks at or after 'from'.</summary>
    private static int FindExactRun(string s, int from, char c, int n)
    {
        int j = from;
        while (j < s.Length)
        {
            if (s[j] == c)
            {
                int m = RunLength(s, j, c);
                if (m == n) return j;
                j += m;
            }
            else j++;
        }
        return -1;
    }

    /// <summary>Closing delimiter run of exactly 'use' chars, not preceded by whitespace.</summary>
    private static int FindCloser(string s, int from, char c, int use)
    {
        int j = from;
        while (j < s.Length)
        {
            char ch = s[j];
            if (ch == '`')
            {
                // skip inline code spans so delimiters inside them do not close
                int n = RunLength(s, j, '`');
                int close = FindExactRun(s, j + n, '`', n);
                j = close >= 0 ? close + n : j + n;
                continue;
            }
            if (ch == c)
            {
                int m = RunLength(s, j, c);
                bool ok = m == use && !char.IsWhiteSpace(s[j - 1]) &&
                          (c != '_' || j + m >= s.Length || !char.IsLetterOrDigit(s[j + m]));
                if (ok) return j;
                j += m;
                continue;
            }
            j++;
        }
        return -1;
    }

    private static bool TryLink(string s, int open, out int textEnd, out int end, out string href)
    {
        textEnd = end = -1;
        href = "";
        int depth = 0;
        int k = open;
        for (; k < s.Length; k++)
        {
            if (s[k] == '\\') { k++; continue; }
            if (s[k] == '[') depth++;
            else if (s[k] == ']' && --depth == 0) break;
        }
        if (k >= s.Length || k + 1 >= s.Length || s[k + 1] != '(') return false;
        textEnd = k;
        int p = k + 2, pd = 1;
        int q = p;
        for (; q < s.Length; q++)
        {
            if (s[q] == '(') pd++;
            else if (s[q] == ')' && --pd == 0) break;
        }
        if (q >= s.Length) return false;
        var target = s.Substring(p, q - p).Trim();
        int sp = target.IndexOf(' ');
        if (sp > 0) target = target[..sp];           // drop an optional "title"
        target = target.Trim('<', '>');
        if (target.Length == 0) return false;
        href = target;
        end = q + 1;
        return true;
    }
}

// =====================================================================
//  Syntax highlighting (generic, keyword based)
// =====================================================================

internal enum TokKind { Plain, Keyword, String, Comment, Number }

internal sealed class LangSpec
{
    public bool None;
    public string[] LineComments = Array.Empty<string>();
    public string? BlockStart, BlockEnd;
    public HashSet<string>? Keywords;
    public string Quotes = "\"'`";
}

internal static class Highlighter
{
    private static readonly HashSet<string> General = new(StringComparer.Ordinal)
    {
        "abstract","and","as","async","await","base","bool","boolean","break","byte","case","catch","char",
        "class","const","continue","def","default","del","delegate","do","double","elif","else","enum",
        "except","export","extends","extern","false","False","final","finally","float","fn","for","foreach",
        "from","func","function","get","global","go","goto","if","impl","implements","import","in","int",
        "interface","internal","is","lambda","let","long","loop","match","mod","module","mut","namespace",
        "new","nil","None","nonlocal","not","null","nullptr","object","operator","or","out","override",
        "package","pass","private","protected","pub","public","raise","readonly","record","ref","return",
        "sealed","select","self","set","short","static","string","struct","super","switch","this","throw",
        "throws","trait","true","True","try","type","typeof","uint","ulong","undefined","unsafe","use",
        "using","val","var","virtual","void","volatile","when","where","while","with","yield","echo","fi",
        "then","done","esac","elseif","end","local","defer","chan","map","range","debugger","instanceof",
        "keyof","declare","readonly","dynamic","sizeof","template","typename","inline","auto","unsigned",
        "signed","crate","dyn","move","Self","assert","print"
    };

    private static readonly HashSet<string> Sql = new(StringComparer.OrdinalIgnoreCase)
    {
        "select","from","where","and","or","not","insert","into","values","update","set","delete","create",
        "table","drop","alter","add","index","primary","key","foreign","references","join","left","right",
        "inner","outer","full","cross","on","as","group","by","order","having","limit","offset","distinct",
        "union","all","case","when","then","else","end","null","is","in","exists","between","like","asc",
        "desc","with","view","int","integer","varchar","text","date","timestamp","boolean","default",
        "unique","constraint","begin","commit","rollback","transaction","top","count","sum","avg","min","max"
    };

    public static LangSpec SpecFor(string lang)
    {
        var l = lang.Trim().ToLowerInvariant();
        switch (l)
        {
            case "": case "text": case "txt": case "plaintext": case "plain": case "output":
            case "console": case "log": case "markdown": case "md": case "diff":
                return new LangSpec { None = true };
            case "python": case "py": case "bash": case "sh": case "shell": case "zsh": case "ruby":
            case "rb": case "yaml": case "yml": case "toml": case "r": case "perl": case "dockerfile":
            case "makefile": case "make": case "powershell": case "ps1": case "pwsh": case "ps":
            case "nix": case "cmake": case "conf": case "properties":
                return new LangSpec { LineComments = new[] { "#" }, Keywords = General, Quotes = "\"'" };
            case "ini":
                return new LangSpec { LineComments = new[] { ";", "#" }, Quotes = "\"" };
            case "sql": case "mysql": case "postgres": case "postgresql": case "sqlite": case "tsql":
                return new LangSpec { LineComments = new[] { "--" }, BlockStart = "/*", BlockEnd = "*/", Keywords = Sql, Quotes = "\"'" };
            case "lua": case "haskell": case "hs":
                return new LangSpec { LineComments = new[] { "--" }, Keywords = General, Quotes = "\"'" };
            case "html": case "xml": case "xaml": case "svg": case "vue":
                return new LangSpec { BlockStart = "<!--", BlockEnd = "-->", Quotes = "\"'" };
            case "css": case "scss": case "less":
                return new LangSpec { BlockStart = "/*", BlockEnd = "*/", LineComments = l == "css" ? Array.Empty<string>() : new[] { "//" }, Quotes = "\"'" };
            case "json": case "jsonc": case "json5":
                return new LangSpec { LineComments = new[] { "//" }, BlockStart = "/*", BlockEnd = "*/", Keywords = General, Quotes = "\"" };
            case "bat": case "cmd": case "batch":
                return new LangSpec { LineComments = new[] { "REM ", "rem ", "::" }, Quotes = "\"" };
            default:   // C-like: c, cpp, cs, java, js, ts, go, rust, swift, kotlin, php, ...
                return new LangSpec { LineComments = new[] { "//" }, BlockStart = "/*", BlockEnd = "*/", Keywords = General };
        }
    }

    public static List<(string Text, TokKind Kind)> Tokenize(string line, LangSpec spec, ref bool inBlock)
    {
        var res = new List<(string, TokKind)>();
        if (spec.None || line.Length == 0)
        {
            res.Add((line, TokKind.Plain));
            return res;
        }

        var plain = new StringBuilder();
        void Emit(string s, TokKind k)
        {
            if (k == TokKind.Plain) { plain.Append(s); return; }
            if (plain.Length > 0) { res.Add((plain.ToString(), TokKind.Plain)); plain.Clear(); }
            res.Add((s, k));
        }

        int i = 0, n = line.Length;
        while (i < n)
        {
            if (inBlock)
            {
                int e = line.IndexOf(spec.BlockEnd!, i, StringComparison.Ordinal);
                if (e < 0) { Emit(line[i..], TokKind.Comment); i = n; break; }
                e += spec.BlockEnd!.Length;
                Emit(line[i..e], TokKind.Comment);
                i = e;
                inBlock = false;
                continue;
            }
            if (spec.BlockStart != null && Starts(line, i, spec.BlockStart))
            {
                Emit(spec.BlockStart, TokKind.Comment);
                i += spec.BlockStart.Length;
                inBlock = true;
                continue;
            }
            bool lineComment = false;
            foreach (var lc in spec.LineComments)
                if (Starts(line, i, lc)) { lineComment = true; break; }
            if (lineComment) { Emit(line[i..], TokKind.Comment); break; }

            char ch = line[i];
            if (spec.Quotes.IndexOf(ch) >= 0)
            {
                int j = i + 1;
                while (j < n && line[j] != ch)
                {
                    if (line[j] == '\\') j++;
                    j++;
                }
                if (j < n) { Emit(line[i..(j + 1)], TokKind.String); i = j + 1; continue; }
                if (ch != '\'') { Emit(line[i..], TokKind.String); i = n; continue; }  // unterminated
                Emit("'", TokKind.Plain);   // e.g. Rust lifetimes, apostrophes
                i++;
                continue;
            }
            if (char.IsDigit(ch) && (i == 0 || !IsIdent(line[i - 1])))
            {
                int j = i + 1;
                while (j < n && (char.IsLetterOrDigit(line[j]) || line[j] == '.' || line[j] == '_')) j++;
                Emit(line[i..j], TokKind.Number);
                i = j;
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                int j = i + 1;
                while (j < n && IsIdent(line[j])) j++;
                var w = line[i..j];
                Emit(w, spec.Keywords != null && spec.Keywords.Contains(w) ? TokKind.Keyword : TokKind.Plain);
                i = j;
                continue;
            }
            Emit(ch.ToString(), TokKind.Plain);
            i++;
        }
        if (plain.Length > 0) res.Add((plain.ToString(), TokKind.Plain));
        return res;
    }

    private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool Starts(string s, int i, string p) =>
        i + p.Length <= s.Length && string.CompareOrdinal(s, i, p, 0, p.Length) == 0;
}

// =====================================================================
//  Fonts + measurement
// =====================================================================

internal sealed class MdFont
{
    public readonly Font F;
    public readonly int Height;
    public readonly bool Mono;
    public int SpaceWidth => _space >= 0 ? _space : (_space = MdMeasure.Raw(this, "a a") - MdMeasure.Raw(this, "aa"));
    private int _space = -1;

    public MdFont(Font f, bool mono)
    {
        F = f;
        Mono = mono;
        Height = f.Height;
    }
}

internal static class MdFonts
{
    private static readonly Dictionary<(float, FontStyle, bool), MdFont> Cache = new();

    public static MdFont Body => Get(10.5F, FontStyle.Regular);
    public static MdFont Code => Get(9.75F, FontStyle.Regular, mono: true);
    public static MdFont Small => Get(8F, FontStyle.Regular);

    public static MdFont Get(float size, FontStyle style, bool mono = false)
    {
        if (!Cache.TryGetValue((size, style, mono), out var f))
        {
            f = new MdFont(new Font(mono ? "Consolas" : "Segoe UI", size, style), mono);
            Cache[(size, style, mono)] = f;
        }
        return f;
    }

    public static MdFont For(MdStyle st, int heading, bool link)
    {
        var fs = FontStyle.Regular;
        if ((st & MdStyle.Strike) != 0) fs |= FontStyle.Strikeout;
        if (link) fs |= FontStyle.Underline;
        if ((st & MdStyle.Code) != 0) return Get(9.75F, fs, mono: true);

        if ((st & MdStyle.Bold) != 0 || heading > 0) fs |= FontStyle.Bold;
        if ((st & MdStyle.Italic) != 0) fs |= FontStyle.Italic;
        float size = heading switch { 1 => 15F, 2 => 13F, 3 => 11.5F, _ => 10.5F };
        return Get(size, fs);
    }
}

internal static class MdMeasure
{
    private const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
    private static readonly Dictionary<(MdFont, string), int> Cache = new();

    public static int Raw(MdFont f, string s) =>
        s.Length == 0 ? 0 : TextRenderer.MeasureText(s, f.F, new Size(int.MaxValue, 0), Flags).Width;

    /// <summary>Cached width of a word (words repeat a lot while a reply streams).</summary>
    public static int Word(MdFont f, string s)
    {
        if (s.Length == 0) return 0;
        if (s.Length > 48) return Raw(f, s);
        if (Cache.TryGetValue((f, s), out var w)) return w;
        if (Cache.Count > 50000) Cache.Clear();
        w = Raw(f, s);
        Cache[(f, s)] = w;
        return w;
    }

    /// <summary>Longest prefix of s (at least 1 char) that fits avail.</summary>
    public static int FitChars(MdFont f, string s, int avail)
    {
        int lo = 1, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Raw(f, s[..mid]) <= avail) lo = mid; else hi = mid - 1;
        }
        if (lo < s.Length && char.IsHighSurrogate(s[lo - 1]))
            lo = lo > 1 ? lo - 1 : Math.Min(2, s.Length);
        return lo;
    }
}

// =====================================================================
//  Layout model
// =====================================================================

internal enum FragKind { Text, Link, InlineCode, Code, Marker }

/// <summary>A run of same-styled text on one visual line.</summary>
internal sealed class Frag
{
    public string Text = "";
    public MdFont Font = null!;
    public int X, Width;
    public int Disp;            // offset of Text in the block's display string
    public FragKind Kind;
    public TokKind Tok;
    public string? Url;
}

internal sealed class VLine
{
    public int X, Y, H, Right;   // Right = end of visible (non-space) content
    public int DispStart, DispEnd;
    public bool Muted;           // quote text
    public readonly List<Frag> Frags = new();
}

internal enum DecoKind { CodeBlock, QuoteBar, Rule, TableCell, TableHeaderCell }

internal sealed class Deco
{
    public DecoKind Kind;
    public Rectangle R;
    public bool FullWidth;       // extends to the bubble's right content edge
    public string Lang = "", Code = "";
}

internal sealed class BlockLayout
{
    public MdBlockKind Kind;
    public readonly List<VLine> Lines = new();
    public readonly List<Deco> Decos = new();
    public int Height, NaturalWidth;
    public string Display = "";
    /// <summary>Per display char: source offset relative to the block start, or -1.</summary>
    public int[] DispSrc = Array.Empty<int>();
    public int SrcMin = -1, SrcMax = -1;   // range of mapped source offsets (relative)
}

internal sealed class PlacedBlock
{
    public BlockLayout L = null!;
    public int Y, Disp;
    public int SrcStart, SrcEnd;   // absolute source range of the block
}

internal sealed class DocLayout
{
    public int Width;            // wrap width the layout was made for
    public int Height, NaturalWidth;
    public string Display = "";
    public readonly List<PlacedBlock> Blocks = new();
    public Dictionary<string, BlockLayout> Cache = new();

    /// <summary>
    /// The Markdown source behind the display range [a, b). Markup next to
    /// the selected text on the same line (**, `, [..](..), ##, table pipes)
    /// is included, and a block selected completely is copied whole, so
    /// e.g. a fully selected code block keeps its ``` fences.
    /// Returns null when the range holds no source-backed text.
    /// </summary>
    public string? SourceFor(string text, int a, int b)
    {
        int s = int.MaxValue, e = -1;
        var mapped = new bool[text.Length];
        foreach (var pb in Blocks)
        {
            var map = pb.L.DispSrc;
            for (int k = 0; k < map.Length; k++)
            {
                if (map[k] < 0) continue;
                int abs = pb.SrcStart + map[k];
                if (abs >= text.Length) continue;
                mapped[abs] = true;
                int d = pb.Disp + k;
                if (d >= a && d < b)
                {
                    s = Math.Min(s, abs);
                    e = Math.Max(e, abs + 1);
                }
            }
        }
        if (e < 0) return null;

        // pull in unmapped markup adjacent to the selection on the same line,
        // but not bare whitespace (e.g. the space after a list marker)
        int s0 = s, e0 = e;
        while (s > 0 && text[s - 1] != '\n' && !mapped[s - 1]) s--;
        while (s < s0 && char.IsWhiteSpace(text[s])) s++;
        while (e < text.Length && text[e] != '\n' && !mapped[e]) e++;
        while (e > e0 && char.IsWhiteSpace(text[e - 1])) e--;

        // blocks whose whole content is selected are copied with all their syntax
        foreach (var pb in Blocks)
        {
            if (pb.L.SrcMin < 0) continue;
            int cs = pb.SrcStart + pb.L.SrcMin, ce = pb.SrcStart + pb.L.SrcMax + 1;
            if (s <= cs && e >= ce)
            {
                s = Math.Min(s, pb.SrcStart);
                e = Math.Max(e, pb.SrcEnd);
            }
        }
        s = Math.Clamp(s, 0, text.Length);
        e = Math.Clamp(e, s, text.Length);
        return text[s..e];
    }
}

/// <summary>Builds a block's display string together with its source map.</summary>
internal sealed class DispBuilder
{
    private readonly StringBuilder _sb = new();
    private readonly List<int> _src = new();
    private readonly int _base;

    public DispBuilder(int srcBase) => _base = srcBase;

    public int Length => _sb.Length;

    /// <summary>Append text whose chars come from map[offset..] (absolute offsets).</summary>
    public void Append(string s, int[] map, int offset = 0)
    {
        _sb.Append(s);
        for (int k = 0; k < s.Length; k++)
        {
            int v = offset + k < map.Length ? map[offset + k] : -1;
            _src.Add(v < 0 ? -1 : v - _base);
        }
    }

    /// <summary>Append text that is not in the source (separators, bullets).</summary>
    public void AppendSynthetic(string s)
    {
        _sb.Append(s);
        for (int k = 0; k < s.Length; k++) _src.Add(-1);
    }

    /// <summary>Append text mapped to a single source offset (e.g. "•" for "-").</summary>
    public void AppendAt(string s, int src)
    {
        _sb.Append(s);
        for (int k = 0; k < s.Length; k++) _src.Add(src < 0 ? -1 : src - _base);
    }

    /// <summary>Append a child block's display; its map is relative to childBase.</summary>
    public void AppendChild(string s, int[] relMap, int childBase)
    {
        _sb.Append(s);
        foreach (var v in relMap) _src.Add(v < 0 ? -1 : v + childBase - _base);
    }

    public void Into(BlockLayout l)
    {
        l.Display = _sb.ToString();
        l.DispSrc = _src.ToArray();
        int min = int.MaxValue, max = -1;
        foreach (var v in l.DispSrc)
        {
            if (v < 0) continue;
            if (v < min) min = v;
            if (v > max) max = v;
        }
        l.SrcMin = max < 0 ? -1 : min;
        l.SrcMax = max;
    }
}

// =====================================================================
//  Layout engine
// =====================================================================

internal static class MdLayoutEngine
{
    public const int CodeHeaderH = 24, CodePad = 10, CellPad = 8, QuoteIndent = 14, ListIndent = 18;

    public static DocLayout LayoutDoc(string text, bool markdown, int avail, DocLayout? previous)
    {
        var doc = new DocLayout { Width = avail };
        var old = previous != null && previous.Width == avail ? previous.Cache : null;
        var blocks = MarkdownParser.Parse(text, markdown);
        var disp = new StringBuilder();
        int y = 0;
        MdBlock? prev = null;
        foreach (var b in blocks)
        {
            // layouts hold source offsets relative to the block start, so a
            // cached layout is valid wherever the same source text appears
            if (!doc.Cache.TryGetValue(b.Raw, out var l) && (old == null || !old.TryGetValue(b.Raw, out l)))
                l = Layout(b, 0, avail);
            doc.Cache[b.Raw] = l;

            if (prev != null)
            {
                y += Gap(prev, b);
                disp.Append(Separator(prev, b));
            }
            doc.Blocks.Add(new PlacedBlock { L = l, Y = y, Disp = disp.Length, SrcStart = b.SrcStart, SrcEnd = b.SrcEnd });
            disp.Append(l.Display);
            y += l.Height;
            doc.NaturalWidth = Math.Max(doc.NaturalWidth, l.NaturalWidth);
            prev = b;
        }
        doc.Height = Math.Max(y, MdFonts.Body.Height);
        doc.Display = disp.ToString();
        return doc;
    }

    private static int Gap(MdBlock prev, MdBlock cur) =>
        prev.Kind == MdBlockKind.ListItem && cur.Kind == MdBlockKind.ListItem ? 3
        : cur.Kind == MdBlockKind.Heading ? 12
        : 8;

    private static string Separator(MdBlock prev, MdBlock cur) =>
        prev.Kind == MdBlockKind.ListItem && cur.Kind == MdBlockKind.ListItem ? "\n" : "\n\n";

    public static BlockLayout Layout(MdBlock b, int x0, int avail)
    {
        var L = new BlockLayout { Kind = b.Kind };
        var disp = new DispBuilder(b.SrcStart);
        int y = 0;
        avail = Math.Max(20, avail);

        switch (b.Kind)
        {
            case MdBlockKind.Paragraph:
            case MdBlockKind.Heading:
                for (int i = 0; i < b.Lines.Count; i++)
                {
                    if (i > 0) disp.AppendAt("\n", b.Lines[i].Pos - 1);   // the source newline
                    List<MdRun> runs;
                    if (b.Plain)
                    {
                        var t = b.Lines[i].ExpandTabs();
                        runs = new List<MdRun> { new(t.Text, t.Map, MdStyle.None, null) };
                    }
                    else runs = InlineParser.Parse(b.Lines[i]);
                    y = WrapRuns(runs, b.Kind == MdBlockKind.Heading ? b.Level : 0, x0, y, avail, L.Lines, disp);
                }
                break;

            case MdBlockKind.ListItem:
                y = LayoutListItem(b, x0, avail, L, disp);
                break;

            case MdBlockKind.Quote:
            {
                int cy = 0;
                MdBlock? prev = null;
                foreach (var child in b.Children)
                {
                    if (prev != null) { cy += Gap(prev, child); disp.AppendSynthetic(Separator(prev, child)); }
                    var cl = Layout(child, x0 + QuoteIndent, avail - QuoteIndent);
                    Merge(L, cl, cy, disp.Length);
                    disp.AppendChild(cl.Display, cl.DispSrc, child.SrcStart);
                    cy += cl.Height;
                    prev = child;
                }
                cy = Math.Max(cy, MdFonts.Body.Height);
                foreach (var line in L.Lines) line.Muted = true;
                L.Decos.Insert(0, new Deco { Kind = DecoKind.QuoteBar, R = new Rectangle(x0 + 2, 0, 3, cy) });
                y = cy;
                break;
            }

            case MdBlockKind.Code:
                y = LayoutCode(b, x0, avail, L, disp);
                break;

            case MdBlockKind.Rule:
                L.Decos.Add(new Deco { Kind = DecoKind.Rule, R = new Rectangle(x0, 7, 0, 1), FullWidth = true });
                y = 14;
                break;

            case MdBlockKind.Table:
                y = LayoutTable(b, x0, avail, L, disp);
                break;
        }

        L.Height = y;
        disp.Into(L);
        int natural = 0;
        foreach (var line in L.Lines) natural = Math.Max(natural, line.Right);
        foreach (var d in L.Decos) natural = Math.Max(natural, d.R.Right);
        L.NaturalWidth = natural;
        return L;
    }

    /// <summary>Append a child layout's lines/decos (laid out at y = 0) shifted by dy / dispBase.</summary>
    private static void Merge(BlockLayout into, BlockLayout child, int dy, int dispBase)
    {
        foreach (var line in child.Lines)
        {
            line.Y += dy;
            line.DispStart += dispBase;
            line.DispEnd += dispBase;
            foreach (var f in line.Frags) f.Disp += dispBase;
            into.Lines.Add(line);
        }
        foreach (var d in child.Decos)
        {
            d.R = new Rectangle(d.R.X, d.R.Y + dy, d.R.Width, d.R.Height);
            into.Decos.Add(d);
        }
    }

    // ---------- inline wrapping ----------

    /// <summary>
    /// Greedy word wrap of styled runs starting at (x0, y) within avail
    /// pixels. Adds visual lines to 'lines' and their text to 'disp';
    /// returns the y below the last line. Always produces at least one line.
    /// </summary>
    public static int WrapRuns(List<MdRun> runs, int heading, int x0, int y, int avail,
                               List<VLine> lines, DispBuilder disp)
    {
        avail = Math.Max(10, avail);
        int right = x0 + avail;
        int baseH = MdFonts.For(MdStyle.None, heading, false).Height;
        var line = new VLine { X = x0, Y = y, H = baseH, Right = x0, DispStart = disp.Length };
        int x = x0;

        void Finish()
        {
            line.DispEnd = disp.Length;
            lines.Add(line);
            y += line.H;
        }
        void Break()
        {
            Finish();
            line = new VLine { X = x0, Y = y, H = baseH, Right = x0, DispStart = disp.Length };
            x = x0;
        }
        void Add(string text, int w, MdFont f, FragKind kind, string? url, bool space, int[] map, int mapOffset)
        {
            var last = line.Frags.Count > 0 ? line.Frags[^1] : null;
            if (last != null && last.Font == f && last.Kind == kind && last.Url == url &&
                last.Disp + last.Text.Length == disp.Length)
            {
                last.Text += text;
                last.Width += w;
            }
            else
            {
                line.Frags.Add(new Frag { Text = text, Font = f, X = x, Width = w, Disp = disp.Length, Kind = kind, Url = url });
            }
            disp.Append(text, map, mapOffset);
            x += w;
            if (!space) line.Right = x;
            if (f.Height > line.H) line.H = f.Height;
        }

        foreach (var run in runs)
        {
            var f = MdFonts.For(run.Style, heading, run.Url != null);
            var kind = (run.Style & MdStyle.Code) != 0 ? FragKind.InlineCode
                     : run.Url != null ? FragKind.Link
                     : FragKind.Text;
            var s = run.Text;
            int p = 0;
            while (p < s.Length)
            {
                bool space = s[p] == ' ';
                int q = p;
                while (q < s.Length && (s[q] == ' ') == space) q++;
                int tokStart = p;
                var tok = s.Substring(p, q - p);
                p = q;

                if (space)
                {
                    // spaces never start a wrap; trailing ones stay (invisible) on the line
                    Add(tok, tok.Length * f.SpaceWidth, f, kind, run.Url, true, run.Src, tokStart);
                    continue;
                }

                int w = MdMeasure.Word(f, tok);
                if (x + w > right && x > x0) Break();
                while (w > right - x && tok.Length > 1)
                {
                    // a word wider than the line (URL, hash, base64): break into chunks
                    int fit = MdMeasure.FitChars(f, tok, right - x);
                    var piece = tok[..fit];
                    Add(piece, MdMeasure.Raw(f, piece), f, kind, run.Url, false, run.Src, tokStart);
                    Break();
                    tok = tok[fit..];
                    tokStart += fit;
                    w = MdMeasure.Word(f, tok);
                }
                Add(tok, w, f, kind, run.Url, false, run.Src, tokStart);
            }
        }
        Finish();
        return y;
    }

    private static int RunsWidth(List<MdRun> runs)
    {
        int w = 0;
        foreach (var r in runs)
        {
            var f = MdFonts.For(r.Style, 0, r.Url != null);
            foreach (var part in r.Text.Split(' '))
                w += MdMeasure.Word(f, part);
            w += r.Text.Count(c => c == ' ') * f.SpaceWidth;
        }
        return w;
    }

    // ---------- lists ----------

    private static int LayoutListItem(MdBlock b, int x0, int avail, BlockLayout L, DispBuilder disp)
    {
        int indent = x0 + b.Level * ListIndent;
        string marker = b.Task != null ? (b.Task.Value ? "☑" : "☐")
            : b.Ordered ? b.Marker.Text
            : (b.Level % 3) switch { 0 => "•", 1 => "◦", _ => "▪" };
        var mf = MdFonts.Body;
        int mw = MdMeasure.Word(mf, marker);
        int contentX = indent + Math.Max(mw, 10) + 6;

        int markerDisp = disp.Length;
        if (b.Ordered && b.Task == null) disp.Append(marker, b.Marker.Map);
        else disp.AppendAt(marker, b.Marker.Pos);
        disp.AppendSynthetic(" ");

        int first = L.Lines.Count;
        int y = 0;
        for (int i = 0; i < b.Lines.Count; i++)
        {
            if (i > 0) disp.AppendAt("\n", b.Lines[i].Pos - 1);
            y = WrapRuns(InlineParser.Parse(b.Lines[i]), 0, contentX, y, avail - (contentX - x0), L.Lines, disp);
        }
        var fl = L.Lines[first];
        fl.Frags.Insert(0, new Frag { Text = marker, Font = mf, X = indent, Width = mw, Disp = markerDisp, Kind = FragKind.Marker });
        fl.DispStart = markerDisp;
        fl.X = indent;
        if (fl.Right < indent + mw) fl.Right = indent + mw;
        return y;
    }

    // ---------- code blocks ----------

    private static int LayoutCode(MdBlock b, int x0, int avail, BlockLayout L, DispBuilder disp)
    {
        var font = MdFonts.Code;
        int cw = Math.Max(1, MdMeasure.Raw(font, new string('0', 40)) / 40);
        int lineH = font.Height + 1;
        int textX = x0 + CodePad;
        int cols = Math.Max(8, (avail - CodePad * 2) / cw);
        var spec = Highlighter.SpecFor(b.Lang);
        bool inBlock = false;
        int maxLen = 0;
        int y = CodeHeaderH + 6;

        for (int li = 0; li < b.Lines.Count; li++)
        {
            var lt = b.Lines[li].ExpandTabs();
            if (li > 0) disp.AppendAt("\n", b.Lines[li].Pos - 1);
            maxLen = Math.Max(maxLen, Math.Min(lt.Length, cols));

            var row = new VLine { X = textX, Y = y, H = lineH, Right = textX, DispStart = disp.Length };
            int col = 0, at = 0;   // at = offset in lt
            foreach (var (tokText, kind) in Highlighter.Tokenize(lt.Text, spec, ref inBlock))
            {
                int p = 0;
                while (p < tokText.Length)
                {
                    if (col == cols)
                    {
                        // long code lines wrap by characters (no horizontal scrolling)
                        row.DispEnd = disp.Length;
                        L.Lines.Add(row);
                        y += lineH;
                        row = new VLine { X = textX, Y = y, H = lineH, Right = textX, DispStart = disp.Length };
                        col = 0;
                    }
                    int take = Math.Min(cols - col, tokText.Length - p);
                    var piece = tokText.Substring(p, take);
                    row.Frags.Add(new Frag
                    {
                        Text = piece, Font = font, X = textX + col * cw, Width = take * cw,
                        Disp = disp.Length, Kind = FragKind.Code, Tok = kind
                    });
                    disp.Append(piece, lt.Map, at);
                    col += take;
                    p += take;
                    at += take;
                    row.Right = textX + col * cw;
                }
            }
            row.DispEnd = disp.Length;
            L.Lines.Add(row);
            y += lineH;
        }
        y += 8;

        int natural = Math.Min(avail, Math.Max(200, maxLen * cw + CodePad * 2));
        L.Decos.Add(new Deco
        {
            Kind = DecoKind.CodeBlock,
            R = new Rectangle(x0, 0, natural, y),
            FullWidth = true,
            Lang = b.Lang,
            Code = string.Join("\n", b.Lines.Select(l => l.Text))
        });
        return y;
    }

    // ---------- tables ----------

    private static int LayoutTable(MdBlock b, int x0, int avail, BlockLayout L, DispBuilder disp)
    {
        int ncol = b.Rows[0].Count;
        var cells = new List<List<List<MdRun>>>();
        for (int r = 0; r < b.Rows.Count; r++)
        {
            var row = new List<List<MdRun>>();
            foreach (var c in b.Rows[r])
                row.Add(InlineParser.Parse(c, r == 0 ? MdStyle.Bold : MdStyle.None));
            cells.Add(row);
        }

        var colW = new int[ncol];
        for (int c = 0; c < ncol; c++)
        {
            int w = 0;
            foreach (var row in cells) w = Math.Max(w, RunsWidth(row[c]));
            colW[c] = Math.Max(40, w + CellPad * 2 + 1);
        }
        int total = colW.Sum();
        if (total > avail)
        {
            // shrink proportionally; cells then wrap
            double scale = (double)avail / total;
            for (int c = 0; c < ncol; c++) colW[c] = Math.Max(40, (int)(colW[c] * scale));
        }

        int ty = 0;
        int bodyH = MdFonts.Body.Height;
        for (int r = 0; r < cells.Count; r++)
        {
            if (r > 0) disp.AppendSynthetic("\n");
            int rowTop = ty, rowBottom = ty + bodyH + 8;
            int cx = x0;
            for (int c = 0; c < ncol; c++)
            {
                if (c > 0) disp.AppendSynthetic("\t");
                int first = L.Lines.Count;
                int inner = colW[c] - CellPad * 2;
                int endY = WrapRuns(cells[r][c], 0, cx + CellPad, rowTop + 4, inner, L.Lines, disp);
                var align = b.Align[c];
                if (align != HorizontalAlignment.Left)
                {
                    for (int k = first; k < L.Lines.Count; k++)
                    {
                        var line = L.Lines[k];
                        int lw = line.Right - line.X;
                        int off = align == HorizontalAlignment.Right ? inner - lw : (inner - lw) / 2;
                        if (off <= 0) continue;
                        line.X += off;
                        line.Right += off;
                        foreach (var f in line.Frags) f.X += off;
                    }
                }
                rowBottom = Math.Max(rowBottom, endY + 4);
                cx += colW[c];
            }
            cx = x0;
            for (int c = 0; c < ncol; c++)
            {
                L.Decos.Add(new Deco
                {
                    Kind = r == 0 ? DecoKind.TableHeaderCell : DecoKind.TableCell,
                    R = new Rectangle(cx, rowTop, colW[c], rowBottom - rowTop)
                });
                cx += colW[c];
            }
            ty = rowBottom;
        }
        return ty + 1;
    }
}
