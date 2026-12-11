using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// Chat text as Claude Code shows it: Markdown (headings, bold, italic, lists, code, tables, quotes), clickable links,
    /// file:line references (open in the code editor) and scene paths in backticks (select the object).
    /// A message is parsed once per text and laid out once per width (cached); drawing only walks the layout.
    /// Text stays selectable: drag, double-click a word, triple-click the message; Cmd/Ctrl+C or right-click copies.
    public static class ChatText
    {
        /// Tests: what the last click did ("url:…", "file:path:line", "scene:path", "copy:N"); DryRun records without opening.
        public static bool DryRun; public static string LastAction;
        static int selecting;
        /// Text is being selected with the mouse now (the chat scrolls when the pointer nears its top or bottom).
        public static bool Selecting => selecting != 0 && GUIUtility.hotControl == selecting;
        /// A file link clicked: the chat window may show the file beside the chat (true) instead of opening the code editor.
        public static Func<string, int, bool> Preview;
        /// The height of one line in a code block (to scroll a preview to a line).
        public static float CodeLineH { get { Styles(); return monoLH; } }
        /// Tests: where links and Copy buttons were last drawn, in screen points.
        public static readonly Dictionary<string, Rect> Clickable = new();

        enum R : byte { Text, Bold, Italic, BoldItalic, H1, H2, H3, Code, Mono, Kw, Type, Str, Com, Num, Faint, Link, LinkBold, Mark, Count }
        static bool IsLink(R r) => r is R.Link or R.LinkBold;
        enum K : byte { Para, Head, Item, Code, Table, Quote, Rule }
        enum D : byte { CodeBox, QuoteBar, Rule, TableFrame, TableHead, TableLine }

        class Lk { public string url, file, scene; public int line; }
        struct Tok { public string s; public R role; public short link; public byte kind; public float w, padL, padR; public bool strike; }   // kind: 0 word, 1 space, 2 line break
        class Blk { public K kind; public int level; public List<Tok> toks; public string marker, lang, code; public byte[] roles; public List<List<List<Tok>>> rows; public List<Blk> inner; }
        class Doc { public List<Blk> blocks = new(); public List<Lk> links = new(); public string raw; public int w1 = -1, w2 = -1; public Layout l1, l2; }
        struct Seg { public Rect r; public string s; public R role; public short link; public string sep; public bool dim, noSel, bg, strike; }
        struct Deco { public Rect r; public D kind; }
        class CopyBtn { public Rect r; public string code; }
        class Layout { public float h, maxX; public List<Seg> segs = new(); public List<Deco> decos = new(); public List<CopyBtn> copies = new(); public List<Lk> links; public string raw; }

        // ── public API: measure and draw ──
        public static float Height(string text, float w, bool user = false) => Get(text, w, user).h;
        /// The width the text wants on one line per source line (user bubbles).
        public static float Width(string text) => Get(text, 100000, true).maxX;

        // ── styles ──
        static GUIStyle[] st; static float[] lh; static Font mono; static bool noMono; static float charW, monoLH;
        static readonly GUIContent tmp = new();
        const float Gap = 12, Indent = 20;
        static void Styles()
        {
            if (st != null && (mono || noMono)) return;
            mono = MonoFont(13); noMono = !mono;
            GUIStyle M(int size, FontStyle f = FontStyle.Normal, Font font = null)
            {
                var s = S(size, Color.white, false, f, TextAnchor.MiddleLeft); s.clipping = TextClipping.Overflow;
                if (font) { s.font = font; s.fontSize = size; }
                return s;
            }
            st = new GUIStyle[(int)R.Count]; lh = new float[(int)R.Count];
            // body text like the Claude app's (15 px, line height ~1.6): 15 pt here, where the editor's 13 pt reads small
            st[(int)R.Text] = M(14); st[(int)R.Bold] = M(14, FontStyle.Bold); st[(int)R.Italic] = M(14, FontStyle.Italic); st[(int)R.BoldItalic] = M(14, FontStyle.BoldAndItalic);
            st[(int)R.H1] = M(20, FontStyle.Bold); st[(int)R.H2] = M(17, FontStyle.Bold); st[(int)R.H3] = M(15, FontStyle.Bold);
            foreach (var r in new[] { R.Code, R.Mono, R.Kw, R.Type, R.Str, R.Com, R.Num }) st[(int)r] = M(12, FontStyle.Normal, mono);
            st[(int)R.Faint] = M(12); st[(int)R.Link] = M(14); st[(int)R.LinkBold] = M(14, FontStyle.Bold); st[(int)R.Mark] = M(14);
            float body = Mathf.Ceil(st[0].lineHeight) + 4;   // lines a little closer; paragraphs keep their Gap
            for (int i = 0; i < lh.Length; i++) lh[i] = body;
            lh[(int)R.H1] = Mathf.Ceil(st[(int)R.H1].lineHeight) + 8; lh[(int)R.H2] = Mathf.Ceil(st[(int)R.H2].lineHeight) + 7; lh[(int)R.H3] = Mathf.Ceil(st[(int)R.H3].lineHeight) + 6;
            charW = Measure(R.Mono, "0000000000") / 10f; monoLH = Mathf.Ceil(st[(int)R.Mono].lineHeight) + 3;
            widths.Clear(); docs.Clear();
        }
        static float Measure(R r, string s) { tmp.text = s; return st[(int)r].CalcSize(tmp).x; }
        static readonly Dictionary<(R, string), float> widths = new();
        static float W(R r, string s)
        {
            if (widths.TryGetValue((r, s), out var w)) return w;
            if (widths.Count > 60000) widths.Clear();
            return widths[(r, s)] = Measure(r, s);
        }
        static readonly Dictionary<R, float> spaces = new();
        static float SpaceW(R r) { if (!spaces.TryGetValue(r, out var w)) spaces[r] = w = Mathf.Max(2, Measure(r, "a a") - Measure(r, "aa")); return w; }

        static Color Col(R r, bool dim, bool resolved)
        {
            bool d = EditorGUIUtility.isProSkin;
            switch (r)
            {
                case R.Link: case R.LinkBold: return d ? Hex("#7AAEF7") : Hex("#2F6FD6");   // links blue, like in Claude
                case R.Code: return dim ? muted : text;
                case R.Kw: return d ? Hex("#CF9BD0") : Hex("#9A2D96");
                case R.Type: return d ? Hex("#7FC6CF") : Hex("#0B7380");
                case R.Str: return d ? Hex("#AFCB8C") : Hex("#3A7D34");
                case R.Com: return d ? Hex("#7F7F7F") : Hex("#8F8B82");
                case R.Num: return d ? Hex("#E3AE78") : Hex("#A55F00");
                case R.Faint: return muted;
                case R.Mark: return accent;   // list bullets and numbers: the accent, a quiet rhythm down the answer
                default: return dim ? muted : text;
            }
        }
        static Color CodeBg => EditorGUIUtility.isProSkin ? Hex("#212121") : Hex("#F1EFE8");
        static Color InlineCode => EditorGUIUtility.isProSkin ? Hex("#E9A07E") : Hex("#B0502A");   // `names` in the text: warm orange, like code in Claude
        static Color InlineBg => EditorGUIUtility.isProSkin ? new Color(1, 1, 1, 0.08f) : new Color(0, 0, 0, 0.06f);
        static Color SelBg => new(accent.r, accent.g, accent.b, EditorGUIUtility.isProSkin ? 0.35f : 0.28f);

        // ── cache ──
        static readonly Dictionary<(string, bool), Doc> docs = new();
        static Layout Get(string text, float w, bool user)
        {
            Styles();
            text ??= "";
            if (!docs.TryGetValue((text, user), out var d))
            {
                if (docs.Count > 2000) docs.Clear();
                docs[(text, user)] = d = Parse(text, user);
            }
            int wi = Mathf.Max(40, Mathf.RoundToInt(w));
            if (d.w1 == wi) return d.l1;
            if (d.w2 == wi) { (d.w1, d.l1, d.w2, d.l2) = (d.w2, d.l2, d.w1, d.l1); return d.l1; }
            var l = Lay(d, wi);
            (d.w2, d.l2) = (d.w1, d.l1); (d.w1, d.l1) = (wi, l);
            return l;
        }

        // ── parsing: blocks ──
        static readonly Regex HeadRx = new(@"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$");
        static readonly Regex RuleRx = new(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$");
        static readonly Regex ListRx = new(@"^(\s*)([-*+•]|\d{1,3}[.)])\s+(.*)$");
        static readonly Regex TableSepRx = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$");
        static readonly Regex FenceRx = new(@"^(\s*)(`{3,}|~{3,})\s*([^\s`]*)");
        static readonly Regex QuoteRx = new(@"^\s{0,3}>\s?(.*)$");

        static Doc Parse(string text, bool user)
        {
            var d = new Doc { raw = text };
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (user) d.blocks.Add(new Blk { kind = K.Para, toks = Inline(text.Replace("\r\n", "\n"), R.Text, d, true) });
            else d.blocks = Blocks(lines, d);
            return d;
        }

        static bool Starts(string[] ls, int i) =>
            FenceRx.IsMatch(ls[i]) || HeadRx.IsMatch(ls[i]) || RuleRx.IsMatch(ls[i]) || QuoteRx.IsMatch(ls[i]) || ListRx.IsMatch(ls[i]) ||
            ls[i].Contains('|') && i + 1 < ls.Length && TableSepRx.IsMatch(ls[i + 1]) && ls[i + 1].Contains('-');

        static int Lead(string s) { int n = 0; foreach (var c in s) { if (c == ' ') n++; else if (c == '\t') n += 4; else break; } return n; }

        static List<Blk> Blocks(string[] ls, Doc d)
        {
            var list = new List<Blk>(); var indents = new List<int>();
            int i = 0, n = ls.Length;
            while (i < n)
            {
                var line = ls[i];
                if (string.IsNullOrWhiteSpace(line)) { i++; continue; }
                Match m;
                if ((m = FenceRx.Match(line)).Success)
                {
                    int ind = m.Groups[1].Length; var fence = m.Groups[2].Value; var lang = m.Groups[3].Value;
                    var sb = new StringBuilder(); i++;
                    while (i < n && !(ls[i].TrimStart().StartsWith(fence) && ls[i].Trim().Trim(fence[0]).Length == 0))
                    {
                        var c = ls[i]; int k = 0; while (k < ind && k < c.Length && c[k] == ' ') k++;
                        if (sb.Length > 0) sb.Append('\n');
                        sb.Append(c.Substring(k).Replace("\t", "    ")); i++;
                    }
                    i++;   // the closing fence
                    var code = sb.ToString();
                    list.Add(new Blk { kind = K.Code, lang = lang, code = code, roles = Lex(code, lang), level = indents.Count > 0 && ind >= 2 ? indents.Count : 0 });
                    if (ind < 2) indents.Clear();
                    continue;
                }
                if ((m = HeadRx.Match(line)).Success)
                {
                    int lv = m.Groups[1].Length; var r = lv == 1 ? R.H1 : lv == 2 ? R.H2 : R.H3;
                    list.Add(new Blk { kind = K.Head, level = lv, toks = Inline(m.Groups[2].Value, r, d, false) }); indents.Clear(); i++; continue;
                }
                if (RuleRx.IsMatch(line)) { list.Add(new Blk { kind = K.Rule }); indents.Clear(); i++; continue; }
                if (line.Contains('|') && i + 1 < n && TableSepRx.IsMatch(ls[i + 1]) && ls[i + 1].Contains('-'))
                {
                    var rows = new List<List<List<Tok>>>();
                    var head = Cells(line); int nc = head.Count;
                    rows.Add(head.Select(c => Inline(c, R.Bold, d, false)).ToList());
                    i += 2;
                    while (i < n && ls[i].Contains('|') && !string.IsNullOrWhiteSpace(ls[i]))
                    {
                        var cs = Cells(ls[i]); while (cs.Count < nc) cs.Add("");
                        rows.Add(cs.Take(nc).Select(c => Inline(c, R.Text, d, false)).ToList()); i++;
                    }
                    list.Add(new Blk { kind = K.Table, rows = rows }); indents.Clear(); continue;
                }
                if (QuoteRx.IsMatch(line))
                {
                    var inner = new List<string>();
                    while (i < n && (m = QuoteRx.Match(ls[i])).Success) { inner.Add(m.Groups[1].Value); i++; }
                    list.Add(new Blk { kind = K.Quote, inner = Blocks(inner.ToArray(), d) }); indents.Clear(); continue;
                }
                if ((m = ListRx.Match(line)).Success)
                {
                    int lead = Lead(m.Groups[1].Value);
                    while (indents.Count > 0 && indents[^1] > lead) indents.RemoveAt(indents.Count - 1);
                    if (indents.Count == 0 || indents[^1] < lead) indents.Add(lead);
                    var sb = new StringBuilder(m.Groups[3].Value); i++;
                    while (i < n && !string.IsNullOrWhiteSpace(ls[i]) && !Starts(ls, i)) { sb.Append('\n').Append(ls[i].Trim()); i++; }
                    var mk = m.Groups[2].Value; int lv = Mathf.Min(indents.Count - 1, 4);
                    if (!char.IsDigit(mk[0])) mk = (lv % 3) switch { 0 => "•", 1 => "◦", _ => "▪" };
                    list.Add(new Blk { kind = K.Item, level = lv, marker = mk, toks = Inline(sb.ToString(), R.Text, d, false) });
                    continue;
                }
                {   // a paragraph: up to a blank line or another block; its line breaks stay
                    var sb = new StringBuilder(line.Trim()); i++;
                    while (i < n && !string.IsNullOrWhiteSpace(ls[i]) && !Starts(ls, i)) { sb.Append('\n').Append(ls[i].Trim()); i++; }
                    // text indented under a list item continues it
                    bool under = indents.Count > 0 && Lead(line) >= 2;
                    if (!under) indents.Clear();
                    list.Add(new Blk { kind = K.Para, level = under ? indents.Count : 0, toks = Inline(sb.ToString(), R.Text, d, false) });
                }
            }
            return list;
        }

        static List<string> Cells(string row)
        {
            var t = row.Trim(); if (t.StartsWith("|")) t = t.Substring(1); if (t.EndsWith("|") && !t.EndsWith("\\|")) t = t.Substring(0, t.Length - 1);
            var cells = new List<string>(); var sb = new StringBuilder(); bool code = false;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (c == '\\' && i + 1 < t.Length && t[i + 1] == '|') { sb.Append('|'); i++; continue; }
                if (c == '`') code = !code;
                if (c == '|' && !code) { cells.Add(sb.ToString().Trim()); sb.Clear(); continue; }
                sb.Append(c);
            }
            cells.Add(sb.ToString().Trim());
            return cells;
        }

        // ── parsing: inline ──
        static readonly Regex AutoRx = new(
            @"(?<url>\bhttps?://[^\s<>""'`]*[^\s<>""'`.,;:!?)\]])" +
            @"|(?<file>(?<![\w/.~\-])/?(?:[\w.~\-]+/)*[\w\-][\w.\-]*\.(?:cs|js|mjs|ts|json|shader|hlsl|cginc|compute|uss|uxml|asmdef|md|txt|prefab|unity|asset|mat|yaml|yml|xml|sh|py|anim|controller|inputactions))(?::(?<line>\d+)(?::\d+)?)?(?![\w/])",
            RegexOptions.Compiled);
        static readonly Regex FileOnlyRx = new(@"^(?<file>/?(?:[\w.~\- ]+/)*[\w\-][\w.\- ]*\.[A-Za-z]{1,12})(?::(?<line>\d+)(?::\d+)?)?$");
        static readonly Regex NotSceneRx = new(@"\w\(|[;=<>{}""'`\\]|::|^\s|\s$|^\d+$");

        static List<Tok> Inline(string s, R baseR, Doc d, bool user)
        {
            var toks = new List<Tok>(); var sb = new StringBuilder();
            bool b = false, it = false;
            R Cur() => baseR is R.H1 or R.H2 or R.H3 ? baseR : (b || baseR == R.Bold) && it ? R.BoldItalic : b || baseR == R.Bold ? R.Bold : it ? R.Italic : R.Text;
            void Flush() { if (sb.Length > 0) { Plain(sb.ToString(), Cur(), toks, d); sb.Clear(); } }
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length && char.IsPunctuation(s[i + 1]) | char.IsSymbol(s[i + 1]) && !user) { sb.Append(s[i + 1]); i += 2; continue; }
                if (c == '`')
                {
                    int n = 0; while (i + n < s.Length && s[i + n] == '`') n++;
                    int close = s.IndexOf(new string('`', n), i + n, StringComparison.Ordinal);
                    while (close >= 0 && close + n < s.Length && s[close + n] == '`') close = s.IndexOf(new string('`', n), close + n + 1, StringComparison.Ordinal);
                    if (close > i + n - 1 && close >= 0)
                    {
                        Flush();
                        var code = s.Substring(i + n, close - i - n).Replace('\n', ' ');
                        if (code.Length > 1 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0) code = code.Substring(1, code.Length - 2);
                        Code(code, toks, d);
                        i = close + n; continue;
                    }
                    sb.Append(s, i, n); i += n; continue;
                }
                if (!user && (c == '*' || c == '_'))
                {
                    int n = 0; while (i + n < s.Length && s[i + n] == c) n++;
                    char prev = i > 0 ? s[i - 1] : ' ', next = i + n < s.Length ? s[i + n] : ' ';
                    bool leftOk = !char.IsWhiteSpace(next), rightOk = !char.IsWhiteSpace(prev);
                    if (c == '_') { leftOk &= !char.IsLetterOrDigit(prev); rightOk &= !char.IsLetterOrDigit(next); }
                    int k = Mathf.Min(n, 3);
                    bool open = k == 3 ? b && it : k == 2 ? b : it;
                    if (open && rightOk || !open && leftOk && s.IndexOf(new string(c, k), i + n, StringComparison.Ordinal) > i + n)
                    {
                        Flush();
                        if (k != 1) b = !b; if (k != 2) it = !it;
                        if (n > 3) sb.Append(c, n - 3);
                        i += n; continue;
                    }
                    sb.Append(c, n); i += n; continue;
                }
                if (!user && c == '~' && i + 1 < s.Length && s[i + 1] == '~' && (strikeNow || s.IndexOf("~~", i + 2, StringComparison.Ordinal) > i + 2))
                {   // ~~strike~~
                    Flush(); strikeNow = !strikeNow; i += 2; continue;
                }
                if (!user && c == '[')
                {   // [text](url)
                    int close = s.IndexOf(']', i + 1);
                    if (close > i && close + 1 < s.Length && s[close + 1] == '(')
                    {
                        int end = s.IndexOf(')', close + 2);
                        if (end > close)
                        {
                            var raw = s.Substring(i + 1, close - i - 1);
                            var label = Regex.Replace(raw, @"[*_`]", "");
                            bool boldLabel = b || Regex.IsMatch(raw, @"^\s*(\*\*|__).+(\*\*|__)\s*$");   // **[x](u)** and [**x**](u) stay bold
                            var url = s.Substring(close + 2, end - close - 2).Trim();
                            int sp = url.IndexOf(' '); if (sp > 0) url = url.Substring(0, sp);   // [x](url "title")
                            Flush();
                            var lk = FileOnlyRx.IsMatch(url) && !url.Contains("://") ? FileLink(url) : new Lk { url = url };
                            Emit(label, lk != null ? (boldLabel ? R.LinkBold : R.Link) : Cur(), lk != null ? Add(d, lk) : (short)-1, toks);
                            i = end + 1; continue;
                        }
                    }
                }
                if (c == '<' && !user)
                {
                    int end = s.IndexOf('>', i + 1);
                    if (end > i && s.Substring(i + 1, end - i - 1) is var u && (u.StartsWith("http://") || u.StartsWith("https://")) && !u.Contains(' '))
                    { Flush(); Emit(u, R.Link, Add(d, new Lk { url = u }), toks); i = end + 1; continue; }
                }
                sb.Append(c); i++;
            }
            Flush(); strikeNow = false;
            return toks;
        }
        static bool strikeNow;   // inside ~~…~~ while a piece of text is parsed

        static short Add(Doc d, Lk k) { d.links.Add(k); return (short)(d.links.Count - 1); }

        /// Plain text: bare URLs and file references become links.
        static void Plain(string s, R r, List<Tok> toks, Doc d)
        {
            int at = 0;
            foreach (Match m in AutoRx.Matches(s))
            {
                Lk lk = null;
                if (m.Groups["url"].Success) lk = new Lk { url = m.Value };
                else
                {
                    var f = m.Groups["file"].Value; int.TryParse(m.Groups["line"].Value, out var ln);
                    if (ResolveFile(f) != null) lk = new Lk { file = f, line = ln };
                }
                if (lk == null) continue;
                if (m.Index > at) Emit(s.Substring(at, m.Index - at), r, -1, toks);
                Emit(m.Value, r is R.Bold or R.BoldItalic ? R.LinkBold : R.Link, Add(d, lk), toks);
                at = m.Index + m.Length;
            }
            if (at < s.Length) Emit(at == 0 ? s : s.Substring(at), r, -1, toks);
        }

        static Lk FileLink(string s)
        {
            var m = FileOnlyRx.Match(s.Trim()); if (!m.Success) return null;
            var f = m.Groups["file"].Value; if (ResolveFile(f) == null) return null;
            int.TryParse(m.Groups["line"].Value, out var ln);
            return new Lk { file = f, line = ln };
        }

        /// `code`: a file in the project opens; a path that may be a scene object is checked when drawn.
        static void Code(string code, List<Tok> toks, Doc d)
        {
            short link = -1;
            var fl = code.Length < 260 ? FileLink(code) : null;
            if (fl != null) link = Add(d, fl);
            else if (code.Length <= 120 && code.Trim().Length > 0 && !NotSceneRx.IsMatch(code)) link = Add(d, new Lk { scene = code });
            int first = toks.Count;
            Emit(code, R.Code, link, toks);
            if (toks.Count > first) { var t = toks[first]; t.padL = 3; toks[first] = t; t = toks[^1]; t.padR = 3; toks[^1] = t; }
        }

        static void Emit(string s, R r, short link, List<Tok> toks)
        {
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\n') { toks.Add(new Tok { kind = 2, role = r, link = -1 }); i++; continue; }
                int j = i;
                if (c == ' ' || c == '\t')
                {
                    while (j < s.Length && (s[j] == ' ' || s[j] == '\t')) j++;
                    toks.Add(new Tok { kind = 1, s = r == R.Code ? s.Substring(i, j - i) : " ", role = r, link = link, w = r == R.Code ? SpaceW(r) * (j - i) : SpaceW(r), strike = strikeNow });
                }
                else
                {
                    while (j < s.Length && s[j] != ' ' && s[j] != '\t' && s[j] != '\n') j++;
                    var w = s.Substring(i, j - i);
                    toks.Add(new Tok { kind = 0, s = w, role = r, link = link, w = W(r, w), strike = strikeNow });
                }
                i = j;
            }
        }

        // ── code: a light lexer for C-like languages (C#, JS, JSON, HLSL…) and #-comment languages ──
        static readonly HashSet<string> Keywords = new(("abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double " +
            "else enum event explicit extern false finally fixed float for foreach get goto if implicit in init int interface internal is lock long namespace new null " +
            "object operator out override params private protected public readonly record ref return sbyte sealed set short sizeof stackalloc static string struct switch " +
            "this throw true try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while yield nameof let function export import from " +
            "of undefined def elif None True False self pass lambda not and or fi then done echo local").Split(' '));
        static byte[] Lex(string code, string lang)
        {
            var r = new byte[code.Length]; for (int i = 0; i < r.Length; i++) r[i] = (byte)R.Mono;
            lang = (lang ?? "").ToLowerInvariant();
            bool hash = lang is "sh" or "bash" or "zsh" or "shell" or "console" or "py" or "python" or "yaml" or "yml" or "toml" or "rb" or "ruby";
            bool cLike = lang is "cs" or "csharp" or "c#" or "js" or "javascript" or "mjs" or "ts" or "typescript" or "json" or "jsonc" or "java" or "c" or "cpp" or "c++"
                or "hlsl" or "glsl" or "shader" or "shaderlab" or "swift" or "kotlin" or "go" or "rust" or "luau" or "lua"
                || lang.Length == 0 && (code.Contains(';') || code.Contains('{') || code.Contains("//"));
            if (!cLike && !hash) return r;
            void Mark(int a, int b, R x) { for (int k = a; k < b && k < r.Length; k++) r[k] = (byte)x; }
            int n = code.Length, p = 0;
            while (p < n)
            {
                char c = code[p], nx = p + 1 < n ? code[p + 1] : '\0';
                if (cLike && c == '/' && nx == '/' || hash && c == '#' || lang.StartsWith("lua") && c == '-' && nx == '-')
                { int e = code.IndexOf('\n', p); if (e < 0) e = n; Mark(p, e, R.Com); p = e; continue; }
                if (cLike && c == '/' && nx == '*')
                { int e = code.IndexOf("*/", p + 2, StringComparison.Ordinal); e = e < 0 ? n : e + 2; Mark(p, e, R.Com); p = e; continue; }
                if (c == '"' || c == '\'' || c == '`' && cLike)
                {
                    bool verb = p > 0 && code[p - 1] == '@' || p > 1 && code[p - 1] == '$' && code[p - 2] == '@';
                    int s0 = p; while (s0 > 0 && (code[s0 - 1] == '@' || code[s0 - 1] == '$')) s0--;
                    int e = p + 1;
                    while (e < n)
                    {
                        char q = code[e];
                        if (!verb && q == '\\') { e += 2; continue; }
                        if (q == c) { if (verb && e + 1 < n && code[e + 1] == c) { e += 2; continue; } e++; break; }
                        if (q == '\n' && c != '`' && !verb) break;
                        e++;
                    }
                    Mark(s0, Mathf.Min(e, n), R.Str); p = Mathf.Min(e, n); continue;
                }
                if (char.IsDigit(c) && (p == 0 || !(char.IsLetterOrDigit(code[p - 1]) || code[p - 1] == '_')))
                { int e = p; while (e < n && (char.IsLetterOrDigit(code[e]) || code[e] == '.' || code[e] == '_') && !(code[e] == '.' && (e + 1 >= n || !char.IsDigit(code[e + 1])))) e++; Mark(p, e, R.Num); p = e; continue; }
                if (char.IsLetter(c) || c == '_')
                {
                    int e = p; while (e < n && (char.IsLetterOrDigit(code[e]) || code[e] == '_')) e++;
                    var w = code.Substring(p, e - p);
                    if (Keywords.Contains(w)) Mark(p, e, R.Kw);
                    else if (cLike && char.IsUpper(c) && lang != "json") Mark(p, e, R.Type);
                    p = e; continue;
                }
                p++;
            }
            return r;
        }

        // ── layout ──
        static Layout Lay(Doc d, float w)
        {
            var L = new Layout { links = d.links, raw = d.raw };
            float y = Blocks(L, d.blocks, 0, w, 0, false);
            L.h = Mathf.Ceil(y);
            // the last selectable piece ends the message
            for (int i = L.segs.Count - 1; i >= 0; i--) if (!L.segs[i].noSel) { var s = L.segs[i]; s.sep = ""; L.segs[i] = s; break; }
            return L;
        }

        static float Blocks(Layout L, List<Blk> blocks, float x, float w, float y, bool dim)
        {
            Blk prev = null;
            foreach (var b in blocks)
            {
                if (prev != null)
                    y += b.kind == K.Head ? (b.level <= 2 ? 16 : 12) : prev.kind == K.Head ? 6 : prev.kind == K.Item && b.kind == K.Item ? 4 : Gap;
                float ix = x + b.level * Indent;
                switch (b.kind)
                {
                    case K.Para: case K.Head:
                        y = Flow(L, b.toks, b.kind == K.Para ? x + (b.level > 0 ? b.level * Indent + 2 : 0) : x, w - (b.kind == K.Para && b.level > 0 ? b.level * Indent + 2 : 0), y, dim, "\n");
                        break;
                    case K.Item:
                    {
                        bool num = char.IsDigit(b.marker[0]);
                        float gutter = num ? Mathf.Max(20, W(R.Text, b.marker) + 6) : 16;
                        L.segs.Add(new Seg { r = new Rect(ix + (num ? 0 : 3), y, W(R.Text, b.marker), lh[0]), s = b.marker, role = R.Mark, link = -1, sep = " " });   // bullets and numbers in the accent
                        y = Flow(L, b.toks, ix + gutter + 2, w - (ix - x) - gutter - 2, y, dim, "\n");
                        break;
                    }
                    case K.Code: y = CodeBlock(L, b, ix, w - (ix - x), y); break;
                    case K.Table: y = Table(L, b, x, w, y); break;
                    case K.Rule: L.decos.Add(new Deco { r = new Rect(x, y + 6, w, 1), kind = D.Rule }); y += 13; break;
                    case K.Quote:
                    {
                        float y0 = y;
                        y = Blocks(L, b.inner, x + 14, w - 14, y, true);
                        L.decos.Add(new Deco { r = new Rect(x + 2, y0 + 1, 3, y - y0 - 2), kind = D.QuoteBar });
                        break;
                    }
                }
                prev = b;
            }
            return y;
        }

        /// Words in lines: wraps at spaces, keeps the source line breaks; runs of one style on a line become one piece.
        static float Flow(Layout L, List<Tok> toks, float x, float w, float y, bool dim, string endSep)
        {
            var line = new List<(Tok t, float x)>(); float cx = 0; Tok pend = default; bool hasPend = false;
            w = Mathf.Max(w, 30);
            void EmitLine(bool hard, bool last)
            {
                float h = lh[0];
                foreach (var (t, _) in line) h = Mathf.Max(h, lh[(int)t.role]);
                int i = 0, startSeg = L.segs.Count;
                while (i < line.Count)
                {
                    int j = i; var sb = new StringBuilder();
                    while (j < line.Count && line[j].t.role == line[i].t.role && line[j].t.link == line[i].t.link && line[j].t.strike == line[i].t.strike) { sb.Append(line[j].t.s); j++; }
                    var a = line[i]; var z = line[j - 1];
                    var text = sb.ToString();
                    if (z.t.kind == 1 && j == line.Count) text = text.TrimEnd();
                    float sx = a.x, sw = z.x + z.t.w - a.x;
                    L.segs.Add(new Seg { r = new Rect(x + sx, y, sw, h), s = text, role = a.t.role, link = a.t.link, sep = "", dim = dim, bg = a.t.role == R.Code, strike = a.t.strike });
                    L.maxX = Mathf.Max(L.maxX, x + z.x + z.t.w + z.t.padR);
                    i = j;
                }
                if (L.segs.Count > startSeg) { var s = L.segs[^1]; s.sep = last ? endSep : hard ? "\n" : " "; L.segs[^1] = s; }
                else if (hard || last) L.segs.Add(new Seg { r = new Rect(x, y, 0, h), s = "", link = -1, sep = last ? endSep : "\n" });   // an empty line keeps its line break when copied
                y += h; line.Clear(); cx = 0; hasPend = false;
            }
            foreach (var t0 in toks)
            {
                var t = t0;
                if (t.kind == 2) { EmitLine(true, false); continue; }
                if (t.kind == 1) { if (line.Count > 0) { pend = t; hasPend = true; } continue; }
                float sw = hasPend ? pend.w : 0, need = t.padL + t.w + t.padR;
                if (line.Count > 0 && cx + sw + need > w)
                {
                    // no space before this piece: it is glued to the pieces before it (**word**, `code`, a link) — they go down together
                    var carry = new List<Tok>();
                    if (!hasPend)
                    {
                        int k = line.Count; while (k > 0 && line[k - 1].t.kind == 0) k--;
                        if (k > 0) { for (int q = k; q < line.Count; q++) carry.Add(line[q].t); line.RemoveRange(k, line.Count - k); while (line.Count > 0 && line[^1].t.kind == 1) line.RemoveAt(line.Count - 1); }
                    }
                    EmitLine(false, false); sw = 0;
                    foreach (var ct in carry) { cx += ct.padL; line.Add((ct, cx)); cx += ct.w + ct.padR; }
                }
                if (line.Count == 0 && need > w)
                {   // a word longer than the line (a long URL or path): cut it by characters
                    var s = t.s; int k = 0;
                    while (k < s.Length)
                    {
                        int e = k + 1; while (e < s.Length && W(t.role, s.Substring(k, e - k + 1)) + t.padL + t.padR <= w) e++;
                        var piece = new Tok { s = s.Substring(k, e - k), role = t.role, link = t.link, w = W(t.role, s.Substring(k, e - k)), padL = k == 0 ? t.padL : 0, padR = e >= s.Length ? t.padR : 0 };
                        cx += piece.padL; line.Add((piece, cx)); cx += piece.w + piece.padR;
                        k = e; if (k < s.Length) EmitLine(false, false);
                    }
                    continue;
                }
                if (hasPend) { line.Add((pend, cx)); cx += sw; hasPend = false; }
                cx += t.padL; line.Add((t, cx)); cx += t.w + t.padR;
            }
            if (line.Count > 0 || toks.Count == 0 || toks[^1].kind == 2) EmitLine(false, true);
            else if (L.segs.Count > 0) { var s = L.segs[^1]; s.sep = endSep; L.segs[^1] = s; }
            return y;
        }

        static float CodeBlock(Layout L, Blk b, float x, float w, float y)
        {
            const float head = 24, pad = 12;
            int cols = Mathf.Max(8, Mathf.FloorToInt((w - pad * 2) / charW));
            var src = b.code.Split('\n');
            // a long line wraps at its last space in the second half of the row, else mid-word
            List<(int a, int e)> Pieces(string s)
            {
                var ps = new List<(int, int)>(); int a = 0;
                while (s.Length - a > cols)
                {
                    int e = a + cols, sp = s.LastIndexOf(' ', e - 1, cols);
                    if (sp > a + cols / 2) e = sp + 1;
                    ps.Add((a, e)); a = e;
                }
                ps.Add((a, s.Length));
                return ps;
            }
            int vis = 0; foreach (var s in src) vis += Pieces(s).Count;
            float h = head + vis * monoLH + 10;
            L.decos.Add(new Deco { r = new Rect(x, y, w, h), kind = D.CodeBox });
            if (b.lang.Length > 0) L.segs.Add(new Seg { r = new Rect(x + pad, y + 3, W(R.Faint, b.lang), head - 6), s = b.lang, role = R.Faint, link = -1, noSel = true });
            L.copies.Add(new CopyBtn { r = new Rect(x + w - 64, y + 3, 56, head - 6), code = b.code });
            float yy = y + head; int at = 0;
            for (int li = 0; li < src.Length; li++)
            {
                var s = src[li]; var pieces = Pieces(s);
                for (int p = 0; p < pieces.Count; p++)
                {
                    var (a, e) = pieces[p]; bool lastPiece = p == pieces.Count - 1;
                    int before = L.segs.Count;
                    int k = a;
                    while (k < e)
                    {
                        var role = (R)b.roles[at + k]; int j = k + 1; while (j < e && b.roles[at + j] == (byte)role) j++;
                        L.segs.Add(new Seg { r = new Rect(x + pad + (k - a) * charW, yy, (j - k) * charW, monoLH), s = s.Substring(k, j - k), role = role, link = -1, sep = "" });
                        k = j;
                    }
                    if (L.segs.Count == before) L.segs.Add(new Seg { r = new Rect(x + pad, yy, 0, monoLH), s = "", role = R.Mono, link = -1, sep = "" });
                    if (lastPiece) { var sg = L.segs[^1]; sg.sep = "\n"; L.segs[^1] = sg; }
                    L.maxX = Mathf.Max(L.maxX, x + w);
                    yy += monoLH;
                }
                at += s.Length + 1;
            }
            return y + h;
        }

        static float Table(Layout L, Blk b, float x, float w, float y)
        {
            int nc = b.rows[0].Count; const float cp = 8;
            var nat = new float[nc];
            foreach (var row in b.rows)
                for (int c = 0; c < nc; c++)
                {
                    float s = 0, m = 0;
                    foreach (var t in row[c]) { if (t.kind == 2) { m = Mathf.Max(m, s); s = 0; } else s += t.w + t.padL + t.padR; }
                    nat[c] = Mathf.Max(nat[c], Mathf.Max(m, s) + cp * 2 + 1);
                }
            var cw = (float[])nat.Clone();
            if (nat.Sum() > w)
            {   // too wide: narrow columns keep their width, wide ones share what is left
                var fixedCols = new bool[nc]; bool changed = true;
                while (changed)
                {
                    changed = false;
                    float free = w - Enumerable.Range(0, nc).Where(c => fixedCols[c]).Sum(c => nat[c]);
                    int open = fixedCols.Count(f => !f); if (open == 0) break;
                    float fair = free / open;
                    for (int c = 0; c < nc; c++) if (!fixedCols[c] && nat[c] <= fair) { fixedCols[c] = true; changed = true; }
                    if (!changed)
                    {
                        float wide = Enumerable.Range(0, nc).Where(c => !fixedCols[c]).Sum(c => nat[c]);
                        for (int c = 0; c < nc; c++) cw[c] = fixedCols[c] ? nat[c] : Mathf.Max(48, free * nat[c] / wide);
                    }
                }
            }
            float tw = Mathf.Min(w, cw.Sum()), y0 = y;
            for (int ri = 0; ri < b.rows.Count; ri++)
            {
                float rowEnd = y + 22, cx = x;
                for (int c = 0; c < nc; c++)
                {
                    float e = Flow(L, b.rows[ri][c], cx + cp, cw[c] - cp * 2, y + 4, false, c == nc - 1 ? "\n" : "\t");
                    rowEnd = Mathf.Max(rowEnd, e + 4); cx += cw[c];
                }
                if (ri == 0) L.decos.Add(new Deco { r = new Rect(x, y, tw, rowEnd - y), kind = D.TableHead });
                if (ri < b.rows.Count - 1) L.decos.Add(new Deco { r = new Rect(x, rowEnd, tw, 1), kind = D.TableLine });
                y = rowEnd;
            }
            L.decos.Add(new Deco { r = new Rect(x, y0, tw, y - y0), kind = D.TableFrame });
            L.maxX = Mathf.Max(L.maxX, x + tw);
            return y;
        }

        // ── drawing and input ──
        struct Pos { public int seg, ch; }
        static Layout sel; static Pos anchor, focus; static bool moved; static Vector2 downAt; static int pressLink = -1;
        static string copied; static double copiedAt;
        static readonly int Hash = "FlexLabChatText".GetHashCode();

        public static void Draw(Rect r, string text, bool user = false)
        {
            var L = Get(text, r.width, user); var e = Event.current; var o = r.position;
            var vis = Visible();
            bool paint = e.type == EventType.Repaint;

            // code Copy buttons take their clicks before the text does
            for (int i = 0; i < L.copies.Count; i++)
            {
                var c = L.copies[i]; var cr = new Rect(o.x + c.r.x, o.y + c.r.y, c.r.width, c.r.height);
                if (cr.yMax < vis.yMin || cr.y > vis.yMax) continue;
                if (GUI.Button(cr, GUIContent.none, GUIStyle.none))
                {
                    EditorGUIUtility.systemCopyBuffer = c.code; copied = c.code; copiedAt = EditorApplication.timeSinceStartup;
                    LastAction = "copy:" + c.code.Length;
                }
            }

            int id = GUIUtility.GetControlID(Hash, FocusType.Passive, r);
            var local = e.mousePosition - o;
            switch (e.GetTypeForControl(id))
            {
                case EventType.MouseDown:
                    if (!r.Contains(e.mousePosition)) { if (sel == L && e.button == 0) sel = null; break; }
                    if (e.button != 0) break;
                    GUIUtility.hotControl = id; GUIUtility.keyboardControl = 0;
                    sel = L; moved = false; downAt = e.mousePosition; pressLink = LinkAt(L, local);
                    var p = Hit(L, local);
                    if (e.clickCount >= 3) { anchor = new Pos(); focus = End(L); }
                    else if (e.clickCount == 2) Word(L, p);
                    else anchor = focus = p;
                    e.Use(); break;
                case EventType.MouseDrag when GUIUtility.hotControl == id && sel == L:
                    if ((e.mousePosition - downAt).sqrMagnitude > 9) moved = true;
                    if (moved) focus = Hit(L, local);
                    selecting = id; e.Use(); break;
                case EventType.Repaint when GUIUtility.hotControl == id && sel == L && moved:
                    focus = Hit(L, local); break;   // the chat scrolls under a still mouse while selecting: the selection follows
                case EventType.MouseUp when GUIUtility.hotControl == id:
                    GUIUtility.hotControl = 0; selecting = 0;
                    if (!moved && e.clickCount <= 1)
                    {
                        int lk = LinkAt(L, local);
                        if (lk >= 0 && lk == pressLink && Usable(L.links[lk])) { sel = null; Open(L.links[lk]); }
                    }
                    pressLink = -1; e.Use(); break;
                case EventType.ContextClick when r.Contains(e.mousePosition):
                    Menu(L, local); e.Use(); break;
                case EventType.ValidateCommand when sel == L && (e.commandName == "Copy" && Has() || e.commandName == "SelectAll") && GUIUtility.keyboardControl == 0:
                    e.Use(); break;
                case EventType.ExecuteCommand when sel == L && GUIUtility.keyboardControl == 0:
                    if (e.commandName == "Copy" && Has()) { EditorGUIUtility.systemCopyBuffer = Selected(L); e.Use(); }
                    else if (e.commandName == "SelectAll") { anchor = new Pos(); focus = End(L); e.Use(); }
                    break;
            }
            if (!paint) return;

            foreach (var dc in L.decos)
            {
                var dr = new Rect(o.x + dc.r.x, o.y + dc.r.y, dc.r.width, dc.r.height);
                if (dr.yMax < vis.yMin || dr.y > vis.yMax) continue;
                switch (dc.kind)
                {
                    case D.CodeBox: Box(dr, CodeBg, 8); if (!EditorGUIUtility.isProSkin) Frame(dr, line, 8); break;
                    case D.QuoteBar: Box(dr, new Color(accent.r, accent.g, accent.b, 0.6f), 1.5f); break;
                    case D.Rule: case D.TableLine: Box(dr, line, 0); break;
                    case D.TableHead: Box(dr, hover, 0); break;
                    case D.TableFrame: Frame(dr, line, 6); break;
                }
            }
            // selection
            if (sel == L && Has())
            {
                var (a, b) = Order();
                for (int i = a.seg; i <= b.seg && i < L.segs.Count; i++)
                {
                    var s = L.segs[i]; if (s.noSel) continue;
                    float x0 = i == a.seg ? CharX(s, a.ch) : 0, x1 = i == b.seg ? CharX(s, b.ch) : s.r.width;
                    if (i != b.seg)
                    {   // one band per line: reach the next piece on the same line
                        var nx = i + 1 < L.segs.Count ? L.segs[i + 1] : default;
                        if (i + 1 < L.segs.Count && !nx.noSel && Mathf.Approximately(nx.r.y, s.r.y) && nx.r.x >= s.r.xMax - 0.5f) x1 = nx.r.x - s.r.x;
                        else if (s.sep.Length > 0) x1 += 4;
                    }
                    if (x1 > x0) Box(new Rect(o.x + s.r.x + x0, o.y + s.r.y + 1, x1 - x0, s.r.height - 2), SelBg, 0);
                }
            }
            foreach (var s in L.segs)
            {
                if (s.s.Length == 0) continue;
                var sr = new Rect(o.x + s.r.x, o.y + s.r.y, s.r.width, s.r.height);
                if (sr.yMax < vis.yMin || sr.y > vis.yMax) continue;
                bool resolved = false;
                if (s.link >= 0)
                {
                    var lk = L.links[s.link];
                    resolved = Usable(lk);
                    if (resolved)
                    {
                        EditorGUIUtility.AddCursorRect(sr, MouseCursor.Link);
                        Clickable[Key(lk)] = GUIToScreen(sr);
                        bool web = lk.url != null, hov = Over(sr);
                        var ul = new Rect(sr.x, sr.y + sr.height / 2 + st[(int)s.role].lineHeight / 2 - 1, sr.width, 1);
                        var lc = Col(R.Link, false, true);
                        if (hov) Box(ul, lc, 0);
                        else { Box(ul, new Color(lc.r, lc.g, lc.b, IsLink(s.role) ? 0.45f : 0.3f), 0); }   // links: a quiet blue underline (a `path` in code type too)
                    }
                }
                if (s.bg)
                {
                    float bh = Mathf.Ceil(st[(int)R.Code].lineHeight) + 3;
                    Box(new Rect(sr.x - 3, sr.y + (sr.height - bh) / 2, sr.width + 6, bh), InlineBg, 4);
                }
                var style = st[(int)s.role];
                style.normal.textColor = s.role == R.Faint ? muted : s.link >= 0 && resolved && (IsLink(s.role) || s.role == R.Code) ? Col(R.Link, false, true)
                    : s.bg && s.role == R.Code ? (s.dim ? new Color(InlineCode.r, InlineCode.g, InlineCode.b, 0.75f) : InlineCode) : Col(s.role, s.dim && s.role != R.Code, resolved);
                tmp.text = s.s;
                style.Draw(sr, tmp, false, false, false, false);
                if (s.strike) Box(new Rect(sr.x, sr.y + sr.height / 2, sr.width, 1.2f), style.normal.textColor, 0);   // ~~strike~~
            }
            for (int i = 0; i < L.copies.Count; i++)
            {   // over the code box
                var c = L.copies[i]; var cr = new Rect(o.x + c.r.x, o.y + c.r.y, c.r.width, c.r.height);
                if (cr.yMax < vis.yMin || cr.y > vis.yMax) continue;
                bool done = copied == c.code && EditorApplication.timeSinceStartup - copiedAt < 1.5;
                var s = st[(int)R.Faint]; s.alignment = TextAnchor.MiddleRight;
                s.normal.textColor = Over(cr) ? text_ : muted; tmp.text = done ? "Copied" : "Copy";
                s.Draw(new Rect(cr.x, cr.y, cr.width - 4, cr.height), tmp, false, false, false, false);
                s.alignment = TextAnchor.MiddleLeft;
                EditorGUIUtility.AddCursorRect(cr, MouseCursor.Link);
                Clickable["copy:" + i] = GUIToScreen(cr);
            }
        }
        static Color text_ => FlexUI.text;

        static string Key(Lk k) => k.url != null ? "url:" + k.url : k.file != null ? "file:" + k.file + (k.line > 0 ? ":" + k.line : "") : "scene:" + k.scene;
        static Rect GUIToScreen(Rect r) { var p = GUIUtility.GUIToScreenPoint(r.position); return new Rect(p, r.size); }
        static bool Usable(Lk k) => k.scene == null || SceneObj(k.scene) != null;

        static int LinkAt(Layout L, Vector2 p)
        {
            foreach (var s in L.segs) if (s.link >= 0 && s.r.Contains(p)) return s.link;
            return -1;
        }
        static Pos Hit(Layout L, Vector2 p)
        {
            int best = -1; float bd = float.MaxValue;
            for (int i = 0; i < L.segs.Count; i++)
            {
                var s = L.segs[i]; if (s.noSel) continue;
                float dy = p.y < s.r.y ? s.r.y - p.y : p.y > s.r.yMax ? p.y - s.r.yMax : 0;
                float dx = p.x < s.r.x ? s.r.x - p.x : p.x > s.r.xMax ? p.x - s.r.xMax : 0;
                float d = dy * 1000 + dx; if (d < bd) { bd = d; best = i; }
            }
            if (best < 0) return new Pos();
            var b = L.segs[best];
            int ch = p.x <= b.r.x ? 0 : p.x >= b.r.xMax ? b.s.Length : CharAt(b, p.x - b.r.x);
            return new Pos { seg = best, ch = ch };
        }
        static float CharX(Seg s, int ch) => ch <= 0 ? 0 : ch >= s.s.Length ? s.r.width : Measure(s.role, s.s.Substring(0, ch));
        static int CharAt(Seg s, float x)
        {
            int lo = 0, hi = s.s.Length;
            while (lo < hi) { int mid = (lo + hi + 1) / 2; if (CharX(s, mid) <= x) lo = mid; else hi = mid - 1; }
            if (lo < s.s.Length && x - CharX(s, lo) > CharX(s, lo + 1) - x) lo++;
            return lo;
        }
        static Pos End(Layout L) => L.segs.Count == 0 ? new Pos() : new Pos { seg = L.segs.Count - 1, ch = L.segs[^1].s.Length };
        static void Word(Layout L, Pos p)
        {
            var s = L.segs[p.seg].s; int a = Mathf.Min(p.ch, s.Length), b = a;
            while (a > 0 && !char.IsWhiteSpace(s[a - 1])) a--;
            while (b < s.Length && !char.IsWhiteSpace(s[b])) b++;
            anchor = new Pos { seg = p.seg, ch = a }; focus = new Pos { seg = p.seg, ch = b };
        }
        static bool Has() => anchor.seg != focus.seg || anchor.ch != focus.ch;
        static (Pos, Pos) Order() => anchor.seg < focus.seg || anchor.seg == focus.seg && anchor.ch <= focus.ch ? (anchor, focus) : (focus, anchor);
        static string Selected(Layout L)
        {
            var (a, b) = Order(); var sb = new StringBuilder();
            for (int i = a.seg; i <= b.seg && i < L.segs.Count; i++)
            {
                var s = L.segs[i]; if (s.noSel) continue;
                int from = i == a.seg ? Mathf.Min(a.ch, s.s.Length) : 0, to = i == b.seg ? Mathf.Min(b.ch, s.s.Length) : s.s.Length;
                if (to > from) sb.Append(s.s, from, to - from);
                if (i != b.seg) sb.Append(s.sep);
            }
            return sb.ToString();
        }

        static void Menu(Layout L, Vector2 p)
        {
            var m = new GenericMenu();
            var picked = sel == L && Has() ? Selected(L) : null;
            if (picked != null) m.AddItem(new GUIContent("Copy"), false, () => EditorGUIUtility.systemCopyBuffer = picked); else m.AddDisabledItem(new GUIContent("Copy"));
            m.AddItem(new GUIContent("Copy Message"), false, () => EditorGUIUtility.systemCopyBuffer = L.raw);
            int lk = LinkAt(L, p);
            if (lk >= 0 && L.links[lk].url is string u) m.AddItem(new GUIContent("Copy Link"), false, () => EditorGUIUtility.systemCopyBuffer = u);
            if (lk >= 0 && L.links[lk].file is string f) m.AddItem(new GUIContent("Copy Path"), false, () => EditorGUIUtility.systemCopyBuffer = ResolveFile(f) ?? f);
            m.AddSeparator("");
            m.AddItem(new GUIContent("Select All"), false, () => { sel = L; anchor = new Pos(); focus = End(L); });
            m.ShowAsContext();
        }

        // ── what links do ──
        static void Open(Lk k)
        {
            if (k.url != null) { LastAction = "url:" + k.url; if (!DryRun) Application.OpenURL(k.url); return; }
            if (k.file != null)
            {
                var p = ResolveFile(k.file); LastAction = "file:" + (p ?? k.file) + ":" + k.line;
                if (DryRun || p == null) return;
                if (Preview != null && Preview(p, k.line)) return;   // the chat window shows it in its side panel
                var a = p.StartsWith("Assets/") || p.StartsWith("Packages/") ? AssetDatabase.LoadMainAssetAtPath(p) : null;
                if (a != null) AssetDatabase.OpenAsset(a, k.line > 0 ? k.line : -1);
                else InternalEditorUtility.OpenFileAtLineExternal(Path.GetFullPath(p), k.line > 0 ? k.line : -1);
                return;
            }
            var go = SceneObj(k.scene); LastAction = "scene:" + k.scene + (go ? "" : " (not found)");
            if (go) { Selection.activeGameObject = go; EditorGUIUtility.PingObject(go); }
        }

        // files: an index of the project's asset paths by file name (rebuilt when the project changes)
        static Dictionary<string, List<string>> byName;
        static void Index()
        {
            if (byName != null) return;
            byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in AssetDatabase.GetAllAssetPaths())
            {
                if (!(a.StartsWith("Assets/") || a.StartsWith("Packages/"))) continue;
                var n = Path.GetFileName(a);
                if (!byName.TryGetValue(n, out var l)) byName[n] = l = new List<string>();
                l.Add(a);
            }
            EditorApplication.projectChanged -= Forget; EditorApplication.projectChanged += Forget;
        }
        static void Forget() => byName = null;
        internal static string ResolveFile(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            p = p.Replace('\\', '/');
            try
            {
                if (Path.IsPathRooted(p))
                {
                    if (!File.Exists(p)) return null;
                    var root = Path.GetFullPath(".").Replace('\\', '/') + "/";
                    return p.StartsWith(root) ? p.Substring(root.Length) : p;
                }
                Index();
                if (byName.TryGetValue(Path.GetFileName(p), out var list))
                    foreach (var a in list) if (a.Equals(p, StringComparison.OrdinalIgnoreCase) || a.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase)) return a;
                return p.Contains('/') && File.Exists(p) ? p : null;
            }
            catch { return null; }
        }

        // scene objects: looked up when drawn, remembered until the hierarchy changes (at most once a second)
        static readonly Dictionary<string, GameObject> objs = new(); static bool objsDirty; static double objsAt;
        static GameObject SceneObj(string path)
        {
            if (objsDirty && EditorApplication.timeSinceStartup - objsAt > 1) { objs.Clear(); objsDirty = false; }
            if (objs.Count == 0) { objsAt = EditorApplication.timeSinceStartup; EditorApplication.hierarchyChanged -= Dirty; EditorApplication.hierarchyChanged += Dirty; }
            if (objs.TryGetValue(path, out var go) && (go || ReferenceEquals(go, null))) return go;
            go = FindObj(path); objs[path] = go; return go;
        }
        static void Dirty() => objsDirty = true;
        /// For the chat as a page (ChatPage): is this `code` span a file of the project, or an object of the open scene — what is
        /// drawn here as a link.
        internal static bool IsFileLink(string code) => !string.IsNullOrEmpty(code) && code.Length < 260 && FileLink(code) != null;
        internal static bool IsSceneLink(string code) => !string.IsNullOrEmpty(code) && code.Length <= 120 && code.Trim().Length > 0 && !NotSceneRx.IsMatch(code) && SceneObj(code) != null;
        /// What a click on a scene-object link does: selects it and shows it in the Hierarchy. False: no such object now.
        internal static bool ShowSceneObj(string path)
        {
            var go = string.IsNullOrEmpty(path) ? null : SceneObj(path);
            if (!go) return false;
            Selection.activeGameObject = go; EditorGUIUtility.PingObject(go);
            return true;
        }
        static GameObject FindObj(string path)
        {
            try
            {
                var p = path.Trim().Trim('/');
                if (p.Length == 0) return null;
                var go = GameObject.Find(p); if (go) return go;
                int k = p.IndexOf('/'); var rootName = k < 0 ? p : p.Substring(0, k); var rest = k < 0 ? null : p.Substring(k + 1);
                var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
                var roots = new List<GameObject>();
                if (stage != null) roots.Add(stage.prefabContentsRoot);
                for (int i = 0; i < SceneManager.sceneCount; i++) { var sc = SceneManager.GetSceneAt(i); if (sc.isLoaded) roots.AddRange(sc.GetRootGameObjects()); }
                foreach (var r in roots)
                {
                    if (r.name != rootName) continue;
                    if (rest == null) return r;
                    var t = r.transform.Find(rest); if (t) return t.gameObject;
                }
            }
            catch { }
            return null;
        }

        // only what is on screen is drawn (long code blocks stay fast)
        static Func<Rect> visGet;
        static Rect Visible()
        {
            if (visGet == null)
            {
                var prop = typeof(GUI).Assembly.GetType("UnityEngine.GUIClip")?.GetProperty("visibleRect", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var get = prop?.GetGetMethod(true);
                visGet = get != null ? (Func<Rect>)Delegate.CreateDelegate(typeof(Func<Rect>), get) : () => new Rect(-1e7f, -1e7f, 2e7f, 2e7f);
            }
            try { var v = visGet(); v.yMin -= 40; v.yMax += 40; return v; } catch { return new Rect(-1e7f, -1e7f, 2e7f, 2e7f); }
        }
    }
}
