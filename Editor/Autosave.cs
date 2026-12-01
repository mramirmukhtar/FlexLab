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
    /// The "Restore from autosave" window (a button in FlexLab): snapshots, what differs from now, restore a file or everything.
    [InitializeOnLoad]
    public static class Autosave
    {
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Live.Autosave", true); set => EditorPrefs.SetBool("FlexLab.Live.Autosave", value); }
        public static int Minutes { get => EditorPrefs.GetInt("FlexLab.Live.AutosaveMinutes", 2); set => EditorPrefs.SetInt("FlexLab.Live.AutosaveMinutes", Math.Max(1, value)); }
        public static string Last { get; private set; } = "";
        public static string Ref => "refs/flexlab/autosave/" + Safe(LiveSession.Name);
        static string Safe(string s) => new string((s ?? "me").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-').ToLowerInvariant() is var r && r.Length > 0 ? r : "me";

        static double nextAt; static Task running; static string root, gitDir;

        static Autosave()
        {
            nextAt = EditorApplication.timeSinceStartup + 60;
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredEditMode) Request("left Play"); };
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
            catch (Exception e) { Debug.LogWarning("[live] scene autosave: " + e.Message); }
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

        static void Tick()
        {
            HostSaveSoon();
            if (!Enabled || EditorApplication.timeSinceStartup < nextAt) return;
            nextAt = EditorApplication.timeSinceStartup + Minutes * 60;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) { nextAt = EditorApplication.timeSinceStartup + 10; return; }
            Snapshot("every " + Minutes + " min");
        }

        /// Snapshot now (in the background), e.g. before a risky action or on connection loss.
        public static void Request(string reason) { if (Enabled) Later.Run(() => Snapshot(reason)); }

        public static void Snapshot(string reason, bool wait = false)
        {
            if (running != null && !running.IsCompleted) { if (!wait) return; running.Wait(30000); }
            if (!FindRepo()) return;
            var copies = reason != "closing Unity" ? SceneCopies() : new List<(string, string)>();
            var who = LiveSession.Name; var reff = Ref;
            running = Task.Run(() =>
            {
                try { var r = Make(reason, who, reff, copies); if (r != null) Last = r; }
                catch (Exception e) { Last = "error: " + e.Message; }
            });
            if (wait) running.Wait(30000);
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
        public static string Checkpoint(string reff, string reason)
        {
            if (!FindRepo()) return null;
            if (running != null && !running.IsCompleted) running.Wait(30000);
            var copies = SceneCopies();
            try { Make(reason, LiveSession.Name, reff, copies); } catch (Exception e) { Debug.LogWarning("[flexlab] checkpoint: " + e.Message); return null; }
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
            foreach (var l in Git(root, null, $"-c core.quotePath=false diff --name-status --no-renames {commit} {now}").outp.Split('\n'))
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
            var psi = new ProcessStartInfo("git", args) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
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

        static byte[] GitBytes(string args)
        {
            var psi = new ProcessStartInfo("git", args) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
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
        public struct Save { public string commit, when, msg; }

        public static List<Save> List(int max = 100)
        {
            if (!FindRepo()) return new List<Save>();
            var o = Git(root, null, $"log -n {max} --format=%H%x09%ci%x09%s {Ref} --").outp;
            return o.Split('\n').Where(l => l.Contains('\t')).Select(l => l.Split('\t')).Select(a => new Save { commit = a[0], when = a[1], msg = a.Length > 2 ? a[2] : "" }).ToList();
        }

        /// How a snapshot differs from what is on disk now (project files only).
        public static List<(string status, string path)> Diff(string commit)
        {
            // Compare with a fresh snapshot (through the same temporary index): new files not in git show up too.
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Index };
            if (!File.Exists(Index)) Git(root, env, "read-tree HEAD");
            Git(root, env, "add -A -- .");
            var now = Git(root, env, "write-tree").outp.Trim();
            // core.quotePath=false: a non-ASCII name comes as it is, not as "Assets/\320\242.cs" (the quotes break Path.* on Windows)
            var o = Git(root, null, "-c core.quotePath=false diff --name-status --no-renames " + commit + " " + now + " --").outp;
            return o.Split('\n').Where(l => l.Contains('\t')).Select(l => l.Split('\t')).Select(a => (a[0], a[1])).ToList();
        }

        /// Restore a file from a snapshot (Git LFS aware: the content, not the pointer). Index and branch stay as they are.
        public static bool RestoreFile(string commit, string path)
        {
            var bytes = GitBytes("cat-file --filters " + commit + ":\"" + path + "\"");
            var full = Path.Combine(root, path);
            if (bytes == null) { if (File.Exists(full)) { File.Delete(full); return true; } return false; }   // the file was not in the snapshot
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, bytes);
            return true;
        }
    }

    /// "Restore from autosave": a plain list of snapshots, what changed since then, restore a file or everything.
    public class RestoreWindow : EditorWindow
    {
        List<Autosave.Save> saves; int sel = -1; List<(string status, string path)> diff; Vector2 s1, s2;

        static void Open() => GetWindow<RestoreWindow>("Restore").Load();

        public void Load() { saves = Autosave.List(); sel = -1; diff = null; minSize = new Vector2(380, 360); }

        static string When(string iso)
        {
            if (!DateTime.TryParse(iso, out var t)) return iso;
            var day = t.Date == DateTime.Today ? "today" : t.Date == DateTime.Today.AddDays(-1) ? "yesterday" : t.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture);
            return day + " " + t.ToString("HH:mm");
        }
        static string Why(string msg)
        {
            var p = msg.Split('·'); return p.Length > 2 ? p[2].Trim() : msg;
        }

        void OnGUI()
        {
            if (saves == null) Load();
            GUILayout.Space(8);
            GUILayout.Label("Restore from autosave", new GUIStyle(EditorStyles.boldLabel) { fontSize = 15 });
            GUILayout.Label("Project snapshots are made automatically (every 2 min, on leaving Play, on closing Unity). Your git and branch stay as they are.", EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Take a snapshot now", GUILayout.Height(24))) { Autosave.Snapshot("by hand", wait: true); Load(); }
                if (GUILayout.Button("Refresh", GUILayout.Height(24), GUILayout.Width(90))) Load();
            }
            if (saves.Count == 0) { EditorGUILayout.HelpBox(Autosave.Last.Length > 0 ? Autosave.Last : "No snapshots yet. The first one appears in a couple of minutes.", MessageType.Info); return; }
            GUILayout.Space(6);
            GUILayout.Label("1. Pick the moment to go back to:", EditorStyles.boldLabel);
            s1 = EditorGUILayout.BeginScrollView(s1, GUILayout.Height(Mathf.Min(220, position.height * 0.4f)));
            for (int i = 0; i < saves.Count; i++)
                if (GUILayout.Toggle(sel == i, "  " + When(saves[i].when) + "   ·   " + Why(saves[i].msg), "Button", GUILayout.Height(22)) && sel != i) { sel = i; diff = Autosave.Diff(saves[i].commit); }
            EditorGUILayout.EndScrollView();
            if (sel < 0 || diff == null) return;
            GUILayout.Space(6);
            if (diff.Count == 0) { EditorGUILayout.HelpBox("Nothing has changed since then.", MessageType.Info); return; }
            GUILayout.Label($"2. Files changed since {When(saves[sel].when)}: {diff.Count}", EditorStyles.boldLabel);
            s2 = EditorGUILayout.BeginScrollView(s2);
            foreach (var (st, path) in diff.ToList())
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(st == "M" ? "changed" : st == "D" ? "deleted" : st == "A" ? "new" : st, EditorStyles.miniLabel, GUILayout.Width(60));
                    GUILayout.Label(FlexSystem.FileName(path), GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Restore", GUILayout.Width(70)))
                    {
                        Autosave.Snapshot("before restoring a file", wait: true);
                        Autosave.RestoreFile(saves[sel].commit, path); AssetDatabase.Refresh(); diff = Autosave.Diff(saves[sel].commit);
                    }
                }
            EditorGUILayout.EndScrollView();
            if (GUILayout.Button($"Restore everything as it was {When(saves[sel].when)}", GUILayout.Height(30))
                && EditorUtility.DisplayDialog("Restore everything", $"Restore {diff.Count} file(s) to {When(saves[sel].when)}?\nThe current state is saved first, so you can get it back.", "Restore", "Cancel"))
            {
                Autosave.Snapshot("before restoring everything", wait: true);
                foreach (var (_, path) in diff) Autosave.RestoreFile(saves[sel].commit, path);
                AssetDatabase.Refresh(); Load();
            }
        }
    }
}
