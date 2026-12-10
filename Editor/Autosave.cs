using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// Autosave to git without touching your work: a snapshot of all project files (like `git add -A`, respecting .gitignore and Git LFS)
    /// is written to a hidden ref refs/flexlab/autosave/<name> through its own temporary index; branch, index and commits stay as they are.
    /// Every N minutes if something changed, and also on leaving Play, restart, connection loss, closing Unity.
    /// "Restore" in the FlexLab window (RestorePanel): the saved moments, what changed in each, restore a file or everything.
    [InitializeOnLoad]
    public static class Autosave
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Live.Autosave", true); set => EditorPrefs.SetBool("FlexLab.Live.Autosave", value); }
        public static int Minutes { get => EditorPrefs.GetInt("FlexLab.Live.AutosaveMinutes", 2); set => EditorPrefs.SetInt("FlexLab.Live.AutosaveMinutes", Math.Max(1, value)); }
        public static string Last { get; private set; } = "";
        public static string Ref => "refs/flexlab/autosave/" + Safe(LiveSession.Name);
        static string Safe(string s) => new string((s ?? "me").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-').ToLowerInvariant() is var r && r.Length > 0 ? r : "me";

        static double nextAt; static Task<bool> running; static string root, gitDir;

        static Autosave()
        {
            nextAt = EditorApplication.timeSinceStartup + 60;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredEditMode) Request("left Play"); };
            EditorApplication.projectChanged += () => changed = true;
            ObjectChangeEvents.changesPublished += (ref ObjectChangeEventStream _) => changed = true;   // scene edits
            EditorApplication.quitting += () => { if (Enabled) Snapshot("closing Unity", wait: true); };
        }

        public static bool SaveScenes { get => EditorPrefs.GetBool("FlexLab.Live.AutosaveScenes", true); set => EditorPrefs.SetBool("FlexLab.Live.AutosaveScenes", value); }

        /// Unsaved scenes go into the snapshot as copies — the person's scene files are never written by FlexLab (it once saved a
        /// room's runaway duplicates into the real scene). Prefabs / ScriptableObjects in memory are saved, as Unity does anyway.
        /// Returns (path in the repo, copy on disk) for each unsaved open scene.
        static List<(string path, string copy)> SceneCopies()
        {
            var l = new List<(string, string)>();
            if (!SaveScenes || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || !FindRepo()) return l;
            try
            {
                AssetDatabase.SaveAssets();
                for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.isDirty || !sc.isLoaded || string.IsNullOrEmpty(sc.path)) continue;
                    var copy = "Temp/FlexLabAutosave" + i + ".unity";
                    if (!UnityEditor.SceneManagement.EditorSceneManager.SaveScene(sc, copy, true)) continue;
                    var rel = Path.GetRelativePath(root, Path.GetFullPath(sc.path)).Replace('\\', '/');
                    l.Add((rel, Path.GetFullPath(copy)));
                }
            }
            catch (Exception e) { FlexLog.LogWarning("[live] scene autosave: " + e.Message); }
            return l;
        }

        static double dirtySince = -1;
        static void HostSaveSoon()
        {
            // Room host: teammates' scene edits live in its memory; 30 s after changes they go into a snapshot (outside Play) — the scene file stays the person's to save.
            if (!SaveScenes || !LiveSession.Active || !LiveSession.IsHost || EditorApplication.isPlayingOrWillChangePlaymode) { dirtySince = -1; return; }
            bool dirty = false;
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++) dirty |= UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).isDirty;
            if (!dirty) { dirtySince = -1; return; }
            if (dirtySince < 0) { dirtySince = EditorApplication.timeSinceStartup; return; }
            if (EditorApplication.timeSinceStartup - dirtySince < 30) return;
            dirtySince = -1; Snapshot("room edits");   // into the snapshot, not into the scene file
        }

        static bool changed = true;   // a project file or an open scene changed since the last timed snapshot (no git scan otherwise)

        static void Tick()
        {
            HostSaveSoon();
            if (!Enabled || EditorApplication.timeSinceStartup < nextAt) return;
            nextAt = EditorApplication.timeSinceStartup + Minutes * 60;
            // not while compiling or while FlexLab AI works (it keeps its own per-request snapshots; a whole-project git scan then only slows it)
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || LiveAgent.Busy) { nextAt = EditorApplication.timeSinceStartup + 10; return; }
            if (!changed) return;
            changed = false;
            Snapshot("every " + Minutes + " min");
        }

        /// Snapshot now (in the background), e.g. before a risky action or on connection loss.
        public static void Request(string reason) { if (Enabled) Later.Run(() => Snapshot(reason)); }

        /// With `wait`: true only when the project is saved (or had nothing new) within 30 s — a restore must not go on without it.
        public static bool Snapshot(string reason, bool wait = false)
        {
            if (running != null && !running.IsCompleted) { if (!wait || !running.Wait(30000)) return false; }
            if (!FindRepo()) return false;
            var copies = reason != "closing Unity" ? SceneCopies() : new List<(string, string)>();
            var who = LiveSession.Name; var reff = Ref;
            var task = Task.Run(() =>
            {
                try { var r = Make(reason, who, reff, copies); if (r != null) Last = r; return r == null || !r.Contains("error"); }
                catch (Exception e) { Last = "error: " + e.Message; return false; }
            });
            running = task;
            return wait && task.Wait(30000) && task.Result;
        }

        static bool FindRepo()
        {
            if (root != null) return root.Length > 0;
            var (code, outp, _) = Git(Path.GetFullPath("."), null, "rev-parse --show-toplevel --absolute-git-dir");
            var lines = outp.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (code != 0 || lines.Length < 2) { root = ""; Last = "project is not in git, autosave is off"; return false; }
            root = lines[0]; gitDir = lines[1];
            return true;
        }

        static string Index => Path.Combine(gitDir, "flexlab-autosave.index");
        /// The git root of the project ("" when it isn't in git): Diff paths are relative to it.
        public static string Root => FindRepo() ? root : "";

        // ── checkpoints for "Revert this request" (FlexLab AI): the same kind of snapshot, under its own hidden ref ──
        public const string AgentRef = "refs/flexlab/agent";

        /// The whole project right now (unsaved scenes as copies), as a commit under reff. Null if the project isn't in git.
        /// scenes: false — files on disk only (no copies of unsaved scenes, no saving of assets).
        public static string Checkpoint(string reff, string reason, bool scenes = true)
        {
            if (!FindRepo()) return null;
            if (running != null && !running.IsCompleted) running.Wait(30000);
            var copies = scenes ? SceneCopies() : new List<(string, string)>();
            try { Make(reason, LiveSession.Name, reff, copies); } catch (Exception e) { FlexLog.LogWarning("[flexlab] checkpoint: " + e.Message); return null; }
            var c = Git(root, null, "rev-parse -q --verify " + reff).outp.Trim();
            return c.Length >= 40 ? c : null;
        }

        /// Back to a checkpoint: files changed since come back, files added since go away, open scenes reload from the restored files.
        /// Everything since that moment is undone — the agent's work and anything else changed meanwhile. A summary line.
        public static string RevertTo(string commit)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "leave Play first";
            var now = Checkpoint("refs/flexlab/agent-now", "before revert");   // the current state, to see what differs
            if (now == null) return "the project isn't in git — nothing to revert to";
            var changed = new List<string>(); var added = new List<string>();
            foreach (var l in Git(root, null, $"diff --name-status --no-renames {commit} {now}").outp.Split('\n'))
            {
                var t = l.Split('\t'); if (t.Length < 2) continue;
                (t[0].StartsWith("A") ? added : changed).Add(t[1]);
            }
            if (changed.Count + added.Count == 0) return "nothing changed since then";
            if (changed.Count > 0)
            {   // through a separate index: the person's real index and branch stay as they are
                var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(gitDir, "flexlab-revert.index"), ["GIT_LITERAL_PATHSPECS"] = "1" };
                var list = Path.Combine(gitDir, "flexlab-revert.paths"); File.WriteAllText(list, string.Join("\n", changed));
                var r = Git(root, env, $"checkout {commit} --pathspec-from-file=\"{list}\" -- ");
                if (r.code != 0) return "couldn't restore: " + r.err.Trim();
            }
            foreach (var f in added) try { File.Delete(Path.Combine(root, f)); } catch { }
            // open scenes that changed: reload them from the restored files (their in-memory state is the agent's)
            var project = Path.GetFullPath(".");
            var touched = new HashSet<string>(changed.Concat(added).Select(f => Path.GetRelativePath(project, Path.Combine(root, f)).Replace('\\', '/')));
            AssetDatabase.Refresh();
            var setup = UnityEditor.SceneManagement.EditorSceneManager.GetSceneManagerSetup();
            if (setup.Any(s => touched.Contains(s.path)))
            {
                var keep = setup.Where(s => File.Exists(s.path)).ToArray();
                if (keep.Length > 0) UnityEditor.SceneManagement.EditorSceneManager.RestoreSceneManagerSetup(keep);
            }
            return $"reverted: {changed.Count} file(s) restored, {added.Count} removed";
        }

        const int MaxChain = 300;
        static string Make(string reason, string who, string reff, List<(string path, string copy)> copies)
        {
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Index, ["GIT_AUTHOR_NAME"] = "FlexLab (" + who + ")", ["GIT_AUTHOR_EMAIL"] = "flexlab@local",
                ["GIT_COMMITTER_NAME"] = "FlexLab (" + who + ")", ["GIT_COMMITTER_EMAIL"] = "flexlab@local" };
            if (!File.Exists(Index)) Git(root, env, "read-tree HEAD");      // first time: from the current commit (after that only what changed)
            var add = Git(root, env, "add -A -- .");
            if (add.code != 0) return "git add error: " + add.err.Trim();
            // unsaved scenes: their in-memory state (a copy), in place of the file on disk
            foreach (var (path, copy) in copies)
            {
                var hash = Git(root, env, "hash-object -w -- \"" + copy + "\"").outp.Trim();
                if (hash.Length >= 40) Git(root, env, $"update-index --add --cacheinfo 100644,{hash},\"{path}\"");
            }
            var tree = Git(root, env, "write-tree").outp.Trim();
            if (tree.Length == 0) return null;
            var prev = Git(root, null, "rev-parse -q --verify " + reff).outp.Trim();
            if (prev.Length > 0 && Git(root, null, "rev-parse " + prev + "^{tree}").outp.Trim() == tree) return null;   // nothing changed
            var head = Git(root, null, "rev-parse -q --verify HEAD").outp.Trim();
            var branch = Git(root, null, "rev-parse --abbrev-ref HEAD").outp.Trim();
            // a ref's chain stays short: past MaxChain snapshots a new chain starts (from the current commit), so the old snapshots are
            // no longer reachable and git's own gc frees them — .git doesn't grow forever
            if (prev.Length > 0 && int.TryParse(Git(root, null, $"rev-list --count --max-count={MaxChain} {prev}").outp.Trim(), out var n) && n >= MaxChain) prev = "";
            var parents = (prev.Length > 0 ? " -p " + prev : "") + (head.Length > 0 && prev.Length == 0 ? " -p " + head : "");
            var msg = $"FlexLab autosave · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · {reason} · branch {branch} @ {(head.Length > 7 ? head.Substring(0, 7) : head)}";
            var commit = Git(root, env, "commit-tree " + tree + parents + " -m \"" + msg.Replace("\"", "'") + "\"").outp.Trim();
            if (commit.Length == 0) return "commit-tree error";
            Git(root, null, "update-ref -m \"" + reason.Replace("\"", "'") + "\" " + reff + " " + commit);
            return $"{DateTime.Now:HH:mm:ss} saved ({reason})";
        }

        // ── git ──
        public static (int code, string outp, string err) Git(string dir, Dictionary<string, string> env, string args, byte[] stdoutBytes = null)
        {
            // core.quotePath=false everywhere: file lists name non-ASCII files as they are, not as "Assets/\320\242.cs" (quotes break Path.* on Windows)
            var psi = new ProcessStartInfo(FlexSetup.Git, "-c core.quotePath=false " + args) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
            if (env != null) foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            AddPath(psi);
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } return (-1, "", "git didn't finish in 2 minutes (waiting for a password or a hook?)"); }
            return (p.ExitCode, o.Result, e.Result);
        }

        // On Mac, Unity starts without the terminal PATH, so git-lfs from Homebrew would not be found.
        static void AddPath(ProcessStartInfo psi)
        {
            if (Application.platform != RuntimePlatform.OSXEditor) return;
            var path = psi.EnvironmentVariables["PATH"] ?? "";
            foreach (var d in new[] { "/opt/homebrew/bin", "/usr/local/bin" }) if (!path.Split(':').Contains(d)) path += ":" + d;
            psi.EnvironmentVariables["PATH"] = path;
        }

        internal static byte[] GitBytes(string args)
        {
            var psi = new ProcessStartInfo(FlexSetup.Git, args) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            AddPath(psi);
            using var p = Process.Start(psi);
            var err = p.StandardError.ReadToEndAsync();   // read, or a long error output blocks git
            using var ms = new MemoryStream();
            var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
            if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } return null; }
            copy.Wait(5000);
            return p.ExitCode == 0 ? ms.ToArray() : null;
        }

        // ── restore ──
        /// A moment the project was saved: when, why, and the files that changed since the save before it (status A/M/D, path).
        public class Moment { public string commit, when, why; public List<(string st, string path)> files = new(); }

        /// The saves under reff (Ref; read it on the main thread), newest first, each with what changed since the one before; a save that changed nothing is left out.
        public static List<Moment> History(string reff, int max = 200)
        {
            var list = new List<Moment>();
            if (!FindRepo()) return list;
            var o = Git(root, null, $"log -n {max} --no-renames --name-status --format=%x01%H%x09%ci%x09%s {reff} --").outp;
            foreach (var block in o.Split('\x01'))
            {
                var lines = block.Split('\n');
                if (!lines[0].Contains('\t')) continue;
                var a = lines[0].Split('\t');
                var m = new Moment { commit = a[0], when = a[1], why = a.Length > 2 ? a[2] : "" };
                foreach (var l in lines.Skip(1)) { var t = l.Split('\t'); if (t.Length >= 2 && t[0].Length > 0) m.files.Add((t[0].Substring(0, 1), t[1].Trim())); }
                if (m.files.Count > 0) list.Add(m);
            }
            return list;
        }

        /// How a snapshot differs from what is on disk now (project files only).
        public static List<(string status, string path)> Diff(string commit)
        {
            // Compare with a fresh snapshot (through the same temporary index): new files not in git show up too.
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Index };
            if (!File.Exists(Index)) Git(root, env, "read-tree HEAD");
            Git(root, env, "add -A -- .");
            var now = Git(root, env, "write-tree").outp.Trim();
            var o = Git(root, null, "diff --name-status --no-renames " + commit + " " + now + " --").outp;
            return o.Split('\n').Where(l => l.Contains('\t')).Select(l => l.Split('\t')).Select(a => (a[0], a[1])).ToList();
        }

        /// Restore a file from a snapshot (Git LFS aware: the content, not the pointer). Index and branch stay as they are.
        public static bool RestoreFile(string commit, string path)
        {
            var bytes = GitBytes("cat-file --filters " + commit + ":\"" + path + "\"");
            var full = Path.Combine(root, path);
            if (bytes == null)
            {
                // deleted only when the snapshot really has no such file: a failed read (Git LFS, a timeout) leaves it as it is
                var ls = Git(root, null, "ls-tree --name-only " + commit + " -- \"" + path + "\"");
                if (ls.code != 0 || ls.outp.Trim().Length > 0) return false;
                if (File.Exists(full)) { File.Delete(full); return true; }
                return false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, bytes);
            return true;
        }
    }

    /// "Restore", inline in the FlexLab window under its buttons: the moments the project was saved automatically, each with what
    /// changed then; open one to restore a file as it was at that moment, or everything (asks first). The project as it is now is
    /// saved before any restore, so a restore can be undone from the same list.
    public class RestorePanel
    {
        const string NotSaved = "Nothing was restored: saving your project as it is now didn't finish (see the line at the top) — try again in a moment.";
        EditorWindow host; Task<List<Autosave.Moment>> loading; List<Autosave.Moment> moments;
        int shown = 10; string open, done = ""; float height = 160; bool allFiles;

        public void Start(EditorWindow w) { host = w; done = ""; Load(); EditorApplication.update += Poll; }
        public void Stop() => EditorApplication.update -= Poll;
        void Load()
        {
            if (Autosave.Root.Length == 0) { moments = new List<Autosave.Moment>(); return; }   // the git root is found here, on the main thread
            var reff = Autosave.Ref; loading = Task.Run(() => Autosave.History(reff));
        }
        void Poll()
        {
            if (loading == null || !loading.IsCompleted) return;
            moments = loading.IsFaulted ? new List<Autosave.Moment>() : loading.Result; loading = null;
            if (host) host.Repaint();
        }

        static string When(string iso)
        {
            if (!DateTime.TryParse(iso, out var t)) return iso;
            var day = t.Date == DateTime.Today ? "today" : t.Date == DateTime.Today.AddDays(-1) ? "yesterday" : t.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture);
            return day + " " + t.ToString("HH:mm");
        }
        /// Why the save was made, as one small word.
        static string Why(string msg)
        {
            var p = msg.Split('·'); var r = p.Length > 2 ? p[2].Trim() : msg;
            return r.StartsWith("every ") ? "" : r == "left Play" ? "after Play" : r == "closing Unity" ? "Unity closed" : r == "by hand" ? "by hand"
                : r.StartsWith("before restoring") ? "before a restore" : r == "room edits" ? "team" : r;
        }
        static List<(string st, string path)> Shown(Autosave.Moment m) { var l = m.files.Where(f => !f.path.EndsWith(".meta")).ToList(); return l.Count > 0 ? l : m.files; }
        /// "3 files: Player.cs, Level.unity +1"
        static string Summary(Autosave.Moment m)
        {
            var f = Shown(m); var names = f.Take(2).Select(x => FlexSystem.FileName(x.path));
            return (f.Count == 1 ? "1 file: " : f.Count + " files: ") + string.Join(", ", names) + (f.Count > 2 ? " +" + (f.Count - 2) : "");
        }

        /// Draws the panel at (x, y), w wide; returns its bottom.
        public float Inline(float x, float y, float w)
        {
            FlexUI.Box(new Rect(x, y, w, height), FlexUI.field, 12); FlexUI.Frame(new Rect(x, y, w, height), FlexUI.line, 12);
            float y0 = y; x += 14; w -= 28; y += 12;
            GUI.Label(new Rect(x, y, w, 22), "Restore", new GUIStyle(FlexUI.sTitle) { fontSize = 14 });
            float nw = FlexUI.PillWidth("Save now", 20);
            if (FlexUI.Pill(new Rect(x + w - nw, y - 2, nw, 26), "Save now", false, "Save the project as it is now, to come back to later")) { Autosave.Snapshot("by hand", wait: true); Load(); }
            y += 26;
            var about = new GUIStyle(FlexUI.sSideSub) { fontSize = 11, wordWrap = true };
            const string aboutText = "Go back to how the project was at an earlier moment — if something broke and you hadn't committed.";
            float ah = about.CalcHeight(new GUIContent(aboutText), w);
            GUI.Label(new Rect(x, y, w, ah), aboutText, about);
            y += ah + 10;

            var say = new GUIStyle(FlexUI.sMuted) { fontSize = 12, wordWrap = true };
            if (Autosave.Root.Length == 0) { GUI.Label(new Rect(x, y, w, 34), "This project isn't in git, so nothing is saved automatically.", say); y += 36; }
            else if (moments == null) { GUI.Label(new Rect(x, y, w, 20), "Reading the saves…", say); y += 24; }
            else if (moments.Count == 0) { GUI.Label(new Rect(x, y, w, 34), $"No saves yet — the first one appears within {Autosave.Minutes} min.", say); y += 36; }
            else
            {
                for (int i = 0; i < Mathf.Min(shown, moments.Count); i++) y = Row(x, y, w, moments[i]);
                if (moments.Count > shown)
                {
                    y += 4;
                    var more = "Show more"; float mw = FlexUI.PillWidth(more, 24);
                    if (FlexUI.Pill(new Rect(x, y, mw, 26), more, false, "Show 10 older moments")) shown += 10;
                    y += 30;
                }
            }
            if (done.Length > 0)
            {
                var ds = new GUIStyle(FlexUI.sSideSub) { fontSize = 11, wordWrap = true, normal = { textColor = FlexUI.green } };
                float dh = ds.CalcHeight(new GUIContent(done), w);
                GUI.Label(new Rect(x, y + 4, w, dh), done, ds); y += dh + 6;
            }
            y += 12;
            if (FlexUI.Paint && Mathf.Abs(y - y0 - height) > 0.5f) { height = y - y0; if (host) host.Repaint(); }
            return y0 + height;
        }

        /// One moment: its time and what changed then; open, its files (each restorable) and "Restore everything to this moment".
        float Row(float x, float y, float w, Autosave.Moment m)
        {
            bool isOpen = open == m.commit;
            var head = new Rect(x - 6, y, w + 12, 34);
            bool hov = FlexUI.Over(head);
            if (isOpen) FlexUI.Box(head, FlexUI.sel, 8); else if (hov) FlexUI.Box(head, FlexUI.hover, 8);
            FlexUI.IconChevron(new Rect(x - 4, y + 9, 16, 16), hov || isOpen ? FlexUI.text : FlexUI.muted, isOpen);
            var ts = new GUIStyle(FlexUI.sSideTitle) { fontSize = 12, alignment = TextAnchor.MiddleLeft };
            var when = When(m.when); float tw = ts.CalcSize(new GUIContent(when)).x + 2;
            GUI.Label(new Rect(x + 16, y, tw, 34), when, ts);
            var why = Why(m.why); var ws = new GUIStyle(FlexUI.sSideSub) { fontSize = 10, alignment = TextAnchor.MiddleRight, normal = { textColor = FlexUI.faint } };
            float ww = why.Length > 0 ? ws.CalcSize(new GUIContent(why)).x + 2 : 0;
            if (ww > 0) GUI.Label(new Rect(x + w - ww, y, ww, 34), why, ws);
            var ss = new GUIStyle(FlexUI.sSideSub) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
            float sx = x + 16 + tw + 10, sw = x + w - (ww > 0 ? ww + 10 : 0) - sx;
            if (sw > 30) GUI.Label(new Rect(sx, y, sw, 34), FlexUI.Fit(Summary(m), ss, sw), ss);
            EditorGUIUtility.AddCursorRect(head, MouseCursor.Link);
            if (GUI.Button(head, new GUIContent("", isOpen ? "Hide the files" : "What changed then, and restore it"), GUIStyle.none)) { open = isOpen ? null : m.commit; allFiles = false; }
            y += 36;
            if (!isOpen) return y;

            // its files: what happened to each at that moment, and a button to get that version back
            var files = Shown(m);
            foreach (var (st, path) in allFiles ? files : files.Take(8))
            {
                var r = new Rect(x + 16, y, w - 16, 28);
                var (tag, c, tip) = st == "A" ? ("added", FlexUI.green, "Made at this moment") : st == "D" ? ("deleted", FlexUI.bad, "Deleted at this moment — restoring it deletes it now")
                    : ("edited", FlexUI.warn, "Changed at this moment — restoring it puts this version back");
                var tgs = new GUIStyle(FlexUI.sBtn) { fontSize = 10, alignment = TextAnchor.MiddleCenter, normal = { textColor = c } };
                var tr = new Rect(r.x, r.y + 6, 52, 16);
                FlexUI.Box(tr, new Color(c.r, c.g, c.b, 0.15f), 8);
                GUI.Label(tr, new GUIContent(tag, tip), tgs);
                var one = w < 360 ? "Restore" : "Restore this file"; float ow = FlexUI.PillWidth(one, 18);   // narrow: the file name keeps its room
                var name = FlexSystem.FileName(path); var ns = new GUIStyle(FlexUI.sSideTitle) { fontSize = 11, alignment = TextAnchor.MiddleLeft };
                float nx = tr.xMax + 8, nmw = r.xMax - ow - 8 - nx;
                GUI.Label(new Rect(nx, r.y, nmw, r.height), new GUIContent(FlexUI.Fit(name, ns, nmw), path), ns);
                if (FlexUI.Pill(new Rect(r.xMax - ow, r.y + 3, ow, 22), one, false, $"Put {name} back as it was {When(m.when)} (your version now is saved first)"))
                {
                    if (!Autosave.Snapshot("before restoring a file", wait: true)) done = NotSaved;
                    else if (!Autosave.RestoreFile(m.commit, path)) done = $"Couldn't read {name} from that moment (git: {Autosave.Last}) — nothing was changed.";
                    else
                    {
                        if (m.files.Any(f => f.path == path + ".meta")) Autosave.RestoreFile(m.commit, path + ".meta");
                        done = $"{name} is back as it was {When(m.when)}. Your version from before is saved too (the newest moment).";
                    }
                    AssetDatabase.Refresh();
                    Load(); open = null;
                    GUIUtility.ExitGUI();
                }
                y += 30;
            }
            if (files.Count > 8 && !allFiles)
            {
                var more = $"Show all {files.Count} files"; float mw = FlexUI.PillWidth(more, 24);
                if (FlexUI.Pill(new Rect(x + 16, y + 2, mw, 24), more, false, "List every file that changed at this moment")) allFiles = true;
                y += 30;
            }
            var all = "Restore everything to this moment"; float aw = Mathf.Min(w - 16, FlexUI.PillWidth(all, 28));
            if (FlexUI.Pill(new Rect(x + 16, y + 4, aw, 28), FlexUI.Fit(all, FlexUI.sBtn, aw - 20), false, $"Every file goes back to how it was {When(m.when)} (asks first)"))
            {
                var diff = Autosave.Diff(m.commit);
                if (diff.Count == 0) done = $"The project is already the same as {When(m.when)}.";
                else if (EditorUtility.DisplayDialog("Restore everything?", $"Every file goes back to how it was {When(m.when)}: {diff.Count(d => !d.path.EndsWith(".meta"))} file(s) change.\n\nYour project as it is now is saved first, so you can undo this from the same list.", "Restore everything", "Cancel"))
                {
                    if (!Autosave.Snapshot("before restoring everything", wait: true)) done = NotSaved;
                    else
                    {
                        var failed = diff.Where(d => !Autosave.RestoreFile(m.commit, d.path) && !(d.status == "A" && !File.Exists(Path.Combine(Autosave.Root, d.path)))).Select(d => d.path).ToList();
                        done = failed.Count == 0 ? $"Everything is back as it was {When(m.when)}. Your project from before is saved too (the newest moment)."
                            : $"Back as it was {When(m.when)}, except {failed.Count} file(s) git couldn't read (left as they are): {string.Join(", ", failed.Take(5).Select(FlexSystem.FileName))}{(failed.Count > 5 ? ", …" : "")}. Your project from before is saved too.";
                    }
                    AssetDatabase.Refresh();
                    Load(); open = null;
                }
                GUIUtility.ExitGUI();
            }
            return y + 40;
        }
    }
}
