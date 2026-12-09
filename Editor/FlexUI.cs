using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// The look of the FlexLab windows (FlexLab AI, FlexLab): Claude-like colors, rounded boxes, icons drawn by hand.
    public static class FlexUI
    {
        // ── theme ──
        public static bool inited, dark;
        public static Color bg, side, line, text, muted, faint, bubble, field, hover, sel, accent, errBg, errText, green, warn, bad;
        public static GUIStyle sText, sTitle, sSideTitle, sSideSub, sStep, sMuted, sErr, sInput, sHint, sChip, sGlyph, sArrow, sBig, sBtn;
        public static Color Hex(string h) { ColorUtility.TryParseHtmlString(h, out var c); return c; }
        public static GUIStyle S(int size, Color c, bool wrap = true, FontStyle f = FontStyle.Normal, TextAnchor a = TextAnchor.UpperLeft)
        {
            var s = new GUIStyle(EditorStyles.label) { fontSize = size, wordWrap = wrap, richText = false, fontStyle = f, alignment = a,
                padding = new RectOffset(0, 0, 0, 0), margin = new RectOffset(0, 0, 0, 0), border = new RectOffset(0, 0, 0, 0),
                clipping = TextClipping.Clip, imagePosition = ImagePosition.TextOnly, fixedHeight = 0, stretchHeight = false };
            foreach (var st in new[] { s.normal, s.hover, s.active, s.focused, s.onNormal, s.onHover, s.onActive, s.onFocused })
            { st.textColor = c; st.background = null; st.scaledBackgrounds = Array.Empty<Texture2D>(); }
            return s;
        }
        /// A monospace font of this OS: only fonts that are installed are named — a missing one (Menlo on Windows) made Unity warn on every
        /// drawn line ("Unable to load font face") and leave text out. null: none found, the editor's own font is used.
        public static Font MonoFont(int size)
        {
            if (monoFonts.TryGetValue(size, out var f) && f) return f;
            if (monoNames == null)
            {
                var have = new HashSet<string>(Font.GetOSInstalledFontNames(), StringComparer.OrdinalIgnoreCase);
                monoNames = new[] { "Menlo", "SF Mono", "Cascadia Mono", "Consolas", "Lucida Console", "DejaVu Sans Mono", "Liberation Mono", "Courier New" }
                    .Where(have.Contains).ToArray();
            }
            if (monoNames.Length == 0) return null;
            f = Font.CreateDynamicFontFromOSFont(monoNames, size); f.hideFlags = HideFlags.HideAndDontSave;
            return monoFonts[size] = f;
        }
        static string[] monoNames; static readonly Dictionary<int, Font> monoFonts = new();

        public static void Init()
        {
            if (inited && dark == EditorGUIUtility.isProSkin) return;
            inited = true; bool d = dark = EditorGUIUtility.isProSkin;
            // dark: neutral greys a little lighter than the Claude app's, closer to Unity's panels (less contrast, easier on the eyes)
            bg = d ? Hex("#1C1C1C") : Hex("#FAF9F5");
            side = d ? Hex("#222222") : Hex("#F0EEE6");
            line = d ? Hex("#363636") : Hex("#E0DDD3");
            text = d ? Hex("#D6D5D2") : Hex("#1F1E1D");   // softer than white on the dark page: easier on the eyes
            muted = d ? Hex("#8F8E8A") : Hex("#6F6C65");
            faint = d ? Hex("#6B6B6B") : Hex("#A7A399");
            bubble = d ? Hex("#2A2A2A") : Hex("#EAE7DD");
            field = d ? Hex("#363636") : Hex("#FFFFFF");
            hover = d ? Hex("#262626") : Hex("#E7E4DA");
            sel = d ? Hex("#363636") : Hex("#DFDBCF");
            accent = Hex("#D97757");
            errBg = d ? new Color(0.55f, 0.2f, 0.15f, 0.28f) : new Color(0.93f, 0.55f, 0.45f, 0.2f);
            errText = d ? Hex("#F0A090") : Hex("#A63A22");
            green = Hex("#6CC27A"); warn = Hex("#E8A33D"); bad = Hex("#E5685A");   // status colours: OK, needs attention, error
            sText = S(13, text); sTitle = S(13, text, false, FontStyle.Bold, TextAnchor.MiddleLeft);
            sSideTitle = S(12, text, false); sSideSub = S(10, muted, false);
            sStep = S(12, muted, false, FontStyle.Normal, TextAnchor.MiddleLeft); sMuted = S(12, muted, true);
            sErr = S(12, errText); sInput = S(15, text); sHint = S(15, faint, false);
            sChip = S(11, muted, false, FontStyle.Normal, TextAnchor.MiddleLeft);
            sGlyph = S(14, accent, false, FontStyle.Bold, TextAnchor.UpperLeft);
            sArrow = S(15, Color.white, false, FontStyle.Bold, TextAnchor.MiddleCenter);
            sBig = S(44, new Color(accent.r, accent.g, accent.b, 0.18f), false, FontStyle.Normal, TextAnchor.MiddleCenter);
            sBtn = S(12, text, false, FontStyle.Bold, TextAnchor.MiddleCenter);
        }

        // ── drawing ──
        public static bool Paint => Event.current.type == EventType.Repaint;
        /// Buttons are rounded rectangles (not pills or circles), in every theme.
        public const float ButtonRadius = 7f;
        public static void Box(Rect r, Color c, float radius) { if (Paint && c.a > 0) GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, c, 0, radius); }
        public static void Frame(Rect r, Color c, float radius, float w = 1) { if (Paint) GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, c, w, radius); }
        public static bool Over(Rect r) => r.Contains(Event.current.mousePosition);
        public static Rect Center(Rect r, float w, float h) => new(r.center.x - w / 2, r.center.y - h / 2, w, h);

        public static void IconSidebar(Rect r, Color c) { var b = Center(r, 16, 13); Frame(b, c, 3, 1.4f); Box(new Rect(b.x + 5, b.y + 1, 1.4f, b.height - 2), c, 0); }
        public static void IconPlus(Rect r, Color c) { Box(Center(r, 12, 1.6f), c, 0.8f); Box(Center(r, 1.6f, 12), c, 0.8f); }
        /// A git commit: a dot on a line.
        public static void IconCommit(Rect r, Color c) { Box(Center(r, 16, 1.6f), c, 0.8f); var o = Center(r, 8, 8); Box(o, bg, 4); Frame(o, c, 4, 1.6f); }
        /// The text cursor blinks only if the window repaints: while typing in a focused window, repaint twice a second.
        static double nextBlink;
        public static void Blink(EditorWindow w)
        {
            if (!w || !w.hasFocus || !EditorGUIUtility.editingTextField) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < nextBlink) return;
            nextBlink = now + 0.25; w.Repaint();
        }

        public static bool IconButton(Rect r, Action<Rect, Color> icon, string tip)
        {
            bool hov = Over(r);
            if (hov) Box(r, hover, 7);
            icon(r, hov ? text : muted);
            return GUI.Button(r, new GUIContent("", tip), GUIStyle.none) && Event.current.button == 0;   // a right-click is not a click here
        }
        /// Microphone, drawn smooth (a small texture made once from shapes, tinted when drawn).
        static Texture2D micTex;
        public static void IconMic(Rect r, Color c)
        {
            micTex ??= Shape(64, p =>
            {
                float body = Seg(p, new Vector2(0, 0.08f), new Vector2(0, 0.48f)) - 0.2f;                      // capsule
                var cc = new Vector2(0, 0.2f); float arc;
                if (p.y <= cc.y) arc = Mathf.Abs((p - cc).magnitude - 0.44f) - 0.065f;                          // the cup under it
                else arc = Mathf.Min((p - new Vector2(-0.44f, cc.y)).magnitude, (p - new Vector2(0.44f, cc.y)).magnitude) - 0.065f;
                float stem = Seg(p, new Vector2(0, -0.24f), new Vector2(0, -0.58f)) - 0.065f;
                float foot = Seg(p, new Vector2(-0.24f, -0.6f), new Vector2(0.24f, -0.6f)) - 0.065f;
                return Mathf.Min(Mathf.Min(body, arc), Mathf.Min(stem, foot));
            });
            if (Paint) GUI.DrawTexture(Center(r, 18, 18), micTex, ScaleMode.StretchToFill, true, 0, c, 0, 0);
        }
        /// A scene object: a small cube.
        static Texture2D cubeTex;
        public static void IconObject(Rect r, Color c)
        {
            cubeTex ??= Shape(64, p =>
            {
                // outline of a hexagon (cube seen from a corner) plus the three inner edges
                float hex = float.MaxValue; var v = new Vector2[6];
                for (int i = 0; i < 6; i++) { float a = Mathf.PI / 2 + i * Mathf.PI / 3; v[i] = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * 0.78f; }
                for (int i = 0; i < 6; i++) hex = Mathf.Min(hex, Seg(p, v[i], v[(i + 1) % 6]));
                float inner = Mathf.Min(Seg(p, Vector2.zero, v[0]), Mathf.Min(Seg(p, Vector2.zero, v[2]), Seg(p, Vector2.zero, v[4])));
                return Mathf.Min(hex, inner) - 0.07f;
            });
            if (Paint) GUI.DrawTexture(Center(r, 16, 16), cubeTex, ScaleMode.StretchToFill, true, 0, c, 0, 0);
        }
        // Scene marks: a map pin, a path (a zigzag with end dots), an area (a closed outline over a light fill)
        static Texture2D pinTex, pathTex, areaTex, areaFill;
        static readonly Vector2[] pathPts = { new(-0.8f, -0.5f), new(-0.27f, 0.42f), new(0.25f, -0.32f), new(0.8f, 0.5f) };
        static Vector2[] Penta() { var v = new Vector2[5]; for (int i = 0; i < 5; i++) { float a = Mathf.PI / 2 + i * 2 * Mathf.PI / 5; v[i] = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * 0.8f; } return v; }
        static float PentaIn(Vector2 p) { var v = Penta(); float d = float.MaxValue; bool inside = true; for (int i = 0; i < 5; i++) { var a = v[i]; var b = v[(i + 1) % 5]; d = Mathf.Min(d, Seg(p, a, b)); if ((b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x) < 0) inside = false; } return inside ? -d : d; }
        public static void IconPin(Rect r, Color c)
        {
            pinTex ??= Shape(64, p =>
            {
                var head = new Vector2(0, 0.28f);
                float t = Mathf.Clamp01((p.y + 0.85f) / 1.13f);
                float body = Mathf.Min((p - head).magnitude - 0.5f, Seg(p, new Vector2(0, -0.85f), head) - Mathf.Lerp(0.03f, 0.5f, t * t));
                return Mathf.Max(body, -((p - head).magnitude - 0.18f));   // a hole in the head
            });
            if (Paint) GUI.DrawTexture(Center(r, 18, 18), pinTex, ScaleMode.StretchToFill, true, 0, c, 0, 0);
        }
        public static void IconPath(Rect r, Color c)
        {
            pathTex ??= Shape(64, p =>
            {
                float d = float.MaxValue;
                for (int i = 1; i < pathPts.Length; i++) d = Mathf.Min(d, Seg(p, pathPts[i - 1], pathPts[i]) - 0.08f);
                return Mathf.Min(d, Mathf.Min((p - pathPts[0]).magnitude, (p - pathPts[^1]).magnitude) - 0.16f);
            });
            if (Paint) GUI.DrawTexture(Center(r, 18, 18), pathTex, ScaleMode.StretchToFill, true, 0, c, 0, 0);
        }
        public static void IconArea(Rect r, Color c)
        {
            areaFill ??= Shape(64, PentaIn);
            areaTex ??= Shape(64, p => Mathf.Abs(PentaIn(p)) - 0.07f);
            if (!Paint) return;
            GUI.DrawTexture(Center(r, 18, 18), areaFill, ScaleMode.StretchToFill, true, 0, new Color(c.r, c.g, c.b, 0.3f), 0, 0);
            GUI.DrawTexture(Center(r, 18, 18), areaTex, ScaleMode.StretchToFill, true, 0, c, 0, 0);
        }
        /// The FlexLab test tube: a tilted glass with liquid and a bubble.
        static Texture2D tubeTex, tubeTab;
        static float Tube(Vector2 q)
        {
            float a = -32 * Mathf.Deg2Rad;   // tilt to the right
            var p = new Vector2(q.x * Mathf.Cos(a) - q.y * Mathf.Sin(a), q.x * Mathf.Sin(a) + q.y * Mathf.Cos(a));
            Vector2 bottom = new(0, -0.5f), top = new(0, 0.6f);
            float d = Seg(p, bottom, top);
            float glass = p.y > 0.6f ? float.MaxValue : Mathf.Abs(d - 0.24f) - 0.065f;                       // open-top tube
            float rim = Seg(p, new Vector2(-0.34f, 0.62f), new Vector2(0.34f, 0.62f)) - 0.07f;
            float liquid = Mathf.Max(d - 0.13f, p.y + 0.02f);                                                   // lower half filled
            float bubble = Mathf.Abs((p - new Vector2(0.02f, 0.2f)).magnitude - 0.055f) - 0.03f;
            return Mathf.Min(Mathf.Min(glass, rim), Mathf.Min(liquid, bubble));
        }
        public static void IconTube(Rect r, Color c, float size = 18)
        {
            tubeTex ??= Shape(96, Tube);
            if (Paint) GUI.DrawTexture(Center(r, size, size), tubeTex, ScaleMode.StretchToFill, true, 0, c, 0, 0);
        }
        /// For the window tab: already orange (a tab icon isn't tinted).
        public static Texture2D TubeTab => tubeTab ? tubeTab : tubeTab = Shape(64, Tube, Hex("#D97757"));

        static float Seg(Vector2 p, Vector2 a, Vector2 b) { var ab = b - a; float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude); return (p - (a + ab * t)).magnitude; }
        /// A white texture from a distance function (−1…1 square, y up): inside where it is below 0, with soft edges.
        /// A progress ring, drawn smooth from textures (not lines, which blur when thick): `used` 0..1 from 12 o'clock, clockwise.
        static Texture2D ringTrack; static readonly Dictionary<int, Texture2D> ringArcs = new();
        public static void Ring(Rect r, float used, Color track, Color fill)
        {
            if (!Paint) return;
            const float R = 0.72f, W = 0.17f;   // in an 18-pt square: radius 6.5 pt, stroke 3 pt
            ringTrack ??= Shape(72, p => Mathf.Abs(p.magnitude - R) - W);
            var box = Center(r, 18, 18);
            GUI.DrawTexture(box, ringTrack, ScaleMode.StretchToFill, true, 0, track, 0, 0);
            int pct = Mathf.RoundToInt(Mathf.Clamp01(used) * 100); if (pct == 0) return;
            if (!ringArcs.TryGetValue(pct, out var arc))
            {
                float u = pct / 100f, end = u * Mathf.PI * 2;
                var p0 = new Vector2(0, R); var p1 = new Vector2(R * Mathf.Sin(end), R * Mathf.Cos(end));
                ringArcs[pct] = arc = Shape(72, p =>
                {
                    float a = Mathf.Atan2(p.x, p.y); if (a < 0) a += Mathf.PI * 2;
                    return a <= end ? Mathf.Abs(p.magnitude - R) - W : Mathf.Min((p - p0).magnitude, (p - p1).magnitude) - W;   // round ends
                });
            }
            GUI.DrawTexture(box, arc, ScaleMode.StretchToFill, true, 0, fill, 0, 0);
        }

        static Texture2D Shape(int size, Func<Vector2, float> sdf, Color? tint = null)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    var p = new Vector2((x + 0.5f) / size * 2 - 1, (y + 0.5f) / size * 2 - 1);
                    var a = Mathf.Clamp01(0.5f - sdf(p) * size / 2);
                    var c = tint ?? Color.white; px[y * size + x] = new Color(c.r, c.g, c.b, a);
                }
            t.SetPixels32(px); t.Apply();
            return t;
        }
        public static void IconClose(Rect r, Color c)
        {
            // an × from small squares along the two diagonals
            for (int i = -3; i <= 3; i++) { Box(new Rect(r.center.x + i - 0.8f, r.center.y + i - 0.8f, 1.6f, 1.6f), c, 0.8f); Box(new Rect(r.center.x + i - 0.8f, r.center.y - i - 0.8f, 1.6f, 1.6f), c, 0.8f); }
        }
        // line icons like Claude Code's message actions (16 px, 1.5 px strokes)
        static void Lines(Rect r, Color c, params Vector2[][] paths)
        {
            var o = new Vector2(r.center.x - 8, r.center.y - 8);
            var was = Handles.color; Handles.color = c;
            foreach (var p in paths) Handles.DrawAAPolyLine(2.2f, p.Select(v => (Vector3)(o + v)).ToArray());
            Handles.color = was;
        }
        static Vector2 V(float x, float y) => new Vector2(x, y);
        static Vector2[] Arc(float cx, float cy, float rad, float from, float to, int n = 14) =>
            Enumerable.Range(0, n + 1).Select(i => { var a = Mathf.Deg2Rad * Mathf.Lerp(from, to, i / (float)n); return V(cx + Mathf.Cos(a) * rad, cy + Mathf.Sin(a) * rad); }).ToArray();
        public static void IconCopy(Rect r, Color c) { var b = Center(r, 9, 9); b.x += 2; b.y += 2; Frame(b, c, 2, 1.3f); Lines(r, c, new[] { V(3.5f, 10.5f), V(3.5f, 3.5f), V(10.5f, 3.5f) }); }
        public static void IconPencil(Rect r, Color c) => Lines(r, c, new[] { V(3, 13), V(3.5f, 10), V(11, 2.5f), V(13.5f, 5), V(6, 12.5f), V(3, 13) }, new[] { V(9.5f, 4), V(12, 6.5f) });
        public static void IconRewind(Rect r, Color c) => Lines(r, c, Arc(8, 8.5f, 5.2f, 200, 520), new[] { V(2.6f, 3.6f), V(2.9f, 6.9f), V(6.2f, 6.6f) });
        // one line in, two out with arrows (like Claude Code's "Fork from here")
        public static void IconFork(Rect r, Color c) => Lines(r, c, new[] { V(2, 8), V(6, 8), V(12.5f, 3) }, new[] { V(6, 8), V(12.5f, 13) },
            new[] { V(9.3f, 3), V(12.5f, 3), V(12.5f, 6.2f) }, new[] { V(9.3f, 13), V(12.5f, 13), V(12.5f, 9.8f) });

        /// A chevron for tree rows: › closed, ⌄ open.
        /// A chevron 1.4× the usual: down, or up when `up`
        public static void IconChevronBig(Rect r, Color c, bool up) =>
            Lines(r, c, up ? new[] { V(3.8f, 10.1f), V(8, 5.9f), V(12.2f, 10.1f) } : new[] { V(3.8f, 5.9f), V(8, 10.1f), V(12.2f, 5.9f) });
        public static void IconChevronUp(Rect r, Color c) => Lines(r, c, new[] { V(5, 9.5f), V(8, 6.5f), V(11, 9.5f) });
        public static void IconChevron(Rect r, Color c, bool open) => Lines(r, c, open ? new[] { V(5, 6.5f), V(8, 9.5f), V(11, 6.5f) } : new[] { V(6.5f, 5), V(9.5f, 8), V(6.5f, 11) });
        public static void IconFile(Rect r, Color c) { var b = Center(r, 10, 13); Frame(b, c, 2, 1.3f); Box(new Rect(b.x + 2.5f, b.y + 4, 5, 1.2f), c, 0); Box(new Rect(b.x + 2.5f, b.y + 7, 5, 1.2f), c, 0); }
        public static void IconFolder(Rect r, Color c) { var b = Center(r, 14, 10); b.y += 1; Frame(b, c, 2, 1.3f); Box(new Rect(b.x, b.y - 2.5f, 6, 3), c, 1.2f); }

        /// A switch like on a phone; the whole row is clickable. Returns the new value.
        public static bool Switch(Rect row, string label, bool on, string tip = null)
        {
            bool hov = Over(row);
            if (hov) Box(row, hover, 8);
            var track = new Rect(row.xMax - 40, row.center.y - 9, 32, 18);
            Box(track, on ? accent : (dark ? Hex("#4A4A4A") : Hex("#CFCBC0")), 9);
            Box(new Rect(on ? track.xMax - 16 : track.x + 2, track.y + 2, 14, 14), Color.white, 7);
            var st = new GUIStyle(sSideTitle) { wordWrap = true, alignment = TextAnchor.MiddleLeft, fontSize = 12 };
            GUI.Label(new Rect(row.x + 10, row.y, row.width - 60, row.height), new GUIContent(label, tip), st);
            return GUI.Button(row, GUIContent.none, GUIStyle.none) ? !on : on;
        }

        /// A switch with a plain one-line explanation under its label (the whole text in the tooltip when it doesn't fit).
        public static bool Switch(Rect row, string label, string sub, bool on)
        {
            bool hov = Over(row);
            if (hov) Box(row, hover, 8);
            var track = new Rect(row.xMax - 40, row.center.y - 9, 32, 18);
            Box(track, on ? accent : (dark ? Hex("#4A4A4A") : Hex("#CFCBC0")), 9);
            Box(new Rect(on ? track.xMax - 16 : track.x + 2, track.y + 2, 14, 14), Color.white, 7);
            float w = row.width - 60, top = row.y + (row.height - 36) / 2;
            GUI.Label(new Rect(row.x + 10, top, w, 18), Fit(label, sSideTitle, w), new GUIStyle(sSideTitle) { fontSize = 12, alignment = TextAnchor.MiddleLeft });
            var ss = new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
            GUI.Label(new Rect(row.x + 10, top + 18, w, 18), Fit(sub, ss, w), ss);
            return GUI.Button(row, new GUIContent("", sub), GUIStyle.none) ? !on : on;
        }

        /// A rounded text field with a label above. Password fields hide the text. An empty field shows the grey placeholder.
        public static string Field(Rect r, string label, string value, bool password = false, string placeholder = null)
        {
            GUI.Label(new Rect(r.x + 2, r.y, r.width, 16), label, sSideSub);
            var box = new Rect(r.x, r.y + 17, r.width, r.height - 17);
            Box(box, field, 8); Frame(box, line, 8);
            var st = new GUIStyle(sInput) { fontSize = 12, wordWrap = false, alignment = TextAnchor.MiddleLeft };
            var inner = new Rect(box.x + 9, box.y, box.width - 18, box.height);
            if (string.IsNullOrEmpty(value) && placeholder != null) GUI.Label(inner, placeholder, new GUIStyle(sHint) { fontSize = 12, alignment = TextAnchor.MiddleLeft });   // grey in every state: never lights up on hover or focus
            return password ? EditorGUI.PasswordField(inner, value, st) : EditorGUI.TextField(inner, value, st);
        }

        /// One line of text that fits the width, with "…" at the end.
        public static string Fit(string s, GUIStyle st, float w)
        {
            if (st.CalcSize(new GUIContent(s)).x <= w) return s;
            int lo = 0, hi = s.Length;
            while (lo < hi) { int m = (lo + hi + 1) / 2; if (st.CalcSize(new GUIContent(s.Substring(0, m).TrimEnd() + "…")).x <= w) lo = m; else hi = m - 1; }
            return s.Substring(0, lo).TrimEnd() + "…";
        }

        /// The width a Pill needs for its label (buttons are sized to what they say, not stretched).
        public static float PillWidth(string label, float pad = 28) => sBtn.CalcSize(new GUIContent(label)).x + pad;

        /// A Pill with a tooltip; enabled = false greys it out (the tooltip still shows), selected = it is open now.
        public static bool Pill(Rect r, string label, bool primary, string tip, bool enabled = true, bool selected = false, int fontSize = 0)
        {
            bool hov = enabled && Over(r);
            var tint = new Color(accent.r, accent.g, accent.b, hov ? 0.3f : 0.2f);
            var fill = primary ? (hov ? Color.Lerp(accent, Color.white, 0.12f) : accent) : selected ? tint : hov ? sel : hover;
            if (!enabled) fill.a *= 0.5f;
            Box(r, fill, ButtonRadius);
            var st = new GUIStyle(sBtn); st.normal.textColor = primary ? Color.white : !enabled ? faint : text;
            if (fontSize > 0) st.fontSize = fontSize;
            GUI.Label(r, label, st);
            if (enabled) EditorGUIUtility.AddCursorRect(r, MouseCursor.Link);
            return GUI.Button(r, new GUIContent("", tip), GUIStyle.none) && enabled;
        }

        /// A round status mark: a soft circle in the status colour with a glyph in it (✓, !, ↓…).
        public static void StatusMark(Rect r, Color c, string glyph)
        {
            var o = Center(r, 22, 22);
            Box(o, new Color(c.r, c.g, c.b, 0.18f), 11);
            GUI.Label(o, glyph, new GUIStyle(sBtn) { fontSize = 11, alignment = TextAnchor.MiddleCenter, normal = { textColor = c } });
        }

        /// A small rounded count (errors waiting, …) at the right edge of r.
        public static void Badge(Rect r, int n, Color c, string tip)
        {
            var st = new GUIStyle(sBtn) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
            var t = n > 99 ? "99+" : n.ToString(); float w = Mathf.Max(18, st.CalcSize(new GUIContent(t)).x + 10);
            var b = new Rect(r.xMax - w, r.y, w, r.height);
            Box(b, c, r.height / 2);
            GUI.Label(b, new GUIContent(t, tip), st);
        }

        public static bool Pill(Rect r, string label, bool primary)
        {
            bool hov = Over(r);
            Box(r, primary ? (hov ? Color.Lerp(accent, Color.white, 0.12f) : accent) : (hov ? sel : hover), ButtonRadius);
            var st = new GUIStyle(sBtn); st.normal.textColor = primary ? Color.white : text;
            GUI.Label(r, label, st);
            return GUI.Button(r, GUIContent.none, GUIStyle.none);
        }

    }
}
