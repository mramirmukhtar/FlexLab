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

        const float MaxH = 760; string seenLast = FlexGit.Last;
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
            { var hr = Path.GetFullPath("."); loadingHist = Task.Run(() => LoadHistory(hr)); }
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
            if (loadingHist != null && loadingHist.IsCompleted) { history = loadingHist.IsFaulted ? new List<Hist>() : loadingHist.Result; loadingHist = null; Repaint(); }
            if (undoing != null && undoing.IsCompleted)
            {
                histMsg = undoing.IsFaulted ? "Couldn't undo it." : undoing.Result; undoing = null; histOpen = null;
                AssetDatabase.Refresh(); var hr = Path.GetFullPath("."); loadingHist = Task.Run(() => LoadHistory(hr));
            }
            if (FlexGit.Last != seenLast) { seenLast = FlexGit.Last; var hr = Path.GetFullPath("."); loadingHist = Task.Run(() => LoadHistory(hr)); }   // a new commit: on the timeline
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

        /// The content: what to commit now, then the commits made before (a timeline, newest on top).
        float Body(float x, float y, float w, float maxH)
        {
            y = Changes(x, y, w, maxH - HistoryH(w));
            return History(x, y + 6, w);
        }

        // ── the history: the latest commits as a timeline; one opens to its files, and can be undone (git revert: a new commit
        // that takes its changes back; later commits stay) ──
        class Hist { public string sha, subject, when; public int plus, minus; public List<(int a, int d, string path)> files = new(); }
        List<Hist> history; Task<List<Hist>> loadingHist; string histOpen, histMsg; bool histMore; Task<string> undoing;
        const float HistRow = 38, HistFile = 18;
        static List<Hist> LoadHistory(string root)
        {
            var list = new List<Hist>();
            var (code, o, _) = Autosave.Git(root, null, "log -n 20 --format=%x1e%h%x1f%s%x1f%ar --numstat -- .");
            if (code != 0) return list;
            foreach (var block in o.Split('\x1e'))
            {
                var lines = block.Split('\n'); var head = lines[0].Split('\x1f'); if (head.Length < 3) continue;
                var h = new Hist { sha = head[0], subject = head[1], when = head[2] };
                foreach (var l in lines.Skip(1))
                {
                    var p = l.Split('\t'); if (p.Length < 3) continue;
                    int.TryParse(p[0], out var a); int.TryParse(p[1], out var d);
                    if (p[2].EndsWith(".meta")) continue;
                    h.plus += a; h.minus += d; h.files.Add((a, d, p[2]));
                }
                list.Add(h);
            }
            return list;
        }
        int HistCount => history == null ? 0 : Mathf.Min(history.Count, histMore ? 20 : 6);
        float HistoryH(float w)
        {
            if (history == null) return 40;
            float h = 34 + HistCount * HistRow + (history.Count > 6 ? 24 : 0) + (histMsg != null ? 22 : 0);
            var o = history.Take(HistCount).FirstOrDefault(x => x.sha == histOpen);
            if (o != null) h += Mathf.Min(o.files.Count, 12) * HistFile + 40;
            return h;
        }
        float History(float x, float y, float w)
        {
            var e = Event.current;
            Box(new Rect(x, y, w, 1), line, 0); y += 10;
            GUI.Label(new Rect(x, y, w, 18), "History", new GUIStyle(sSideSub) { fontSize = 11, fontStyle = FontStyle.Bold });
            GUI.Label(new Rect(x, y, w, 18), "newest on top", new GUIStyle(sSideSub) { fontSize = 11, alignment = TextAnchor.UpperRight, normal = { textColor = faint } });
            y += 24;
            if (history == null) { GUI.Label(new Rect(x, y, w, 18), "Reading the commits…", new GUIStyle(sSideSub) { fontSize = 11 }); return y + 20; }
            if (history.Count == 0) { GUI.Label(new Rect(x, y, w, 18), "No commits yet.", new GUIStyle(sSideSub) { fontSize = 11 }); return y + 20; }
            int n = HistCount; float lineX = x + 7;
            for (int i = 0; i < n; i++)
            {
                var h = history[i]; bool isOpen = histOpen == h.sha;
                var row = new Rect(x - 4, y, w + 8, HistRow - 2);
                bool hov = Over(row);
                if (hov || isOpen) Box(row, hover, 7);
                // the timeline: a line through the dots, the latest commit's dot in the accent colour
                if (i < n - 1 || isOpen) Box(new Rect(lineX, y + 14, 1.5f, HistRow + (isOpen ? Mathf.Min(h.files.Count, 12) * HistFile + 40 : 0) - 10), new Color(muted.r, muted.g, muted.b, 0.45f), 0);
                if (i > 0) Box(new Rect(lineX, y - 2, 1.5f, 10), new Color(muted.r, muted.g, muted.b, 0.45f), 0);
                Box(new Rect(lineX - 4, y + 9, 9.5f, 9.5f), i == 0 ? accent : muted, 4.75f);
                float tx = x + 22, tw = w - 22;
                GUI.Label(new Rect(tx, y + 3, tw, 18), new GUIContent(Fit(h.subject, sText, tw), h.subject), new GUIStyle(sText) { wordWrap = false });
                var sub = new GUIStyle(sSideSub) { fontSize = 11 };
                var meta = h.when + " · " + h.sha; float mw = sub.CalcSize(new GUIContent(meta)).x;
                GUI.Label(new Rect(tx, y + 20, mw, 16), meta, sub);
                var ps = new GUIStyle(sub) { normal = { textColor = green } }; float px = tx + mw + 6;
                if (h.plus > 0) { var t = "+" + h.plus; float pw = ps.CalcSize(new GUIContent(t)).x; GUI.Label(new Rect(px, y + 20, pw, 16), t, ps); px += pw + 4; }
                if (h.minus > 0) { ps.normal.textColor = bad; var t = "−" + h.minus; GUI.Label(new Rect(px, y + 20, 60, 16), t, ps); }
                EditorGUIUtility.AddCursorRect(row, MouseCursor.Link);
                if (e.type == EventType.MouseDown && e.button == 0 && hov) { histOpen = isOpen ? null : h.sha; e.Use(); Repaint(); }
                y += HistRow;
                if (isOpen)
                {
                    var fs = new GUIStyle(sSideTitle) { fontSize = 11 }; var ds = new GUIStyle(sub);
                    foreach (var f in h.files.Take(12))
                    {
                        var name = FlexSystem.FileName(f.path); var nums = (f.a > 0 ? "+" + f.a + " " : "") + (f.d > 0 ? "−" + f.d : "");
                        float nw2 = ds.CalcSize(new GUIContent(nums)).x + 4;
                        GUI.Label(new Rect(tx, y, tw - nw2, HistFile), new GUIContent(Fit(name, fs, tw - nw2), f.path), fs);
                        GUI.Label(new Rect(x + w - nw2, y, nw2, HistFile), nums, new GUIStyle(ds) { alignment = TextAnchor.UpperRight });
                        y += HistFile;
                    }
                    if (h.files.Count > 12) { GUI.Label(new Rect(tx, y - 2, tw, 14), $"+{h.files.Count - 12} more", ds); }
                    y += 6;
                    var undo = new Rect(tx, y, PillWidth("Undo this commit", 24), 26);
                    if (Pill(undo, undoing != null ? "Undoing…" : "Undo this commit", false, "A new commit takes this one's changes back (git revert). Commits after it stay.", undoing == null && !FlexGit.Busy)
                        && EditorUtility.DisplayDialog("Undo this commit?", $"“{h.subject}”\n\nA new commit takes its changes back. Commits made after it stay, and nothing is pushed.", "Undo it", "Cancel"))
                    {
                        var root = Path.GetFullPath("."); var sha = h.sha;
                        AssetDatabase.SaveAssets(); UnityEditor.SceneManagement.EditorSceneManager.SaveOpenScenes();
                        undoing = Task.Run(() => { var r = Autosave.Git(root, null, "revert --no-edit " + sha); return r.code == 0 ? "Undone: a new commit took “" + h.subject + "” back." : "Couldn't undo it: " + (r.err.Trim().Split('\n').FirstOrDefault() ?? "git failed"); });
                    }
                    var copy = new Rect(undo.xMax + 6, y, PillWidth("Copy id", 24), 26);
                    if (Pill(copy, "Copy id", false, "Copy the commit's id (" + h.sha + ")")) EditorGUIUtility.systemCopyBuffer = h.sha;
                    y += 34;
                }
            }
            if (history.Count > 6)
            {
                var more = new Rect(x + 18, y, 160, 20);
                bool mh = Over(more);
                GUI.Label(more, histMore ? "Show fewer" : $"Show {Mathf.Min(history.Count, 20) - 6} more", new GUIStyle(sSideSub) { fontSize = 11, normal = { textColor = mh ? text : muted } });
                EditorGUIUtility.AddCursorRect(more, MouseCursor.Link);
                if (e.type == EventType.MouseDown && mh) { histMore = !histMore; e.Use(); Repaint(); }
                y += 24;
            }
            if (histMsg != null) { GUI.Label(new Rect(x, y, w, 18), new GUIContent(Fit(histMsg, sSideSub, w), histMsg), new GUIStyle(sSideSub) { fontSize = 11 }); y += 22; }
            return y;
        }

        /// What to commit now, from (x, y), w wide; the list scrolls only past maxH. Returns the bottom.
        float Changes(float x, float y, float w, float maxH)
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
