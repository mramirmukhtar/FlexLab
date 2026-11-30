using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// The commit button of FlexLab AI: FlexLab AI lists what was done, point by point (all ticked), with a commit message;
    /// untick what shouldn't go in, Commit — only those files are committed. A local commit, never a push.
    /// Works in Play and in a FlexLab room (there only the host commits).
    public class CommitPopup : PopupWindowContent
    {
        string message = ""; Task<FlexGit.Plan> making, naming; FlexGit.Plan plan; Vector2 scroll; bool committed, touched;
        const float W = 380, Row = 28;

        public override Vector2 GetWindowSize()
        {
            int n = plan?.items.Count ?? 0;
            return new Vector2(W, plan == null || n == 0 ? 150 : Mathf.Min(520, 168 + 30 + n * Row));
        }

        public override void OnOpen()
        {
            FlexGit.Changed += Repaint; EditorApplication.update += Poll;
            if (!FlexGit.CanSave) return;
            // read everything Unity-side here, on the main thread
            var root = Path.GetFullPath("."); var claude = LiveAgent.ClaudePath; bool win = Application.platform == RuntimePlatform.WindowsEditor;
            var chat = string.Join("\n", LiveAgent.Current.lines.Where(l => l.kind == LiveAgent.Kind.Me || l.kind == LiveAgent.Kind.Done || l.kind == LiveAgent.Kind.Ai)
                .Reverse().Take(12).Reverse().Select(l => (l.kind == LiveAgent.Kind.Me ? "Developer: " : "AI: ") + (l.text.Length > 400 ? l.text.Substring(0, 400) + "…" : l.text)));
            var unsaved = new List<string>();
            if (!EditorApplication.isPlaying)
                for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                {
                    var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (s.isDirty && s.path.Length > 0) unsaved.Add(s.path);
                }
            // right away: the changes by folder (git only, a second); FlexLab AI names the points meanwhile and replaces the list if untouched
            making = Task.Run(() => FlexGit.MakePlan(root, chat, null, win, unsaved));
            if (!string.IsNullOrEmpty(claude)) naming = Task.Run(() => FlexGit.MakePlan(root, chat, claude, win, unsaved));
        }
        public override void OnClose() { FlexGit.Changed -= Repaint; EditorApplication.update -= Poll; }
        void Repaint() { if (editorWindow) editorWindow.Repaint(); }
        void Poll()
        {
            if (making != null && making.IsCompleted)
            {
                plan = making.IsFaulted ? new FlexGit.Plan { note = "couldn't read the changes: " + making.Exception?.InnerException?.Message } : making.Result;
                if (naming != null && plan.items.Count > 0) plan.note = "";
                making = null; message = plan.message;
            }
            if (naming != null && naming.IsCompleted && making == null)
            {
                var ai = naming.IsFaulted ? null : naming.Result; naming = null;
                if (ai != null && ai.items.Count > 0 && !touched && !committed && !FlexGit.Busy) { plan = ai; if (message.Length == 0) message = ai.message; }
            }
            if (making != null || naming != null) Repaint();   // the "…" moves
        }

        public override void OnGUI(Rect r)
        {
            Init();
            Box(r, bg, 0);
            float x = 14, w = r.width - 28, y = 10;
            GUI.Label(new Rect(x, y, w, 22), "Commit to git", new GUIStyle(sTitle) { fontSize = 13 }); y += 30;
            if (!FlexGit.CanSave) { GUI.Label(new Rect(x, y, w, 60), "In a FlexLab room only the host commits — one commit for everyone's files.", sMuted); return; }
            var dots = new string('.', 1 + (int)(EditorApplication.timeSinceStartup * 3) % 3);
            if (plan == null) { GUI.Label(new Rect(x, y, w, 40), "Reading the changes" + dots, sMuted); return; }
            if (plan.items.Count == 0)
            {
                GUI.Label(new Rect(x, y, w, 40), committed && FlexGit.Last.Length > 0 ? FlexGit.Last : plan.note.Length > 0 ? plan.note : "nothing to commit", sMuted);
                return;
            }

            // all / none
            int on = plan.items.Count(i => i.on);
            if (Check(new Rect(x, y, w, 22), on == plan.items.Count, $"Everything ({plan.items.Sum(i => i.files.Count(f => !f.EndsWith(".meta")))} files)", naming != null ? "FlexLab AI is naming the points" + dots : null))
            { foreach (var i in plan.items) i.on = on != plan.items.Count; touched = true; }
            y += 26;
            Box(new Rect(x, y, w, 1), line, 0); y += 4;

            // the points
            float listH = Mathf.Max(Row, r.height - y - 120);
            var view = new Rect(0, 0, w - 14, plan.items.Count * Row);
            scroll = GUI.BeginScrollView(new Rect(x, y, w, listH), scroll, view, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            for (int k = 0; k < plan.items.Count; k++)
            {
                var it = plan.items[k];
                var files = it.files.Where(f => !f.EndsWith(".meta")).ToList();
                var tip = string.Join("\n", files.Take(15)) + (files.Count > 15 ? $"\n… and {files.Count - 15} more" : "");
                if (Check(new Rect(0, k * Row + 3, view.width, 22), it.on, it.title, files.Count > 1 ? files.Count + " files" : Path.GetFileName(files.FirstOrDefault() ?? it.files[0]), tip)) { it.on = !it.on; touched = true; }
            }
            GUI.EndScrollView();
            y += listH + 8;

            // the message
            var box = new Rect(x, y, w, 30);
            Box(box, field, 8); Frame(box, line, 8);
            var typed = EditorGUI.TextField(new Rect(box.x + 8, box.y + 6, box.width - 16, 18), message, sInput);
            if (typed != message) { message = typed; touched = true; }
            if (message.Length == 0) GUI.Label(new Rect(box.x + 8, box.y + 6, box.width - 16, 18), "Commit message (empty — a list of files)", sHint);
            y += 40;

            on = plan.items.Count(i => i.on);
            var ok = new Rect(x, y, 150, 30);
            if (Pill(ok, FlexGit.Busy ? "Saving…" : on == plan.items.Count ? "Commit" : $"Commit {on} of {plan.items.Count}", true) && !FlexGit.Busy && on > 0)
            {
                var chosen = plan.items.Where(i => i.on).SelectMany(i => i.files).Distinct().ToList();
                FlexGit.Save(message.Trim().Length > 0 ? message.Trim() : null, chosen);
                plan.items.RemoveAll(i => i.on); committed = true;
            }
            var status = FlexGit.Last.Length > 0 ? FlexGit.Last : "A local commit — pushing stays yours.";
            GUI.Label(new Rect(ok.xMax + 10, y, r.width - ok.xMax - 24, 30), Fit(status, sSideSub, r.width - ok.xMax - 24), new GUIStyle(sSideSub) { alignment = TextAnchor.MiddleLeft });
            if (plan.note.Length > 0) GUI.Label(new Rect(x, y + 34, w, 16), Fit(plan.note, sSideSub, w), sSideSub);
        }

        /// A tick box with a title and a grey note; true when clicked.
        static bool Check(Rect r, bool on, string title, string note, string tip = null)
        {
            bool hov = Over(r);
            if (hov) Box(new Rect(r.x - 4, r.y - 2, r.width + 8, r.height + 4), hover, 6);
            var b = new Rect(r.x + 2, r.y + 4, 14, 14);
            if (on) { Box(b, accent, 4); GUI.Label(b, "✓", new GUIStyle(sBtn) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } }); }
            else Frame(b, muted, 4, 1.3f);
            float nw = note != null ? Mathf.Min(220, sSideSub.CalcSize(new GUIContent(note)).x + 4) : 0;
            GUI.Label(new Rect(r.x + 24, r.y + 2, r.width - 30 - nw, 18), Fit(title, sText, r.width - 30 - nw), new GUIStyle(sText) { wordWrap = false });
            if (note != null) GUI.Label(new Rect(r.xMax - nw, r.y + 3, nw, 18), Fit(note, sSideSub, nw), new GUIStyle(sSideSub) { alignment = TextAnchor.UpperRight });
            return GUI.Button(r, new GUIContent("", tip), GUIStyle.none);
        }
    }
}
