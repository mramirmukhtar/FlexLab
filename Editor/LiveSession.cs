using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// Live session in the editor: host or member, room = repository + branch (git), who selected what, who saves.
    /// After a Unity script reload (code edit, Play) the session comes back by itself with the same settings.
    [InitializeOnLoad]
    public static class LiveSession
    {
        public static LiveNet Net { get; private set; }
        public static SceneSync Sync { get; private set; }
        public static bool Active => Net != null && Net.Connected;
        public static bool IsHost => Net != null && Net.IsHost;
        public static string Name => EditorPrefs.GetString("FlexLab.Live.Name", Environment.UserName);
        public static readonly List<string> Log = new();
        public static event Action Changed;

        /// Branch and commit of this project; for the host, the host's (they arrive on join).
        public static (string repo, string branch, string commit) Git { get; private set; }
        public static (string repo, string branch, string commit, string scene, bool dirty) HostInfo { get; private set; }
        /// Who holds what: object number → person's name (with " · AI" while their FlexLab AI works). The one who selected it first
        /// holds it: the others can't change it until it's let go (deselected, left the room, or 5 min without doing anything).
        public static readonly Dictionary<string, string> Selected = new();
        static readonly Dictionary<int, (string[] ids, long[] since, bool ai)> selectionOf = new();
        static readonly Dictionary<string, long> mySince = new();   // what I hold → since when (ms)
        static readonly Dictionary<string, long> heldSince = new();  // object → since when its holder (not me) holds it
        static readonly Dictionary<string, double> aiTouched = new(); // objects my FlexLab AI changed (shown as mine while it works)
        static double lastActive, lastSel, followAt; static bool idle, aiWas;
        // who is in which scene (their active one) — told with the selection; shown in Team with "Open"
        static readonly Dictionary<int, string> sceneOfPerson = new();
        public static string SceneOf(int id) => sceneOfPerson.TryGetValue(id, out var s) ? s : id == 0 && !IsHost ? HostInfo.scene : null;
        const double IdleSeconds = 300;
        static readonly Dictionary<int, string> names = new();
        static readonly Dictionary<int, string[]> agentFilesOf = new();   // member → project files their FlexLab AI is changing now

        /// Files teammates' FlexLab AI is changing now (project paths like Assets/…/Dash.cs) and who.
        public static IEnumerable<(string who, string file)> TeamAgentFiles()
        {
            foreach (var kv in agentFilesOf)
                foreach (var f in kv.Value)
                    yield return (names.TryGetValue(kv.Key, out var n) ? n : "a teammate", f);
        }
        /// Tell the room now (my FlexLab AI took or let go of a file).
        public static void AgentFilesChanged() { if (Active) SendSelection(); }

        const string Resume = "FlexLab.Live.Resume";

        static LiveSession()
        {
            EditorApplication.update += Tick;
            Selection.selectionChanged += OnSelectionChanged;
            UnityEditor.SceneManagement.EditorSceneManager.sceneOpened += (scene, _) => { if (Active) { Sync?.SceneOpened(scene); SendSelection(); } };
            UnityEditor.SceneManagement.EditorSceneManager.activeSceneChangedInEditMode += (_, _) => { if (Active) SendSelection(); };
            // leaving Play, FlexLab puts the kept tweaks back into the scene — not the person's edits: no lock put-backs for a moment
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredEditMode) Sync?.Quiet(5); };
            AssemblyReloadEvents.beforeAssemblyReload += () => { if (Net != null) { Sync?.SaveIds(); Net.Stop(); Sync?.Stop(); } };
            EditorApplication.quitting += () => SessionState.EraseString(Resume);
            var r = SessionState.GetString(Resume, "");
            if (r.Length > 0) Later.Run(() => { var j = JObject.Parse(r); Start((bool)j["host"], (string)j["address"], (int)j["port"], (string)j["key"], true); });
        }

        static bool syncStarted;
        /// When the session started (UTC): file edits after this count as our own.
        public static DateTime Since => DateTime.TryParse(SessionState.GetString("FlexLab.Live.Since", ""), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : DateTime.UtcNow;

        public static void Start(bool host, string address, int port, string key, bool resumed = false)
        {
            Stop(false);
            syncStarted = false;
            if (!resumed) { SessionState.SetString("FlexLab.Live.Since", DateTime.UtcNow.ToString("o")); SessionState.EraseBool("FlexLab.Live.Followed"); }
            Git = ReadGit();
            Net = new LiveNet
            {
                LastSeq = () => SessionState.GetInt("FlexLab.Live.Seq", 0), SetLastSeq = v => SessionState.SetInt("FlexLab.Live.Seq", v),
                MyCommit = () => Git.commit ?? "",
                KnownSession = () => SessionState.GetString("FlexLab.Live.HostSession", ""), SetKnownSession = v => SessionState.SetString("FlexLab.Live.HostSession", v),
            };
            if (!resumed) { SessionState.SetInt("FlexLab.Live.Seq", 0); if (host) SessionState.SetString("FlexLab.Live.MySession", Guid.NewGuid().ToString("N")); }
            Sync = new SceneSync(Net);
            Net.Message += OnMessage;
            Net.Joined += (id, name) =>
            {
                if (id > 0 || Net.IsHost) names[id] = name;
                Say(id == 0 && !Net.IsHost ? $"you're in the room · {Git.branch}" : $"{name} joined");
                if (Net.IsHost && id > 0) { Net.SendTo(id, Info()); NetPrefabs.OnJoined(id); PlayTogether.OnJoined(id); }
                if (!Net.IsHost && id == 0) { if (!syncStarted) { Sync.Start(); syncStarted = true; } SendSelection(); AssetSync.AskMissing(); }
                if (Net.IsHost && id > 0) AssetSync.AskMissing();
            };
            Net.Left += (id, name) =>
            {
                if (id == -2) { Say("host is gone (script reload?), reconnecting"); return; }
                if (id < 0) { Say(Net.Status); return; }
                Say($"{name} left");
                GameRelay.Drop(id);
                names.Remove(id); selectionOf.Remove(id); agentFilesOf.Remove(id); Recount(); LiveAgent.TeamFilesChanged();
            };
            if (host) { Net.Host(port, key, Name, SessionState.GetString("FlexLab.Live.MySession", Guid.NewGuid().ToString("N")), resumed); Sync.Start(); syncStarted = true; Say($"room open · {Git.branch} · port {port}"); }
            else Net.Join(address, port, key, Name);
            SessionState.SetString(Resume, new JObject { ["host"] = host, ["address"] = address, ["port"] = port, ["key"] = key }.ToString());
            Changed?.Invoke();
        }

        public static void Stop(bool forget = true)
        {
            if (Net == null) return;
            Sync?.Stop(); Net.Stop(); Net = null; Sync = null;
            FlexLabNote = (null, false);
            Selected.Clear(); selectionOf.Clear(); agentFilesOf.Clear(); names.Clear(); sceneOfPerson.Clear(); followAt = 0; mySince.Clear(); heldSince.Clear(); aiTouched.Clear(); RoomHistory.Clear();
            if (forget) SessionState.EraseString(Resume);
            Changed?.Invoke();
        }

        static void Tick()
        {
            Net?.Pump();
            if (!Active || Sync == null) return;
            Sync.AskAgain();   // the host's scenes, if they're still to come (someone was in Play)
            var now = EditorApplication.timeSinceStartup;
            // FlexLab AI started/stopped: tell the room (its objects show as "· AI")
            if (LiveAgent.Busy != aiWas) { aiWas = LiveAgent.Busy; if (aiWas) Activity(); else aiTouched.Clear(); SendSelection(); }
            // nothing done for 5 min: let go of what I hold (the selection stays here)
            if (!idle && mySince.Count > 0 && !LiveAgent.Busy && now - lastActive > IdleSeconds) { idle = true; SendSelection(); }
            if (now - lastSel > 20) SendSelection();   // now and then, for late joiners
            // just joined: go to the host's scene (once per room; after Play if I'm playing; a moment later, so its snapshot is here first)
            if (followAt > 0 && now > followAt && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                followAt = 0;
                SessionState.SetBool("FlexLab.Live.Followed", true);
                if (!string.IsNullOrEmpty(HostInfo.scene) && UnityEngine.SceneManagement.SceneManager.GetActiveScene().path != HostInfo.scene) OpenScene(HostInfo.scene);
            }
        }

        /// I did something (selected, edited, my agent works): I hold my selection again.
        public static void Activity()
        {
            lastActive = EditorApplication.timeSinceStartup;
            if (idle) { idle = false; SendSelection(); }
        }

        /// My FlexLab AI changed this object: others see it as mine ("· AI") while the agent works.
        public static void AiTouched(string id) { if (LiveAgent.Busy && !aiTouched.ContainsKey(id)) { aiTouched[id] = EditorApplication.timeSinceStartup; SendSelection(); } }

        /// The same by object number (for an object that is already deleted here).
        public static string HeldByOtherId(string id) =>
            Selected.TryGetValue(id, out var who) && !(mySince.TryGetValue(id, out var mine) && !idle && heldSince.TryGetValue(id, out var theirs) && mine < theirs) ? who : null;

        /// Who else holds this object right now (null = nobody, or me). Their hold blocks my edits.
        public static string HeldByOther(GameObject go)
        {
            if (!Active || Sync == null || !go) return null;
            for (var t = go.transform; t; t = t.parent)   // holding a parent holds its children too
            {
                var id = Sync.Id(t.gameObject);
                if (Selected.TryGetValue(id, out var who) && !(mySince.TryGetValue(id, out var mine) && !idle && heldSince.TryGetValue(id, out var theirs) && mine < theirs)) return who;
            }
            return null;
        }

        static JObject Info()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            return new JObject { ["op"] = "info", ["host"] = Name, ["repo"] = Git.repo, ["branch"] = Git.branch, ["commit"] = Git.commit, ["scene"] = scene.path, ["dirty"] = scene.isDirty, ["flexlab"] = FlexUpdate.Version, ["names"] = JObject.FromObject(names.ToDictionary(k => k.Key.ToString(), k => k.Value)), ["_private"] = true };
        }

        static void OnMessage(int from, JObject m)
        {
            switch ((string)m["op"])
            {
                case "info":
                    HostName = (string)m["host"];
                    if (m["names"] is JObject nm) foreach (var p in nm) if (int.TryParse(p.Key, out var nid) && nid > 0) names[nid] = (string)p.Value;
                    HostInfo = ((string)m["repo"], (string)m["branch"], (string)m["commit"], (string)m["scene"], (bool?)m["dirty"] == true);
                    if (HostInfo.branch != Git.branch) Say($"⚠ the host is on branch \"{HostInfo.branch}\", you are on \"{Git.branch}\". Switch, or objects won't match");
                    else if (HostInfo.commit != Git.commit) Say($"⚠ the host has a different commit ({Short(HostInfo.commit)}, you have {Short(Git.commit)}). Do git pull, or ask the host to push");
                    if (HostInfo.dirty) Say("⚠ the host has unsaved scene edits, new objects may not match. Ask the host to save and push");
                    if (!SessionState.GetBool("FlexLab.Live.Followed", false)) followAt = EditorApplication.timeSinceStartup + 2;
                    else if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().path != HostInfo.scene) Say($"the host is in scene {Path.GetFileNameWithoutExtension(HostInfo.scene)} — Open it in Team");
                    CompareFlexLab((string)m["flexlab"]);
                    break;
                case "flexlab.ver":   // host: a member has a newer FlexLab
                    if (Net.IsHost && FlexUpdate.Cmp((string)m["ver"], FlexUpdate.Version) > 0)
                    { FlexLabNote = ($"{m["who"]} has FlexLab {m["ver"]}, you have {FlexUpdate.Version}", true); Say($"⚠ {m["who"]} has a newer FlexLab ({m["ver"]}) — update so the room runs one version"); }
                    break;
                case "sel":
                {
                    var ids = ((JArray)m["ids"]).Select(x => (string)x).ToArray();
                    var since = m["since"] is JArray sa ? sa.Select(x => (long)x).ToArray() : ids.Select(_ => 0L).ToArray();
                    selectionOf[from] = (ids, since, (bool?)m["ai"] == true);
                    names[from] = (string)m["name"];
                    if (m["scene"] != null) sceneOfPerson[from] = (string)m["scene"];
                    agentFilesOf[from] = m["agentFiles"] is JArray af ? af.Select(x => (string)x).ToArray() : new string[0];
                    LiveAgent.TeamFilesChanged();
                    Recount();
                    break;
                }
                case "_catchup":
                    if (IsHost) CatchUp(from, (string)m["commit"]);
                    break;
                case "scene.snap":
                    Sync?.OnSnapshot(m);
                    break;
                case "scene.need":
                    if (IsHost) Sync?.SendSnapshot(from, (string)m["path"]);
                    break;
                case "scene.later":
                    Sync?.Later();
                    break;
                case "scene.none":
                    Sync?.NoSnapshot((string)m["path"]);
                    break;
                case "hist":
                    RoomHistory.OnMessage(NameOf(from), m);
                    break;
                case "file": case "file.delete": case "file.move": case "file.begin": case "file.part": case "file.need":
                    AssetSync.OnMessage(m);
                    break;
                case "play.start": case "play.stop":
                    PlayTogether.OnMessage(from, m);
                    break;
                case "run.req": case "run.res":
                    RemoteRun.OnMessage(m);
                    break;
                case "git.done":
                    FlexGit.OnMessage(m);
                    break;
                case "voice.state": case "voice.sig": case "voice.a":
                    FlexVoice.OnNet(from, m);
                    break;
                case "code.ver":
                    CodeVersions.OnMessage(m);
                    break;
                case "net.prefab": case "net.prefab.ok":
                    LastFrom = from;
                    NetPrefabs.OnMessage(m);
                    break;
                default:
                    Sync?.OnMessage(from, m);
                    break;
            }
            Changed?.Invoke();
        }

        static void SendSelection()
        {
            if (!Active || Sync == null) return;
            lastSel = EditorApplication.timeSinceStartup;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sel = Selection.gameObjects.Where(g => g.scene.IsValid()).Take(64).Select(g => Sync.Id(g)).ToList();
            foreach (var gone in mySince.Keys.Where(k => !sel.Contains(k)).ToList()) mySince.Remove(gone);
            foreach (var id in sel) if (!mySince.ContainsKey(id)) mySince[id] = nowMs;
            var held = idle ? new List<string>() : sel.Concat(aiTouched.Keys).Distinct().ToList();
            Net.Send(new JObject { ["op"] = "sel", ["ids"] = new JArray(held), ["since"] = new JArray(held.Select(id => mySince.TryGetValue(id, out var t) ? t : nowMs)), ["name"] = Name, ["ai"] = LiveAgent.Busy, ["agentFiles"] = new JArray(AgentMcp.ProjectFiles()),
                ["scene"] = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path });
        }

        static void OnSelectionChanged() { Activity(); SendSelection(); }

        static void Recount()
        {
            Selected.Clear(); heldSince.Clear();
            foreach (var (peer, sel) in selectionOf)
                for (int i = 0; i < sel.ids.Length; i++)
                {
                    var id = sel.ids[i]; var t = i < sel.since.Length ? sel.since[i] : 0;
                    if (heldSince.TryGetValue(id, out var other) && other <= t) continue;   // someone selected it earlier: theirs
                    heldSince[id] = t;
                    Selected[id] = (names.TryGetValue(peer, out var n) ? n : "p" + peer) + (sel.ai ? " · AI" : "");
                    if (Sync?.Find(id) is GameObject go) Sync.Remember(go);   // so an edit to it can be put back
                }
            EditorApplication.RepaintHierarchyWindow();
        }

        /// A new member: send the files that differ from their commit (and what isn't committed yet), the saved scenes that changed,
        /// and a snapshot of every open scene with its unsaved edits — they see exactly what the host sees, however late they come.
        static void CatchUp(int id, string commit)
        {
            if (Net == null || Sync == null) return;
            var root = System.IO.Path.GetFullPath(".");
            var files = new HashSet<string>();
            bool known = !string.IsNullOrEmpty(commit) && Autosave.Git(root, null, "cat-file -e " + commit + "^{commit}").code == 0;
            if (known) foreach (var f in Autosave.Git(root, null, $"diff --name-only --relative {commit} -- Assets").outp.Split('\n')) files.Add(f.Trim());
            foreach (var f in Autosave.Git(root, null, "ls-files -m -o --exclude-standard -- Assets").outp.Split('\n')) files.Add(f.Trim());
            var open = new HashSet<string>();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++) { var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i); if (s.isLoaded) open.Add(s.path); }
            int sent = 0, big = 0;
            foreach (var f in files.Where(f => f.Length > 0 && !f.EndsWith(".meta") && !FlexGit.Junk(f) && !open.Contains(f) && File.Exists(f)))
                if (new FileInfo(f).Length > 4 * 1024 * 1024) big++; else if (AssetSync.SendTo(id, f)) sent++;
            int scenes = 0;
            foreach (var p in open) if (Sync.SendSnapshot(id, p)) scenes++;
            Net.SendTo(id, new JObject { ["op"] = "_caughtup", ["_seq"] = Net.Seq });
            Say($"{NameOf(id)} joined: sent {sent} changed file(s) and {scenes} open scene(s)" + (EditorApplication.isPlayingOrWillChangePlaymode ? " · the open scenes go when you leave Play" : "") + (big > 0 ? $"; {big} big file(s) differ — they need git pull" : "") + (known || string.IsNullOrEmpty(commit) ? "" : " · their commit isn't here (another branch?) — only uncommitted files were sent"));
        }

        public static void Note(string text) => Say(text);
        internal static int LastFrom;
        /// Numbers of teammates in the room (except yourself).
        public static List<int> Peers() => IsHost ? names.Keys.Where(k => k > 0).ToList()
                                                  : new[] { 0 }.Concat(names.Keys.Where(k => k > 0 && (Net == null || k != Net.MyId))).Distinct().ToList();
        public static string HostName { get; private set; }

        /// One FlexLab version per room: when this person's FlexLab differs from the host's — what to say, and whether updating here fixes it.
        public static (string text, bool update) FlexLabNote { get; private set; }

        /// Member: compare my FlexLab with the host's (null — the host's FlexLab is older than this check). If mine is newer, tell the host.
        static void CompareFlexLab(string hostVer)
        {
            var mine = FlexUpdate.Version;
            int c = hostVer == null ? -1 : FlexUpdate.Cmp(hostVer, mine);
            if (c > 0) { FlexLabNote = ($"{HostName} (host) has FlexLab {hostVer}, you have {mine}", true); Say($"⚠ the host has a newer FlexLab ({hostVer}) — update so the room runs one version"); }
            else if (c < 0)
            {
                FlexLabNote = ($"{HostName} (host) has an older FlexLab{(hostVer != null ? " " + hostVer : "")}, you have {mine} — ask them to update", false);
                Say($"⚠ the host has an older FlexLab — ask {HostName} to update");
                if (hostVer != null) Net.Send(new JObject { ["op"] = "flexlab.ver", ["who"] = Name, ["ver"] = mine, ["_private"] = true });   // an older host without this check wouldn't understand it
            }
            else FlexLabNote = (null, false);
        }
        /// Open a teammate's scene here (asks to save mine first, like Unity does). Its current state comes from the host.
        public static void OpenScene(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Say($"leave Play to open {Path.GetFileNameWithoutExtension(path)}"); return; }
            if (!File.Exists(path)) { Say($"you don't have {path} yet — git pull, or ask them to save it"); return; }
            EditorApplication.delayCall += () =>
            {
                if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
                UnityEditor.SceneManagement.EditorSceneManager.OpenScene(path, UnityEditor.SceneManagement.OpenSceneMode.Single);
                Say($"opened {Path.GetFileNameWithoutExtension(path)}");
            };
        }

        public static string NameOf(int id) => id == 0 ? (IsHost ? Name : HostName ?? "host") : names.TryGetValue(id, out var n) ? n : "#" + id;
        static void Say(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Log.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
            if (Log.Count > 50) Log.RemoveAt(0);
            FlexLog.Log("[live] " + text);
            Changed?.Invoke();
        }

        static string Short(string c) => string.IsNullOrEmpty(c) ? "?" : c.Substring(0, Math.Min(7, c.Length));

        public static (string, string, string) ReadGit()
        {
            string Run(string args)
            {
                try
                {
                    var psi = new ProcessStartInfo(FlexSetup.Git, args) { WorkingDirectory = Path.GetFullPath("."), RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                    foreach (var p in new[] { "/usr/bin/git", "/opt/homebrew/bin/git", "/usr/local/bin/git" }) if (File.Exists(p)) { psi.FileName = p; break; }
                    using var proc = Process.Start(psi);
                    var o = proc.StandardOutput.ReadToEnd().Trim();
                    proc.WaitForExit(3000);
                    return proc.ExitCode == 0 ? o : "";
                }
                catch { return ""; }
            }
            var remote = Run("config --get remote.origin.url");
            var repo = remote.Length > 0 ? Path.GetFileNameWithoutExtension(remote.TrimEnd('/')) : Path.GetFileName(Path.GetFullPath("."));
            return (repo, Run("rev-parse --abbrev-ref HEAD"), Run("rev-parse HEAD"));
        }
    }

    /// Only the host saves the scene: otherwise everyone has their own numbers for new objects and git conflicts.
    class SaveGuard : AssetModificationProcessor
    {
        static string[] OnWillSaveAssets(string[] paths)
        {
            if (!LiveSession.Active || LiveSession.IsHost) return paths;
            var kept = paths.Where(p => !p.EndsWith(".unity")).ToArray();
            if (kept.Length != paths.Length) FlexLog.Log("[live] in a live session the host saves the scene, not saving it here");
            return kept;
        }
    }

    /// In Hierarchy: who is holding an object right now.
    [InitializeOnLoad]
    static class LiveMarks
    {
        static GUIStyle style;
        static LiveMarks()
        {
            EditorApplication.hierarchyWindowItemOnGUI += Draw;
            Editor.finishedDefaultHeaderGUI += InspectorNote;
        }
        /// Top of the Inspector: "🔒 Nail is working on it" — edits here won't stick.
        static void InspectorNote(Editor ed)
        {
            if (!LiveSession.Active || EditorApplication.isPlaying || ed.target is not GameObject go) return;
            var who = LiveSession.HeldByOther(go);
            if (who != null) EditorGUILayout.HelpBox($"🔒 {who} is working on this object. Your changes are undone until they let go (deselect it).", MessageType.Info);
        }
        static void Draw(int instanceId, Rect rect)
        {
            if (EditorApplication.isPlaying) return;   // in Play nothing is held: everyone plays their own copy
            if (!LiveSession.Active || LiveSession.Selected.Count == 0 || LiveSession.Sync == null) return;
            if (EditorUtility.InstanceIDToObject(instanceId) is not GameObject go) return;
            if (!LiveSession.Selected.TryGetValue(LiveSession.Sync.Id(go), out var who)) return;
            style ??= new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight, normal = { textColor = new Color(0.95f, 0.6f, 0.3f) } };
            GUI.Label(new Rect(rect.x, rect.y, rect.width - 4, rect.height), (LiveSession.HeldByOther(go) != null ? "🔒 " : "● ") + who, style);
        }
    }
}
