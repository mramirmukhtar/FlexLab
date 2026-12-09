using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;

namespace FlexLab.Live
{
    /// FlexLab → FlexLab MCP: a small window to hand your own agent (Claude Code, Claude Desktop, Cursor, Codex…) what you mean in Unity.
    /// Write what to do, attach scene objects, components, assets, files, pictures or the flight recorder's clip, press Copy and paste
    /// it in the agent's chat. The attachments wait as a parcel its `inbox` tool reads (pictures, components' fields); files and pictures
    /// also open by their path.
    public sealed class AgentSendWindow : EditorWindow
    {
        [SerializeField] string text = "";
        [SerializeField] List<string> items = new();   // kept over script reloads
        Vector2 scroll;
        string status; bool statusError; double statusUntil;
        bool focusText = true;

        [MenuItem("FlexLab/FlexLab MCP (copy for my agent)", priority = 30)]
        public static void Open() => Open(null, null);

        // Cmd+Alt+S (Ctrl+Alt+S): open it, or back to it from anywhere in Unity (rebind in Edit → Shortcuts → FlexLab)
        [Shortcut("FlexLab/FlexLab MCP", KeyCode.S, ShortcutModifiers.Action | ShortcutModifiers.Alt)]
        static void OpenShortcut() => Open(null, null);

