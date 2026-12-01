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
    /// A popup in the FlexLab AI window; in the FlexLab window it opens inline under its buttons (Start / Inline / Stop).
    public class CommitPopup : PopupWindowContent
    {
        string message = ""; Task<FlexGit.Plan> making, naming; FlexGit.Plan plan; Vector2 scroll; bool committed, touched;
        const float W = 380, Row = 38;   // a card of 32 + a 6 gap

        readonly System.Collections.Generic.HashSet<FlexGit.Item> open = new();   // sections showing their files
        FlexGit.Item reveal;   // just opened: scroll so its files are in view
        const float FileRow = 20;
        static System.Collections.Generic.List<string> Shown(FlexGit.Item it) => it.files.Where(f => !f.EndsWith(".meta")).ToList();
        float ListHeight() => plan == null ? 0 : plan.items.Sum(it => Row + (open.Contains(it) ? Shown(it).Count * FileRow + 6 : 0));

        const float MaxH = 560;
        float need = 150, inlineH = 200;   // the popup's height as last drawn; the inline card's
        EditorWindow inlineHost;
        EditorWindow Host => editorWindow ? editorWindow : inlineHost;
        public override Vector2 GetWindowSize() => new Vector2(W, Mathf.Clamp(need, 110, MaxH));   // fits what's in it

        /// Inline in another window (no popup): start reading the changes / draw a card at y, returns its bottom / stop.
        public void Start(EditorWindow host) { inlineHost = host; OnOpen(); }
        public void Stop() => OnClose();
        public float Inline(float x, float y, float w)
        {
            Box(new Rect(x, y, w, inlineH), field, 12); Frame(new Rect(x, y, w, inlineH), line, 12);
            float h = Body(x + 14, y + 12, w - 28, float.MaxValue) + 12 - y;
            if (Paint && Mathf.Abs(h - inlineH) > 0.5f) { inlineH = h; Repaint(); }
            return y + inlineH;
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
        void Repaint() { if (Host) Host.Repaint(); }
        void Poll()
        {
            if (making != null && making.IsCompleted)
            {
                plan = making.IsFaulted ? new FlexGit.Plan { note = "couldn't read the changes: " + making.Exception?.InnerException?.Message } : making.Result;
                if (naming != null && plan.items.Count > 0) plan.note = "";
                making = null; message = plan.message; OpenSmall();
            }
            if (naming != null && naming.IsCompleted && making == null)
            {
                var ai = naming.IsFaulted ? null : naming.Result; naming = null;
                if (ai != null && ai.items.Count > 0 && !touched && !committed && !FlexGit.Busy) { plan = ai; if (message.Length == 0) message = ai.message; open.Clear(); OpenSmall(); }
            }
            if (making != null || naming != null) Repaint();   // the "…" moves
            if (Host) Blink(Host);   // the text cursor blinks in the message field
        }

        /// A short list shows its files right away: what goes in is plain to see.
        void OpenSmall() { if (plan != null && plan.items.Sum(i => Shown(i).Count) <= 10) open.UnionWith(plan.items); }

        public override void OnGUI(Rect r)
        {
            Init();
            Box(r, bg, 0);
            var h = Body(14, 10, r.width - 28, MaxH) + 12;
            if (Paint && Mathf.Abs(h - need) > 0.5f) { need = h; Repaint(); }
        }

        /// The content from (x, y), w wide; the list scrolls only past maxH in all. Returns the bottom.
        float Body(float x, float y, float w, float maxH)
        {
            float top = y;
            GUI.Label(new Rect(x, y, w, 22), "Commit", new GUIStyle(sTitle) { fontSize = 14 });
            y += 24;
            var about = new GUIStyle(sSideSub) { fontSize = 11, wordWrap = true };
            const string aboutText = "Saves the ticked changes as a git commit on this computer. Nothing is pushed.";
            float ah = about.CalcHeight(new GUIContent(aboutText), w);
            GUI.Label(new Rect(x, y, w, ah), aboutText, about);
            y += ah + 12;
            var dots = new string('.', 1 + (int)(EditorApplication.timeSinceStartup * 3) % 3);
            var say = new GUIStyle(sMuted) { fontSize = 12 };
            if (!FlexGit.CanSave) { GUI.Label(new Rect(x, y, w, 36), "In a team room only the host commits — one commit for everyone's files.", say); return y + 36; }
            if (plan == null) { GUI.Label(new Rect(x, y, w, 20), "Reading your changes" + dots, say); return y + 24; }
            if (plan.items.Count == 0)
            {
                bool done = committed && FlexGit.Last.Length > 0;
                var t = done ? FlexGit.Last : plan.note.Length > 0 ? plan.note : "Nothing to commit — no changes since the last commit.";
                GUI.Label(new Rect(x, y, w, 36), t, new GUIStyle(say) { normal = { textColor = done ? green : muted } });
                return y + 36;
            }

            // "Changes" and Select all
            int on = plan.items.Count(i => i.on), total = plan.items.Sum(i => Shown(i).Count);
            GUI.Label(new Rect(x, y, w, 22), naming != null ? "Changes · FlexLab AI is grouping them" + dots : $"Changes · {total} file{(total == 1 ? "" : "s")}", new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft });
            const string allText = "Select all";
            float aw = sText.CalcSize(new GUIContent(allText)).x + 30;
            if (Check(new Rect(x + w - aw, y, aw, 22), on == plan.items.Count, allText, null, "Tick or untick every change"))
            { foreach (var i in plan.items) i.on = on != plan.items.Count; touched = true; }
            y += 28;

            // the changes: one card per group, its files listed under it
            float after = 18 + 30 + 10 + 34 + 26;
            float listH = Mathf.Max(Row, Mathf.Min(ListHeight(), maxH - (y - top) - after - 12));
            bool scrolls = ListHeight() > listH + 0.5f;   // no scroll view when it all fits (it would eat the outer window's wheel)
            var view = new Rect(0, 0, scrolls ? w - 14 : w, ListHeight());
            if (scrolls) scroll = GUI.BeginScrollView(new Rect(x, y, w, listH), scroll, view, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            else { scroll = Vector2.zero; GUI.BeginGroup(new Rect(x, y, w, listH)); }
            float ly = 0;
            foreach (var it in plan.items)
            {
                var files = Shown(it); bool isOpen = open.Contains(it);
                float ch = 32 + (isOpen ? files.Count * FileRow + 6 : 0);
                var card = new Rect(0, ly, view.width, ch);
                var head = new Rect(card.x, card.y, card.width, 32);
                bool hov = Over(head);
                Box(card, hov ? hover : inlineHost ? bg : field, 8); Frame(card, line, 8);
                var b2 = new Rect(head.x + 10, head.y + 9, 14, 14);
                if (it.on) { Box(b2, accent, 4); GUI.Label(b2, "✓", new GUIStyle(sBtn) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } }); }
                else Frame(b2, muted, 4, 1.3f);
                var title = it.title == "(project root)" ? "Project files" : it.title;
                var count = files.Count == 1 ? "1 file" : files.Count + " files";
                float cw2 = sSideSub.CalcSize(new GUIContent(count)).x + 6;
                GUI.Label(new Rect(head.x + 32, head.y + 7, head.width - 62 - cw2, 18), Fit(title, sText, head.width - 62 - cw2), new GUIStyle(sText) { wordWrap = false, normal = { textColor = it.on ? text : muted } });
                GUI.Label(new Rect(head.xMax - 28 - cw2, head.y + 9, cw2, 18), count, new GUIStyle(sSideSub) { alignment = TextAnchor.UpperRight });
                IconChevron(new Rect(head.xMax - 26, head.y + 8, 16, 16), hov ? text : muted, isOpen);
                if (GUI.Button(new Rect(head.x, head.y, 30, 32), new GUIContent("", it.on ? "Leave this out of the commit" : "Put this in the commit"), GUIStyle.none)) { it.on = !it.on; touched = true; }
                else if (GUI.Button(head, new GUIContent("", isOpen ? "Hide the files" : "Show the files"), GUIStyle.none)) { if (isOpen) open.Remove(it); else { open.Add(it); reveal = it; } }
                if (isOpen)
                {
                    float fy = head.yMax;
                    var ns = new GUIStyle(sSideTitle) { fontSize = 11, alignment = TextAnchor.MiddleLeft, normal = { textColor = it.on ? text : muted } };
                    var ds = new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
                    foreach (var f in files)
                    {   // the name first, its folder after it in grey
                        var name = FlexSystem.FileName(f); var dir = f.Length > name.Length ? f.Substring(0, f.Length - name.Length).TrimEnd('/', '\\') : "";
                        float fx = head.x + 32, fw = head.width - 44, nw = Mathf.Min(fw, ns.CalcSize(new GUIContent(name)).x + 2);
                        GUI.Label(new Rect(fx, fy, nw, FileRow), new GUIContent(Fit(name, ns, nw), f), ns);
                        if (dir.Length > 0 && fw - nw > 30) GUI.Label(new Rect(fx + nw + 6, fy, fw - nw - 6, FileRow), new GUIContent(Fit(dir, ds, fw - nw - 6), f), ds);
                        fy += FileRow;
                    }
                }
                if (it == reveal && Paint)
                {   // the whole card in view; if it's taller than the list, its top
                    scroll.y = Mathf.Max(0, Mathf.Min(Mathf.Max(scroll.y, card.yMax - listH), card.y));
                    reveal = null; Repaint();
                }
                ly += ch + 6;
            }
            if (scrolls) GUI.EndScrollView(); else GUI.EndGroup();
            y += listH + 6;

            // the message
            GUI.Label(new Rect(x + 2, y, w, 16), "Message", new GUIStyle(sSideSub) { fontSize = 11 });
            y += 18;
            var box = new Rect(x, y, w, 30);
            Box(box, inlineHost ? bg : field, 8); Frame(box, line, 8);   // inline it sits on a field-coloured card
            var typed = EditorGUI.TextField(new Rect(box.x + 8, box.y + 6, box.width - 16, 18), message, sInput);
            if (typed != message) { message = typed; touched = true; }
            if (message.Length == 0) GUI.Label(new Rect(box.x + 8, box.y + 6, box.width - 16, 18), Fit("What changed (optional)", sHint, box.width - 16), sHint);
            y += 40;

            // one button: what it commits, in its words
            on = plan.items.Count(i => i.on);
            int n = plan.items.Where(i => i.on).Sum(i => Shown(i).Count);
            var label = FlexGit.Busy ? "Committing…" : n == 0 ? "Nothing ticked" : $"Commit {n} file{(n == 1 ? "" : "s")}";
            var ok = new Rect(x, y, PillWidth(label, 40), 32);
            if (Pill(ok, label, n > 0, n > 0 ? "Make the commit (nothing is pushed)" : "Tick at least one change", n > 0 && !FlexGit.Busy) && on > 0)
            {
                var chosen = plan.items.Where(i => i.on).SelectMany(i => i.files).Distinct().ToList();
                FlexGit.Save(message.Trim().Length > 0 ? message.Trim() : null, chosen);
                plan.items.RemoveAll(i => i.on); committed = true;
            }
            y += 38;
            if (FlexGit.Last.Length > 0) { GUI.Label(new Rect(x, y, w, 18), new GUIContent(Fit(FlexGit.Last, sSideSub, w), FlexGit.Last), new GUIStyle(sSideSub) { fontSize = 11 }); y += 20; }
            if (plan.note.Length > 0) { GUI.Label(new Rect(x, y, w, 18), new GUIContent(Fit(plan.note, sSideSub, w), plan.note), new GUIStyle(sSideSub) { fontSize = 11 }); y += 20; }
            return y;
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
