using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// The last 20 s of Play that "Clip" froze, like a small video review tool: scrub the filmstrip, step frames, and mark what's
    /// wrong — each mark is a time range with red paint on its frames and an optional "what's wrong"; mark 1 starts as the whole clip (drag its ends to trim) — then send all marks to the
    /// chat: their frames with the paint burned in, a close crop, the objects under the paint and how they moved, the console.
    public class ReplayWindow : EditorWindow
    {
        // red paint over what's wrong, like a marker pen: one colour, see-through so the picture under it stays readable
        [Serializable] class Stroke { public int frame; public float size; public List<Vector2> pts = new(); }   // points 0..1 from the top-left
        [Serializable] class Mark { public int a, b; public string text = ""; public List<Stroke> strokes = new(); }
        static readonly Color Red = new(1f, 0.23f, 0.23f, 1f);
        const float PaintAlpha = 0.45f;
        const int Lead = 5;   // a new mark reaches half a second (5 frames) each side of its frame
        static readonly Color Playhead = Hex("#ff5c6c");

        [NonSerialized] List<FlightRecorder.Frame> frames = new();   // pictures aren't serialized: over a script reload they come back from the clip on disk
        [SerializeField] List<Mark> marks = new();   // survive a script reload
        [SerializeField] int sel = -1;   // the mark being edited
        Mark Sel => sel >= 0 && sel < marks.Count ? marks[sel] : null;
        int cur;
        float brush = 0.035f;   // of the picture's width; [ and ] change it
        bool playing; double playClock, flashAt = -10;
        Stroke drawing;
        bool focusText;
        int hoverAt = -1;
        readonly Dictionary<int, Texture2D> cache = new(); readonly List<int> lru = new();
        // the paint of the frame on screen: one see-through layer, rebuilt when the frame or its strokes change
        Texture2D layer; byte[] cov; Color32[] layerPx; int layerFor = -1;

        IEnumerable<Stroke> On(int frame) => marks.SelectMany(m => m.strokes).Where(s => s.frame == frame);

        Texture2D Layer()
        {
            int w = Mathf.Max(2, frames[cur].w), h = Mathf.Max(2, frames[cur].h);
            if (!layer || layer.width != w || layer.height != h)
            {
                if (layer) DestroyImmediate(layer);
                layer = new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear };
                cov = new byte[w * h]; layerPx = new Color32[w * h];
                var c = (Color32)Red; c.a = 0; for (int k = 0; k < layerPx.Length; k++) layerPx[k] = c;   // red at zero alpha: no dark rim when filtered
                layerFor = -1;
            }
            if (layerFor == cur) return layer;
            Array.Clear(cov, 0, cov.Length);
            foreach (var s in On(cur)) for (int k = 0; k < s.pts.Count; k++) Capsule(cov, w, h, s.pts[Mathf.Max(0, k - 1)], s.pts[k], s.size * w / 2);
            if (drawing != null) for (int k = 0; k < drawing.pts.Count; k++) Capsule(cov, w, h, drawing.pts[Mathf.Max(0, k - 1)], drawing.pts[k], drawing.size * w / 2);
            Upload(); layerFor = cur; return layer;
        }
        void Upload()
        {
            for (int k = 0; k < cov.Length; k++) layerPx[k].a = (byte)(cov[k] * PaintAlpha);
            layer.SetPixels32(layerPx); layer.Apply();
        }

        // one segment of a stroke into a coverage map (0..255, rows bottom-up like a texture): exact distance with a soft 1 px edge,
        // the larger value wins so overlaps don't get darker
        static void Capsule(byte[] cov, int W, int H, Vector2 p0, Vector2 p1, float rad)
        {
            Vector2 a = new(p0.x * W, p0.y * H), b = new(p1.x * W, p1.y * H), ab = b - a; float len2 = ab.sqrMagnitude, r = rad + 1;
            int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, b.x) - r)), x1 = Mathf.Min(W - 1, Mathf.CeilToInt(Mathf.Max(a.x, b.x) + r));
            int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, b.y) - r)), y1 = Mathf.Min(H - 1, Mathf.CeilToInt(Mathf.Max(a.y, b.y) + r));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    float t = len2 > 0 ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / len2) : 0;
                    float c = rad + 0.5f - (p - a - ab * t).magnitude;
                    if (c <= 0) continue;
                    int k = (H - 1 - y) * W + x; byte v = (byte)(Mathf.Min(1, c) * 255);
                    if (v > cov[k]) cov[k] = v;
                }
        }

        public static void Open()
        {
            var w = GetWindow<ReplayWindow>("Replay");
            w.minSize = new Vector2(640, 440);
            w.Load(FlightRecorder.Caught);
            w.Show(); w.Focus();
        }

        void Load(List<FlightRecorder.Frame> f)
        {
            if (f != null && f == frames) return;   // the same clip: keep the marks
            Clear();
            frames = f ?? new List<FlightRecorder.Frame>();
            cur = Mathf.Max(0, frames.Count - 1); marks.Clear(); sel = -1; playing = false; drawing = null;
        }

        void OnEnable()
        {
            wantsMouseMove = true;   // the brush ring follows the mouse
            frames ??= new();
            if (frames.Count == 0 && FlightRecorder.Caught != null) { frames = FlightRecorder.Caught; cur = Mathf.Max(0, frames.Count - 1); }   // over a script reload: marks stay
            marks.RemoveAll(m => m.b >= frames.Count);
        }
        void OnDisable() => Clear();
        void Clear()
        {
            foreach (var t in cache.Values) if (t) DestroyImmediate(t); cache.Clear(); lru.Clear();
            if (layer) DestroyImmediate(layer); layer = null; layerFor = -1;
        }

        Texture2D Tex(int i)
        {
            if (i < 0 || i >= frames.Count || frames[i].jpg == null) return null;
            if (cache.TryGetValue(i, out var t) && t) { lru.Remove(i); lru.Add(i); return t; }
            t = new Texture2D(2, 2, TextureFormat.RGB24, false) { hideFlags = HideFlags.HideAndDontSave };
            t.LoadImage(frames[i].jpg);
            cache[i] = t; lru.Add(i);
            while (lru.Count > 80) { var old = lru[0]; lru.RemoveAt(0); if (cache.TryGetValue(old, out var o) && o) DestroyImmediate(o); cache.Remove(old); }
            return t;
        }

        void Update()
        {
            if (EditorApplication.timeSinceStartup - flashAt < 1.3) Repaint();
            if (!playing || frames.Count == 0) return;
            if (EditorApplication.timeSinceStartup - playClock < 1 / FlightRecorder.Rate) return;
            playClock = EditorApplication.timeSinceStartup;
            var (start, end) = Range();
            cur = cur >= end || cur < start ? start : cur + 1;
            Repaint();
        }

        // ── marks ──
        Mark NewMark(int at)
        {
            var m = new Mark { a = Mathf.Max(0, at - Lead), b = Mathf.Min(frames.Count - 1, at + Lead) };
            marks.Add(m); marks.Sort((x, y) => x.a.CompareTo(y.a));
            Select(marks.IndexOf(m), seek: false);
            return m;
        }
        /// Edit mark i (-1: none).
        void Select(int i, bool seek = true)
        {
            var keep = i >= 0 && i < marks.Count ? marks[i] : null;
            sel = keep != null ? marks.IndexOf(keep) : -1;
            if (seek && keep != null) cur = keep.strokes.Count > 0 ? keep.strokes.Min(s => s.frame) : keep.a;
            GUIUtility.keyboardControl = 0;
        }
        void Remove(Mark m) { marks.Remove(m); sel = -1; layerFor = -1; }
        (int a, int b) Range() => Sel is Mark m ? (m.a, m.b) : (0, frames.Count - 1);

        void OnGUI()
        {
            FlexUI.Init(); Styles();
            var e = Event.current;
            if (e.type == EventType.MouseMove) Repaint();
            EditorGUI.DrawRect(new Rect(0, 0, position.width, position.height), bg);
            if (frames.Count == 0)
            {
                GUI.Label(new Rect(0, 0, position.width, position.height), "No replay yet.\nIn Play, press Replay in FlexLab AI.",
                    new GUIStyle(EditorStyles.label) { alignment = TextAnchor.MiddleCenter, wordWrap = true, normal = { textColor = muted }, fontSize = 13 });
                return;
            }
            cur = Mathf.Clamp(cur, 0, frames.Count - 1);
            if (marks.Count == 0) { marks.Add(new Mark { a = 0, b = frames.Count - 1 }); sel = 0; }   // mark 1 = the whole clip: drag its ends to trim
            if (sel >= marks.Count) sel = -1;
            if (marks.Count == 1 && sel < 0) sel = 0;   // one mark: always the one being edited, its ends ready to drag
            Keys(e);
            const float Bar = 40, ComposerH = 46, TimeH = 92;
            TopBar(new Rect(0, 0, position.width, Bar), e);
            var view = new Rect(10, Bar + 6, position.width - 20, position.height - Bar - ComposerH - TimeH - 46);
            Picture(view, e);
            Composer(new Rect(10, view.yMax + 20, position.width - 20, ComposerH), e);   // the console line above it, a clear gap below
            Timeline(new Rect(10, position.height - TimeH - 6, position.width - 20, TimeH), e);
        }

        static GUIStyle stClock, stChip, stHint, stLog, stRuler, stField, stRange, stHover; static bool stDark;
        static void Styles()
        {
            if (stClock != null && stDark == dark) return;
            stDark = dark;
            stClock = new GUIStyle(sStep) { normal = { textColor = text } };
            stChip = new GUIStyle(sChip) { alignment = TextAnchor.MiddleLeft, normal = { textColor = text } };
            stHint = new GUIStyle(sStep) { normal = { textColor = faint } };
            stLog = new GUIStyle(sChip) { normal = { textColor = warn } };
            stRuler = new GUIStyle(sChip) { fontSize = 10, alignment = TextAnchor.UpperCenter, normal = { textColor = muted } };
            stField = new GUIStyle(sStep) { normal = { textColor = text }, focused = { textColor = text }, alignment = TextAnchor.MiddleLeft };
            stRange = new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter, normal = { textColor = text } };
            stHover = new GUIStyle(sChip) { alignment = TextAnchor.MiddleCenter, normal = { textColor = text } };
        }

        // ── top: play, where we are, one chip per mark, + ──
        void TopBar(Rect r, Event e)
        {
            Box(new Rect(r.x, r.yMax - 1, r.width, 1), line, 0);
            var play = new Rect(10, 7, 30, 26);
            if (Pill(play, playing ? "❚❚" : "▶", false, playing ? "Pause" : "Play")) { playing = !playing; playClock = 0; }
            GUI.Label(new Rect(play.xMax + 10, 7, 210, 26), $"{Clock(cur)}   ·   frame {cur + 1} of {frames.Count}", stClock);
            float x = play.xMax + 230, right = r.xMax - 40;
            var add = new Rect(r.xMax - 36, 7, 26, 26);
            if (Pill(add, "+", false, "New mark")) { NewMark(cur); focusText = true; }
            for (int i = 0; i < marks.Count; i++)
            {
                var m = marks[i]; var label = $"{i + 1}  " + (string.IsNullOrWhiteSpace(m.text) ? "what's wrong?" : m.text.Trim());
                float w = Mathf.Min(170, stChip.CalcSize(new GUIContent(label)).x + 30);
                if (x + w > right) { GUI.Label(new Rect(x, 7, 40, 26), $"+{marks.Count - i}", stChip); break; }
                var c = new Rect(x, 7, w, 26); bool on = i == sel, hov = Over(c);
                Box(c, on ? sel_ : hover, 13); if (on) Frame(c, new Color(text.r, text.g, text.b, 0.5f), 13);
                if (string.IsNullOrWhiteSpace(m.text)) Box(new Rect(c.x + 9, c.y + 10, 6, 6), muted, 3);
                GUI.Label(new Rect(c.x + 20, c.y, c.width - 26, c.height), new GUIContent(Fit(label, stChip, c.width - 26), m.text), stChip);
                if (e.type == EventType.MouseDown && e.button == 0 && hov) { Select(i); playing = false; e.Use(); }
                x += w + 6;
            }
        }
        static Color sel_ => FlexUI.sel;

        string Clock(int i) => $"{frames[i].real - frames[frames.Count - 1].real:0.0} s";

        // ── the frame, the paint on it; left drag paints, right click removes a stroke ──
        Rect pic;
        void Picture(Rect area, Event e)
        {
            var tex = Tex(cur);
            float aspect = frames[cur].w / (float)Mathf.Max(1, frames[cur].h);
            float w = Mathf.Min(area.width, area.height * aspect), h = w / aspect;
            pic = new Rect(area.x + (area.width - w) / 2, area.y + (area.height - h) / 2, w, h);
            if (tex) GUI.DrawTexture(pic, tex, ScaleMode.StretchToFill);
            if (drawing != null || On(cur).Any()) GUI.DrawTexture(pic, Layer(), ScaleMode.StretchToFill, true);
            Vector2 N(Vector2 p) => new((p.x - pic.x) / pic.width, (p.y - pic.y) / pic.height);
            bool inPic = pic.Contains(e.mousePosition);
            if (inPic) EditorGUIUtility.AddCursorRect(pic, MouseCursor.ArrowPlus);

            if (e.type == EventType.MouseDown && inPic && e.button == 1) { Erase(N(e.mousePosition)); e.Use(); }
            else if (e.type == EventType.MouseDown && inPic && e.button == 0)
            {
                playing = false; GUIUtility.keyboardControl = 0;
                drawing = new Stroke { frame = cur, size = brush, pts = { N(e.mousePosition) } };
                var lt = Layer(); Capsule(cov, lt.width, lt.height, drawing.pts[0], drawing.pts[0], brush * lt.width / 2); Upload();
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && drawing != null)
            {
                var p = N(e.mousePosition); var last = drawing.pts[drawing.pts.Count - 1];
                if ((p - last).magnitude * pic.width >= 1.5f)
                {
                    drawing.pts.Add(p);
                    var lt = Layer(); Capsule(cov, lt.width, lt.height, last, p, drawing.size * lt.width / 2); Upload();
                }
                e.Use(); Repaint();
            }
            else if (e.type == EventType.MouseUp && drawing != null)
            {   // the paint goes to the selected mark if this frame is in its part; otherwise it starts a new mark here
                var m = Sel is Mark s && cur >= s.a && cur <= s.b ? s : NewMark(cur);
                m.strokes.Add(drawing); drawing = null; layerFor = -1;
                if (string.IsNullOrWhiteSpace(m.text)) focusText = true;
                e.Use(); Repaint();
            }
            // the brush size under the mouse, drawn last (also while painting)
            if (e.type == EventType.Repaint && inPic)
            {
                float r = brush * pic.width / 2; var c = new Rect(e.mousePosition.x - r, e.mousePosition.y - r, r * 2, r * 2);
                Frame(new Rect(c.x - 1, c.y - 1, c.width + 2, c.height + 2), new Color(0, 0, 0, 0.35f), r + 1, 1);   // readable on bright frames
                Frame(c, new Color(1, 1, 1, 0.9f), r, 1.5f);
            }
            var logs = frames[cur].logs;
            if (logs.Count > 0) GUI.Label(new Rect(area.x + 4, area.yMax + 1, area.width, 16), logs[0], stLog);
        }

        void Erase(Vector2 at)
        {
            Mark owner = null; Stroke near = null; float best = float.MaxValue;
            foreach (var m in marks) foreach (var s in m.strokes.Where(s => s.frame == cur))
            {
                float d = s.pts.Min(p => (p - at).magnitude);
                if (d < best) { best = d; near = s; owner = m; }
            }
            if (near == null || best > near.size + 0.02f) return;
            owner.strokes.Remove(near); layerFor = -1;
            Repaint();
        }
        void Undo()
        {
            var m = Sel ?? marks.LastOrDefault(x => x.strokes.Count > 0); if (m == null || m.strokes.Count == 0) return;
            var s = m.strokes[m.strokes.Count - 1]; m.strokes.RemoveAt(m.strokes.Count - 1); cur = s.frame; layerFor = -1; Repaint();
        }

        // ── under the picture: the selected mark's part, what's wrong (required), send ──
        void Composer(Rect r, Event e)
        {
            int n = marks.Count;
            var send = new Rect(r.xMax - 160, r.y, 160, r.height);
            if (Pill(send, ForMcp ? "Add to FlexLab MCP" : n > 1 ? $"Send {n} to chat" : "Send to chat", true, null)) Send();
            var box = new Rect(r.x, r.y, send.x - 8 - r.x, r.height);
            if (Sel is not Mark m)
            {
                GUI.Label(new Rect(box.x + 4, box.y, box.width, box.height), n == 0 ? "Paint over what's wrong" : "Click a mark to edit", stHint);
                return;
            }
            var chip = new Rect(box.x, box.y, 150, box.height);
            Box(chip, field, 8);
            GUI.Label(chip, $"{sel + 1}   {frames[m.a].real - frames[frames.Count - 1].real:0.0} – {frames[m.b].real - frames[frames.Count - 1].real:0.0} s", stRange);
            var fr = new Rect(chip.xMax + 6, box.y, box.xMax - chip.xMax - 6, box.height);
            bool flash = EditorApplication.timeSinceStartup - flashAt < 1.2;
            Box(fr, field, 10);
            if (flash || GUI.GetNameOfFocusedControl() == "markText") Frame(fr, flash ? bad : Color.Lerp(line, muted, 0.45f), 10, flash ? 2 : 1);
            if (string.IsNullOrEmpty(m.text)) GUI.Label(new Rect(fr.x + 14, fr.y, fr.width - 28, fr.height), "What's wrong?", stHint);
            GUI.SetNextControlName("markText");
            m.text = EditorGUI.TextField(new Rect(fr.x + 12, fr.y + 4, fr.width - 24, fr.height - 8), m.text, stField);
            if (focusText && e.type == EventType.Repaint) { focusText = false; EditorGUI.FocusTextInControl("markText"); Repaint(); }
        }

        // ── bottom: the ruler (seconds before the clip's end), the filmstrip, the marks' lane, the playhead ──
        int dragEnd;   // 0 none, 1 the selected mark's start, 2 its end, 3 the playhead
        void Timeline(Rect r, Event e)
        {
            Box(r, field, 8);
            var ruler = new Rect(r.x + 8, r.y + 2, r.width - 16, 18);
            var strip = new Rect(r.x + 8, ruler.yMax + 2, r.width - 16, 44);
            var lane = new Rect(r.x + 8, strip.yMax + 4, r.width - 16, 20);
            // by time, not by frame number: frames come unevenly (the editor stutters), seconds must be evenly spaced
            float end = frames[frames.Count - 1].real, start = frames[0].real, total = Mathf.Max(0.001f, end - start);
            float X(int i) => strip.x + (frames[i].real - start) / total * strip.width;
            int I(float x)
            {
                float t = start + Mathf.Clamp01((x - strip.x) / strip.width) * total;
                int lo = frames.FindLastIndex(f => f.real <= t); if (lo < 0) return 0;
                return lo + 1 < frames.Count && frames[lo + 1].real - t < t - frames[lo].real ? lo + 1 : lo;
            }
            float XT(float t) => strip.x + (t - start) / total * strip.width;
            if (strip.width / frames.Count >= 4) for (int i = 0; i < frames.Count; i++) Box(new Rect(X(i), ruler.yMax - 3, 1, 3), line, 0);
            int every = total * 46 / strip.width < 1 ? 1 : total * 46 / strip.width < 2 ? 2 : 5;
            for (int sec = 1; sec <= Mathf.FloorToInt(total); sec++)
            {
                float x = XT(end - sec);
                Box(new Rect(x, ruler.yMax - 7, 1, 7), faint, 0);
                if (sec % every == 0 && x - strip.x > 18) GUI.Label(new Rect(x - 20, ruler.y, 40, 14), $"-{sec} s", stRuler);
            }
            // the filmstrip
            float aspect = frames[0].w / (float)Mathf.Max(1, frames[0].h);
            int tiles = Mathf.Max(2, Mathf.CeilToInt(strip.width / (strip.height * aspect)));
            float tw = strip.width / tiles;
            for (int k = 0; k < tiles; k++)
            {
                int i = I(strip.x + (k + 0.5f) * tw);
                if (Tex(i) is Texture2D t) GUI.DrawTexture(new Rect(strip.x + k * tw, strip.y, tw + 0.5f, strip.height), t, ScaleMode.ScaleAndCrop, false, 0, Color.white, 0, 0);
            }
            for (int i = 0; i < frames.Count; i++) if (frames[i].logs.Count > 0) Box(new Rect(X(i) - 1, strip.yMax - 5, 3, 4), warn, 1);
            // the marks' lane: a bar per mark over its part, a dot per painted frame; the selected one solid, with handles
            Rect bar(Mark m) { float x0 = X(m.a), x1 = Mathf.Max(X(m.b), x0 + 16); return new Rect(x0, lane.y, x1 - x0, lane.height); }
            Rect hA = default, hB = default;
            for (int i = 0; i < marks.Count; i++)
            {
                var m = marks[i]; var b = bar(m); bool on = i == sel;
                Box(b, on ? new Color(text.r, text.g, text.b, 0.35f) : new Color(muted.r, muted.g, muted.b, 0.25f), 5);
                foreach (var f in m.strokes.Select(s => s.frame).Distinct()) Box(new Rect(X(f) - 2, b.y + 2, 4, 4), Color.white, 2);
                GUI.Label(new Rect(b.x, b.y + 2, Mathf.Max(16, b.width), b.height - 2), (i + 1).ToString(), new GUIStyle(stRange) { fontSize = 10, normal = { textColor = text } });
                if (!on) continue;
                // its part on the strip: the rest dimmed, a light frame around it (no colour: red is only the paint)
                Box(new Rect(strip.x, strip.y, b.x - strip.x, strip.height), new Color(0, 0, 0, 0.55f), 0);
                Box(new Rect(b.xMax, strip.y, strip.xMax - b.xMax, strip.height), new Color(0, 0, 0, 0.55f), 0);
                Frame(new Rect(b.x, strip.y, b.width, strip.height), new Color(1, 1, 1, 0.85f), 3, 1.5f);
                hA = new Rect(b.x - 4, lane.y - 2, 8, lane.height + 4); hB = new Rect(b.xMax - 4, lane.y - 2, 8, lane.height + 4);
                Box(new Rect(b.x - 3, lane.y, 6, lane.height), Color.white, 3); Box(new Rect(b.xMax - 3, lane.y, 6, lane.height), Color.white, 3);
                EditorGUIUtility.AddCursorRect(hA, MouseCursor.ResizeHorizontal); EditorGUIUtility.AddCursorRect(hB, MouseCursor.ResizeHorizontal);
            }
            // the playhead
            Box(new Rect(X(cur) - 1, ruler.y + 4, 2, strip.yMax - ruler.y - 4), Playhead, 0);
            Box(new Rect(X(cur) - 5, ruler.y + 2, 10, 10), Playhead, 3);
            // hover over the strip: a bigger look at that frame
            var area = new Rect(r.x, r.y, r.width, strip.yMax - r.y);
            hoverAt = area.Contains(e.mousePosition) ? I(e.mousePosition.x) : -1;
            if (hoverAt >= 0 && dragEnd == 0 && Tex(hoverAt) is Texture2D ht)
            {
                float pw = 220, ph = pw / aspect;
                var pr = new Rect(Mathf.Clamp(e.mousePosition.x - pw / 2, 4, position.width - pw - 4), r.y - ph - 10, pw, ph);
                Box(new Rect(pr.x - 3, pr.y - 3, pr.width + 6, pr.height + 22), side, 6);
                GUI.DrawTexture(pr, ht, ScaleMode.StretchToFill, false, 0, Color.white, 0, 4);
                GUI.Label(new Rect(pr.x, pr.yMax + 1, pr.width, 16), $"{Clock(hoverAt)} · frame {hoverAt + 1}", stHover);
            }
            if (e.button == 0 && e.type == EventType.MouseDown)
            {
                if (Sel != null && (hA.Contains(e.mousePosition) || hB.Contains(e.mousePosition))) dragEnd = hA.Contains(e.mousePosition) ? 1 : 2;
                else if (lane.Contains(e.mousePosition))
                {   // a bar: select it; empty lane: a new mark here, drag to set its end
                    int hit = -1; for (int i = marks.Count - 1; i >= 0; i--) if (bar(marks[i]).Contains(e.mousePosition)) { hit = i; break; }
                    if (hit >= 0) Select(hit);
                    else { var m = NewMark(I(e.mousePosition.x)); m.a = m.b = I(e.mousePosition.x); cur = m.a; dragEnd = 2; focusText = true; }
                }
                else if (area.Contains(e.mousePosition)) { dragEnd = 3; cur = I(e.mousePosition.x); }
                else return;
                playing = false; e.Use(); Repaint();
            }
            else if (dragEnd != 0 && e.type == EventType.MouseDrag)
            {
                int i = I(e.mousePosition.x);
                if (dragEnd == 1 && Sel is Mark ma) { ma.a = Mathf.Min(i, ma.b); cur = ma.a; }
                else if (dragEnd == 2 && Sel is Mark mb) { mb.b = Mathf.Max(i, mb.a); cur = mb.b; }
                else cur = i;
                e.Use(); Repaint();
            }
            else if (e.type == EventType.MouseUp && dragEnd != 0)
            {
                if (dragEnd == 2 && Sel is Mark m && m.b == m.a) { m.a = Mathf.Max(0, m.a - Lead); m.b = Mathf.Min(frames.Count - 1, m.b + Lead); }   // a click, not a drag: half a second each side
                dragEnd = 0;
            }
        }

        void Keys(Event e)
        {
            if (e.type != EventType.KeyDown) return;
            bool typing = GUIUtility.keyboardControl != 0;
            if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) { Send(); e.Use(); return; }
            if (e.keyCode == KeyCode.Escape) { if (typing) GUIUtility.keyboardControl = 0; else Select(-1); e.Use(); Repaint(); return; }
            if (typing) return;
            bool cmd = e.control || e.command; int step = e.shift ? 10 : 1;
            switch (e.keyCode)
            {
                case KeyCode.LeftArrow: playing = false; cur = Mathf.Max(0, cur - step); break;
                case KeyCode.RightArrow: playing = false; cur = Mathf.Min(frames.Count - 1, cur + step); break;
                case KeyCode.Space: playing = !playing; playClock = 0; break;
                case KeyCode.Home: cur = Range().a; break;
                case KeyCode.End: cur = Range().b; break;
                case KeyCode.I: { var m = Sel ?? NewMark(cur); m.a = cur; if (m.b < m.a) m.b = m.a; break; }
                case KeyCode.O: { var m = Sel ?? NewMark(cur); m.b = cur; if (m.a > m.b) m.a = m.b; break; }
                case KeyCode.N: NewMark(cur); focusText = true; break;
                case KeyCode.Delete: case KeyCode.Backspace: if (Sel is Mark d) Remove(d); break;
                case KeyCode.LeftBracket: brush = Mathf.Max(0.01f, brush * 0.8f); break;
                case KeyCode.RightBracket: brush = Mathf.Min(0.15f, brush * 1.25f); break;
                case KeyCode.Z when cmd: Undo(); break;
                default: return;
            }
            e.Use(); Repaint();
        }

        // ── out ──

        /// A frame's picture with paint burned in (JPG bytes) and the paint's bounds (0..1, top-left origin), or null bounds.
        /// `only`: just that mark's paint (each problem's pictures show its own marks).
        (byte[] jpg, Rect? box) Burn(int i, Mark only = null)
        {
            var src = Tex(i); if (!src) return (null, null);
            int W = src.width, H = src.height;
            var px = src.GetPixels32();
            Rect? box = null;
            var list = (only != null ? only.strokes : marks.SelectMany(m => m.strokes)).Where(s => s.frame == i).ToList();
            if (list.Count > 0)
            {
                var c = new byte[W * H];
                foreach (var s in list)
                {
                    for (int k = 0; k < s.pts.Count; k++) Capsule(c, W, H, s.pts[Mathf.Max(0, k - 1)], s.pts[k], s.size * W / 2);
                    var ext = new Vector2(s.size / 2, s.size / 2 * W / H);
                    foreach (var p in s.pts)
                    {
                        var pr = Rect.MinMaxRect(p.x - ext.x, p.y - ext.y, p.x + ext.x, p.y + ext.y);
                        box = box is Rect b0 ? Rect.MinMaxRect(Mathf.Min(b0.xMin, pr.xMin), Mathf.Min(b0.yMin, pr.yMin), Mathf.Max(b0.xMax, pr.xMax), Mathf.Max(b0.yMax, pr.yMax)) : pr;
                    }
                }
                var red = (Color32)Red;
                for (int k = 0; k < px.Length; k++) if (c[k] > 0) px[k] = Color32.Lerp(px[k], red, PaintAlpha * c[k] / 255f);
            }
            var t = new Texture2D(W, H, TextureFormat.RGB24, false);
            t.SetPixels32(px); t.Apply();
            var jpg = t.EncodeToJPG(90); DestroyImmediate(t);
            return (jpg, box);
        }

        static byte[] Crop(byte[] jpg, Rect box)
        {
            var t = new Texture2D(2, 2); t.LoadImage(jpg);
            float pad = 0.08f;
            var b = Rect.MinMaxRect(Mathf.Clamp01(box.xMin - pad), Mathf.Clamp01(box.yMin - pad), Mathf.Clamp01(box.xMax + pad), Mathf.Clamp01(box.yMax + pad));
            int w = Mathf.Max(64, Mathf.RoundToInt(b.width * t.width)), h = Mathf.Max(64, Mathf.RoundToInt(b.height * t.height));
            int x = Mathf.Clamp(Mathf.RoundToInt(b.xMin * t.width), 0, t.width - Mathf.Min(w, t.width)), y = Mathf.Clamp(Mathf.RoundToInt((1 - b.yMax) * t.height), 0, t.height - Mathf.Min(h, t.height));
            w = Mathf.Min(w, t.width); h = Mathf.Min(h, t.height);
            var c = new Texture2D(w, h, TextureFormat.RGB24, false); c.SetPixels(t.GetPixels(x, y, w, h)); c.Apply();
            var res = c.EncodeToJPG(88); DestroyImmediate(t); DestroyImmediate(c);
            return res;
        }

        /// Frames on one sheet (a grid, tiles about 320 px wide, paint burned in), saved as JPG; returns the columns, 0 when nothing.
        int Sheet(List<int> idx, Mark m, string path)
        {
            idx = idx.Where(i => Tex(i)).ToList(); if (idx.Count == 0) return 0;
            int cols = idx.Count <= 4 ? idx.Count : idx.Count <= 16 ? 4 : idx.Count <= 36 ? 6 : 8;
            int rows = (idx.Count + cols - 1) / cols;
            var t0 = Tex(idx[0]); int tw = Mathf.Min(320, t0.width), th = Mathf.Max(1, tw * t0.height / t0.width), gap = 4;
            int W = cols * tw + (cols + 1) * gap, H = rows * th + (rows + 1) * gap;
            var px = new Color32[W * H]; var back = new Color32(24, 24, 24, 255); for (int k = 0; k < px.Length; k++) px[k] = back;
            var tmp = new Texture2D(2, 2);
            for (int n = 0; n < idx.Count; n++)
            {
                var src = Tex(idx[n]);
                if (m.strokes.Any(st => st.frame == idx[n])) { var (jpg, _) = Burn(idx[n], m); if (jpg == null) continue; tmp.LoadImage(jpg); src = tmp; }   // paint burned in only where there is some
                int c = n % cols, r = n / cols, ox = gap + c * (tw + gap), oy = H - (gap + r * (th + gap)) - th;   // rows top-down; textures are bottom-up
                for (int y = 0; y < th; y++)
                    for (int x = 0; x < tw; x++)
                        px[(oy + y) * W + ox + x] = src.GetPixelBilinear((x + 0.5f) / tw, (y + 0.5f) / th);
            }
            DestroyImmediate(tmp);
            var sheet = new Texture2D(W, H, TextureFormat.RGB24, false); sheet.SetPixels32(px); sheet.Apply();
            File.WriteAllBytes(path, sheet.EncodeToJPG(85)); DestroyImmediate(sheet);
            return cols;
        }

        /// Opened from FlexLab MCP's window: its Send goes there (into the message to copy), not into FlexLab AI.
        public static bool ForMcp;
        void Send()
        {
            var (files, draft, _) = Pack();
            if (ForMcp) { ForMcp = false; AgentSendWindow.Open(draft, files); return; }
            LiveAgentWindow.Hand(files, draft);
        }

        /// The last caught clip as Send would make it — for an outside agent (`recorder`): the open Replay window's marks if it shows
        /// that clip, else the whole clip unmarked. Files (replay.md first, then the pictures), the person's words, whether they marked anything.
        public static (List<string> files, string draft, bool marked) Latest()
        {
            var caught = FlightRecorder.Caught;
            if (caught == null || caught.Count == 0) return (null, null, false);
            var open = Resources.FindObjectsOfTypeAll<ReplayWindow>().FirstOrDefault(w => w && w.frames == caught);
            var w = open != null ? open : CreateInstance<ReplayWindow>();
            try
            {
                if (open == null) { w.hideFlags = HideFlags.HideAndDontSave; w.Load(caught); }
                return w.Pack();
            }
            finally { if (open == null) DestroyImmediate(w); }
        }

        (List<string> files, string draft, bool marked) Pack()
        {
            bool marked = marks.Any(m => m.strokes.Count > 0 || m.text.Trim().Length > 0 || m.a != 0 || m.b != frames.Count - 1);
            if (marks.Count == 0) marks.Add(new Mark { a = 0, b = frames.Count - 1 });   // nothing marked: the whole clip (say what's wrong in the chat)
            playing = false;
            var dir = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "replay", DateTime.Now.ToString("yyyyMMdd-HHmmss")));
            Directory.CreateDirectory(dir);
            var files = new List<string>();
            var md = new StringBuilder();
            float endT = frames[frames.Count - 1].real, total = endT - frames[0].real;
            string Ago(int i) => $"{endT - frames[i].real:0.0}";
            md.AppendLine("# Caught in Play (FlexLab flight recorder)");
            md.AppendLine($"The last {total:0.0} s of the game, {frames.Count} frames ({FlightRecorder.Rate:0} a second), game time {frames[0].time:0.00}–{frames[frames.Count - 1].time:0.00} s.");
            md.AppendLine("What's wrong is in the person's message (numbered like the parts here). Red see-through paint is theirs. For each part: read its sheets " +
                "(its frames in order, left to right, top to bottom), then the crop of the paint.");
            md.AppendLine();
            for (int mi = 0; mi < marks.Count; mi++)
            {
                var m = marks[mi]; int no = mi + 1;
                md.AppendLine($"## {no}. " + (m.a == m.b ? $"{Ago(m.a)} s before the end, frame {m.a + 1} (game time {frames[m.a].time:0.00} s, game frame {frames[m.a].frame})"
                    : $"{Ago(m.a)}–{Ago(m.b)} s before the end, frames {m.a + 1}–{m.b + 1} (game time {frames[m.a].time:0.00}–{frames[m.b].time:0.00} s, game frames {frames[m.a].frame}–{frames[m.b].frame})"));
                // the part's frames, 48 to a sheet (one big sheet would be shrunk until nothing reads), at most 2 sheets:
                // a short part keeps every frame, a long one every 2nd (or more); paint burned in
                int step = Mathf.CeilToInt((m.b - m.a + 1) / 96f);
                var part = Enumerable.Range(m.a, m.b - m.a + 1).Where(i => (i - m.a) % step == 0 || m.strokes.Any(st => st.frame == i)).ToList();
                for (int k = 0; k * 48 < part.Count; k++)
                {
                    var tiles = part.Skip(k * 48).Take(48).ToList();
                    var sheet = Path.Combine(dir, part.Count > 48 ? $"part{no}_sheet{k + 1}.jpg" : $"part{no}_sheet.jpg");
                    int cols = Sheet(tiles, m, sheet);
                    if (cols > 0) { files.Add(sheet); md.AppendLine($"Sheet: {sheet} — frames {tiles[0] + 1}–{tiles[^1] + 1}" + (step > 1 ? $", every {step}{(step == 2 ? "nd" : "th")}" : "") + $", {cols} a row"); }
                }
                var painted = m.strokes.Select(s => s.frame).Distinct().OrderBy(x => x).ToList();
                if (painted.Count > 0)
                {
                    int i = painted[0]; var (jpg, box) = Burn(i, m);
                    if (jpg != null)
                    {
                        var full = Path.Combine(dir, $"part{no}_f{i + 1:000}.jpg"); File.WriteAllBytes(full, jpg); files.Add(full);
                        md.Append($"Painted frame {i + 1} (game time {frames[i].time:0.00} s): {full}");
                        if (box is Rect bx && (bx.width < 0.6f || bx.height < 0.6f)) { var crop = Path.Combine(dir, $"part{no}_f{i + 1:000}_crop.jpg"); File.WriteAllBytes(crop, Crop(jpg, bx)); files.Insert(files.Count - 1, crop); md.Append($", crop of the paint: {crop}"); }
                        md.AppendLine(painted.Count > 1 ? $"; also painted: frames {string.Join(", ", painted.Skip(1).Select(x => x + 1))} (on the sheet)" : "");
                    }
                }
                // the objects under the paint; no paint (or nothing under it): the fastest ones on screen in that part
                var under = m.strokes.SelectMany(s => NearObjs(frames[s.frame], s).Select(p => (p, s.frame))).GroupBy(x => x.p).Select(g => g.First()).Take(3).ToList();
                if (under.Count > 0) md.AppendLine("Under the paint: " + string.Join(", ", under.Select(x => $"{x.p} (frame {x.frame + 1})")));
                var watch = under.Select(x => x.p).ToList();
                if (watch.Count == 0)
                    watch = Enumerable.Range(m.a, m.b - m.a + 1).SelectMany(i => frames[i].objs.Where(o => o.seen)).GroupBy(o => o.path)
                        .OrderByDescending(g => g.Max(o => o.vel.magnitude)).Select(g => g.Key).Take(3).ToList();
                int from = Mathf.Max(0, m.a - Lead), to = Mathf.Min(frames.Count - 1, m.b + Lead);
                if (watch.Count > 0)
                {
                    md.AppendLine($"How {(under.Count > 0 ? "these" : "the fastest things on screen")} moved, frames {from + 1}–{to + 1}:");
                    foreach (var p in watch)
                    {
                        md.AppendLine($"{p}:");
                        for (int i = from; i <= to; i += Mathf.Max(1, (to - from) / 12))
                            if (frames[i].objs.FirstOrDefault(o => o.path == p) is FlightRecorder.Obj o)
                                md.AppendLine($"  {frames[i].time:0.00}s  pos {AgentText.V(o.pos)}  vel {AgentText.V(o.vel)}" + (o.anim != null ? $"  {o.anim}" : ""));
                    }
                }
                var logs = frames.Skip(from).Take(to - from + 1).SelectMany(f => f.logs.Select(l => $"{f.time:0.00}s {l}")).Distinct().Take(12).ToList();
                if (logs.Count > 0) { md.AppendLine("Console in that part:"); foreach (var l in logs) md.AppendLine("- " + l); }
                md.AppendLine();
            }
            var mdPath = Path.Combine(dir, "replay.md"); File.WriteAllText(mdPath, md.ToString());
            files.Insert(0, mdPath);
            Prune(dir);
            // what's wrong goes into the message itself, numbered like the parts; empty: the person writes it in the chat
            string When(Mark m) => m.a == 0 && m.b == frames.Count - 1 ? "" : $"({(m.a == m.b ? Ago(m.a) : Ago(m.a) + "–" + Ago(m.b))} s before the end) ";
            var draft = marks.Count == 1 ? marks[0].text.Trim()
                : string.Join("\n", marks.Select((m, k) => $"{k + 1}. {When(m)}{m.text.Trim()}".TrimEnd()));
            return (files, draft, marked);
        }

        // only the last few sends stay on disk (each holds its frames)
        static void Prune(string keep)
        {
            try
            {
                var root = Path.GetDirectoryName(keep);
                foreach (var d in Directory.GetDirectories(root).OrderByDescending(d => d).Skip(5)) Directory.Delete(d, true);
            }
            catch { }
        }

        // the watched objects whose screen position is under a stroke on its frame
        static IEnumerable<string> NearObjs(FlightRecorder.Frame f, Stroke s)
        {
            var pts = s.pts.Select(p => new Vector2(p.x, 1 - p.y)).ToList();
            var c = new Vector2(pts.Average(p => p.x), pts.Average(p => p.y));
            float reach = Mathf.Max(0.06f, pts.Max(p => (p - c).magnitude) + s.size);
            return f.objs.Where(o => o.seen && (o.view - c).magnitude <= reach).OrderBy(o => (o.view - c).magnitude).Select(o => o.path).Take(3);
        }
    }
}