        /// Opened with a message and attachments already in (the FlexLab AI window's ↗). Docked as a tab beside FlexLab AI's window
        /// (or the Inspector), so it stays in the layout.
        public static AgentSendWindow Open(string message, IEnumerable<string> attach)
        {
            var dock = new[] { typeof(LiveAgentWindow), typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow") }.Where(t => t != null).ToArray();
            var w = HasOpenInstances<AgentSendWindow>() ? GetWindow<AgentSendWindow>() : GetWindow<AgentSendWindow>("FlexLab MCP", true, dock);
            w.titleContent = new GUIContent(" FlexLab MCP", FlexUI.TubeTab);
            w.minSize = new Vector2(280, 130);
            if (!string.IsNullOrEmpty(message)) w.text = message;
            if (attach != null) foreach (var a in attach) if (!w.items.Contains(a)) w.items.Add(a);
            w.Show(); w.Focus(); w.focusText = true;
            return w;
        }

        void OnEnable() { EditorApplication.update += Tick; ScenePins.Changed += Repaint; }   // a pin or sketch placed in the Scene shows in the list at once
        void OnDisable() { EditorApplication.update -= Tick; ScenePins.Changed -= Repaint; ClearThumbs(); }
        void Tick() => OutsideTasks.Poll(Repaint);

        // ── the connected agent's task list (OutsideTasks): the most recently active session, or the one picked from the head ──
        [SerializeField] string pickedSession;
        readonly TaskChecklist.View tasksView = new();
        OutsideTasks.Session Shown()
        {
            var all = OutsideTasks.Active;
            if (all.Count == 0) return null;
            if (!string.IsNullOrEmpty(pickedSession)) foreach (var s in all) if (s.id == pickedSession) return s;
            return all[0];
        }
        bool picking;   // the head was clicked: the sessions to pick from show in place of the list
        void PickSession(Rect at) { picking = !picking; Repaint(); }

        /// The sessions to pick from, in the card's look: the first row follows the most recently active one.
        float Sessions(Rect r, bool draw)
        {
            var all = OutsideTasks.Active;
            const float Row = 24;
            float h = TaskChecklist.Head + (all.Count + 1) * Row + 6;
            if (!draw) return h;
            r.height = h;
            FlexUI.Box(r, Color.Lerp(FlexUI.bg, FlexUI.hover, 0.6f), 8); FlexUI.Frame(r, FlexUI.line, 8);
            var head = new Rect(r.x, r.y, r.width, TaskChecklist.Head);
            sPickHead ??= new GUIStyle(FlexUI.sStep) { fontSize = 12, fontStyle = FontStyle.Bold, normal = { textColor = FlexUI.text } };
            sPickRow ??= new GUIStyle(FlexUI.sStep) { fontSize = 12, normal = { textColor = FlexUI.text } };
            sPickSub ??= new GUIStyle(FlexUI.sStep) { fontSize = 11, alignment = TextAnchor.MiddleRight, normal = { textColor = FlexUI.faint } };
            GUI.Label(new Rect(r.x + 10, r.y + 4, r.width - 40, 20), "Whose tasks to show", sPickHead);
            FlexUI.IconChevron(new Rect(r.xMax - 26, r.y + 5, 16, 16), FlexUI.muted, false);
            EditorGUIUtility.AddCursorRect(head, MouseCursor.Link);
            var e = Event.current;
            if (e.type == EventType.MouseDown && e.button == 0 && head.Contains(e.mousePosition)) { picking = false; e.Use(); Repaint(); return h; }
            for (int i = 0; i <= all.Count; i++)
            {
                var row = new Rect(r.x + 4, r.y + TaskChecklist.Head + i * Row, r.width - 8, Row - 2);
                var s = i == 0 ? null : all[i - 1];
                bool on = s == null ? string.IsNullOrEmpty(pickedSession) : pickedSession == s.id;
                if (row.Contains(e.mousePosition) || on) FlexUI.Box(row, on ? new Color(FlexUI.accent.r, FlexUI.accent.g, FlexUI.accent.b, 0.12f) : FlexUI.hover, 5);
                string sub = null;
                if (s != null) { var mins = (int)(DateTime.Now - s.at).TotalMinutes; sub = s.where + ", " + (mins < 1 ? "now" : mins + " min ago"); }
                float sw = sub != null ? Mathf.Min(sPickSub.CalcSize(new GUIContent(sub)).x + 8, row.width * 0.4f) : 0;
                var label = s == null ? "The most recently active" : s.title;
                GUI.Label(new Rect(row.x + 8, row.y, row.width - 16 - sw, row.height), FlexUI.Fit(label, sPickRow, row.width - 16 - sw), sPickRow);
                if (sub != null) GUI.Label(new Rect(row.xMax - 8 - sw, row.y, sw, row.height), sub, sPickSub);
                EditorGUIUtility.AddCursorRect(row, MouseCursor.Link);
                if (e.type == EventType.MouseDown && e.button == 0 && row.Contains(e.mousePosition))
                { pickedSession = s?.id; picking = false; tasksView.all = false; e.Use(); Repaint(); }
            }
            return h;
        }
        static GUIStyle sPickHead, sPickRow, sPickSub;
        void Say(string s, bool error) { status = s; statusError = error; statusUntil = EditorApplication.timeSinceStartup + 6; }

        // ── drawing: the FlexLab AI window's look (FlexUI) ──
        bool dragOver;
        readonly Dictionary<string, Texture2D> thumbs = new();
        Texture2D Thumb(string path)
        {
            if (thumbs.TryGetValue(path, out var t)) return t;
            t = null;
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length < 20 << 20)
                { t = new Texture2D(2, 2) { hideFlags = HideFlags.HideAndDontSave }; if (!t.LoadImage(File.ReadAllBytes(path))) { DestroyImmediate(t); t = null; } }
            }
            catch { t = null; }
            return thumbs[path] = t;
        }
        void ClearThumbs() { foreach (var t in thumbs.Values) if (t) DestroyImmediate(t); thumbs.Clear(); }

