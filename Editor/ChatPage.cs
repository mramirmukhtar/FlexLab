using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// FlexLab AI in a window of its own, outside Unity: a page served by FlexLab's tools front (McpRelay~ --front, a process that
    /// lives through script reloads), so the chat stays usable while Unity compiles. Unity stays the only one that runs the chats:
    /// it writes what the page shows into Library/FlexLabLive/ui (state.json; chats/<id>.json, the chat as blocks) and does what
    /// the page asks (outbox/, one file per ask: send, stop, a new chat, a permission answer…). A send made during a reload waits
    /// there and goes when Unity is back; what it did, or why not, goes back in state.json ("did"). Chats and state are written
    /// only while a page is open (watch.json, touched by every page request, says so); asks are done whether or not one is.
    [InitializeOnLoad]
    public static class ChatPage
    {
        static string Dir => Path.Combine("Library", "FlexLabLive", "ui");
        static string ChatsDir => Path.Combine(Dir, "chats");
        static string OutboxDir => Path.Combine(Dir, "outbox");
        static double nextTick, sigsDirtyAt = -1;
        static readonly Dictionary<string, long> written = new();   // chat id → signature of what is on disk (sigs.json: also over reloads)
        static string lastState, watched; static bool pageOpen, wasSeen;
        static long seqOpen, seqBack, seqAdd, ver; static string openChat; static string backText; static List<string> backFiles, addFiles;
        // several page windows on one project: what Unity hands back (a chat to show, text to edit, things to attach, a file to
        // preview) goes to the window that asked for it — its id comes with each ask
        static string asker, byOpen, byBack, byAdd, byPrev, byOutside;
        static long seqOutside; static List<LiveAgent.Outside> outside;   // conversations of the Claude app or a terminal, listed when the page's menu asks
        static bool fromPage;   // a chat opened while doing what the page asked: the page shows it
        static readonly List<(string id, string err, long at)> done = new();   // asks done lately, and why one wasn't (done.json)
        static JObject confirm; static double confirmAt;   // a Rewind question for the page (never a dialog in Unity): for the window that asked, for a few minutes
        // a Rewind asked in the Play FlexLab AI started: asked once Play is left (kept over the script reload that may follow)
        const string UndoAfterPlayKey = "FlexLab.ChatPage.UndoAfterPlay";
        static (string chat, long ticks, string by) undoAfterPlay
        {
            get { var p = SessionState.GetString(UndoAfterPlayKey, "").Split('|'); return p.Length == 3 && long.TryParse(p[1], out var t) ? (p[0], t, p[2]) : default; }
            set { if (value.chat == null) SessionState.EraseString(UndoAfterPlayKey); else SessionState.SetString(UndoAfterPlayKey, value.chat + "|" + value.ticks + "|" + value.by); }
        }
        static void Confirm(JObject c) { c["by"] = asker ?? ""; confirm = c; confirmAt = EditorApplication.timeSinceStartup; }
        /// The page's mic is on: what dictation hears goes to the page's input, not into a chat window's.
        internal static bool Dictating { get; private set; }
        static bool dictStarting, dictDrop; static long seqDict; static string dictFin;
        static long seqPrev; static JObject prevFile;   // a file link clicked in the page: what its side panel shows (the chat window's preview pane)
        static (Transform t, string name)[] mentionAll; static double mentionAllAt;
        static JObject mention;   // what "@…" typed in the page matches: scene objects, then the chosen one's components (asked as it is typed)

        static ChatPage()
        {
            if (Application.isBatchMode) return;   // a build or a test run does no one's asks
            EditorApplication.update += Tick;
            SweepTmp();
            LiveAgent.Opened += c => { if (fromPage && c != null) { openChat = c.id; seqOpen = DateTime.UtcNow.Ticks; byOpen = asker; } };
            LiveAgent.Changed += Dirty; Selection.selectionChanged += () => selAt = -10;
            FlexDictation.Changed += OnDictation;
            Load();
            // a page already used here: its files and Unity's fonts may have moved (a package update, a Unity upgrade)
            EditorApplication.delayCall += () => { try { if (File.Exists(Path.Combine(Dir, "ui.json"))) Config(); } catch { } };
            // a message sent from the page that a script reload caught between showing it and handing it to the agent: it goes now,
            // whichever chat it is in and whether or not a page is open
            EditorApplication.delayCall += () =>
            {
                try
                {
                    foreach (var c in LiveAgent.ChatsFor(null).Concat(LiveAgent.Archived).Concat(LiveAgent.OtherBranches))
                        for (int i = c.lines.Count - 1, n = 0; i >= 0 && n < 10; i--, n++)
                            if (c.lines[i].send == "sending" && c.lines[i].ask != null) LiveAgent.StillSending(c, c.lines[i]);
                }
                catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI window: " + e.Message); }
            };
        }

        /// The page shows this chat now (another window mustn't drop it as an empty chat no one shows).
        /// The page is the window in front: the person is at FlexLab AI, as when Unity is the app in use (no "done" notice, no beep).
        internal static bool InFront => pageOpen && wasSeen;
        internal static bool Shows(string id) => pageOpen && id != null && (id == watched || shownIds.Contains(id));
        // the chats the page's windows show now (the front names them in watch.json): the one in front is `watched`; each stays a
        // chat of its window — listed, written, and made again by its id after a script reload if it was still empty
        static readonly HashSet<string> shownIds = new();
        static readonly System.Text.RegularExpressions.Regex IdRx = new("^[A-Za-z0-9_-]{1,64}$");
        static LiveAgent.Chat Mine(string id) => id != null && IdRx.IsMatch(id) ? LiveAgent.Get(id) : null;

        /// The chat in a browser window is being tried out: off until EditorPrefs "FlexLab.Live.BrowserChat" is true on this computer.
        public static bool Enabled => EditorPrefs.GetBool("FlexLab.Live.BrowserChat", false);
        [MenuItem("FlexLab/FlexLab AI Window", true)] static bool OpenValid() => Enabled;
        [MenuItem("FlexLab/FlexLab AI Window", priority = 21)]
        public static void Open()
        {
            AgentMcp.ConfigEntry();   // the tools server and its front
            int port = McpRelay.RunningPort;
            if (port == 0) { EditorUtility.DisplayDialog("FlexLab AI Window", "FlexLab's tools front isn't running here, so the window has nothing to open (see the Console).", "OK"); return; }
            var url = $"http://127.0.0.1:{port}/ui/{Config()}/";
            var at = Beside();
            BranchGraph.ShowApp(url + $"?at={at.x:0},{at.y:0},{at.width:0},{at.height:0}", "chat-browser", (int)at.width, (int)at.height);
        }

        // the window opens flush to the right of Unity's main window, as tall as it: Unity gives up that width once (opened again,
        // Unity isn't narrowed a second time and the window goes where it was). The page moves itself there (chat.js, "?at=").
        const string BesideKey = "FlexLab.ChatPage.Beside";
        static string Key(Rect r) => $"{r.x:0},{r.y:0},{r.width:0},{r.height:0}";
        static Rect Beside()
        {
            var m = EditorGUIUtility.GetMainWindowPosition();
            var was = SessionState.GetString(BesideKey, "").Split('|');   // Unity as it was narrowed | the width it gave up
            if (was.Length == 2 && was[0] == Key(m) && float.TryParse(was[1], out var gave)) return new Rect(m.xMax, m.y, gave, m.height);
            var w = Mathf.Clamp(Mathf.Round(m.width * 0.3f), 420, 640);
            if (m.width - w < 900) return new Rect(m.xMax - w, m.y, w, m.height);   // too narrow to give up: over its right edge
            EditorGUIUtility.SetMainWindowPosition(new Rect(m.x, m.y, m.width - w, m.height));
            var now = EditorGUIUtility.GetMainWindowPosition();
            if (now.width > m.width - w + 20) return new Rect(m.xMax - w, m.y, w, m.height);   // full screen: Unity kept its size
            SessionState.SetString(BesideKey, Key(now) + "|" + w);
            return new Rect(now.xMax, now.y, w, now.height);
        }

        // the page's own files as they are now (their sizes and times): a page that runs older ones loads itself again
        static string build;
        static string Build()
        {
            if (build != null) return build;
            long h = 17;
            try { foreach (var f in new DirectoryInfo(Path.Combine(Hot.HotReload.PackageDir(), "Editor", "ChatPage~")).GetFiles().OrderBy(f => f.Name, StringComparer.Ordinal)) unchecked { h = h * 31 + f.Length; h = h * 31 + f.LastWriteTimeUtc.Ticks; } } catch { }
            return build = FlexUpdate.Version + "-" + ((ulong)h).ToString("x");
        }
        // how a chat's file is made: a FlexLab that makes it another way writes every chat again (the page mustn't read old shapes)
        static long format;
        static long Format() => format != 0 ? format : format = (Build() + "/1").GetHashCode() | 1L;

        /// ui.json: the page's token (kept, so an open page goes on after Unity restarts), where its files and Unity's fonts are.
        static string Config()
        {
            var f = Path.Combine(Dir, "ui.json");
            string token = null;
            try { if (File.Exists(f)) token = (string)JObject.Parse(File.ReadAllText(f))["token"]; } catch { }
            if (string.IsNullOrEmpty(token)) token = Guid.NewGuid().ToString("N");
            var cfg = new JObject
            {
                ["token"] = token,
                ["page"] = Path.Combine(Hot.HotReload.PackageDir(), "Editor", "ChatPage~"),
                ["fonts"] = Path.Combine(EditorApplication.applicationContentsPath, "Resources", "Fonts"),
                // where the front may read a text file from for the page's side panel, besides the project's folder: Claude Code's plans
                ["roots"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "plans"),
            };
            Directory.CreateDirectory(Dir);
            var json = cfg.ToString(Formatting.None);
            if (!File.Exists(f) || File.ReadAllText(f) != json) Put(f, json);
            return token;
        }

        static void Load()
        {
            try
            {
                var s = Path.Combine(Dir, "sigs.json");
                if (File.Exists(s)) foreach (var p in JObject.Parse(File.ReadAllText(s)).Properties()) written[p.Name] = (long)p.Value;
            }
            catch { }
            try
            {
                var d = Path.Combine(Dir, "done.json");
                if (File.Exists(d)) foreach (var x in JArray.Parse(File.ReadAllText(d))) done.Add(((string)x["id"], (string)x["err"], (long)x["at"]));
            }
            catch { }
        }

        // ── each quarter second ──
        static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < nextTick) return;
            nextTick = now + 0.25;
            if (Commit.On) try { Commit.Poll(); } catch { }
            try { Outbox(); }   // what the page asked goes even if it was closed since (too old: dropped there)
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI window: " + e.Message); }
            if (sigsDirtyAt >= 0 && now - sigsDirtyAt > 2) { sigsDirtyAt = -1; try { Put(Path.Combine(Dir, "sigs.json"), JObject.FromObject(written).ToString(Formatting.None)); } catch { } }
            var wf = Path.Combine(Dir, "watch.json");
            DateTime at;
            try { at = File.Exists(wf) ? File.GetLastWriteTimeUtc(wf) : DateTime.MinValue; } catch { return; }
            bool was = pageOpen;
            pageOpen = (DateTime.UtcNow - at).TotalSeconds <= 30;
            if (pageOpen && !was) FlexUpdate.CheckSoon();   // a FlexLab window opened: is there a newer FlexLab
            if (confirm != null && (!pageOpen || now - confirmAt > 180)) confirm = null;   // a question nobody answered: not asked of the next page
            if (!pageOpen) { lastState = lastLive = null; mention = null; mentionAll = null; if (Commit.On) Commit.Close(); return; }
            try
            {
                // (a read that fails — the front is writing it this moment — leaves what was read last)
                string chat = watched; bool seen = wasSeen;
                try
                {
                    var w = JObject.Parse(File.ReadAllText(wf)); chat = (string)w["chat"]; seen = (bool?)w["seen"] ?? false;
                    shownIds.Clear();
                    foreach (var x in w["shown"] as JArray ?? new JArray()) if ((string)x is { Length: > 0 } id) shownIds.Add(id);
                    if (!string.IsNullOrEmpty(chat)) shownIds.Add(chat);
                }
                catch { }
                Upkeep(chat, seen);
                // every chat is looked at once a second (or when something changed); each tick only the ones on screen or at work
                bool wide = slowDirty || now - slowAt > 1 || lastState == null;
                if (wide) listed = Listed().ToList();
                WriteChats(wide);
                WriteState();
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI window: " + e.Message); nextTick = now + 2; }
        }

        // dictation started from the page (FlexDictation, as the chat window's mic uses it): the words go into the state as they
        // come; the finished text once, unless the message was sent meanwhile (then what it still heard is dropped)
        static void OnDictation()
        {
            if (!Dictating || dictStarting) return;
            var fin = FlexDictation.TakeFinished();
            if (fin != null || !FlexDictation.Active)
            {
                if (!dictDrop) { dictFin = fin ?? ""; seqDict = DateTime.UtcNow.Ticks; }
                Dictating = false; dictDrop = false;
            }
            nextTick = 0;   // the page gets it at once
        }

        // what a chat window does for the chat it shows, by drawing it: the page can't, so here
        static void Upkeep(string chat, bool seen)
        {
            foreach (var id in shownIds) Mine(id);   // a new empty chat isn't on disk: after a reload it is that chat again, as a chat window's is
            var wc = Mine(chat);
            bool switched = !string.IsNullOrEmpty(chat) && chat != watched;
            if (switched) watched = chat;
            bool cameBack = seen && !wasSeen; wasSeen = seen;
            if (wc != null)
            {
                if (switched || cameBack) { LiveAgent.SetCurrent(wc); LiveAgent.TakeBack(wc); }   // what was said in the Claude app since comes in
                if (seen) LiveAgentWindow.MarkSeen(wc);   // in front and shown: its question or permission card counts as seen
                for (int i = wc.lines.Count - 1, n = 0; i >= 0 && n < 30; i--, n++)
                    if (wc.lines[i].send == "sending") LiveAgent.StillSending(wc, wc.lines[i]);   // a reload came between: it goes now
            }
            LiveAgent.RefreshInfo();   // limits and models (at most every 5 minutes)
            if (undoAfterPlay.chat != null && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && !EditorApplication.isUpdating)
            {
                var (id, ticks, by) = undoAfterPlay; undoAfterPlay = default;
                var c = LiveAgent.ById(id); int k = c?.lines.FindIndex(x => x.ticks == ticks && x.kind == LiveAgent.Kind.Me) ?? -1;
                if (k >= 0) { asker = by; try { Ask(c, k); } finally { asker = null; } }
            }
        }

        // ── what the page asked: outbox/<when>-<n>.json, done in order ──
        static void Outbox()
        {
            var dir = OutboxDir;
            if (!Directory.Exists(dir)) return;
            var files = Directory.GetFiles(dir, "*.json");
            if (files.Length == 0) return;
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var f in files)
            {
                JObject a;
                try { a = JObject.Parse(File.ReadAllText(f)); }
                catch (IOException) { return; }   // held for a moment (Windows): next time, still in order
                catch { TryDelete(f); continue; }
                try { File.Delete(f); } catch { return; }   // taken first: one that throws below isn't done again and again
                var id = (string)a["id"];
                if (id != null && done.Any(d => d.id == id)) continue;   // the page sent it again (its answer got lost)
                string err;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long age = nowMs - Math.Min((long?)a["at"] ?? nowMs, (long?)a["came"] ?? nowMs);   // from when it was asked (it may have waited in the page)
                var what = (string)a["a"];
                // what is still meant after a long script reload: a message, Stop (the agent goes on working through a reload), a
                // setting, an answer to a card; the rest (a click on something that may have changed) only for a few seconds.
                // Nothing over 10 minutes: an ask left from before Unity was closed isn't done the next day
                bool keeps = what is "send" or "resend" or "stop" or "external" or "rename" or "model" or "effort" or "access" or "permit" or "undoAnswer";
                if (age > 10 * 60 * 1000) err = what is "send" or "resend" or "external" ? "Not sent: it waited over 10 minutes for Unity. Edit it, or send it again." : "Skipped: it waited over 10 minutes for Unity.";
                else if (!keeps && age > 15 * 1000) err = "Skipped: it waited " + age / 1000 + " s for Unity, too long to still be meant.";
                else
                {
                    try { fromPage = true; asker = (string)a["page"]; err = Do(a); }
                    catch (Exception e) { err = "Couldn't do that: " + e.Message; }
                    finally { fromPage = false; asker = null; }
                }
                slowDirty = true;
                if (id != null) Did(id, err);
                else if (err != null) FlexLog.LogWarning("[live] FlexLab AI window: " + err);
            }
        }
        static void TryDelete(string f) { try { File.Delete(f); } catch { } }

        static void Did(string id, string err)
        {
            done.Add((id, err, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            if (done.Count > 60) done.RemoveRange(0, done.Count - 60);
            try { Put(Path.Combine(Dir, "done.json"), new JArray(done.Select(d => new JObject { ["id"] = d.id, ["err"] = d.err, ["at"] = d.at })).ToString(Formatting.None)); } catch { }
        }

        static void Back(string text, List<string> files) { backText = text ?? ""; backFiles = files ?? new List<string>(); seqBack = DateTime.UtcNow.Ticks; byBack = asker; }
        static void BackUnsent() { if (LiveAgent.Unsent == null) return; Back(LiveAgent.Unsent, LiveAgent.UnsentFiles); LiveAgent.Unsent = null; LiveAgent.UnsentFiles = null; }

        // the line an ask points at: by its index, checked against its time (the chat may have changed since the page drew it)
        static int At(LiveAgent.Chat chat, JObject a)
        {
            if (chat == null) return -1;
            int i = (int?)a["i"] ?? -1; long ms = (long?)a["ms"] ?? -1;
            if (i >= 0 && i < chat.lines.Count && (ms < 0 || Ms(chat.lines[i].ticks) == ms)) return i;
            return ms < 0 ? -1 : chat.lines.FindIndex(l => Ms(l.ticks) == ms);
        }

        // the Rewind question goes to the page; the answer comes back as "undoAnswer"
        static void Ask(LiveAgent.Chat chat, int me)
        {
            var (title, msg, buttons) = LiveAgent.UndoQuestion(chat, me);
            Confirm(new JObject { ["chat"] = chat.id, ["ms"] = Ms(chat.lines[me].ticks), ["i"] = me, ["title"] = title, ["msg"] = msg, ["buttons"] = new JArray(buttons) });
        }

        /// Does one ask of the page. null: done; else why not, for the page to show.
        static string Do(JObject a)
        {
            var what = (string)a["a"];
            // a new empty chat isn't on disk: after a reload it is made again by its id (as a chat window's is)
            var chat = what is "send" ? Mine((string)a["chat"]) : LiveAgent.ById((string)a["chat"]);
            int i = At(chat, a);
            LiveAgent.Line line = i >= 0 ? chat.lines[i] : null;
            const string moved = "That message isn't where it was any more: try again.";
            switch (what)
            {
                case "send":
                {
                    if (chat == null) return "Not sent: that chat was deleted.";
                    if (!LiveAgent.OnBranch(chat) && !LiveAgent.BusyIn(chat)) return "Not sent: this chat belongs to the git branch " + chat.branch + ".";
                    var files = a["files"]?.ToObject<List<string>>() ?? new List<string>();
                    var text = ((string)a["text"] ?? "").Trim();
                    // pins and sketches made in the Scene go with a message typed in the page's input, as with one from a chat window
                    bool marks = ((bool?)a["pins"] ?? false) && ScenePins.Marks.Count > 0;
                    if (marks) files.AddRange(ScenePins.Marks.Select(ScenePins.Ref));
                    if (text.Length == 0 && files.Count == 0) return null;
                    if (LiveAgent.Problem != null) return "Not sent: " + LiveAgent.Problem;
                    var ask = (string)a["id"];
                    if (ask != null && chat.lines.Any(l => l.ask == ask)) return null;   // it is in the chat already (sent again: its answer got lost)
                    LiveAgent.Ask(chat, text, files, ask);
                    if (marks) ScenePins.Clear();   // the marks went with this message (its tiles); the next pin goes on from their numbers
                    return null;
                }
                case "stop": if (chat != null) LiveAgent.Stop(chat); return null;
                case "new": { var c = Mine((string)a["id"]) ?? LiveAgent.NewChat(chat); openChat = c.id; seqOpen = DateTime.UtcNow.Ticks; byOpen = asker; return null; }   // (the page makes a new chat itself, by its id: it is here once the page shows it or sends in it)
                case "permit": AgentPermission.Answer((string)a["id"], (AgentPermission.Choice)(int)a["choice"]); return null;
                case "model": LiveAgent.Model = (string)a["v"]; LiveAgent.RefreshInfo(false); return null;
                case "effort": LiveAgent.Effort = (string)a["v"]; return null;
                case "access": LiveAgent.Access = (string)a["v"]; return null;
                case "limits": LiveAgent.RefreshInfo(true); return null;
                case "pins":
                {   // the + menu's Pins and Sketch: the mode in the Scene view, on or off
                    var m = (string)a["mode"] == "sketch" ? ScenePins.Mode.Sketch : ScenePins.Mode.Pin;
                    ScenePins.Begin(ScenePins.Now == m ? ScenePins.Mode.None : m);
                    return null;
                }
                case "pinRemove": { int n = (int?)a["n"] ?? -1; var m = ScenePins.Marks.FirstOrDefault(x => x.n == n); if (m != null) ScenePins.Remove(m); return null; }
                case "pinRename": { int n = (int?)a["n"] ?? -1; var m = ScenePins.Marks.FirstOrDefault(x => x.n == n); if (m != null) ScenePins.Rename(m, (string)a["name"]); return null; }   // a double click on its tile
                case "copyPath": { var f = (string)a["path"]; if (!string.IsNullOrEmpty(f)) EditorGUIUtility.systemCopyBuffer = ChatText.ResolveFile(f) ?? f; return null; }   // the text's right-click menu, on a file link
                case "pinShow":
                {
                    int n = (int?)a["n"] ?? -1; var m = ScenePins.Marks.FirstOrDefault(x => x.n == n); var sv = SceneView.lastActiveSceneView;
                    if (m != null && m.pts.Count > 0 && sv) { sv.LookAt(m.pts[0]); sv.Focus(); }
                    return null;
                }
                case "record":
                {   // the person's play, for the agent to replay: starts in Play; stopped, its file is attached
                    if (global::Hot.Recording())
                    {
                        var f = global::Hot.StopRecording();
                        if (File.Exists(f)) { addFiles = new List<string> { Path.GetFullPath(f) }; seqAdd = DateTime.UtcNow.Ticks; byAdd = asker; }
                        return null;
                    }
                    if (!EditorApplication.isPlaying) return "Record my input works in Play: start the game first.";
                    global::Hot.RecordInput();
                    return null;
                }
                case "dictate":
                {   // the mic: on, or off ("drop": the message went meanwhile, what is still heard isn't wanted)
                    if ((bool?)a["on"] ?? !FlexDictation.Active)
                    {
                        if (FlexDictation.Active) return null;
                        dictDrop = false; dictStarting = true;
                        try { FlexDictation.Start(); } finally { dictStarting = false; }
                        Dictating = FlexDictation.Active;
                    }
                    else { if (Dictating && ((bool?)a["drop"] ?? false)) dictDrop = true; FlexDictation.Stop(); }
                    return null;
                }
                case "suggestDrop": if (chat != null) AgentSuggest.Drop(chat.id); return null;   // taken with Tab, hidden with Esc, or typed over
                case "dictLang": { var v = (string)a["v"]; if (FlexDictation.Languages.Any(l => l.code == v)) FlexDictation.Language = v; return null; }
                case "dictClear": FlexDictation.ClearStatus(); return null;
                case "lookAgain": LiveAgent.LookAgain(); return null;
                case "useClaude": { var f = (string)a["path"]; if (!string.IsNullOrEmpty(f)) ClaudeFind.Use(f); return null; }   // picked in the page's own Open dialog
                case "fixError": { var e = (string)a["err"]; if (!string.IsNullOrEmpty(e) && e == LiveAgent.LastError) LiveAgent.FixError(e, LiveAgent.LastErrorStack, chat); return null; }
                case "resend": if (line == null) return moved; LiveAgent.Resend(chat, line); return null;
                case "editFailed": if (line == null) return moved; LiveAgent.EditFailed(chat, line); BackUnsent(); return null;
                case "edit":
                {
                    if (line == null || line.kind != LiveAgent.Kind.Me) return moved;
                    var err = LiveAgent.Rewind(chat, i, false);
                    if (err != null) return Cap(err);
                    BackUnsent(); return null;
                }
                case "undo":
                {
                    if (line == null || line.kind != LiveAgent.Kind.Me) return moved;
                    if (LiveAgent.BusyIn(chat)) return "Can't rewind while the agent is working in this chat.";
                    if (EditorApplication.isPlayingOrWillChangePlaymode)
                    {
                        if (!SessionState.GetBool(AgentPlay.AgentPlayKey, false)) return "Leave Play first, then Rewind (scenes and scripts go back outside Play).";
                        LiveAgent.Add(chat, LiveAgent.Kind.Step, "leaving the Play FlexLab AI started, then rewinding");
                        EditorApplication.ExitPlaymode();
                        undoAfterPlay = (chat.id, line.ticks, asker ?? "");
                        return null;
                    }
                    Ask(chat, i); return null;
                }
                case "undoAnswer":
                {
                    confirm = null;
                    int answer = (int?)a["answer"] ?? 1;
                    if (answer == 1) return null;
                    if (line == null || line.kind != LiveAgent.Kind.Me) return moved;
                    string err;
                    LiveAgent.UndoAnswer = answer;
                    try { err = LiveAgent.UndoRequest(chat, i); } finally { LiveAgent.UndoAnswer = null; }
                    if (err != null) return Cap(err);
                    BackUnsent(); return null;
                }
                case "fork": { if (line == null) return moved; var err = LiveAgent.ForkAt(chat, i); return err != null ? Cap(err) : null; }
                case "forkChat": if (chat != null && !chat.Empty) LiveAgent.Fork(chat); return null;
                case "rename": if (chat != null) LiveAgent.Rename(chat, (string)a["title"]); return null;
                case "archive": if (chat == null) return null; if (LiveAgent.BusyIn(chat)) return "Not while the agent works in it."; LiveAgent.Archive(chat, (bool?)a["on"] ?? !chat.archived); return null;
                case "delete": if (chat == null) return null; if (LiveAgent.BusyIn(chat)) return "Not while the agent works in it."; LiveAgent.Delete(chat); return null;
                case "compact": if (chat != null) LiveAgent.Compact(chat); return null;
                case "openFile":
                {   // a file:line link in the chat, found as the chat window finds it (a bare name too): text and pictures show in
                    // the page's side panel, as in the chat window's; the rest, and the panel's Open ("editor"), in the code editor
                    var p = ChatText.ResolveFile((string)a["path"]); int ln = (int?)a["line"] ?? 0;
                    if (p == null) return "Couldn't find " + (string)a["path"] + " in the project.";
                    var kind = (bool?)a["editor"] ?? false ? null : LiveAgentWindow.PreviewKind(p);
                    if (kind == "img" && !pictures.Contains(Path.GetExtension(p).ToLowerInvariant())) kind = null;   // (a .tga: no browser shows it)
                    if (kind != null)
                    {
                        if (kind == "img") Allow(p);
                        prevFile = new JObject { ["p"] = Path.GetFullPath(p), ["name"] = Path.GetFileName(p), ["dir"] = (Path.GetDirectoryName(p) ?? "").Replace('\\', '/'), ["line"] = ln, ["kind"] = kind };
                        seqPrev = DateTime.UtcNow.Ticks; byPrev = asker;
                        return null;
                    }
                    var asset = p.StartsWith("Assets/") || p.StartsWith("Packages/") ? AssetDatabase.LoadMainAssetAtPath(p) : null;
                    if (asset != null) AssetDatabase.OpenAsset(asset, ln > 0 ? ln : -1);
                    else UnityEditorInternal.InternalEditorUtility.OpenFileAtLineExternal(Path.GetFullPath(p), ln > 0 ? ln : -1);
                    return null;
                }
                // the window menu's items (the page's ⋮)
                case "mcpWindow": AgentSendWindow.Open(); return null;
                case "outside": outside = LiveAgent.OutsideConversations(); seqOutside = DateTime.UtcNow.Ticks; byOutside = asker; return null;   // listed when asked (it reads Claude Code's records)
                case "openOutside":
                {   // a conversation started in the Claude app or a terminal, opened here as a chat
                    var o = outside?.FirstOrDefault(x => x.session == (string)a["session"]);
                    if (o == null) return "That list is old: open the menu again.";
                    var c = LiveAgent.OpenOutside(o); openChat = c.id; seqOpen = DateTime.UtcNow.Ticks; byOpen = asker;
                    return null;
                }
                case "rewindOutside":
                {   // what Claude Code / Desktop / Cursor / Codex changed through FlexLab's tools in its last turn: asked on the page, then taken back
                    var (title, msg) = AgentTurns.RewindQuestion();
                    if (title == null) return msg;
                    Confirm(new JObject { ["a"] = "rewindOutsideAnswer", ["chat"] = "", ["ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["i"] = -1, ["turn"] = AgentTurns.Last.ToString(), ["title"] = title, ["msg"] = msg, ["buttons"] = new JArray("Rewind", "Cancel") });
                    return null;
                }
                case "rewindOutsideAnswer":
                {
                    confirm = null;
                    if (((int?)a["answer"] ?? 1) != 0) return null;
                    return long.TryParse((string)a["turn"], out var turn) ? AgentTurns.RewindNow(turn) : "The outside agent went on meanwhile: ask again.";
                }
                case "external":
                {   // the + menu: the message and its attachments for the person's own agent outside Unity — on the clipboard, to paste
                    // in its chat ("now"), or into the FlexLab MCP window, where it is sent from
                    var files = a["files"]?.ToObject<List<string>>() ?? new List<string>();
                    var text = ((string)a["text"] ?? "").Trim();
                    if (text.Length == 0 && files.Count == 0) return null;
                    if ((bool?)a["now"] ?? false) AgentInbox.Copy(text, files); else AgentSendWindow.Open(text, files);
                    return null;
                }
                case "update": if (FlexUpdate.Available != null && !FlexUpdate.Updating) FlexUpdate.Update(); return null;   // the bar at the top
                case "replay":
                {   // the header's Replay / Last replay: in Play the game pauses and its last 20 s open in Unity's Replay window; after Play the last clip
                    bool live = EditorApplication.isPlaying || FlightRecorder.Fresh;
                    ReplayWindow.ForMcp = false;
                    if (live) FlightRecorder.Catch(); else ReplayWindow.Open();
                    return null;
                }
                case "openClaude":
                {   // "Open in Claude": the conversation goes on in the Claude desktop app; FlexLab's tools and rules there need FlexLab connected
                    if (chat == null) return null;
                    if (!FlexConnect.Connected)
                    {
                        Confirm(new JObject
                        {
                            ["a"] = "openClaudeAnswer", ["chat"] = chat.id, ["ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["i"] = -1, ["title"] = "Open in Claude app",
                            ["msg"] = "The Claude app has FlexLab's tools (Unity, checks in the game) and rules in this project only when FlexLab is connected to Claude Code.",
                            ["buttons"] = new JArray("Connect and open", "Cancel", "Open without"),
                        });
                        return null;
                    }
                    return LiveAgent.OpenInClaudeApp(chat);
                }
                case "openClaudeAnswer":
                {
                    confirm = null;
                    int answer = (int?)a["answer"] ?? 1;
                    if (answer == 1 || chat == null) return null;
                    if (answer == 0) FlexConnect.Connect();
                    return LiveAgent.OpenInClaudeApp(chat);
                }
                case "commitOpen": Commit.Start(chat ?? LiveAgent.ById(watched) ?? LiveAgent.Current); return null;   // the chat of the window that asked
                case "commitClose": Commit.Close(); return null;
                case "commitTick": case "commitDo": case "commitUndo": return Commit.Do(a);
                case "sceneObj": return ChatText.ShowSceneObj((string)a["path"]) ? null : "No object " + (string)a["path"] + " in the open scene now.";   // a scene-object link: selected and shown in the Hierarchy
                case "reveal": { var p = (string)a["path"]; if (!string.IsNullOrEmpty(p)) LiveAgentWindow.Reveal(p); return null; }
                case "mention":
                {   // "@name" in the page's input: the scene objects it matches (as the chat window lists them), then assets of the
                    // project by name (the page can't take a drag from the Project window); "obj": the chosen object whole, or one
                    // of its components
                    if ((bool?)a["off"] ?? false) { mention = null; mentionAll = null; return null; }
                    var q = (string)a["q"] ?? ""; int oid = (int?)a["obj"] ?? 0;
                    var items = new JArray();
                    JObject Item(string label, string tip, string reference) => new JObject { ["label"] = label, ["tip"] = tip, ["file"] = Files(new List<string> { reference })[0] };
                    if (oid != 0)
                    {
                        if (EditorUtility.InstanceIDToObject(oid) is GameObject go && go.scene.IsValid())
                        {
                            var path = global::Hot.PathOf(go);
                            items.Add(Item("whole " + go.name, path, LiveAgent.ObjectRef(go)));
                            foreach (var c in go.GetComponents<Component>().Where(c => c)) items.Add(Item(c.GetType().Name, "on " + path, LiveAgent.ObjectRef(go, c)));
                        }
                    }
                    else
                    {
                        var ql = q.ToLowerInvariant();
                        // the scene's objects are listed once for a run of typing (each letter asks again), not at every letter
                        if (mentionAll == null || EditorApplication.timeSinceStartup - mentionAllAt > 3)
                        {
                            mentionAll = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(t => t.gameObject.scene.IsValid()).Select(t => (t, t.name.ToLowerInvariant())).ToArray();
                            mentionAllAt = EditorApplication.timeSinceStartup;
                        }
                        foreach (var g in mentionAll.Where(x => x.t && (ql.Length == 0 || x.name.Contains(ql))).Select(x => x.t)
                            .OrderBy(t => t.name.ToLowerInvariant().StartsWith(ql) ? 0 : 1).ThenBy(t => t.name.Length).Take(8).Select(t => t.gameObject))
                        {
                            var path = global::Hot.PathOf(g);
                            items.Add(new JObject { ["label"] = path.Split('/').Last(), ["tip"] = path, ["obj"] = g.GetInstanceID() });
                        }
                        if (ql.Length >= 2 && items.Count < 8)
                            foreach (var f in AssetDatabase.FindAssets(q, new[] { "Assets" }).Take(300).Select(AssetDatabase.GUIDToAssetPath)
                                .Where(f => !string.IsNullOrEmpty(f) && Path.GetFileName(f).ToLowerInvariant().Contains(ql)).Distinct()
                                .OrderBy(f => Path.GetFileName(f).ToLowerInvariant().StartsWith(ql) ? 0 : 1).ThenBy(f => Path.GetFileName(f).Length).Take(8 - items.Count))
                                items.Add(Item(Path.GetFileName(f) + (AssetDatabase.IsValidFolder(f) ? "/" : ""), f, Path.GetFullPath(f)));   // a folder reads as one
                    }
                    mention = new JObject { ["q"] = q, ["obj"] = oid, ["items"] = items };
                    return null;
                }
                case "selection":
                {   // what is selected in Unity, as attachments (the page can't see Unity's selection, or take a drag from Unity)
                    int comp = (int?)a["comp"] ?? -1;
                    if (comp >= 0)
                    {   // one component of the selected object: what dragging its header from the Inspector gives the chat window
                        var gos = Selection.gameObjects.Where(g => g != null && g.scene.IsValid()).ToList();
                        var cs = gos.Count == 1 ? gos[0].GetComponents<Component>() : null;
                        if (cs == null || comp >= cs.Length || !cs[comp] || cs[comp].GetType().Name != (string)a["name"]) return "The selection in Unity changed: try again.";
                        addFiles = new List<string> { LiveAgent.ObjectRef(gos[0], cs[comp]) }; seqAdd = DateTime.UtcNow.Ticks; byAdd = asker;
                        return null;
                    }
                    var objs = Selection.gameObjects.Where(g => g != null && g.scene.IsValid()).Select(g => LiveAgent.ObjectRef(g)).ToList();
                    var assets = Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(x => !string.IsNullOrEmpty(x)).Select(Path.GetFullPath).ToList();
                    addFiles = objs.Concat(assets).ToList(); seqAdd = DateTime.UtcNow.Ticks; byAdd = asker;
                    return addFiles.Count == 0 ? "Nothing is selected in Unity." : null;
                }
            }
            return null;
        }
        static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        // ── the chats as the page draws them ──
        static IEnumerable<LiveAgent.Chat> Listed()
        {
            var cur = LiveAgent.ById(watched) ?? LiveAgent.Current;
            var all = Chats(cur).Concat(LiveAgent.OtherBranches).Concat(shownIds.Select(LiveAgent.ById).Where(c => c != null));
            if (cur != null && cur.archived) all = all.Append(cur);
            return all.Distinct();
        }

        // the page's list: a chat window's, and the still empty chats its other windows show
        static List<LiveAgent.Chat> Chats(LiveAgent.Chat cur)
        {
            var list = LiveAgent.ChatsFor(cur);
            var more = shownIds.Select(LiveAgent.ById).Where(c => c != null && c.Empty && !c.archived && !list.Contains(c)).ToList();
            return more.Count == 0 ? list : list.Concat(more).OrderByDescending(c => c.updated).ToList();
        }

        // the chat the page shows, and chats at work or waiting, at once; the rest a few each tick (hundreds of chats on opening
        // or after a reload would hold Unity's main thread)
        // the page's copies of chats that are no more (deleted; an empty one that was left): removed, once after each script
        // reload and whenever a chat is deleted
        static int prunedAt = -1;
        static void Prune()
        {
            int n = LiveAgent.DeletedLately.Count;
            if (n == prunedAt) return;
            prunedAt = n;
            foreach (var f in Directory.GetFiles(ChatsDir, "*.json"))
            {
                var name = Path.GetFileName(f); var id = name.Substring(0, name.IndexOf('.'));
                if (LiveAgent.ById(id) != null) continue;
                TryDelete(f);
                if (written.Remove(id) && sigsDirtyAt < 0) sigsDirtyAt = EditorApplication.timeSinceStartup;
            }
            foreach (var id in written.Keys.Where(id => LiveAgent.ById(id) == null).ToList()) written.Remove(id);
        }

        static void WriteChats(bool wide)
        {
            Directory.CreateDirectory(ChatsDir);
            try { Prune(); } catch { }
            if (wide && keptOf.Count > 0) foreach (var id in keptOf.Keys.Where(k => !listed.Any(c => c.id == k)).ToList()) keptOf.Remove(id);   // a chat that is gone
            int slow = 0;
            foreach (var c in listed)
            {
                if (!wide && c.id != watched && !shownIds.Contains(c.id) && !LiveAgent.BusyIn(c)) continue;
                long sig;
                try { sig = Sig(c); } catch { continue; }
                if (written.TryGetValue(c.id, out var had) && had == sig) continue;
                bool now = c.id == watched || shownIds.Contains(c.id) || LiveAgent.BusyIn(c) || LiveAgentWindow.NeedsYou(c);
                if (!now && ++slow > 3) continue;
                try
                {
                    WriteChat(c);
                    written[c.id] = sig;
                    if (sigsDirtyAt < 0) sigsDirtyAt = EditorApplication.timeSinceStartup;
                }
                // the file was held (Windows: an antivirus, the front reading it): not written, so tried again next tick
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI window: chat " + c.id + ": " + e.Message); written[c.id] = sig; }   // one bad chat doesn't stop the rest
            }
        }

        static long Sig(LiveAgent.Chat c)
        {
            unchecked
            {
                long h = 17;
                void M(long v) => h = h * 31 + v;
                M(Format()); M(c.lines.Count); M(LiveAgent.BusyIn(c) ? 1 : 0); M(c.ctx); M(c.ctxMax); M((c.title ?? "").GetHashCode()); M(string.IsNullOrEmpty(c.session) ? 0 : 1);
                M(LiveAgent.OnBranch(c) ? 1 : 0); M(c.archived ? 1 : 0); M(LiveAgent.CompactWorth(c) ? 1 : 0);
                foreach (var l in c.lines)
                {
                    M((int)l.kind); M(l.ticks); M(l.text?.Length ?? 0); M(l.result?.Length ?? 0); M(l.detail?.Length ?? 0); M(l.files?.Count ?? 0);
                    M((l.send ?? "").GetHashCode()); M(l.queued ? 1 : 0); M(l.failed ? 1 : 0); M(l.proof?.Count ?? 0); M(l.took?.Count ?? 0);
                    if (l.kind == LiveAgent.Kind.Plan) M((l.text ?? "").GetHashCode());
                }
                return h;
            }
        }

        // a line's time as the page's clock counts it (ticks are local time)
        static long Ms(long ticks) => ticks <= 0 ? 0 : new DateTimeOffset(new DateTime(ticks, DateTimeKind.Local)).ToUnixTimeMilliseconds();

        // Pictures outside the project that a chat shows (an attachment from the Desktop, before it is sent and kept): the front
        // serves a picture only from the project's folder, or one named here (allow.txt) or handed out by the front itself
        static HashSet<string> allowed; static string projectRoot;
        static void Allow(string f)
        {
            try
            {
                projectRoot ??= Path.GetFullPath(".") + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(f);
                if (full.StartsWith(projectRoot, StringComparison.OrdinalIgnoreCase)) return;
                var file = Path.Combine(Dir, "allow.txt");
                if (allowed == null) { allowed = new HashSet<string>(); if (File.Exists(file)) foreach (var l in File.ReadAllLines(file)) allowed.Add(l); }
                if (!allowed.Add(full)) return;
                if (allowed.Count > 4000) { allowed = new HashSet<string>(allowed.Skip(2000)); File.WriteAllLines(file, allowed); }
                else File.AppendAllText(file, full + "\n");
            }
            catch { }
        }

        static readonly HashSet<string> pictures = new() { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };   // what a browser shows
        static JArray Files(List<string> files)
        {
            var arr = new JArray();
            foreach (var f in files ?? new List<string>())
            {
                string kind = ScenePins.IsRef(f) ? "pin" : LiveAgent.IsObjectRef(f) ? "obj"
                    : pictures.Contains(Path.GetExtension(f).ToLowerInvariant()) && File.Exists(f) ? "img" : Directory.Exists(f) ? "folder" : "file";
                var o = new JObject { ["p"] = f, ["name"] = LiveAgent.AttachName(f), ["kind"] = kind };
                if (kind == "img") Allow(f);
                if (kind == "pin") { o["mark"] = ScenePins.KindOf(f); o["n"] = f.Substring(5).Split('|').ElementAtOrDefault(1) ?? ""; }   // pin, path or area, and its number
                arr.Add(o);
            }
            return arr;
        }

        // what the page has: a number that only grows, first in each file (the front reads just that to see a change).
        // Microseconds since 1970: under 2^53, so the page's JavaScript keeps it exact (ticks would round, and look new every time)
        static long Next() => ver = Math.Max(ver + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000);

        static readonly System.Text.RegularExpressions.Regex CodeSpan = new("`([^`\\n]+)`");
        // one line of a chat, as the page draws it
        // sceneOld: an answer far up the chat gets its scene-object links too (asked when its line is kept as made; a chat
        // written whole at every change looks only its last answers up in the scene)
        static JObject LineView(List<LiveAgent.Line> ls, int i, bool sceneOld = false)
        {
            {
                var l = ls[i];
                var o = new JObject { ["k"] = l.kind.ToString(), ["t"] = l.text ?? "", ["ms"] = Ms(l.ticks) };
                if (!string.IsNullOrEmpty(l.at)) o["at"] = l.at;
                if (l.queued) o["queued"] = true;
                if (l.midRun) o["midRun"] = true;
                if (!string.IsNullOrEmpty(l.send)) { o["send"] = l.send; o["why"] = l.sendWhy ?? ""; }
                if (!string.IsNullOrEmpty(l.ask)) o["ask"] = l.ask;
                if (l.files?.Count > 0) o["files"] = Files(l.files);
                switch (l.kind)
                {
                    case LiveAgent.Kind.Step: case LiveAgent.Kind.Check:
                    {
                        var (rt, failed) = LiveAgentWindow.StepRowText(l);
                        o["past"] = LiveAgentWindow.Past(rt, false); o["now"] = LiveAgentWindow.Past(rt, true);
                        o["failed"] = failed; o["kind"] = LiveAgentWindow.StepKind(l);
                        o["done"] = !string.IsNullOrEmpty(l.result) || l.kind == LiveAgent.Kind.Check;
                        o["tool"] = l.tool ?? "";
                        var (d, r) = LiveAgentWindow.StepBody(l);
                        if (d != null) o["detail"] = d;
                        if (r != null) o["result"] = r;
                        if (LiveAgentWindow.DiffOf(l) is { } diff)
                        {
                            o["plus"] = diff.Count(x => x.k == '+'); o["minus"] = diff.Count(x => x.k == '-');
                            var path = (l.detail ?? "").Split('\n')[0].Replace('\\', '/');
                            var root = Path.GetFullPath(".").Replace('\\', '/') + "/";
                            if (path.StartsWith(root)) path = path.Substring(root.Length);
                            o["path"] = path;
                            o["diff"] = new JArray(diff.Take(41).Select(x => new JArray(x.k.ToString(), x.t)));
                            o["diffMore"] = Math.Max(0, diff.Count - 40);
                        }
                        else if (l.tool == "Bash" && !string.IsNullOrEmpty(l.detail) && !(l.text ?? "").StartsWith("checks")) o["extra"] = l.detail.TrimStart('$', ' ').Split('\n')[0];
                        else if (LiveAgentWindow.StepKind(l) is "check" or "look" or "change" && !string.IsNullOrEmpty(l.result))
                            o["extra"] = l.result.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0);
                        break;
                    }
                    case LiveAgent.Kind.Ai:
                    {
                        var (body, q, opts) = LiveAgentWindow.Question(l.text);
                        o["body"] = body;
                        if (q != null) { o["q"] = q; o["opts"] = new JArray(opts); }
                        if (!string.IsNullOrEmpty(body) && body.IndexOf('`') >= 0)
                        {   // which `code` spans the chat window draws as links: files of the project (a bare name too) and objects of the scene
                            var spans = CodeSpan.Matches(body).Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value).Distinct().Take(60).ToList();
                            var lf = spans.Where(ChatText.IsFileLink).ToList();
                            var lo = i >= ls.Count - 80 || sceneOld ? spans.Where(x => !lf.Contains(x) && ChatText.IsSceneLink(x)).ToList() : new List<string>();
                            if (lf.Count > 0) o["lf"] = new JArray(lf);
                            if (lo.Count > 0) o["lo"] = new JArray(lo);
                        }
                        break;
                    }
                    case LiveAgent.Kind.Error:
                        if (LiveAgentWindow.Stopped(l)) o["stopped"] = true;
                        break;
                    case LiveAgent.Kind.Done:
                        if (LiveAgentWindow.Took.IsMatch(l.text ?? "")) o["took"] = true;
                        if ((l.text ?? "").StartsWith("Finished: ") && LiveAgentWindow.TurnEnded(ls, i)) o["hide"] = true;
                        break;
                    case LiveAgent.Kind.Plan:
                        o["proof"] = new JArray(l.proof ?? new List<string>());
                        break;
                }
                return o;
            }
        }

        // the chat without its lines
        static JObject Head(LiveAgent.Chat c)
        {
            int max = c.ctxMax > 0 ? c.ctxMax : EditorPrefs.GetInt("FlexLab.Live.CtxWindow." + LiveAgent.Model, 0);
            return new JObject
            {
                ["id"] = c.id, ["title"] = c.Title, ["session"] = !string.IsNullOrEmpty(c.session), ["onBranch"] = LiveAgent.OnBranch(c), ["branch"] = c.branch ?? "",
                ["archived"] = c.archived, ["ctx"] = c.ctx, ["ctxMax"] = max, ["compact"] = LiveAgent.CompactWorth(c) ? $"Big chat: {c.ctx / 1000}K tokens" : "",
                ["doneAt"] = c.doneAt.ToString(),
            };
        }

        // A long chat stays cheap. Unity: the lines whose text is costly to make (steps, older answers) are kept as made and
        // made again only when the line changed. The page: beside the whole chat (chats/<id>.json) goes its tail
        // (chats/<id>.tail.json) — what changed since the version before ("prev"), from the first changed line on — and the front
        // sends just that to a page that has that version; any other page gets the whole chat as before.
        struct Kept
        {
            public string json; public bool cached;
            public LiveAgent.Kind kind; public long ticks; public bool queued, midRun, failed; public string text, detail, result, tool, send, why, at;
            public bool Is(LiveAgent.Line l) => cached && kind == l.kind && ticks == l.ticks && queued == l.queued && midRun == l.midRun && failed == l.failed
                && text == l.text && detail == l.detail && result == l.result && tool == l.tool && send == l.send && why == l.sendWhy && at == l.at && (l.files == null || l.files.Count == 0);
        }
        // (for every chat a window shows and every chat at work — a long run in a chat nobody looks at costs what the watched one does)
        static readonly Dictionary<string, (List<Kept> kept, long v)> keptOf = new();

        static void WriteChat(LiveAgent.Chat c)
        {
            var ls = c.lines; var f = Path.Combine(ChatsDir, c.id + ".json");
            var head = Head(c).ToString(Formatting.None); head = head.Substring(1, head.Length - 2);
            if (c.id != watched && !shownIds.Contains(c.id) && !LiveAgent.BusyIn(c))
            {   // not on screen and not at work: whole, nothing kept
                keptOf.Remove(c.id);
                Put(f, "{\"v\":" + Next() + "," + head + ",\"lines\":[" + string.Join(",", Enumerable.Range(0, ls.Count).Select(i => LineView(ls, i).ToString(Formatting.None))) + "]}");
                return;
            }
            if (!keptOf.TryGetValue(c.id, out var was)) was = (new List<Kept>(), 0);
            var kept = was.kept; long keptV = was.v;
            var now = new List<Kept>(ls.Count);
            int from = -1;
            for (int i = 0; i < ls.Count; i++)
            {
                var l = ls[i];
                Kept k;
                if (i < kept.Count && kept[i].Is(l)) k = kept[i];
                else
                {
                    // kept: what depends on the line alone — a step, an answer old enough that its links are no longer looked up
                    bool keep = (l.kind == LiveAgent.Kind.Step || l.kind == LiveAgent.Kind.Check || l.kind == LiveAgent.Kind.Ai && i < ls.Count - 80) && (l.files == null || l.files.Count == 0);
                    k = new Kept { json = LineView(ls, i, true).ToString(Formatting.None), cached = keep, kind = l.kind, ticks = l.ticks, queued = l.queued, midRun = l.midRun, failed = l.failed,
                        text = l.text, detail = l.detail, result = l.result, tool = l.tool, send = l.send, why = l.sendWhy, at = l.at };
                }
                if (from < 0 && (i >= kept.Count || !ReferenceEquals(kept[i].json, k.json) && kept[i].json != k.json)) from = i;
                now.Add(k);
            }
            if (from < 0) from = now.Count;   // nothing changed in the lines there are (some may have gone, or only the head changed)
            long v = Next();
            Put(f, "{\"v\":" + v + "," + head + ",\"lines\":[" + string.Join(",", now.Select(x => x.json)) + "]}");
            var tf = Path.Combine(ChatsDir, c.id + ".tail.json");
            if (keptV > 0) Put(tf, "{\"v\":" + v + ",\"prev\":" + keptV + ",\"from\":" + from + "," + head + ",\"lines\":[" + string.Join(",", now.Skip(from).Select(x => x.json)) + "]}");
            keptOf[c.id] = (now, v);
        }

        // what is selected in Unity (Hierarchy, Scene, Project), for "+ Player, Gun" over the page's input: names, and what tells
        // one already attached; with one object selected, its components too (the Inspector's headers)
        static JObject SelView()
        {
            var gos = Selection.gameObjects.Where(g => g != null && g.scene.IsValid()).ToList();
            var assets = Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(x => !string.IsNullOrEmpty(x)).ToList();
            var items = new JArray();
            foreach (var g in gos.Take(40))
            {
                var r = LiveAgent.ObjectRef(g); int cut = r.IndexOf('|', r.IndexOf('|') + 1);
                items.Add(new JObject { ["name"] = g.name, ["key"] = r.Substring(0, cut + 1), ["obj"] = true });
            }
            foreach (var p in assets.Take(40 - items.Count)) items.Add(new JObject { ["name"] = Path.GetFileName(p), ["key"] = Path.GetFullPath(p) });
            var o = new JObject { ["n"] = gos.Count + assets.Count, ["objs"] = gos.Count, ["items"] = items };
            if (gos.Count == 1 && assets.Count == 0)
                o["comps"] = new JArray(gos[0].GetComponents<Component>().Select((c, k) => (c, k)).Where(x => x.c).Select(x => new JObject { ["k"] = x.k, ["name"] = x.c.GetType().Name }));
            return o;
        }

        static JObject Brief(LiveAgent.Chat c) => new()
        {
            ["id"] = c.id, ["title"] = c.Title, ["parent"] = c.parent ?? "", ["updated"] = Ms(c.updated), ["running"] = LiveAgent.BusyIn(c),
            ["needs"] = LiveAgentWindow.NeedsYou(c), ["empty"] = c.Empty, ["branch"] = c.branch ?? "", ["now"] = LiveAgent.NowIn(c) ?? "",
            ["forks"] = LiveAgent.Branch(c).Count - 1, ["kids"] = LiveAgent.ForksOf(c).Count, ["session"] = !string.IsNullOrEmpty(c.session),
        };

        // What the page shows besides the chat is written in two files, so the part that moves all the time stays small:
        // state.json — the lists of chats, models, modes, limits, skills: made when something changed (LiveAgent.Changed, an ask of
        // the page) and once a second; live.json — who works and what it says, cards waiting, dictation, the selection, answers
        // to the page's asks: made every tick, a few hundred bytes when nothing happens. A file is written only when it differs.
        static bool slowDirty = true; static double slowAt = -10, selAt = -10; static string lastLive;
        static List<LiveAgent.Chat> listed = new(); static JObject sel; static JArray copied = new();
        static void Dirty() => slowDirty = true;
        static JObject Sel()
        {   // read when the selection changes, and once a second (a component added to the selected object)
            var now = EditorApplication.timeSinceStartup;
            if (sel == null || now - selAt > 1)
            {
                selAt = now; sel = SelView();
                // things copied in Unity (Cmd/Ctrl+C in Hierarchy, Scene, Project) while nothing else was copied since: a paste in the page attaches them
                copied = Files(FlexCopy.Pasted().Select(x => LiveAgent.IsObjectRef(x) ? x : Path.GetFullPath(x)).ToList());
            }
            return sel;
        }

        static void WriteState()
        {
            var now = EditorApplication.timeSinceStartup;
            if (slowDirty || now - slowAt > 1 || lastState == null) { slowDirty = false; slowAt = now; WriteSlow(); }
            WriteLive();
        }

        static void WriteSlow()
        {
            var cur = LiveAgent.ById(watched) ?? LiveAgent.Current;
            var chats = Chats(cur);
            var state = new JObject
            {
                ["build"] = Build(),
                ["dark"] = EditorGUIUtility.isProSkin,
                ["project"] = Path.GetFileName(Path.GetFullPath(".")),
                ["current"] = LiveAgent.Current?.id ?? "",
                ["problem"] = LiveAgent.Problem ?? "",
                ["setup"] = LiveAgent.Problem == null ? null : new JObject
                {   // the chat window's "Claude Code not found" card
                    ["searching"] = ClaudeFind.Searching, ["choosing"] = ClaudeFind.Choosing, ["note"] = ClaudeFind.ChooseNote ?? "",
                    ["prompt"] = ClaudeFind.ConnectPrompt, ["places"] = new JArray(ClaudeFind.Places), ["report"] = ClaudeFind.Report,
                },
                ["chats"] = new JArray(chats.Select(Brief)),
                ["archived"] = new JArray(LiveAgent.Archived.Select(Brief)),
                ["other"] = new JArray(LiveAgent.OtherBranches.Select(Brief)),
                ["model"] = LiveAgent.Model, ["modelTitle"] = LiveAgent.ModelTitle(LiveAgent.Model),
                ["models"] = new JArray(LiveAgent.Models.Select(m => new JObject { ["v"] = m, ["t"] = LiveAgent.ModelTitle(m) })),
                ["older"] = new JArray(LiveAgent.OlderModels().Select(m => new JObject { ["v"] = m, ["t"] = LiveAgent.ModelTitle(m) })),
                ["effort"] = LiveAgent.Effort, ["efforts"] = new JArray(LiveAgent.Efforts.Select((e, k) => new JObject { ["v"] = e, ["t"] = LiveAgent.EffortTitles[k] })),
                ["access"] = LiveAgent.Access,
                ["accesses"] = new JArray(LiveAgent.Accesses.Select((e, k) => new JObject { ["v"] = e, ["t"] = LiveAgent.AccessTitles[k], ["tip"] = k < LiveAgent.AccessTips.Length ? LiveAgent.AccessTips[k] : "" })),
                ["limits"] = new JArray(LiveAgent.Limits.Select(x => new JObject { ["name"] = x.name, ["used"] = x.used, ["resets"] = x.resets ?? "" })),
                ["skills"] = new JArray(LiveAgent.Skills),   // for "/" in the input
                ["canCommit"] = FlexGit.CanSave,
                ["gone"] = new JArray(LiveAgent.DeletedLately.Skip(Math.Max(0, LiveAgent.DeletedLately.Count - 40))),   // deleted lately: a window that still shows one leaves it

            };
            var json = state.ToString(Formatting.None);
            if (json == lastState) return;
            state.AddFirst(new JProperty("v", Next()));
            Put(Path.Combine(Dir, "state.json"), state.ToString(Formatting.None));
            lastState = json;   // only once it is on disk: a refused write is tried again next tick
        }

        static void WriteLive()
        {
            var busy = new JObject(); var asks = new JObject();
            foreach (var c in listed)
            {
                if (LiveAgent.BusyIn(c))
                {   // the status line under a working chat, in the chat window's words
                    var partial = LiveAgent.PartialIn(c);
                    var now = LiveAgent.NowIn(c) ?? "thinking";
                    bool hookWait = now.StartsWith("waits for Claude Code's");
                    var verb = !string.IsNullOrWhiteSpace(partial) ? "Writing" : hookWait ? "Waiting" : now.StartsWith("think") ? "Thinking" : now.Contains("helper") ? char.ToUpperInvariant(now[0]) + now.Substring(1) : "Working";
                    int tok = LiveAgent.TokensIn(c);
                    var tail = (hookWait ? now.Substring("waits ".Length) + " · " : "") + LiveAgent.ElapsedIn(c) + (tok > 0 ? " · ↓ " + (tok >= 1000 ? $"{tok / 1000f:0.#}k" : tok.ToString()) + " tokens" : "");
                    var unity = UnityPhase.Now() ?? (TypingHold.Holding && (AgentCompile.Waiting || AgentPlay.Busy) ? "Unity waits for you to stop typing to reload scripts" : null);
                    if (unity != null) tail += " · " + unity;
                    busy[c.id] = new JObject { ["verb"] = verb, ["tail"] = tail, ["partial"] = partial?.Trim() ?? "" };
                }
                var pa = AgentPermission.For(c.id);
                if (pa.Count > 0)
                    asks[c.id] = new JArray(pa.Select(x => new JObject
                    {
                        ["id"] = x.id, ["title"] = x.title ?? "", ["summary"] = x.summary ?? "", ["tool"] = x.tool ?? "", ["pattern"] = x.patternText ?? "",
                        ["left"] = Math.Max(0, (int)(AgentPermission.TimeoutSeconds - ((DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds - x.created))),
                    }));
            }
            var err = LiveAgent.LastError;
            // the next step Claude Code guessed for the chat the page shows (AgentSuggest): after its turn, not while a card waits for an answer
            _ = AgentSuggest.Flag;
            var wc = LiveAgent.ById(watched);
            var sug = wc != null && !LiveAgent.BusyIn(wc) ? AgentSuggest.For(wc.id) : null;
            if (sug != null && (AgentPermission.Waiting(wc.id) || wc.lines.LastOrDefault(l => l.kind != LiveAgent.Kind.Done) is { kind: LiveAgent.Kind.Ai } last && LiveAgentWindow.Question(last.text).q != null)) sug = null;
            var state = new JObject
            {
                ["error"] = err != null && !LiveAgent.Busy ? string.Join("\n", err.Split('\n').Take(14)).Trim() : "", ["errorKey"] = err ?? "",
                ["busy"] = busy, ["asks"] = asks,
                ["playing"] = EditorApplication.isPlaying,
                ["sel"] = Sel(), ["mention"] = mention,
                // things copied in Unity (Cmd/Ctrl+C in Hierarchy, Scene, Project) while nothing else was copied since: a paste in the page attaches them
                ["copied"] = copied,
                ["sug"] = sug != null ? new JObject { ["chat"] = wc.id, ["text"] = sug.Value.text } : null,
                ["pins"] = new JObject
                {   // the Scene view's marks waiting for the next message, and the mode that makes them
                    ["mode"] = ScenePins.Now == ScenePins.Mode.Pin ? "pin" : ScenePins.Now == ScenePins.Mode.Sketch ? "sketch" : "",
                    ["marks"] = new JArray(ScenePins.Marks.Select(m => new JObject { ["p"] = "mark:" + m.n, ["n"] = m.n.ToString(), ["name"] = ScenePins.Name(m), ["own"] = m.name ?? "", ["kind"] = "pin", ["mark"] = m.sketch ? m.area ? "area" : "path" : "pin" })),
                },
                ["recording"] = EditorApplication.isPlaying && global::Hot.Recording(),
                ["dict"] = new JObject
                {   // the mic, as the chat window shows it
                    ["on"] = FlexDictation.Active, ["listening"] = FlexDictation.Listening, ["mine"] = Dictating, ["batch"] = FlexDictation.Batch,
                    ["live"] = Dictating && FlexDictation.Active ? FlexDictation.Live ?? "" : "", ["status"] = FlexDictation.Active ? "" : FlexDictation.Status ?? "",
                    ["lang"] = FlexDictation.Language, ["langs"] = new JArray(FlexDictation.Languages.Select(l => new JObject { ["v"] = l.code, ["t"] = l.name })),
                    ["fin"] = seqDict > 0 ? new JObject { ["seq"] = seqDict, ["text"] = dictFin } : null,
                },
                ["open"] = seqOpen > 0 ? new JObject { ["seq"] = seqOpen, ["chat"] = openChat, ["by"] = byOpen } : null,
                ["back"] = seqBack > 0 ? new JObject { ["seq"] = seqBack, ["text"] = backText, ["files"] = Files(backFiles), ["by"] = byBack } : null,
                ["add"] = seqAdd > 0 ? new JObject { ["seq"] = seqAdd, ["files"] = Files(addFiles), ["by"] = byAdd } : null,
                // the header: Replay (the recorder runs in Play: red and blinking) or Last replay (paused, or the clip kept after Play); Commit
                ["replay"] = EditorApplication.isPlaying && FlightRecorder.Enabled || FlightRecorder.Fresh || FlightRecorder.Caught != null
                    ? new JObject { ["rec"] = EditorApplication.isPlaying && !EditorApplication.isPaused } : null,
                // a new FlexLab: a bar at the very top until it is updated
                ["update"] = FlexUpdate.Available != null || FlexUpdate.Updating
                    ? new JObject { ["text"] = FlexUpdate.Updating ? "Updating FlexLab…" : FlexUpdate.AfterPlay ? "FlexLab updates when Play ends" : "FlexLab update", ["can"] = !FlexUpdate.Updating && !FlexUpdate.AfterPlay } : null,
                ["preview"] = seqPrev > 0 ? new JObject { ["seq"] = seqPrev, ["file"] = prevFile, ["by"] = byPrev } : null,
                ["outside"] = seqOutside > 0 ? new JObject { ["seq"] = seqOutside, ["by"] = byOutside, ["items"] = new JArray((outside ?? new List<LiveAgent.Outside>()).Select(o => new JObject { ["session"] = o.session, ["title"] = o.title, ["at"] = Ms(o.at.Ticks) })) } : null,
                ["did"] = new JObject(done.GroupBy(d => d.id).Select(g => new JProperty(g.Key, g.Last().err ?? ""))),
                ["confirm"] = confirm,
                ["commit"] = Commit.On ? Commit.View() : null,
            };
            var json = state.ToString(Formatting.None);
            if (json == lastLive) return;
            state.AddFirst(new JProperty("v", Next()));
            Put(Path.Combine(Dir, "live.json"), state.ToString(Formatting.None));
            lastLive = json;
        }

        // ── Commit, as the chat window's popup (CommitPopup): what was done in points, each its own commit with its title as the
        // message, ticked or not; one button makes the commits (local, never a push); under it the commits made before, one can be
        // undone (git revert). Read and kept here while the page has it open; gone after a script reload (the page closes it). ──
        static class Commit
        {
            internal static bool On { get; private set; }
            static Task<FlexGit.Plan> making, naming; static FlexGit.Plan plan; static bool committed, touched; static string seenLast = "";
            class Hist { public string sha, subject, when; public int plus, minus; public List<(int a, int d, string path)> files = new(); }
            static List<Hist> history; static Task<List<Hist>> loadingHist; static Task<string> undoing; static string histMsg;

            static List<string> Shown(FlexGit.Item it) => it.files.Where(f => !f.EndsWith(".meta") || !it.files.Any(o => o == f.Substring(0, f.Length - 5) || o.StartsWith(f.Substring(0, f.Length - 5) + "/"))).ToList();   // a .meta shows only without its file or folder

            internal static void Start(LiveAgent.Chat of)
            {
                On = true; plan = null; committed = touched = false; making = naming = null; histMsg = null; seenLast = FlexGit.Last;
                var root = Path.GetFullPath(".");
                loadingHist = Task.Run(() => LoadHistory(root));
                if (!FlexGit.CanSave) return;
                // read everything Unity-side here, on the main thread
                var claude = LiveAgent.ClaudePath; bool win = Application.platform == RuntimePlatform.WindowsEditor;
                var said = string.Join("\n", (of?.lines ?? new List<LiveAgent.Line>()).Where(l => l.kind == LiveAgent.Kind.Me || l.kind == LiveAgent.Kind.Done || l.kind == LiveAgent.Kind.Ai)
                    .Reverse().Take(12).Reverse().Select(l => (l.kind == LiveAgent.Kind.Me ? "Developer: " : "AI: ") + ((l.text ?? "").Length > 400 ? l.text.Substring(0, 400) + "…" : l.text ?? "")));
                var unsaved = new List<string>();
                if (!EditorApplication.isPlaying)
                    for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                    {
                        var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                        if (s.isDirty && s.path.Length > 0) unsaved.Add(s.path);
                    }
                // right away: the changes by folder (git only, a second); FlexLab AI names the points meanwhile and replaces the list if untouched
                making = Task.Run(() => FlexGit.MakePlan(root, said, null, win, unsaved));
                if (!string.IsNullOrEmpty(claude)) naming = Task.Run(() => FlexGit.MakePlan(root, said, claude, win, unsaved));
            }
            internal static void Close() { On = false; plan = null; making = naming = null; history = null; loadingHist = null; histMsg = null; }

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

            internal static void Poll()
            {
                var root = Path.GetFullPath(".");
                if (loadingHist != null && loadingHist.IsCompleted) { history = loadingHist.IsFaulted ? new List<Hist>() : loadingHist.Result; loadingHist = null; }
                if (undoing != null && undoing.IsCompleted)
                {
                    histMsg = undoing.IsFaulted ? "Couldn't undo it." : undoing.Result; undoing = null;
                    AssetDatabase.Refresh(); loadingHist = Task.Run(() => LoadHistory(root));
                }
                if (FlexGit.Last != seenLast) { seenLast = FlexGit.Last; if (loadingHist == null) loadingHist = Task.Run(() => LoadHistory(root)); }   // a new commit: on the timeline
                if (making != null && making.IsCompleted)
                {
                    plan = making.IsFaulted ? new FlexGit.Plan { note = "couldn't read the changes: " + making.Exception?.InnerException?.Message } : making.Result;
                    if (naming != null && plan.items.Count > 0) plan.note = "";
                    making = null;
                }
                if (naming != null && naming.IsCompleted && making == null)
                {
                    var ai = naming.IsFaulted ? null : naming.Result; naming = null;
                    if (ai != null && ai.items.Count > 0 && !touched && !committed && !FlexGit.Busy) plan = ai;
                }
            }

            internal static JObject View()
            {
                var o = new JObject { ["canSave"] = FlexGit.CanSave, ["busy"] = FlexGit.Busy, ["last"] = FlexGit.Last ?? "", ["reading"] = plan == null, ["sorting"] = plan != null && plan.items.Count > 0 && naming != null };
                if (plan != null)
                {
                    bool done = committed && FlexGit.Last.Length > 0;
                    o["done"] = done;
                    o["note"] = plan.items.Count > 0 ? "" : done ? FlexGit.Last : plan.note.Length > 0 && plan.note != "nothing to commit" ? plan.note : "Nothing to commit.";
                    o["items"] = new JArray(plan.items.Select(it =>
                    {
                        var files = Shown(it);
                        return new JObject { ["title"] = it.title == "(project root)" ? "Project files" : it.title, ["on"] = it.on, ["n"] = files.Count, ["files"] = new JArray(files.Take(200)) };
                    }));
                }
                if (history != null)
                    o["history"] = new JArray(history.Select(h => new JObject
                    {
                        ["sha"] = h.sha, ["subject"] = h.subject, ["when"] = h.when, ["plus"] = h.plus, ["minus"] = h.minus, ["n"] = h.files.Count,
                        ["files"] = new JArray(h.files.Take(12).Select(f => new JArray(f.a, f.d, f.path))),
                    }));
                o["histMsg"] = histMsg ?? ""; o["undoing"] = undoing != null;
                return o;
            }

            internal static string Do(JObject a)
            {
                if (!On) return "The Commit panel was closed in Unity (a script reload): open it again.";
                switch ((string)a["a"])
                {
                    case "commitTick":
                    {   // one point by its place and title (the list may have been replaced since the page drew it), or all of them
                        if (plan == null) return null;
                        bool on = (bool?)a["on"] ?? true;
                        if ((bool?)a["all"] ?? false) foreach (var it in plan.items) it.on = on;
                        else
                        {
                            int k = (int?)a["k"] ?? -1;
                            if (k < 0 || k >= plan.items.Count || Shown(plan.items[k]).Count != ((int?)a["n"] ?? -1)) return "The list of changes was sorted again meanwhile: look at it once more.";
                            plan.items[k].on = on;
                        }
                        touched = true; return null;
                    }
                    case "commitDo":
                    {
                        if (plan == null || FlexGit.Busy || !FlexGit.CanSave) return null;
                        if ((int?)a["count"] is int was && was != plan.items.Count(i => i.on)) return "The list of changes was sorted again meanwhile: look at it once more.";
                        if (!plan.items.Any(i => i.on)) return null;
                        FlexGit.SaveMany(plan.items.Where(i => i.on).Select(i => (FlexGit.IsKind(i.title) ? null : i.title, i.files.Distinct().ToList())).ToList());
                        plan.items.RemoveAll(i => i.on); committed = true;
                        return null;
                    }
                    case "commitUndo":
                    {   // a new commit takes that one's changes back (git revert); commits after it stay. The page asked "Undo this commit?" first
                        var h = history?.FirstOrDefault(x => x.sha == (string)a["sha"]);
                        if (h == null || undoing != null || FlexGit.Busy) return null;
                        var root = Path.GetFullPath("."); var sha = h.sha; var subject = h.subject;
                        AssetDatabase.SaveAssets(); FlexGit.SaveScenes();
                        undoing = Task.Run(() =>
                        {
                            var r = Autosave.Git(root, null, "revert --no-edit " + sha);
                            if (r.code == 0) return "Undone: a new commit took “" + subject + "” back.";
                            Autosave.Git(root, null, "revert --abort");   // a revert that met a conflict isn't left half done in the project
                            return "Couldn't undo it (nothing was changed): " + (r.err.Trim().Split('\n').FirstOrDefault() ?? "git failed");
                        });
                        return null;
                    }
                }
                return null;
            }
        }

        // a write cut short (Unity or the front closed in the middle of one) leaves its .tmp behind: none older than a minute stays
        static void SweepTmp()
        {
            try
            {
                foreach (var d in new[] { Dir, ChatsDir, Path.Combine(Dir, "outbox") })
                    if (Directory.Exists(d))
                        foreach (var f in Directory.GetFiles(d, "*.tmp"))
                            try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-1)) File.Delete(f); } catch { }
            }
            catch { }
        }

        // whole or not at all: the front may read it at any moment (it reads with delete sharing; still, Windows may refuse a
        // replace for a moment — tried a few times)
        static void Put(string f, string text)
        {
            File.WriteAllText(f + ".tmp", text);
            for (int k = 0; ; k++)
            {
                try { if (File.Exists(f)) File.Replace(f + ".tmp", f, null); else File.Move(f + ".tmp", f); return; }
                catch (IOException) when (k < 4) { System.Threading.Thread.Sleep(15); }
                catch (UnauthorizedAccessException) when (k < 4) { System.Threading.Thread.Sleep(15); }
            }
        }
    }
}
