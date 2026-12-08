using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Pins and sketches in the Scene view for FlexLab AI: "put it HERE", "a path like THIS", "fill THIS area". The person clicks
    /// (a pin on the surface under the mouse) or draws (a path; ending near its start makes an area); the marks are numbered,
    /// drawn in the Scene view, and every request to FlexLab AI carries them as text (points in world space + the object under them).
    [InitializeOnLoad]
    public static class ScenePins
    {
        public enum Mode { None, Pin, Sketch }
        public class Mark { public int n; public bool sketch, area; public List<Vector3> pts = new(); public string on, name; }
        public static readonly List<Mark> Marks = new();
        public static Mode Now { get; private set; }
        public static event System.Action Changed;
        static Mark drawing; static bool ateRight;

        // ── the agent's marks for the person ("here"): A1, A2…, violet, each with its caption; kept over script reloads ──
        [System.Serializable] public class AgentMark { public int n; public List<Vector3> pts = new(); public string label, on; }
        [System.Serializable] class AgentMarks { public List<AgentMark> list = new(); }
        const string AgentKey = "FlexLab.Live.AgentMarks";
        static List<AgentMark> agent;
        public static List<AgentMark> Agent
        {
            get
            {
                if (agent != null) return agent;
                try { agent = JsonUtility.FromJson<AgentMarks>(SessionState.GetString(AgentKey, "")).list; } catch { }
                return agent ??= new List<AgentMark>();
            }
        }
        static void SaveAgent() { SessionState.SetString(AgentKey, JsonUtility.ToJson(new AgentMarks { list = Agent })); SceneView.RepaintAll(); Changed?.Invoke(); }
        public static AgentMark AddAgent(List<Vector3> pts, string label, string on)
        {
            var m = new AgentMark { n = Agent.Count == 0 ? 1 : Agent.Max(x => x.n) + 1, pts = pts, label = label, on = on };
            Agent.Add(m); SaveAgent();
            return m;
        }
        public static bool RemoveAgent(int n) { int k = Agent.RemoveAll(x => x.n == n); if (k > 0) SaveAgent(); return k > 0; }
        public static void ClearAgent() { Agent.Clear(); SaveAgent(); }
        public static readonly Color AgentTint = new(0.66f, 0.44f, 1f);   // violet: not the person's orange, blue or green

        static ScenePins()
        {
            SceneView.duringSceneGui += OnScene;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.ExitingEditMode) Begin(Mode.None); };
        }

        public static void Begin(Mode m)
        {
            Now = m; drawing = null;
            var sv = SceneView.lastActiveSceneView;
            if (m != Mode.None && sv) sv.Focus();   // the hint is a small pill at the top of the Scene view while the mode is on (Hint)
            SceneView.RepaintAll(); Changed?.Invoke();
        }
        /// Remove one mark; the rest are numbered again.
        public static void Remove(Mark m) { Marks.Remove(m); for (int i = 0; i < Marks.Count; i++) Marks[i].n = Base + i + 1; SceneView.RepaintAll(); Changed?.Invoke(); }
        public static void Rename(Mark m, string name) { m.name = string.IsNullOrWhiteSpace(name) ? null : name.Trim().Replace("|", "/"); SceneView.RepaintAll(); Changed?.Invoke(); }

        /// The highest mark number this chat already sent: numbers go on (pin 1 went with a message, the next is pin 2).
        public static System.Func<int> Taken;
        static int Base => Taken?.Invoke() ?? 0;

        // a mark sent with a message is an attachment: "mark:kind|n|name|on|x,y,z;x,y,z…"
        public static bool IsRef(string s) => s != null && s.StartsWith("mark:");
        static string Kind(Mark m) => m.sketch ? m.area ? "area" : "path" : "pin";
        static string V(Vector3 v) => string.Format(CultureInfo.InvariantCulture, "{0:0.##},{1:0.##},{2:0.##}", v.x, v.y, v.z);
        public static string Ref(Mark m) => $"mark:{Kind(m)}|{m.n}|{m.name}|{(m.on ?? "").Replace("|", "/")}|" + string.Join(";", (m.sketch ? Resample(m.pts, 12) : m.pts.Take(1).ToList()).Select(V));
        static string[] Parts(string r) { var f = r.Substring(5).Split('|'); return f.Length >= 5 ? f : null; }
        /// The name in the text after "@": its own name, else "pin 3".
        public static string Label(string r) { var f = Parts(r); return f == null ? r : f[2].Length > 0 ? f[2] : f[0] + " " + f[1]; }
        public static Color TintOf(string r) { var f = Parts(r); return f == null ? Color.gray : Tint(new Mark { sketch = f[0] != "pin", area = f[0] == "area" }); }
        public static string KindOf(string r) => Parts(r)?[0] ?? "pin";
        public static Vector3 FirstPoint(string r)
        {
            var f = Parts(r); if (f == null) return Vector3.zero;
            var c = f[4].Split(';')[0].Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            return c.Length == 3 ? new Vector3(c[0], c[1], c[2]) : Vector3.zero;
        }
        /// One line for the agent: which mark, where (world coordinates), on what.
        public static string Info(string r)
        {
            var f = Parts(r); if (f == null) return r;
            var pts = string.Join(" ", f[4].Split(';').Select(p => "(" + p.Replace(",", ", ") + ")"));
            var what = f[0] == "pin" ? "pin at " + pts : (f[0] == "area" ? "area (closed outline)" : "path") + " through " + pts;
            return $"Scene mark @{Label(r)}{(f[2].Length > 0 ? $" ({f[0]} {f[1]})" : "")} the person placed: {what} (world coordinates){(f[3].Length > 0 ? $" on \"{f[3]}\"" : "")}";
        }
        /// How the person names a mark in the chat: "pin 1", "path 2", "area 3".
        public static Color Tint(Mark m) => m.sketch ? m.area ? FlexUI.Hex("#5CB873") : FlexUI.Hex("#5C9CF5") : FlexUI.Hex("#E8734A");   // pin orange, path blue, area green
        public static string Name(Mark m) => !string.IsNullOrEmpty(m.name) ? m.name : (m.sketch ? m.area ? "area " : "path " : "pin ") + m.n;
        public static void Clear() { Marks.Clear(); drawing = null; SceneView.RepaintAll(); Changed?.Invoke(); }

        /// For the request: what the person marked, in words an agent can use.
        public static string Describe()
        {
            if (Marks.Count == 0) return "";
            string V(Vector3 v) => string.Format(CultureInfo.InvariantCulture, "({0:0.##}, {1:0.##}, {2:0.##})", v.x, v.y, v.z);
            var lines = Marks.Select(k =>
            {
                var on = string.IsNullOrEmpty(k.on) ? "" : $" on \"{k.on}\"";
                if (!k.sketch) return $"{k.n}. pin at {V(k.pts[0])}{on}";
                var pts = Resample(k.pts, 12);
                return $"{k.n}. {(k.area ? "area (closed outline)" : "path")}{on} through {string.Join(" ", pts.Select(V))}";
            });
            return "Marks the person placed in the Scene view (world coordinates; \"pin 2\" etc. in the request means these):\n" + string.Join("\n", lines) + "\n";
        }

        static List<Vector3> Resample(List<Vector3> p, int max)
        {
            if (p.Count <= max) return p;
            return Enumerable.Range(0, max).Select(i => p[Mathf.RoundToInt(i * (p.Count - 1) / (float)(max - 1))]).ToList();
        }

        // ── Scene view ──
        static GUIStyle label;
        static void OnScene(SceneView sv)
        {
            Draw();
            var e = Event.current;
            if (ateRight && (e.type == EventType.MouseUp && e.button == 1 || e.type == EventType.ContextClick)) { e.Use(); if (e.type == EventType.ContextClick) ateRight = false; return; }   // no Scene context menu after it
            if (e.type == EventType.MouseDown && e.button == 1 && Under(e.mousePosition) is Mark hit)
            {   // right-click on a pin or a line removes just that one (in or out of the mode); the rest are numbered again
                Remove(hit); ateRight = true; e.Use(); return;
            }
            if (e.type == EventType.MouseDown) ateRight = false;
            if (Now == Mode.None) return;
            Hint(sv);
            int id = GUIUtility.GetControlID(FocusType.Passive);
            if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(id);   // our clicks, not selection
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape || e.type == EventType.MouseDown && e.button == 1) { e.Use(); Begin(Mode.None); return; }
            if (e.button != 0 || e.alt) return;   // Alt+drag still orbits the view
            if (e.type == EventType.MouseDown)
            {
                if (!Hit(e.mousePosition, out var p, out var on)) return;
                if (Now == Mode.Pin) { Marks.Add(new Mark { n = Base + Marks.Count + 1, pts = { p }, on = on }); Changed?.Invoke(); }
                else drawing = new Mark { n = Base + Marks.Count + 1, sketch = true, pts = { p }, on = on };
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && drawing != null)
            {
                if (Hit(e.mousePosition, out var p, out _) && Vector3.Distance(p, drawing.pts[^1]) > HandleUtility.GetHandleSize(p) * 0.05f) drawing.pts.Add(p);
                e.Use(); sv.Repaint();
            }
            else if (e.type == EventType.MouseUp && drawing != null)
            {
                if (drawing.pts.Count > 1)
                {
                    float len = 0; for (int i = 1; i < drawing.pts.Count; i++) len += Vector3.Distance(drawing.pts[i - 1], drawing.pts[i]);
                    drawing.area = drawing.pts.Count > 3 && Vector3.Distance(drawing.pts[0], drawing.pts[^1]) < Mathf.Max(0.5f, len * 0.15f);
                    Marks.Add(drawing); Changed?.Invoke();
                }
                drawing = null; e.Use();
            }
        }

        /// The mark under the mouse: a pin's number badge or ball, or a sketch line (within a few pixels).
        static Mark Under(Vector2 mouse)
        {
            for (int k = Marks.Count - 1; k >= 0; k--)
            {
                var m = Marks[k];
                if (!m.sketch)
                {
                    var top = m.pts[0] + Vector3.up * HandleUtility.GetHandleSize(m.pts[0]) * 0.4f;
                    if (Vector2.Distance(HandleUtility.WorldToGUIPoint(top), mouse) < 13 || Vector2.Distance(HandleUtility.WorldToGUIPoint(m.pts[0]), mouse) < 10) return m;
                    continue;
                }
                var pts = m.area ? m.pts.Append(m.pts[0]).ToList() : m.pts;
                for (int i = 1; i < pts.Count; i++)
                    if (HandleUtility.DistancePointLine(mouse, HandleUtility.WorldToGUIPoint(pts[i - 1]), HandleUtility.WorldToGUIPoint(pts[i])) < 7) return m;
            }
            return null;
        }

        /// While pinning or sketching: one small line at the top of the Scene view, there until Esc (not a big notification).
        static void Hint(SceneView sv)
        {
            if (Event.current.type != EventType.Repaint) return;
            FlexUI.Init();
            var t = Now == Mode.Pin ? "Click: pin  ·  Right-click: remove  ·  Esc: done" : "Draw: path or loop  ·  Right-click: remove  ·  Esc: done";
            var st = FlexUI.S(12, Color.white, false, FontStyle.Normal, TextAnchor.MiddleLeft);
            float w = st.CalcSize(new GUIContent(t)).x + 34, x = (sv.position.width - w) / 2;
            Handles.BeginGUI();
            var r = new Rect(x, 8, w, 26);
            FlexUI.Box(r, new Color(0.1f, 0.1f, 0.1f, 0.82f), 13);
            FlexUI.Box(new Rect(r.x + 11, r.y + 9, 8, 8), new Color(0.91f, 0.45f, 0.29f), 4);   // FlexLab accent, as the marks
            GUI.Label(new Rect(r.x + 25, r.y, w - 25, r.height), t, st);
            Handles.EndGUI();
        }

        static GUIStyle caption;
        static void DrawAgent()
        {
            if (Agent.Count == 0) return;
            label ??= new GUIStyle(EditorStyles.boldLabel) { normal = { textColor = Color.white }, fontSize = 12, alignment = TextAnchor.MiddleCenter };
            caption ??= new GUIStyle(EditorStyles.label) { normal = { textColor = Color.white }, fontSize = 11, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(6, 6, 0, 0) };
            foreach (var k in Agent)
            {
                if (k.pts.Count == 0) continue;
                Handles.color = AgentTint;
                var p0 = k.pts[0]; var s = HandleUtility.GetHandleSize(p0);
                if (k.pts.Count > 1) Handles.DrawAAPolyLine(5, k.pts.ToArray());
                else
                {
                    Handles.CubeHandleCap(0, p0, Quaternion.Euler(45, 45, 0), s * 0.09f, EventType.Repaint);   // a diamond, not the person's ball
                    Handles.DrawDottedLine(p0, p0 + Vector3.up * s * 0.5f, 3);
                }
                Handles.BeginGUI();
                var gp = HandleUtility.WorldToGUIPoint(k.pts.Count > 1 ? p0 : p0 + Vector3.up * s * 0.5f);
                var tag = "A" + k.n;
                var r = new Rect(gp.x - 14, gp.y - 11, 28, 22);
                GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, AgentTint, 0, 6);
                GUI.Label(r, tag, label);
                if (!string.IsNullOrEmpty(k.label))
                {
                    var w = caption.CalcSize(new GUIContent(k.label)).x;
                    var cr = new Rect(r.xMax + 4, r.y, w, 22);
                    GUI.DrawTexture(cr, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, new Color(0.1f, 0.08f, 0.16f, 0.85f), 0, 6);
                    GUI.Label(cr, k.label, caption);
                }
                Handles.EndGUI();
            }
        }

        static void Draw()
        {
            DrawAgent();
            if (Marks.Count == 0 && drawing == null) return;
            label ??= new GUIStyle(EditorStyles.boldLabel) { normal = { textColor = Color.white }, fontSize = 12, alignment = TextAnchor.MiddleCenter };
            foreach (var k in drawing == null ? Marks : Marks.Append(drawing))
            {
                var color = Tint(k);
                Handles.color = color;
                if (k.sketch)
                {
                    var pts = k.area ? k.pts.Append(k.pts[0]).ToArray() : k.pts.ToArray();
                    Handles.DrawAAPolyLine(5, pts);
                }
                else
                {
                    var s = HandleUtility.GetHandleSize(k.pts[0]) * 0.08f;
                    Handles.SphereHandleCap(0, k.pts[0], Quaternion.identity, s, EventType.Repaint);
                    Handles.DrawAAPolyLine(3, k.pts[0], k.pts[0] + Vector3.up * s * 4);
                }
                Handles.BeginGUI();
                var gp = HandleUtility.WorldToGUIPoint(k.pts[0] + (k.sketch ? Vector3.zero : Vector3.up * HandleUtility.GetHandleSize(k.pts[0]) * 0.4f));
                var r = new Rect(gp.x - 11, gp.y - 11, 22, 22);
                GUI.DrawTexture(r, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0, color, 0, 11);
                GUI.Label(r, k.n.ToString(), label);
                Handles.EndGUI();
            }
        }

        /// The point on a surface under the mouse: a collider, else the mesh of the object under the mouse, else the ground (y = 0).
        static MethodInfo intersect;
        static bool Hit(Vector2 mouse, out Vector3 point, out string on)
        {
            point = default; on = null;
            var ray = HandleUtility.GUIPointToWorldRay(mouse);
            var go = HandleUtility.PickGameObject(mouse, false);
            if (go) on = global::Hot.PathOf(go);
            if (Physics.Raycast(ray, out var h, 10000)) { point = h.point; on ??= global::Hot.PathOf(h.collider.gameObject); return true; }
            if (go && go.TryGetComponent<MeshFilter>(out var mf) && mf.sharedMesh)
            {
                intersect ??= typeof(HandleUtility).GetMethod("IntersectRayMesh", BindingFlags.Static | BindingFlags.NonPublic);
                var args = new object[] { ray, mf.sharedMesh, go.transform.localToWorldMatrix, null };
                if (intersect != null && (bool)intersect.Invoke(null, args)) { point = ((RaycastHit)args[3]).point; return true; }
            }
            if (new Plane(Vector3.up, Vector3.zero).Raycast(ray, out var d) && d < 10000) { point = ray.GetPoint(d); return true; }
            return false;
        }
    }
}