        // The message and what goes with it; one button: Copy.
        void OnGUI()
        {
            FlexUI.Init();
            var e = Event.current;
            bool copyKey = e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && (e.command || e.control);
            if (copyKey) e.Use();
            float W = position.width, H = position.height, pad = 10, x = pad, w = W - 2 * pad;
            FlexUI.Box(new Rect(0, 0, W, H), FlexUI.bg, 0);
            Drop(new Rect(0, 0, W, H));   // anywhere in the window

            bool said = status != null && EditorApplication.timeSinceStartup < statusUntil;
            // in Play, as in FlexLab AI's header: Replay at the top right
            bool rec = EditorApplication.isPlaying && FlightRecorder.Enabled || FlightRecorder.Fresh || FlightRecorder.Caught != null;
            float top = pad;
            if (rec) { ReplayButton(new Rect(W - pad, 6, 0, 28)); top = 40; }
            // the message box sits at the bottom and grows with its text, as FlexLab AI's input does
            const float chipH = 30, bar = 40;
            float below = pad + (said ? 20 : 0), room = H - top - below;
            var ts = new GUIStyle(FlexUI.sInput) { fontSize = 13, wordWrap = true };
            // the Scene's pins and sketches go with the message too (DoCopy): listed under the other attachments
            var marks = ScenePins.Marks.ToList();
            int rows = items.Count + marks.Count;
            float chipsH = rows == 0 ? 0 : Mathf.Min(rows, 3.5f) * chipH + 4;
            float textH = Mathf.Clamp(ts.CalcHeight(new GUIContent(text.Length > 0 ? text : "x\nx"), w - 24) + 6, 44, Mathf.Max(44, Mathf.Min(room * 0.6f, room - chipsH - bar - 16)));
            float boxH = Mathf.Min(room, 8 + chipsH + textH + bar);
            var box = new Rect(x, H - below - boxH, w, boxH);
            var ses = Shown();
            if (picking && OutsideTasks.Active.Count < 2) picking = false;
            if (picking && box.y - top - 8 >= Sessions(default, false))
            {
                float sh = Sessions(default, false);
                Sessions(new Rect(x, top, w, sh), true);
                top += sh + 8;
            }
            else if (ses != null && box.y - top - 8 >= TaskChecklist.Head + TaskChecklist.Row + 6)
            {
                float maxH = box.y - top - 8;
                var title = ses.head;
                float th = TaskChecklist.Draw(new Rect(x, top, w, 0), ses.items, tasksView, false, maxH, 1, fold: true, ended: ses.ended, title: title, asks: ses.asks);
                TaskChecklist.Draw(new Rect(x, top, w, th), ses.items, tasksView, true, maxH, 1, fold: true, ended: ses.ended, title: title,
                    onTitle: OutsideTasks.Active.Count > 1 ? PickSession : null, asks: ses.asks);
                if (GUI.changed) Repaint();
                top += th + 8;
            }
            if (box.y - top > 90)
                GUI.Label(new Rect(x + 16, top, w - 32, box.y - top), "Write what your agent should do, add what it's about, then Copy and paste it in its chat.",
                    new GUIStyle(FlexUI.sHint) { fontSize = 12, wordWrap = true, alignment = TextAnchor.MiddleCenter });
            bool focused = GUI.GetNameOfFocusedControl() == "sendText";
            FlexUI.Box(box, dragOver ? new Color(FlexUI.accent.r, FlexUI.accent.g, FlexUI.accent.b, 0.08f) : FlexUI.field, 12);
            FlexUI.Frame(box, dragOver ? FlexUI.accent : focused ? new Color(FlexUI.accent.r, FlexUI.accent.g, FlexUI.accent.b, 0.6f) : FlexUI.line, 12, dragOver ? 1.5f : 1);

            // attachments on top, the message under them, + and Copy at the bottom
            float iy = box.y + 8;
            if (rows > 0)
            {
                var ca = new Rect(box.x + 6, iy, box.width - 12, chipsH - 4);
                var cv = new Rect(0, 0, ca.width - (rows * chipH > ca.height ? 14 : 0), rows * chipH);
                scroll = GUI.BeginScrollView(ca, scroll, cv, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    var ir = new Rect(0, i * chipH, cv.width, chipH - 4);
                    bool hov = FlexUI.Over(ir);
                    FlexUI.Box(ir, hov ? FlexUI.sel : FlexUI.bubble, 8);
                    var ic = new Rect(ir.x + 4, ir.y + 3, 20, 20);
                    if (AgentExternal.IsPicture(it) && Thumb(it) is Texture2D th) GUI.DrawTexture(ic, th, ScaleMode.ScaleAndCrop, true, 0, Color.white, 0, 4);
                    else ItemIcon(ic, it);
                    float nw = ir.width - 30 - 28;
                    var name = LiveAgent.AttachName(it) + "  ·  " + Kind(it);
                    GUI.Label(new Rect(ir.x + 30, ir.y, nw, ir.height), new GUIContent(FlexUI.Fit(name, FlexUI.sSideSub, nw), LiveAgent.AttachInfo(it)), new GUIStyle(FlexUI.sSideSub) { alignment = TextAnchor.MiddleLeft, normal = { textColor = FlexUI.text } });
                    if (FlexUI.IconButton(new Rect(ir.xMax - 25, ir.y + 1, 24, 24), FlexUI.IconClose, "Remove")) { items.RemoveAt(i); GUIUtility.ExitGUI(); }
                }
                for (int j = 0; j < marks.Count; j++)
                {
                    var m = marks[j];
                    var ir = new Rect(0, (items.Count + j) * chipH, cv.width, chipH - 4);
                    FlexUI.Box(ir, FlexUI.Over(ir) ? FlexUI.sel : FlexUI.bubble, 8);
                    FlexUI.IconPin(new Rect(ir.x + 4, ir.y + 3, 20, 20), ScenePins.Tint(m));
                    float nw = ir.width - 30 - 28;
                    var nm = ScenePins.Name(m);
                    var name = char.ToUpper(nm[0]) + nm.Substring(1) + "  ·  " + (m.sketch ? m.area ? "area" : "path" : "pin") + " in the Scene";
                    var r0 = ScenePins.Ref(m);
                    GUI.Label(new Rect(ir.x + 30, ir.y, nw, ir.height), new GUIContent(FlexUI.Fit(name, FlexUI.sSideSub, nw), ScenePins.Info(r0)),
                        new GUIStyle(FlexUI.sSideSub) { alignment = TextAnchor.MiddleLeft, normal = { textColor = FlexUI.text } });
                    if (FlexUI.IconButton(new Rect(ir.xMax - 25, ir.y + 1, 24, 24), FlexUI.IconClose, "Remove from the Scene")) { ScenePins.Remove(m); GUIUtility.ExitGUI(); }
                }
                GUI.EndScrollView();
                iy += chipsH;
            }
            var ta = new Rect(box.x + 12, iy, box.width - 24, Mathf.Max(20, box.yMax - bar - iy));
            if (text.Length == 0)
                GUI.Label(ta, rows == 0 ? "What should your agent do?" : "What should it do with this?",
                    new GUIStyle(FlexUI.sHint) { fontSize = 13, wordWrap = true });
            GUI.SetNextControlName("sendText");
            text = EditorGUI.TextArea(ta, text, ts);
            if (focusText && e.type == EventType.Repaint) { EditorGUI.FocusTextInControl("sendText"); focusText = false; }

            var plus = new Rect(box.x + 8, box.yMax - 36, 28, 28);
            if (FlexUI.IconButton(plus, FlexUI.IconPlus, "Add: selected objects, pins, a sketch, your recorded input, a file or folder")) LiveAgentWindow.AttachMenu(plus, ps => { foreach (var p in ps) Add(p); });
            bool has = text.Trim().Length > 0 || items.Count > 0 || ScenePins.Marks.Count > 0;
            const string label = "Copy";
            float sw = FlexUI.PillWidth(label, 40);
            var keys = Application.platform == RuntimePlatform.OSXEditor ? "⌘↵" : "Ctrl+↵";
            if (FlexUI.Pill(new Rect(box.xMax - 8 - sw, box.yMax - 36, sw, 28), label, true, $"Copies the message with its attachments: paste it in your agent's chat ({keys})", has, false, 13) || copyKey && has)
                DoCopy();

            if (said)
            {
                var st = new GUIStyle(FlexUI.sSideSub) { wordWrap = false, normal = { textColor = statusError ? FlexUI.errText : FlexUI.green } };
                GUI.Label(new Rect(x + 2, box.yMax + 3, w, 16), new GUIContent(FlexUI.Fit((statusError ? "" : "✓ ") + status, st, w), status), st);
                Repaint();
            }
            if (e.type == EventType.MouseMove || e.type == EventType.DragUpdated) Repaint();
            FlexUI.Blink(this);
        }

