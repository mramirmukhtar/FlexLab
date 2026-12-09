using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// The strip of attachments and Scene marks above a message (FlexLab AI's input, the FlexLab MCP window): cards that scroll
    /// sideways; a card dragged into the text puts its "@name" there, and "@name" in the text gets a pill.
    internal sealed class AttachStrip
    {
        /// Attached things above the text: pictures as thumbnails, scene objects, files and folders as tiles; × removes.
        // the strip of attachments and Scene marks above the input: scrolls sideways (the wheel too); a tile dragged into the
        // text puts its name where it is dropped ("pin 1", "Airport DP")
        Vector2 attScroll; string pressTile; Vector2 pressAt; readonly Dictionary<string, ScenePins.Mark> markOf = new();
        public void Draw(Rect r, List<string> attach, Action Repaint)
        {
            var e = Event.current;
            var tiles = new List<(string key, string name, float w, System.Action<Rect> draw, System.Action remove, System.Action click)>();
            var labels = Labels(attach);
            foreach (var f in attach.ToList())
            {
                bool obj = LiveAgent.IsObjectRef(f), img = !obj && FlexSystem.IsImage(f), dir = !obj && Directory.Exists(f);
                var name = LiveAgent.AttachName(f);
                float w = img ? 56 : Mathf.Min(150, sChip.CalcSize(new GUIContent(name)).x + 36);
                tiles.Add((f, name, w, tile =>
                {
                    var tex = img ? LiveAgentWindow.Thumb(f) : null;
                    if (tex != null) { if (Paint) GUI.DrawTexture(tile, tex, ScaleMode.ScaleAndCrop, true, 0, Color.white, 0, 8); Frame(tile, line, 8); return; }
                    Box(tile, hover, 8); Frame(tile, line, 8);
                    var ir = new Rect(tile.x + 6, tile.y + 6, 20, 20);
                    if (obj) IconObject(ir, accent); else if (dir) IconFolder(ir, muted); else IconFile(ir, muted);
                    GUI.Label(new Rect(tile.x + 8, tile.y + 30, tile.width - 14, 18), Fit(name, sChip, tile.width - 14), sChip);
                }, () => { attach.Remove(f); Repaint(); }, () => LiveAgentWindow.Reveal(f)));
                tiles[^1] = (tiles[^1].key, "@" + labels[f], tiles[^1].w, tiles[^1].draw, tiles[^1].remove, tiles[^1].click);
            }
            foreach (var m in ScenePins.Marks.ToList())
            {
                var name = ScenePins.Name(m); var title = char.ToUpper(name[0]) + name.Substring(1);
                markOf["mark:" + name] = m;
                var tint = ScenePins.Tint(m);
                tiles.Add(("mark:" + name, "@" + name, Mathf.Max(64, sChip.CalcSize(new GUIContent(title)).x + 20), tile =>
                {
                    Box(tile, hover, 8); Frame(tile, new Color(tint.r, tint.g, tint.b, 0.55f), 8);   // each kind its colour and glyph, as in the Scene view
                    var ir = new Rect(tile.x + 6, tile.y + 6, 20, 20);
                    if (!m.sketch) IconPin(ir, tint); else if (m.area) IconArea(ir, tint); else IconPath(ir, tint);
                    GUI.Label(new Rect(ir.xMax + 3, ir.y, 24, 20), m.n.ToString(), S(13, tint, false, FontStyle.Bold, TextAnchor.MiddleLeft));
                    GUI.Label(new Rect(tile.x + 8, tile.y + 30, tile.width - 14, 18), title, sChip);
                }, () => ScenePins.Remove(m), () => { var sv = SceneView.lastActiveSceneView; if (sv) { sv.LookAt(m.pts[0]); sv.Focus(); } }));
            }
            float total = tiles.Sum(t => t.w + 6) - 6;
            if (e.type == EventType.ScrollWheel && r.Contains(e.mousePosition) && total > r.width)
            { attScroll.x = Mathf.Clamp(attScroll.x + (e.delta.x + e.delta.y) * 12, 0, total - r.width); e.Use(); Repaint(); }
            attScroll.x = Mathf.Clamp(attScroll.x, 0, Mathf.Max(0, total - r.width));
            GUI.BeginClip(r);
            var mouse = e.mousePosition;
            float x = -attScroll.x;
            foreach (var t in tiles)
            {
                var tile = new Rect(x, 0, t.w, 56); x += t.w + 6;
                if (tile.xMax < 0 || tile.x > r.width) continue;
                t.draw(tile);
                if (tile.Contains(mouse))
                {
                    var x0 = new Rect(tile.xMax - 18, tile.y + 2, 16, 16);
                    Box(x0, new Color(0, 0, 0, 0.65f), 8); IconClose(x0, Color.white);
                    if (GUI.Button(x0, GUIContent.none, GUIStyle.none)) { t.remove(); continue; }
                }
                // press, then: let go — show it (Hierarchy, Scene); move — drag it into the text
                if (e.type == EventType.MouseDown && e.button == 0 && e.clickCount == 2 && tile.Contains(mouse) && markOf.TryGetValue(t.key, out var mk))
                { pressTile = null; PopupWindow.Show(tile, new RenameMark(mk)); e.Use(); continue; }   // double-click: give it a name
                if (e.type == EventType.MouseDown && e.button == 0 && tile.Contains(mouse)) { pressTile = t.key; pressAt = mouse; e.Use(); }
                else if (pressTile == t.key && e.type == EventType.MouseDrag && (mouse - pressAt).magnitude > 4)
                {
                    pressTile = null;
                    DragAndDrop.PrepareStartDrag(); DragAndDrop.objectReferences = new UnityEngine.Object[0]; DragAndDrop.paths = new string[0];
                    DragAndDrop.SetGenericData(DragRef, t.name); DragAndDrop.StartDrag(t.name); e.Use();
                }
                else if (pressTile == t.key && e.type == EventType.MouseUp) { pressTile = null; if (tile.Contains(mouse)) t.click(); e.Use(); }
            }
            GUI.EndClip();
            if (e.type == EventType.MouseUp) pressTile = null;
        }
        public const string DragRef = "flexlab-ref";

        /// The name each attachment goes by in the text after "@": the object's name as its path ends ("Floor", "Floor[1]" for a
        /// same-named neighbour — the agent sees that path), two path parts when two attached objects still share it; a file's name.
        public static Dictionary<string, string> Labels(List<string> attach)
        {
            string Tail(string f, int parts)
            {
                if (!LiveAgent.IsObjectRef(f)) return LiveAgent.AttachName(f);
                var pth = f.Substring(4).Split('|')[1].Split(new[] { "@@" }, StringSplitOptions.None)[0].Split('/');
                return string.Join("/", pth.Skip(Mathf.Max(0, pth.Length - parts)));
            }
            var d = attach.Distinct().ToDictionary(f => f, f => Tail(f, 1));
            foreach (var g in d.GroupBy(kv => kv.Value).Where(g => g.Count() > 1).ToList())
                foreach (var kv in g.ToList()) d[kv.Key] = Tail(kv.Key, 2);
            return d;
        }

        /// "@name" of an attachment or a Scene mark in the text: a soft accent pill behind it, so it reads as a link, not plain words.
        public static void LinkMarks(string input, List<string> attach, Rect area, GUIStyle st, string control)
        {
            if (!Paint || input.IndexOf('@') < 0) return;
            var blue = new Color(0.36f, 0.61f, 0.96f, 0.28f);
            var names = Labels(attach).Values.Select(n => (n, blue))
                .Concat(ScenePins.Marks.Select(m => { var t = ScenePins.Tint(m); return (ScenePins.Name(m), new Color(t.r, t.g, t.b, 0.28f)); }))
                .GroupBy(x => x.Item1).Select(g => g.First()).OrderByDescending(x => x.Item1.Length).ToList();
            var c = new GUIContent(input);
            var off = area.position - st.GetCursorPixelPosition(area, c, 0);   // measure from where the text really starts
            if (GUI.GetNameOfFocusedControl() == control && LiveAgentWindow.FieldEditor() is TextEditor te && te.controlID == GUIUtility.keyboardControl) off -= te.scrollOffset;
            var taken = new List<(int, int)>();
            foreach (var (n, fill) in names)
                for (int i = input.IndexOf("@" + n, StringComparison.Ordinal); i >= 0; i = input.IndexOf("@" + n, i + 1, StringComparison.Ordinal))
                {
                    int end = i + n.Length + 1;
                    if (taken.Any(t => i < t.Item2 && end > t.Item1)) continue;   // "@pin 1" inside "@pin 12"
                    taken.Add((i, end));
                    var p0 = st.GetCursorPixelPosition(area, c, i) + off; var p1 = st.GetCursorPixelPosition(area, c, end) + off;
                    if (Mathf.Abs(p0.y - p1.y) > 1) continue;   // wrapped over a line end: no pill
                    Box(new Rect(p0.x - 2, p0.y, p1.x - p0.x + 4, st.lineHeight), fill, 5);
                }
        }

        /// A tile from the strip dropped on a message field: its "@name" goes in at the drop point. `caret`: where typing goes on
        /// (-1 while only dragging over).
        public static bool DropRef(Event e, ref string input, Rect inputRect, Vector2 inputScroll, GUIStyle sInput, out int caret)
        {
            caret = -1;
            if (!(DragAndDrop.GetGenericData(DragRef) is string name) || e.type != EventType.DragUpdated && e.type != EventType.DragPerform) return false;
            DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
            if (e.type == EventType.DragPerform)
            {
                DragAndDrop.AcceptDrag(); DragAndDrop.SetGenericData(DragRef, null);
                int at = input.Length;
                if (inputRect.Contains(e.mousePosition))
                {
                    float iw = sInput.CalcHeight(new GUIContent(input + " "), inputRect.width) <= inputRect.height + 1 ? inputRect.width : inputRect.width - 12;
                    var area = new Rect(inputRect.x, inputRect.y - inputScroll.y, iw, Mathf.Max(inputRect.height, sInput.CalcHeight(new GUIContent(input + " "), iw)));
                    at = Mathf.Clamp(sInput.GetCursorStringIndex(area, new GUIContent(input), e.mousePosition - area.position), 0, input.Length);
                }
                string before = input.Substring(0, at), after = input.Substring(at);
                var ins = (before.Length > 0 && !char.IsWhiteSpace(before[^1]) ? " " : "") + name + (after.Length == 0 || !char.IsWhiteSpace(after[0]) ? " " : "");
                input = before + ins + after; caret = before.Length + ins.Length + (after.Length > 0 && after[0] == ' ' ? 1 : 0);   // typing goes on after the link and its space
            }
            e.Use(); return true;
        }
    }
}
