using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// The setup checklist (FlexSetup's rows), showing only what is missing: in the FlexLab window while something required is
    /// missing, and in FlexLab → Setup. The optional rows sit under a small "Optional" fold.
    public static class FlexSetupPanel
    {
        static bool showOptional;

        /// In the FlexLab window: the checklist only while something required is missing (or being installed).
        public static void Draw(ref float y, float x, float cw)
        {
            if (!FlexSetup.NeedsSetup) return;
            Init();
            float h = Height(cw);
            Box(new Rect(x, y, cw, h), new Color(accent.r, accent.g, accent.b, 0.10f), 10);
            Frame(new Rect(x, y, cw, h), new Color(accent.r, accent.g, accent.b, 0.35f), 10);
            Body(new Rect(x, y, cw, h));
            y += h + 10;
        }

        // a row shows only while its thing is missing (or being worked on); "FlexLab tools in your other Claude Code" is a
        // switch, so it always shows under Optional (Connect / Disconnect)
        static List<FlexSetup.Row> Required() => FlexSetup.Rows().Where(r => r.required && (r.known == true && !r.ok || r.busy)).ToList();
        static List<FlexSetup.Row> Optional() => FlexSetup.Rows().Where(r => !r.required && (!r.ok || r.busy || r.id == "connect")).ToList();

        public static float Height(float cw)
        {
            float w = cw - 28, h = 12 + 44;
            h += Required().Sum(r => RowHeight(r, w));
            var opt = Optional();
            if (opt.Count > 0) h += 30 + (showOptional ? opt.Sum(r => RowHeight(r, w)) : 0);
            return h + 8;
        }

        public static void Body(Rect r)
        {
            float x = r.x + 14, w = r.width - 28, y = r.y + 12;
            var req = Required();
            GUI.Label(new Rect(x, y, w - 110, 20), req.Count > 0 ? "Get FlexLab ready" : "FlexLab setup", new GUIStyle(sSideTitle) { fontSize = 14 });
            GUI.Label(new Rect(x, y + 20, w - 110, 16), Fit(req.Count > 0 ? "missing on this computer:" : "everything FlexLab needs is here", sSideSub, w - 110), sSideSub);
            if (req.Count > 0 && FlexSetup.CanInstall && Pill(new Rect(x + w - 100, y + 2, 100, 30), "Install", true)) FlexSetup.InstallAll();
            y += 44;
            foreach (var row in req) { var h = RowHeight(row, w); DrawRow(new Rect(x, y, w, h), row); y += h; }
            var opt = Optional();
            if (opt.Count == 0) return;
            var fold = new Rect(x, y + 4, w, 22);
            EditorGUIUtility.AddCursorRect(fold, MouseCursor.Link);
            IconChevron(new Rect(fold.x - 2, fold.y + 3, 16, 16), muted, showOptional);
            GUI.Label(new Rect(fold.x + 16, fold.y + 2, w - 16, 18), "Optional", new GUIStyle(sSideSub) { fontSize = 12, normal = { textColor = muted } });
            if (GUI.Button(fold, GUIContent.none, GUIStyle.none)) showOptional = !showOptional;
            y += 30;
            if (!showOptional) return;
            foreach (var row in opt) { var h = RowHeight(row, w); DrawRow(new Rect(x, y, w, h), row); y += h; }
        }

        static GUIStyle Mono => new(sSideSub) { fontSize = 11, wordWrap = false, normal = { textColor = muted } };
        static GUIStyle What => new(sSideSub) { fontSize = 11, wordWrap = true };
        static bool ShowCommand(FlexSetup.Row r) => !r.ok && !string.IsNullOrEmpty(r.command) && (r.failed || r.id == "git");

        static GUIStyle Wrap => new(Mono) { wordWrap = true };
        static string State(FlexSetup.Row r) => r.busy ? "working…" : r.ok ? "✓ " + r.detail : r.detail ?? "";
        static float WrapH(string t, float w) => Wrap.CalcHeight(new GUIContent(t ?? ""), w);

        static float RowHeight(FlexSetup.Row r, float w)
        {
            float h = (State(r).Length > 0 ? 40 : 26) + What.CalcHeight(new GUIContent(r.what ?? ""), w - 24);
            if (r.busy || r.failed) h += Mathf.Min(r.lines.Count, 4) * 14;
            if (ShowCommand(r)) h += 26;
            if (r.button2 != null || r.foldLines != null) h += 26;
            if (!string.IsNullOrEmpty(r.note2)) h += WrapH(r.note2, w - 24) + 2;
            if (r.foldOpen && r.foldLines != null) h += r.foldLines.Sum(l => WrapH(l, w - 24)) + 4;
            return h + 8;
        }

        static void DrawRow(Rect r, FlexSetup.Row row)
        {
            float x = r.x, w = r.width, y = r.y;
            Box(new Rect(x, y, w, 1), line, 0);
            y += 8;
            // the dot: green done, accent required and missing, grey optional or still checking
            var dot = row.ok ? green : row.known != true || row.busy ? faint : row.required ? accent : muted;
            Box(new Rect(x + 2, y + 5, 10, 10), dot, 5);
            float bw = string.IsNullOrEmpty(row.button) ? 0 : Mathf.Max(80, sBtn.CalcSize(new GUIContent(row.button)).x + 24);
            GUI.Label(new Rect(x + 22, y, w - 30 - bw, 18), Fit(row.title, sSideTitle, w - 30 - bw), new GUIStyle(sSideTitle) { fontSize = 12 });
            var state = State(row);
            if (state.Length > 0) GUI.Label(new Rect(x + 22, y + 17, w - 30 - bw, 16), Fit(state, sSideSub, w - 30 - bw), new GUIStyle(sSideSub) { normal = { textColor = row.ok ? green : text } });
            if (bw > 0 && row.click != null && Pill(new Rect(x + w - bw, y + 2, bw, 26), row.button, !row.ok && row.required)) row.click();
            y += state.Length > 0 ? 34 : 20;
            var ws = What; float wh = ws.CalcHeight(new GUIContent(row.what ?? ""), w - 24);
            GUI.Label(new Rect(x + 22, y, w - 24, wh), row.what ?? "", ws);
            y += wh + 2;
            if (row.busy || row.failed)
                foreach (var l in row.lines.Skip(Mathf.Max(0, row.lines.Count - 4))) { GUI.Label(new Rect(x + 22, y, w - 24, 14), Fit(l, Mono, w - 24), Mono); y += 14; }
            if (ShowCommand(row))
            {
                var cr = new Rect(x + 22, y + 2, w - 24, 22);
                Box(cr, field, 6);
                GUI.Label(new Rect(cr.x + 8, cr.y + 4, cr.width - 70, 14), Fit(row.command, Mono, cr.width - 70), new GUIStyle(Mono) { normal = { textColor = text } });
                if (GUI.Button(new Rect(cr.xMax - 56, cr.y + 2, 52, 18), "Copy", new GUIStyle(sBtn) { fontSize = 11, normal = { textColor = accent } })) EditorGUIUtility.systemCopyBuffer = row.command;
                y += 26;
            }
            // the second action ("Choose claude…") and the fold of details ("Where FlexLab looked"), with Copy for sending it
            if (row.button2 != null || row.foldLines != null)
            {
                float bx = x + 22;
                if (row.button2 != null)
                {
                    float b2 = PillWidth(row.button2, 24);
                    if (Pill(new Rect(bx, y + 2, b2, 22), row.button2, false, "", row.click2 != null, false, 11)) row.click2?.Invoke();
                    bx += b2 + 10;
                }
                if (row.foldLines != null)
                {
                    var fold = new Rect(bx, y + 2, x + w - bx - 50, 22);
                    EditorGUIUtility.AddCursorRect(fold, MouseCursor.Link);
                    IconChevron(new Rect(fold.x, fold.y + 4, 16, 16), muted, row.foldOpen);
                    GUI.Label(new Rect(fold.x + 16, fold.y, fold.width - 16, 22), Fit(row.foldTitle ?? "Details", sSideSub, fold.width - 16), new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleLeft, normal = { textColor = muted } });
                    if (GUI.Button(fold, GUIContent.none, GUIStyle.none)) row.foldOpen = !row.foldOpen;
                    // Copy: the whole list with its folders and paths, for a bug report
                    if (row.foldOpen && GUI.Button(new Rect(x + w - 48, y + 4, 46, 18), "Copy", new GUIStyle(sBtn) { fontSize = 11, normal = { textColor = accent } }))
                        EditorGUIUtility.systemCopyBuffer = row.foldCopy ?? string.Join("\n", row.foldLines);
                }
                y += 26;
            }
            if (!string.IsNullOrEmpty(row.note2)) { var nh = WrapH(row.note2, w - 24); GUI.Label(new Rect(x + 22, y, w - 24, nh), row.note2, new GUIStyle(Wrap) { normal = { textColor = text } }); y += nh + 2; }
            if (row.foldOpen && row.foldLines != null)
                foreach (var l in row.foldLines) { var lh = WrapH(l, w - 24); GUI.Label(new Rect(x + 22, y, w - 24, lh), l, Wrap); y += lh; }
        }
    }

    /// FlexLab → Setup: the checklist at any time (what's missing, and the optional parts).
    public class FlexSetupWindow : EditorWindow
    {
        Vector2 scroll;
        [MenuItem("FlexLab/Setup", false, 1)]
        public static void Open() { var w = GetWindow<FlexSetupWindow>("FlexLab Setup"); w.minSize = new Vector2(360, 260); FlexSetup.Refresh(); }
        void OnEnable() { FlexSetup.Changed += Repaint; wantsMouseMove = true; }
        void OnDisable() => FlexSetup.Changed -= Repaint;
        void OnGUI()
        {
            Init();
            Box(new Rect(0, 0, position.width, position.height), bg, 0);
            float cw = position.width - 28, h = FlexSetupPanel.Height(cw);
            scroll = GUI.BeginScrollView(new Rect(0, 0, position.width, position.height), scroll, new Rect(0, 0, position.width - 16, h + 24));
            FlexSetupPanel.Body(new Rect(12, 12, cw, h));
            GUI.EndScrollView();
            if (Event.current.type == EventType.MouseMove) Repaint();
        }
    }
}