        void DoCopy()
        {
            AgentInbox.Copy(text.Trim(), items.Concat(ScenePins.Marks.Select(ScenePins.Ref)).Distinct().ToList());
            ScenePins.Clear();
            text = ""; items.Clear(); ClearThumbs(); GUI.FocusControl(null); focusText = true;
            Say("Copied — paste it in your agent's chat", false);
        }

        /// The recorder's button, as in FlexLab AI's window (right-aligned to r.x): red and blinking while it records.
        void ReplayButton(Rect r)
        {
            bool playing = EditorApplication.isPlaying && !EditorApplication.isPaused, live = EditorApplication.isPlaying || FlightRecorder.Fresh;
            var label = playing ? "Replay" : "Last replay";
            var cs = new GUIStyle(FlexUI.sStep) { fontSize = 12, alignment = TextAnchor.MiddleLeft, normal = { textColor = FlexUI.text } };
            float w = cs.CalcSize(new GUIContent(label)).x + 34;
            var cr = new Rect(r.x - w, r.y + 2, w, 24);
            bool hv = cr.Contains(Event.current.mousePosition);
            FlexUI.Box(cr, hv ? FlexUI.hover : FlexUI.field, 7);
            FlexUI.Frame(cr, playing ? new Color(FlexUI.accent.r, FlexUI.accent.g, FlexUI.accent.b, 0.55f) : FlexUI.line, 7);
            if (!playing || EditorApplication.timeSinceStartup % 1.2 < 0.7) FlexUI.Box(new Rect(cr.x + 11, cr.y + 8, 8, 8), playing ? FlexUI.bad : FlexUI.muted, 4);
            GUI.Label(new Rect(cr.x + 26, cr.y, cr.width - 26, cr.height), label, cs);
            if (playing) Repaint();
            if (Event.current.type == EventType.MouseDown && Event.current.button == 0 && hv)
            { ReplayWindow.ForMcp = true; if (live) FlightRecorder.Catch(); else ReplayWindow.Open(); Event.current.Use(); }
        }

