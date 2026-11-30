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
        const float W = 380, Row = 38;   // a card of 32 + a 6 gap

        readonly System.Collections.Generic.HashSet<FlexGit.Item> open = new();   // sections showing their files
        const float FileRow = 18;
        static System.Collections.Generic.List<string> Shown(FlexGit.Item it) => it.files.Where(f => !f.EndsWith(".meta")).ToList();
        float ListHeight() => plan == null ? 0 : plan.items.Sum(it => Row + (open.Contains(it) ? Shown(it).Count * FileRow + 6 : 0));

        public override Vector2 GetWindowSize()
        {
            int n = plan?.items.Count ?? 0;
            return new Vector2(W, plan == null || n == 0 ? 150 : Mathf.Min(560, 168 + 30 + ListHeight()));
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
            if (editorWindow) Blink(editorWindow);   // the text cursor blinks in the message field
        }

        public override void OnGUI(Rect r)
        {
            Init();
            Box(r, bg, 0);
            float x = 14, w = r.width - 28, y = 10;
            GUI.Label(new Rect(x, y, w, 22), "Commit to git", new GUIStyle(sTitle) { fontSize = 13 });
            if (!FlexGit.CanSave) { GUI.Label(new Rect(x, y, w, 60), "In a FlexLab room only the host commits — one commit for everyone's files.", sMuted); return; }
            var dots = new string('.', 1 + (int)(EditorApplication.timeSinceStartup * 3) % 3);
            if (plan == null) { GUI.Label(new Rect(x, y + 30, w, 40), "Reading the changes" + dots, sMuted); return; }
            if (plan.items.Count == 0) y += 30;
            if (plan.items.Count == 0)
            {
                GUI.Label(new Rect(x, y, w, 40), committed && FlexGit.Last.Length > 0 ? FlexGit.Last : plan.note.Length > 0 ? plan.note : "nothing to commit", sMuted);
                return;
            }

            // all / none
            int on = plan.items.Count(i => i.on);
            var allText = $"Everything ({plan.items.Sum(i => Shown(i).Count)})";
            float aw = sText.CalcSize(new GUIContent(allText)).x + 34;
            if (Check(new Rect(x + w - aw, y, aw, 22), on == plan.items.Count, allText, null))
            { foreach (var i in plan.items) i.on = on != plan.items.Count; touched = true; }
            y += 28;
            if (naming != null) { GUI.Label(new Rect(x, y - 4, w, 16), "FlexLab AI is naming the points" + dots, sSideSub); y += 14; }

            // the points
            float listH = Mathf.Max(Row, r.height - y - 120);
            var view = new Rect(0, 0, w - 14, ListHeight());
            scroll = GUI.BeginScrollView(new Rect(x, y, w, listH), scroll, view, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            float ly = 0;
            foreach (var it in plan.items)
            {
                var files = Shown(it); bool isOpen = open.Contains(it);
                float ch = 32 + (isOpen ? files.Count * FileRow + 6 : 0);
                var card = new Rect(0, ly, view.width, ch);
                var head = new Rect(card.x, card.y, card.width, 32);
                bool hov = Over(head);
                if (hov) Box(card, hover, 8);   // outline only; a light fill just under the mouse
                Frame(card, line, 8);
                // ▸ opens the list of files — left of the tick box
                GUI.Label(new Rect(head.x + 4, head.y, 22, 32), isOpen ? "▾" : "▸", new GUIStyle(sTitle) { fontSize = 19, alignment = TextAnchor.MiddleCenter, normal = { textColor = hov ? text : muted } });
                var b2 = new Rect(head.x + 28, head.y + 9, 14, 14);
                if (it.on) { Box(b2, accent, 4); GUI.Label(b2, "✓", new GUIStyle(sBtn) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } }); }
                else Frame(b2, muted, 4, 1.3f);
                var title = it.title == "(project root)" ? "Project files" : it.title;
                var count = files.Count == 1 ? "1 file" : files.Count + " files";
                float cw2 = sSideSub.CalcSize(new GUIContent(count)).x + 6;
                GUI.Label(new Rect(head.x + 50, head.y + 7, head.width - 60 - cw2, 18), Fit(title, sText, head.width - 60 - cw2), new GUIStyle(sText) { wordWrap = false });
                GUI.Label(new Rect(head.xMax - 10 - cw2, head.y + 8, cw2, 18), count, new GUIStyle(sSideSub) { alignment = TextAnchor.UpperRight });
                if (GUI.Button(new Rect(b2.x - 4, head.y, 22, 32), GUIContent.none, GUIStyle.none)) { it.on = !it.on; touched = true; }
                else if (GUI.Button(head, GUIContent.none, GUIStyle.none)) { if (isOpen) open.Remove(it); else open.Add(it); }
                if (isOpen)
                {
                    float fy = head.yMax;
                    var fs = new GUIStyle(sSideSub) { fontSize = 11 };
                    foreach (var f in files) { GUI.Label(new Rect(head.x + 50, fy, head.width - 60, FileRow), new GUIContent(Fit(f, fs, head.width - 60), f), fs); fy += FileRow; }
                }
                ly += ch + 6;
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
