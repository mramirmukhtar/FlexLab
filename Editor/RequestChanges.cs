using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FlexLab.Live
{
    /// What each FlexLab AI request changed, file by file, and Rewind of one request as a reverse patch.
    ///
    /// Recording: every change is a step (the file's content before → after it). Steps come from
    ///  • the agent's edit tools (Write, Edit, MultiEdit) and shell commands that write a project file named in the command: the
    ///    PreToolUse hook reads the file before the tool runs, the PostToolUse hook after it;
    ///  • its `run` calls: a project snapshot (git, through Autosave's own index) before and after the call gives every file the
    ///    call wrote (assets, prefabs, saved scenes, files made by code); open scenes are saved as copies before and after it, so
    ///    edits it left unsaved in a scene are steps too. Files another request touched meanwhile are left out.
    /// Steps that follow each other (one's after is the next one's before) are joined. Contents are kept by hash in
    /// Library/FlexLabLive/agent/changes/blobs, one log per request (keyed by the request message's ticks) beside them.
    ///
    /// Rewind, per file: unchanged since the request → its content before the request; changed since → each step is taken back
    /// by a three-way merge (git merge-file: now / after the step / before it), newest first, so only the request's own hunks go
    /// and later edits stay; a hunk that overlaps a later edit is a conflict and that file stays as it is (unless the person
    /// says to overwrite it). A file the request made goes only if nobody changed it since.
    public static class RequestChanges
    {
        [Serializable] public class Step { public string pre, post; }   // content hashes; None = no file
        [Serializable] public class FileLog { public string path; public List<Step> steps = new(); }
        [Serializable] public class Log { public long req; public string chat, title; public List<FileLog> files = new(); public bool undone; }

        public const string None = "-";
        static string Dir => Path.Combine("Library", "FlexLabLive", "agent", "changes");
        static string Blobs => Path.Combine(Dir, "blobs");
        static readonly object gate = new();
        static readonly Dictionary<long, Log> logs = new();
        static readonly string project = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";

        // ── contents by hash ──
        static string Hash(byte[] data)
        {
            using var sha = System.Security.Cryptography.SHA1.Create();
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }
        static string Put(byte[] data)
        {
            if (data == null) return None;
            var id = Hash(data); var f = Path.Combine(Blobs, id);
            try { if (!File.Exists(f)) { Directory.CreateDirectory(Blobs); File.WriteAllBytes(f, Pack(data)); } else File.SetLastWriteTime(f, DateTime.Now); } catch { }   // fresh time: DiskTidy keeps it
            return id;
        }
        static byte[] Get(string id) { if (id == None || id == null) return null; var f = Path.Combine(Blobs, id); return File.Exists(f) ? Unpack(File.ReadAllBytes(f)) : null; }

        // Big contents are kept gzipped (a 16 MB scene copy is ~1.3 MB): "FLZ1" + gzip; small ones and older copies as they are.
        static readonly byte[] Packed = { (byte)'F', (byte)'L', (byte)'Z', (byte)'1' };
        internal const int PackFrom = 64 * 1024;
        internal static bool IsPacked(byte[] b) => b != null && b.Length >= 4 && b[0] == Packed[0] && b[1] == Packed[1] && b[2] == Packed[2] && b[3] == Packed[3];
        internal static byte[] Pack(byte[] data)
        {
            if (data.Length < PackFrom) return data;
            using var ms = new MemoryStream();
            ms.Write(Packed, 0, 4);
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true)) gz.Write(data, 0, data.Length);
            return ms.ToArray();
        }
        internal static byte[] Unpack(byte[] b)
        {
            if (!IsPacked(b)) return b;
            using var src = new MemoryStream(b, 4, b.Length - 4);
            using var gz = new System.IO.Compression.GZipStream(src, System.IO.Compression.CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            return ms.ToArray();
        }
        static byte[] Read(string rel) { try { var f = project + rel; return File.Exists(f) ? File.ReadAllBytes(f) : null; } catch { return null; } }

        /// A project path (Assets/…) for a full path; null for files outside the project or in its own folders (Library, Temp, Logs…).
        public static string Rel(string full)
        {
            if (string.IsNullOrEmpty(full)) return null;
            string f; try { f = Path.GetFullPath(full).Replace('\\', '/'); } catch { return null; }
            if (!f.StartsWith(project, StringComparison.OrdinalIgnoreCase)) return null;
            var rel = f.Substring(project.Length);
            var top = rel.Split('/')[0];
            return top is "Library" or "Temp" or "Logs" or "obj" or "UserSettings" or ".git" || rel.Length == 0 ? null : rel;
        }

        // ── logs ──
        static string FileOf(long req) => Path.Combine(Dir, req + ".json");
        public static Log Of(long req)
        {
            lock (gate)
            {
                if (logs.TryGetValue(req, out var l)) return l;
                try { if (File.Exists(FileOf(req))) l = JsonUtility.FromJson<Log>(File.ReadAllText(FileOf(req))); } catch { }
                if (l != null) logs[req] = l;
                return l;
            }
        }
        static Log Open(long req, string chat, string title)
        {
            lock (gate)
            {
                var l = Of(req);
                if (l == null) logs[req] = l = new Log { req = req, chat = chat, title = title };
                return l;
            }
        }
        static void Save(Log l) { lock (gate) try { Directory.CreateDirectory(Dir); File.WriteAllText(FileOf(l.req), JsonUtility.ToJson(l)); } catch { } }

        /// A change of one file by the request: joined to its last step when it goes on from it.
        static void AddStep(Log l, string rel, string pre, string post)
        {
            if (pre == post) return;
            lock (gate)
            {
                var f = l.files.FirstOrDefault(x => x.path == rel);
                if (f == null) l.files.Add(f = new FileLog { path = rel });
                var last = f.steps.LastOrDefault();
                if (last != null && last.post == pre) { last.post = post; if (last.pre == last.post) f.steps.Remove(last); }
                else f.steps.Add(new Step { pre = pre, post = post });
                if (f.steps.Count == 0) l.files.Remove(f);
                l.undone = false;
            }
            Save(l);
        }

        // which request touched which file last, and when (a run's snapshot leaves out files another request wrote meanwhile)
        static readonly Dictionary<string, (long req, DateTime at)> touched = new();
        // the edit-tool writes waiting for their PostToolUse: (session, file) → (request, content before)
        static readonly Dictionary<(string session, string rel), (long req, string pre)> pending = new();

        /// PreToolUse of an edit tool or a shell command (any thread): the content of each file it is about to write.
        public static void BeforeTool(string session, string chat, long req, string title, IEnumerable<string> fullPaths)
        {
            if (req == 0) return;
            var l = Open(req, chat, title);
            foreach (var full in fullPaths)
            {
                var rel = Rel(full); if (rel == null) continue;
                var pre = Put(Read(rel));
                lock (gate) { pending[(session, rel)] = (req, pre); touched[rel] = (req, DateTime.UtcNow); }
            }
        }

        /// PostToolUse (any thread): the files after the tool — each a step of its request.
        public static void AfterTool(string session, IEnumerable<string> fullPaths)
        {
            foreach (var full in fullPaths)
            {
                var rel = Rel(full); if (rel == null) continue;
                (long req, string pre) p;
                lock (gate) { if (!pending.TryGetValue((session, rel), out p)) continue; pending.Remove((session, rel)); touched[rel] = (p.req, DateTime.UtcNow); }
                var l = Of(p.req); if (l != null) AddStep(l, rel, p.pre, Put(Read(rel)));
            }
        }

        /// The request is over (main thread): writes whose PostToolUse never came (a refused or failed tool) are closed with the file as it is now.
        public static void End(long req)
        {
            List<string> open;
            lock (gate) open = shells.Where(kv => kv.Value.req == req).Select(kv => kv.Key).ToList();
            foreach (var session in open) AfterShell(session);
            List<KeyValuePair<(string session, string rel), (long req, string pre)>> left;
            lock (gate) left = pending.Where(kv => kv.Value.req == req).ToList();
            foreach (var kv in left)
            {
                lock (gate) pending.Remove(kv.Key);
                if (Of(req) is Log l) AddStep(l, kv.Key.rel, kv.Value.pre, Put(Read(kv.Key.rel)));
            }
        }

        // ── `run` calls ──
        public sealed class RunScope { public long req; public string chat, before; public DateTime at; public Dictionary<string, string> scenes, scenesPre; public bool acts = true; }
        const string RunRef = "refs/flexlab/agent-run";

        /// Before a `run` call of a request (main thread): a snapshot of the project and copies of the open scenes.
        /// scenes: false — files on disk only (a shell command).
        public static RunScope BeginRun(long req, string chat, string title, bool scenes = true)
        {
            if (req == 0) return null;
            try
            {
                Open(req, chat, title);
                if (scenes) DoneGate.Before(req);   // what is already broken in the open scenes isn't this request's doing
                if (scenes && !EditorApplication.isPlayingOrWillChangePlaymode) AssetDatabase.SaveAssets();   // assets changed in memory are on disk in both snapshots
                AgentContext.AgentActs++;   // what this run changes is the agent's, not the person's
                return new RunScope { req = req, chat = chat, at = DateTime.UtcNow, before = Autosave.Checkpoint(RunRef, "before a FlexLab AI step", scenes: false), scenes = scenes ? SceneTexts() : null, scenesPre = scenes ? ScenesBefore() : null };
            }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] request changes: " + e.Message); return null; }
        }

        /// Files on disk only, without counting what changes meanwhile as the agent's (the person may work too): an outside agent's
        /// own edits between its calls (AgentTurns). `before` a snapshot taken now, or one kept over a script reload.
        public static RunScope BeginFiles(long req, string chat, string title, string before = null, DateTime? at = null)
        {
            if (req == 0) return null;
            try { Open(req, chat, title); return new RunScope { req = req, chat = chat, at = at ?? DateTime.UtcNow, acts = false, before = before ?? Autosave.Checkpoint(RunRef, "before an outside agent's step", scenes: false) }; }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] request changes: " + e.Message); return null; }
        }

        /// After the call: what it changed — files on disk (snapshot against snapshot) and the open scenes in memory.
        /// Returns a note for the agent when it changed scene objects another working chat is editing (its scene changes are undone then).
        public static string EndRun(RunScope s)
        {
            if (s == null) return null;
            // Unity publishes scene changes a frame later: the run's own still count as the agent's then
            if (s.acts) EditorApplication.delayCall += () => EditorApplication.delayCall += () => AgentContext.AgentActs = Math.Max(0, AgentContext.AgentActs - 1);
            if (Of(s.req) is not Log l) return null;
            string busy = null;
            try
            {
                if (s.scenes != null && !EditorApplication.isPlayingOrWillChangePlaymode) AssetDatabase.SaveAssets();
                var scenesAfter = s.scenes != null ? SceneTexts() : new Dictionary<string, string>();
                // scene objects: two chats never change one object at once — the objects this run changed are this chat's until its request ends
                var mine = new List<(string key, string name)>(); var theirs = new List<(string name, string holder)>(); var checkObjs = new List<(string scene, string id)>();
                foreach (var kv in scenesAfter)
                    if (s.scenes != null && s.scenes.TryGetValue(kv.Key, out var copy0) && copy0 != kv.Value)
                        foreach (var (id, name) in ChangedObjects(Get(copy0), Get(kv.Value)))
                        {
                            var key = kv.Key + "#" + id;
                            if (AgentMcp.ObjectHolder(key, s.chat) is string h) theirs.Add((name, h)); else mine.Add((key, name));
                            checkObjs.Add((kv.Key, id));
                        }
                if (theirs.Count > 0)
                {   // undo this run's scene changes when it was one quick call (nothing the person did meanwhile is lost); else only say so
                    bool undo = (DateTime.UtcNow - s.at).TotalSeconds < 3;
                    if (undo) foreach (var kv in scenesAfter)
                        if (s.scenes.TryGetValue(kv.Key, out var copy1) && copy1 != kv.Value && Get(copy1) is byte[] back) { File.WriteAllBytes(project + kv.Key, back); Reload(kv.Key); }
                    var holder = theirs[0].holder;
                    busy = $"Another FlexLab AI chat (its task: “{LiveAgent.TitleOf(holder)}”) is changing {string.Join(", ", theirs.Select(t => t.name).Distinct())} in the scene right now. " +
                        (undo ? "Your run's scene changes were undone (files it wrote stay). " : "Your run changed them anyway — tell the person. ") +
                        "Don't change those objects now and don't wait or poll: do the other parts of your task, write down the exact change you will make to them, " +
                        "then end your turn saying what is left. FlexLab continues you automatically when that chat finishes.";
                    LiveAgent.WaitFor(s.chat, holder, theirs[0].name);
                    FlexLog.Log($"[live] FlexLab AI scene objects {string.Join(", ", theirs.Select(t => t.name))}: chat {s.chat} refused (another chat holds them)" + (undo ? ", its scene changes undone" : ""));
                    if (undo) { scenesAfter = SceneTexts(); mine.Clear(); }
                }
                foreach (var m in mine) AgentMcp.ClaimObject(m.key, m.name, s.chat);
                if (theirs.Count == 0 && Problems(checkObjs) is string bad) busy = bad;
                foreach (var kv in scenesAfter)
                    if (s.scenes != null && s.scenes.TryGetValue(kv.Key, out var copy) && copy != kv.Value)
                    {
                        AddStep(l, kv.Key, s.scenesPre != null && s.scenesPre.TryGetValue(kv.Key, out var pre) ? pre : copy, kv.Value);
                        lock (gate) touched[kv.Key] = (s.req, DateTime.UtcNow);
                        // a change by code that Unity didn't mark: marked now, so it is saved with the scene and not lost
                        var sc = SceneManager.GetSceneByPath(kv.Key); if (sc.IsValid() && !sc.isDirty) EditorSceneManager.MarkSceneDirty(sc);
                    }
                var after = Autosave.Checkpoint(RunRef, "after a FlexLab AI step", scenes: false);
                if (s.before == null || after == null || s.before == after) return busy;
                var root = Autosave.Root;
                var o = Autosave.Git(root, null, $"-c core.quotePath=false diff-tree -r --no-renames {s.before} {after}").outp;
                foreach (var line in o.Split('\n'))
                {
                    var t = line.Split('\t'); if (t.Length < 2 || !t[0].StartsWith(":")) continue;
                    var a = t[0].Split(' '); if (a.Length < 5) continue;
                    var rel = Rel(Path.Combine(root, t[1])); if (rel == null) continue;
                    if (scenesAfter.ContainsKey(rel) || (s.scenes?.ContainsKey(rel) ?? false)) continue;   // open scenes: their copies above
                    lock (gate) if (touched.TryGetValue(rel, out var tw) && tw.req != s.req && tw.at >= s.at) continue;   // another request wrote it meanwhile
                    AddStep(l, rel, FromGit(a[2]), FromGit(a[3]));
                    lock (gate) touched[rel] = (s.req, DateTime.UtcNow);
                }
            }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] request changes: " + e.Message); }
            return busy;
        }

        /// What a run broke on the objects it changed: missing scripts and references that point at nothing — said in its result at once.
        static string Problems(List<(string scene, string id)> objs)
        {
            var gos = new List<GameObject>();
            foreach (var (scene, id) in objs.Take(30))
            {
                if (!GlobalObjectId.TryParse($"GlobalObjectId_V1-2-{AssetDatabase.AssetPathToGUID(scene)}-{id}-0", out var gid)) continue;
                if (GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid) is GameObject go && go) gos.Add(go);
            }
            var found = Broken(gos, null);
            return found.Count == 0 ? null : "FlexLab found problems on the objects this run changed — fix them:\n" + string.Join("\n", found.Distinct().Take(10).Select(f => "- " + f));
        }

        /// Missing scripts and references that point at nothing on these objects ("where: what"); `where` prefixes each (a prefab's path).
        public static List<string> Broken(IEnumerable<GameObject> gos, string where)
        {
            var found = new List<string>();
            foreach (var go in gos)
            {
                if (!go) continue;
                var path = (where != null ? where + " › " : "") + global::Hot.PathOf(go);
                if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go) > 0) found.Add($"{path}: a missing script (a component whose script is gone)");
                foreach (var c in go.GetComponents<Component>())
                {
                    if (!c) continue;
                    var it = new SerializedObject(c).GetIterator(); bool enter = true;
                    while (it.Next(enter))
                    {
                        enter = it.propertyType != SerializedPropertyType.String;
                        if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue == null && it.objectReferenceInstanceIDValue != 0)
                            found.Add($"{path}: {c.GetType().Name}.{it.propertyPath} points at a deleted object (Missing)");
                    }
                }
                if (found.Count > 40) break;
            }
            return found;
        }

        /// The scene objects (GameObject fileID → name) whose YAML differs between two copies of a scene: a component counts for its GameObject.
        public static Dictionary<string, string> ChangedObjects(byte[] a, byte[] b)
        {
            var d = new Dictionary<string, string>();
            if (a == null || b == null) return d;
            Dictionary<string, string> Docs(byte[] x)
            {
                var r = new Dictionary<string, string>();
                foreach (var doc in System.Text.Encoding.UTF8.GetString(x).Split("\n--- !u!"))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(doc, @"^(\d+) &(-?\d+)"); if (m.Success) r[m.Groups[1].Value + " " + m.Groups[2].Value] = doc;
                }
                return r;
            }
            var da = Docs(a); var db = Docs(b);
            string Go(string key, string doc)
            {   // a GameObject itself, a component's GameObject, or a prefab instance; scene settings (lighting, navmesh) belong to no object
                var cls = key.Split(' ')[0]; var id = key.Split(' ')[1];
                if (cls == "1" || cls == "1001") return id;
                var g = System.Text.RegularExpressions.Regex.Match(doc, @"m_GameObject: \{fileID: (-?\d+)\}");
                return g.Success && g.Groups[1].Value != "0" ? g.Groups[1].Value : null;
            }
            string Name(string id)
            {
                foreach (var docs in new[] { db, da })
                    if (docs.TryGetValue("1 " + id, out var doc) && System.Text.RegularExpressions.Regex.Match(doc, @"\n  m_Name: (.*)") is var n && n.Success) return n.Groups[1].Value.Trim();
                return da.ContainsKey("1001 " + id) || db.ContainsKey("1001 " + id) ? "a prefab instance" : "object " + id;
            }
            foreach (var key in da.Keys.Union(db.Keys))
            {
                da.TryGetValue(key, out var x); db.TryGetValue(key, out var y);
                if (x == y) continue;
                if (Go(key, y ?? x) is string go && !d.ContainsKey(go)) d[go] = Name(go);
            }
            return d;
        }

        /// Files a chat's requests changed (not rewound) that are still there — what `flexlab commit` takes for that chat.
        public static List<string> FilesOfChat(string chat)
        {
            var set = new HashSet<string>();
            try
            {
                if (Directory.Exists(Dir))
                    foreach (var f in Directory.GetFiles(Dir, "*.json"))
                        if (long.TryParse(Path.GetFileNameWithoutExtension(f), out var req) && Of(req) is Log l && l.chat == chat && !l.undone)
                            foreach (var fl in l.files) if (File.Exists(project + fl.path)) set.Add(fl.path);
            }
            catch { }
            return set.OrderBy(x => x).ToList();
        }

        // shell commands that may write: the snapshot taken before each, by Claude Code session (one command at a time per session)
        static readonly Dictionary<string, RunScope> shells = new();
        /// PreToolUse of a shell command that may write files (main thread).
        public static void BeforeShell(string session, string chat, long req, string title)
        {
            var s = BeginRun(req, chat, title, scenes: false);
            if (s != null) lock (gate) shells[session] = s;
        }
        /// Its PostToolUse (main thread): the files it changed.
        public static void AfterShell(string session)
        {
            RunScope s;
            lock (gate) { if (!shells.TryGetValue(session, out s)) return; shells.Remove(session); }
            EndRun(s);
        }

        static string FromGit(string sha) => sha.Trim('0').Length == 0 ? None : Put(Autosave.GitBytes("cat-file blob " + sha));

        /// The open scenes as Unity would save them now (Edit mode only): project path → content hash.
        static Dictionary<string, string> SceneTexts()
        {
            var d = new Dictionary<string, string>();
            if (EditorApplication.isPlayingOrWillChangePlaymode) return d;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded || string.IsNullOrEmpty(sc.path)) continue;
                var copy = SceneText(sc); if (copy != null) d[sc.path] = Put(copy);
            }
            return d;
        }
        /// What a step's "before" of each open scene is: the file itself when the scene had no unsaved edits (a copy differs from it
        /// in values Unity recomputes on load, like layout-driven anchors), else the copy.
        static Dictionary<string, string> ScenesBefore()
        {
            var d = new Dictionary<string, string>();
            if (EditorApplication.isPlayingOrWillChangePlaymode) return d;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (sc.isLoaded && !string.IsNullOrEmpty(sc.path) && !sc.isDirty && Read(sc.path) is byte[] file) d[sc.path] = Put(file);
            }
            return d;
        }

        static byte[] SceneText(Scene sc)
        {
            try
            {
                var copy = Path.Combine("Temp", "FlexLabRequestScene.unity");
                return EditorSceneManager.SaveScene(sc, copy, true) ? File.ReadAllBytes(copy) : null;
            }
            catch { return null; }
        }

        // ── rewind ──
        public enum Outcome { Restore, Merge, Remove, Conflict, Kept, Nothing }
        public class Plan { public string path; public Outcome what; public byte[] result; public string why; }

        /// The content of a file now: an open scene as it is in memory (with its unsaved edits), anything else from disk.
        static byte[] Current(string rel)
        {
            if (rel.EndsWith(".unity") && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                var sc = SceneManager.GetSceneByPath(rel);
                if (sc.IsValid() && sc.isLoaded && sc.isDirty) return SceneText(sc);
            }
            return Read(rel);
        }

        /// What taking a request back would do, file by file (nothing is changed).
        public static List<Plan> PlanUndo(Log l)
        {
            var list = new List<Plan>();
            foreach (var f in l.files)
            {
                if (f.steps.Count == 0) continue;
                var now = Current(f.path); var nowId = now == null ? None : Hash(now);
                var first = f.steps[0].pre; var last = f.steps[f.steps.Count - 1].post;
                var p = new Plan { path = f.path };
                if (nowId == last)
                {   // nobody changed it since: straight back to before the request
                    p.result = Get(first);
                    if (first != None && p.result == null) { p.what = Outcome.Conflict; p.why = "its earlier content is missing"; }
                    else p.what = first == None ? Outcome.Remove : Outcome.Restore;
                }
                else if (nowId == first) p.what = Outcome.Nothing;   // already as before
                else
                {   // changed since: take each step back on top of what is there now, newest first
                    var x = now; string why = null;
                    for (int i = f.steps.Count - 1; i >= 0 && why == null; i--) x = Back(x, Get(f.steps[i].post), Get(f.steps[i].pre), f.steps[i], out why);
                    if (why != null) { p.what = first == None ? Outcome.Kept : Outcome.Conflict; p.why = first == None ? "changed since it was made" : why; }
                    else if ((x == null ? None : Hash(x)) == nowId) p.what = Outcome.Nothing;   // its changes are out already (undone before)
                    else { p.what = Outcome.Merge; p.result = x; }
                }
                list.Add(p);
            }
            return list;
        }

        /// One step taken back from `now`: three-way merge of now / after the step / before it. Null `why` when it went cleanly.
        static byte[] Back(byte[] now, byte[] post, byte[] pre, Step s, out string why)
        {
            why = null;
            string nowId = now == null ? None : Hash(now);
            if (nowId == s.post) return pre;
            if (nowId == s.pre) return now;
            if (now == null) { why = "deleted since"; return null; }
            if (s.pre == None || s.post == None) { why = "changed since"; return null; }
            if (pre == null || post == null) { why = "its earlier content is missing"; return null; }
            if (Binary(now) || Binary(pre) || Binary(post)) { why = "changed since (not a text file, can't be merged)"; return null; }
            var r = Merge(now, post, pre, out var conflicts);
            if (r == null) why = conflicts > 0 ? "changed since in the same lines" : "couldn't merge";
            return r;
        }

        static bool Binary(byte[] b) { int n = Math.Min(b.Length, 8000); for (int i = 0; i < n; i++) if (b[i] == 0) return true; return false; }

        /// git merge-file: `ours` with the change base → theirs applied. Null on a conflict (their count in `conflicts`) or an error.
        public static byte[] Merge(byte[] ours, byte[] baseText, byte[] theirs, out int conflicts)
        {
            conflicts = 0;
            var tmp = Path.Combine(Dir, "merge"); Directory.CreateDirectory(tmp);
            string a = Path.GetFullPath(Path.Combine(tmp, "ours")), b = Path.GetFullPath(Path.Combine(tmp, "base")), c = Path.GetFullPath(Path.Combine(tmp, "theirs"));
            File.WriteAllBytes(a, ours); File.WriteAllBytes(b, baseText); File.WriteAllBytes(c, theirs);
            var (code, _, _) = Autosave.Git(Path.GetFullPath(tmp), null, $"merge-file -q \"{a}\" \"{b}\" \"{c}\"");
            if (code != 0) { conflicts = Math.Max(code, 0); return null; }
            return File.ReadAllBytes(a);
        }

        /// Do it: write the planned files (conflicts too when `overwrite`, back to before the request), remove what the request
        /// made, reload the open scenes that changed, refresh. A summary for the chat.
        public static string Apply(Log l, List<Plan> plan, bool overwrite)
        {
            // a way back from the undo too (FlexLab → Restore); with autosave on, nothing is taken back without it
            if (!Autosave.Snapshot("before taking back a FlexLab AI request", wait: true) && Autosave.Root.Length > 0)
                return "Nothing was taken back: saving the project as it is now didn't finish (" + Autosave.Last + ") — try again in a moment.";
            var reload = new List<string>(); var done = new List<Plan>(); var kept = new List<Plan>();
            foreach (var p in plan)
            {
                if (p.what == Outcome.Nothing) continue;
                if (p.what is Outcome.Conflict or Outcome.Kept)
                {
                    if (!overwrite) { kept.Add(p); continue; }
                    var f = l.files.First(x => x.path == p.path); p.result = Get(f.steps[0].pre);
                    if (f.steps[0].pre != None && p.result == null) { kept.Add(p); continue; }
                    p.what = p.result == null ? Outcome.Remove : Outcome.Restore;
                }
                try
                {
                    var full = project + p.path;
                    if (p.result == null)
                    {
                        if (File.Exists(full)) File.Delete(full);
                        if (!p.path.EndsWith(".meta") && File.Exists(full + ".meta") && !plan.Any(x => x.path == p.path + ".meta")) File.Delete(full + ".meta");   // its .meta came with it
                    }
                    else { Directory.CreateDirectory(Path.GetDirectoryName(full)); File.WriteAllBytes(full, p.result); }
                    done.Add(p);
                    if (p.path.EndsWith(".unity") && SceneManager.GetSceneByPath(p.path).isLoaded) reload.Add(p.path);
                }
                catch (Exception e) { p.why = e.Message; kept.Add(p); }
            }
            AssetDatabase.Refresh();
            foreach (var path in reload) Reload(path);
            if (kept.Count == 0) l.undone = true;
            Save(l);
            return Summary(done, kept);
        }

        static void Reload(string path)
        {
            var sc = SceneManager.GetSceneByPath(path);
            if (!File.Exists(project + path)) { if (SceneManager.sceneCount > 1) EditorSceneManager.CloseScene(sc, true); return; }
            if (SceneManager.sceneCount == 1) { EditorSceneManager.OpenScene(path, OpenSceneMode.Single); return; }
            bool active = SceneManager.GetActiveScene() == sc;
            EditorSceneManager.CloseScene(sc, true);
            var n = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            if (active) SceneManager.SetActiveScene(n);
        }

        static string Name(string p) => Path.GetFileName(p);

        static string Summary(List<Plan> done, List<Plan> kept)
        {
            var shown = done.Where(p => !p.path.EndsWith(".meta")).ToList();
            var parts = new List<string>();
            if (shown.Count > 0) parts.Add($"Undid {shown.Count} file{(shown.Count == 1 ? "" : "s")}");
            else if (kept.Count == 0) parts.Add("Nothing to undo — its changes are gone already");
            var merged = shown.Where(p => p.what == Outcome.Merge).Select(p => Name(p.path)).ToList();
            if (merged.Count > 0) parts.Add(string.Join(", ", merged) + (merged.Count == 1 ? " kept" : " keep") + " the later edits");
            var removed = shown.Where(p => p.what == Outcome.Remove).Select(p => Name(p.path)).ToList();
            if (removed.Count > 0) parts.Add("removed " + string.Join(", ", removed));
            foreach (var p in kept.Where(p => !p.path.EndsWith(".meta"))) parts.Add($"left {Name(p.path)} as it is: {p.why}");
            return string.Join("; ", parts) + ".";
        }

        /// The confirmation text: what will be undone and what stays.
        public static string Describe(List<Plan> plan)
        {
            var sb = new StringBuilder();
            foreach (var p in plan.Where(p => !p.path.EndsWith(".meta") && p.what != Outcome.Nothing))
                sb.Append("• ").Append(p.path).Append(p.what switch
                {
                    Outcome.Restore => p.path.EndsWith(".unity") ? " — back to before (the scene is saved and reloaded)" : " — back to before",
                    Outcome.Merge => p.path.EndsWith(".unity") ? " — its changes taken out, later edits stay (the scene is saved and reloaded)" : " — its changes taken out, later edits stay",
                    Outcome.Remove => " — removed (it was made by this request)",
                    Outcome.Kept => " — NOT removed: " + p.why,
                    Outcome.Conflict => " — NOT changed: " + p.why,
                    _ => "",
                }).Append('\n');
            return sb.ToString();
        }

        // ── a note for the agent: what the person undid of its earlier work in this chat (goes with the next request) ──
        static string NoteFile(string chat) => Path.Combine(Dir, "note-" + chat + ".txt");   // a file: it outlives script reloads
        public static void Note(string chat, string text) { lock (gate) try { Directory.CreateDirectory(Dir); File.AppendAllText(NoteFile(chat), text + "\n"); } catch { } }
        public static string TakeNote(string chat)
        {
            lock (gate)
                try { var f = NoteFile(chat ?? ""); if (chat == null || !File.Exists(f)) return ""; var n = File.ReadAllText(f).Trim(); File.Delete(f); return n.Length > 0 ? n + "\n\n" : ""; }
                catch { return ""; }
        }

        // ── self-check of the reverse patch (no Unity scene, no agent): `flexlab run --code 'return FlexLab.Live.RequestChanges.SelfTest();'` ──
        public static string SelfTest()
        {
            var dir = "Assets/FlexLabRewindCheck"; var full = project + dir;
            int pass = 0, fail = 0; var log = new StringBuilder();
            void Check(string what, bool ok) { if (ok) pass++; else fail++; log.Append(ok ? "PASS " : "FAIL ").Append(what).Append('\n'); }
            string T(string rel) => File.Exists(project + rel) ? File.ReadAllText(project + rel) : null;
            void W(string rel, string text) { Directory.CreateDirectory(Path.GetDirectoryName(project + rel)); File.WriteAllText(project + rel, text); }
            try
            {
                Directory.CreateDirectory(full);
                string a = dir + "/A.txt", b = dir + "/B.txt", c = dir + "/C.txt", made = dir + "/Made.txt", made2 = dir + "/Made2.txt";   // text, not scripts: no compile
                string Lines(params string[] l) => string.Join("\n", l) + "\n";
                var a0 = Lines("class A {", "  int x = 1;", "  // a", "  // b", "  int y = 2;", "  // c", "  // d", "  int z = 3;", "}");   // edits on touching lines would conflict
                var b0 = Lines("class B {", "  int x = 1;", "}");
                var c0 = Lines("class C {", "  int x = 1;", "}");
                W(a, a0); W(b, b0); W(c, c0);
                var req = -DateTime.Now.Ticks; var l = new Log { req = req, chat = "selftest", title = "self-check" }; lock (gate) logs[req] = l;
                void Edit(string rel, string text) { var pre = Put(Read(rel)); if (text == null) File.Delete(project + rel); else W(rel, text); AddStep(l, rel, pre, Put(Read(rel))); }
                // the "request": edits A (two places), B and C, makes two files; two edits of A in a row become one step
                Edit(a, a0.Replace("int x = 1;", "int x = 10;"));
                Edit(a, T(a).Replace("int z = 3;", "int z = 30;"));
                Edit(b, b0.Replace("int x = 1;", "int x = 10;"));
                Edit(c, c0.Replace("int x = 1;", "int x = 10;"));
                Edit(made, Lines("class Made {}")); Edit(made2, Lines("class Made2 {}"));
                Check("consecutive edits of one file are one step", l.files.First(f => f.path == a).steps.Count == 1);
                // later: the person edits A elsewhere, edits C on the same line, edits Made2
                W(a, T(a).Replace("int y = 2;", "int y = 20;"));
                W(c, T(c).Replace("int x = 10;", "int x = 99;"));
                W(made2, Lines("class Made2 { int mine; }"));
                var plan = PlanUndo(l);
                Outcome O(string rel) => plan.First(p => p.path == rel).what;
                Check("A (changed elsewhere since): merge", O(a) == Outcome.Merge);
                Check("B (unchanged since): restore", O(b) == Outcome.Restore);
                Check("C (same line changed since): conflict", O(c) == Outcome.Conflict);
                Check("Made (made by it, unchanged): remove", O(made) == Outcome.Remove);
                Check("Made2 (made by it, changed since): kept", O(made2) == Outcome.Kept);
                var said = Apply(l, plan, overwrite: false);
                log.Append("summary: ").Append(said).Append('\n');
                Check("A: its edits gone, the later edit stays", T(a) == a0.Replace("int y = 2;", "int y = 20;"));
                Check("B: back to before", T(b) == b0);
                Check("C: untouched (conflict)", T(c) == Lines("class C {", "  int x = 99;", "}"));
                Check("Made: removed", !File.Exists(project + made));
                Check("Made2: kept", T(made2) == Lines("class Made2 { int mine; }"));
                Check("summary names the merge and the conflict", said.Contains("A.txt kept the later edits") && said.Contains("left C.txt as it is"));
                var again = PlanUndo(l);
                Check("a second rewind finds A and B as before already", again.First(p => p.path == a).what == Outcome.Nothing && again.First(p => p.path == b).what == Outcome.Nothing);
                Apply(l, again, overwrite: true);
                Check("overwrite: C back to before", T(c) == c0);
                lock (gate) logs.Remove(req);
                try { File.Delete(FileOf(req)); } catch { }
            }
            catch (Exception e) { fail++; log.Append("FAIL exception: ").Append(e.Message).Append('\n'); }
            finally { try { Directory.Delete(full, true); File.Delete(full + ".meta"); AssetDatabase.Refresh(); } catch { } }
            return log + $"rewind self-check: {pass} passed, {fail} failed";
        }
    }
}