        void Add(string a) { if (!string.IsNullOrEmpty(a) && !items.Contains(a)) items.Add(a); Repaint(); }

        static void ItemIcon(Rect r, string a)
        {
            var c = FlexUI.muted;
            if (ScenePins.IsRef(a)) FlexUI.IconPin(r, FlexUI.accent);
            else if (LiveAgent.IsObjectRef(a)) FlexUI.IconObject(r, a.Substring(4).Split('|').Length > 4 ? FlexUI.accent : c);
            else if (Directory.Exists(a)) FlexUI.IconFolder(r, c);
            else FlexUI.IconFile(r, c);
        }

        static string Kind(string a)
        {
            if (ScenePins.IsRef(a)) return "Scene mark";
            if (LiveAgent.IsObjectRef(a))
            {
                var f = a.Substring(4).Split('|');
                return f.Length > 4 ? "component · its fields go with it" : "scene object" + (f.Length > 2 && f[2].Length > 0 ? " · " + f[2] : "");
            }
            if (a.Replace('\\', '/').Contains("/FlexLabLive/replay/")) return a.EndsWith(".md") ? "flight recorder · what happened, frame by frame" : "flight recorder · frames";
            if (a.StartsWith("Assets/") || a.StartsWith("Packages/")) return "asset · " + Path.GetExtension(a).TrimStart('.');
            if (AgentExternal.IsPicture(a)) return "picture";
            return Directory.Exists(a) ? "folder" : "file · " + Path.GetDirectoryName(a);
        }

        // Hierarchy objects, Inspector components (dragged by their header), assets, Finder/Explorer files
        void Drop(Rect r)
        {
            var e = Event.current;
            if (e.type == EventType.DragExited || e.type == EventType.MouseUp) { if (dragOver) { dragOver = false; Repaint(); } return; }
            if (!r.Contains(e.mousePosition) || (e.type != EventType.DragUpdated && e.type != EventType.DragPerform)) return;
            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (!dragOver) { dragOver = true; Repaint(); }
            if (e.type == EventType.DragPerform)
            {
                dragOver = false;
                DragAndDrop.AcceptDrag();
                var refs = DragAndDrop.objectReferences ?? new UnityEngine.Object[0];
                foreach (var o in refs)
                {
                    if (o is GameObject g && g.scene.IsValid()) Add(LiveAgent.ObjectRef(g));
                    else if (o is UnityEngine.Component c && c.gameObject.scene.IsValid()) Add(LiveAgent.ObjectRef(c.gameObject, c));
                    else if (AssetDatabase.GetAssetPath(o) is string ap && ap.Length > 0) Add(ap);
                }
                if (refs.Length == 0) foreach (var p in DragAndDrop.paths ?? new string[0]) Add(p);
            }
            e.Use();
        }
    }
}
