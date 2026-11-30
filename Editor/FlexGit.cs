using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace FlexLab.Live
{
    /// "Save to git": a local commit of everything that is on disk — from the button in FlexLab, from FlexLab AI ("commit"),
    /// from `unity command flexlab commit`. Never a push (pushing is always the person's own step). Works in Play too: files are
    /// committed right away, and what was done in the game (kept objects, values) is committed once more right after Play.
    /// In a room only the host commits (it has everyone's files); guests see the result.
    [InitializeOnLoad]
    public static class FlexGit
    {
        public static bool AfterEveryPlay { get => EditorPrefs.GetBool("FlexLab.Live.GitAfterPlay", false); set => EditorPrefs.SetBool("FlexLab.Live.GitAfterPlay", value); }
        /// The last result: "saved to git: 1a2b3c4 · 5 files".
        public static string Last { get; private set; } = "";
        public static bool Busy => job != null && !job.IsCompleted;
        public static event Action Changed;

        static Task<string> job; static string jobBy;
        const string AfterPlayKey = "FlexLab.Git.AfterPlay";
        static double afterPlayAt;

        static FlexGit()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingPlayMode && AfterEveryPlay) SessionState.SetBool(AfterPlayKey, true);
                if (s == PlayModeStateChange.EnteredEditMode && SessionState.GetBool(AfterPlayKey, false)) afterPlayAt = EditorApplication.timeSinceStartup + 4;
            };
            // after Play Unity may reload scripts — the flag survives in SessionState
            if (!EditorApplication.isPlayingOrWillChangePlaymode && SessionState.GetBool(AfterPlayKey, false)) afterPlayAt = EditorApplication.timeSinceStartup + 4;
        }

        /// Save everything to git. message — the commit text (null: a short list of what changed).
        /// In a room only the host may save to git (everyone has the same files — one commit, not one per person).
        public static bool CanSave => !(LiveSession.Active && !LiveSession.IsHost);

        public static void Save(string message = null, string by = null) => Save(message, null, by);

        /// files — only these (paths from the repository root, as Plan gives them); null — everything in the project.
        public static void Save(string message, List<string> files, string by = null)
        {
            if (!CanSave) { Set("only the host saves to git in a room"); return; }
            if (Busy) { Set("already saving to git…"); return; }
            if (EditorApplication.isPlaying && files == null) SessionState.SetBool(AfterPlayKey, true);   // what is done in the game reaches the scene after Play — commit it then too
            else { AssetDatabase.SaveAssets(); EditorSceneManager.SaveOpenScenes(); }  // everything into files first
            if (EditorApplication.isPlaying) AssetDatabase.SaveAssets();
            var root = Path.GetFullPath("."); var me = LiveSession.Name; var who = by ?? me;   // read here: Unity settings only on the main thread
            jobBy = by;
            Set("saving to git…");
            job = Task.Run(() => Commit(root, message, who, me, files));
        }

        static void Tick()
        {
            if (afterPlayAt > 0 && EditorApplication.timeSinceStartup > afterPlayAt && !EditorApplication.isPlayingOrWillChangePlaymode
                && !EditorApplication.isCompiling && !Busy)
            {   // a few seconds after Play: kept objects and values are in the scene by now
                afterPlayAt = 0; SessionState.SetBool(AfterPlayKey, false);
                Save("FlexLab: after Play");
            }
            if (job == null || !job.IsCompleted) return;
            var r = job.IsFaulted ? "git error: " + job.Exception?.InnerException?.Message : job.Result;
            job = null;
            Set(r);
            if (r.StartsWith("saved to git")) RoomHistory.Mine("committed (" + r.Substring("saved to git: ".Length) + ")", "git");
            if (LiveSession.Active && LiveSession.IsHost)
                LiveSession.Net.Send(new JObject { ["op"] = "git.done", ["text"] = r });
        }

        static void Set(string s) { Last = s; Debug.Log("[flexlab] " + s); Changed?.Invoke(); }

        /// Room messages: the host tells guests what it saved.
        internal static void OnMessage(JObject m)
        {
            if ((string)m["op"] == "git.done") Set("host: " + (string)m["text"]);
        }

        /// Never committed, even without a .gitignore: what Unity, IDEs and the OS regenerate, crash leftovers.
        /// RootDirs only at the project root (a game's own Assets/Build/ folder is not junk); AnyDirs and JunkEnds anywhere.
        static readonly string[] RootDirs = { "Library/", "Temp/", "Obj/", "Logs/", "UserSettings/", "MemoryCaptures/", "Recordings/", "Build/", "Builds/", "Assets/_Recovery/" };
        static readonly string[] AnyDirs = { ".vs/", ".vscode/", ".idea/", ".gradle/", "__pycache__/" };
        static readonly string[] JunkEnds = { ".csproj", ".sln", ".slnx", ".suo", ".user", ".userprefs", ".pidb", ".booproj", ".svd", ".pdb", ".mdb", ".opendb", ".VC.db",
            ".blend1", ".blend1.meta", ".DS_Store", "Thumbs.db", "Desktop.ini", ".pyc", "Assets/_Recovery.meta" };
        /// path — from the repository root or the project root.
        public static bool Junk(string path)
        {
            var p = "/" + path.Replace('\\', '/');
            foreach (var d in RootDirs)
            {
                int i = p.IndexOf("/" + d, StringComparison.OrdinalIgnoreCase);
                if (i >= 0 && p.Substring(0, i).IndexOf("/Assets/", StringComparison.OrdinalIgnoreCase) < 0 && p.Substring(0, i).IndexOf("/Packages/", StringComparison.OrdinalIgnoreCase) < 0) return true;
            }
            foreach (var d in AnyDirs) if (p.IndexOf("/" + d, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            foreach (var e in JunkEnds) if (p.EndsWith(e, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        /// The same as git pathspecs, relative to the project root (where "add" runs).
        static string JunkSpecs() => string.Join(" ", RootDirs.Select(d => $"\":(exclude,icase){d}\"")
            .Concat(AnyDirs.Select(d => $"\":(exclude,icase,glob)**/{d}**\""))
            .Concat(JunkEnds.Select(e => e.Contains("/") ? $"\":(exclude,icase){e}\"" : $"\":(exclude,icase,glob)**/*{e}\"")));

        static string Commit(string root, string message, string who, string me, List<string> only = null)
        {
            var top = Autosave.Git(root, null, "rev-parse --show-toplevel");
            if (top.code != 0) return "the project is not in git";
            var dir = top.outp.Trim();
            string spec = null;
            var lit = new Dictionary<string, string> { ["GIT_LITERAL_PATHSPECS"] = "1" };
            if (only != null)
            {   // only the chosen files: add them, commit just them (whatever else is staged stays staged)
                only = only.Where(f => !Junk(f)).ToList();
                if (only.Count == 0) return "nothing chosen";
                spec = Path.Combine(Path.GetTempPath(), "flexlab-commit-files.txt");
                File.WriteAllText(spec, string.Join("\n", only) + "\n");
                var a = Autosave.Git(dir, lit, $"add -A --pathspec-from-file=\"{spec}\"");
                if (a.code != 0) return "git add: " + a.err.Trim();
            }
            else
            {
                var add = Autosave.Git(root, null, "add -A -- . " + JunkSpecs());   // only the Unity project folder, never junk
                if (add.code != 0) return "git add: " + add.err.Trim();
            }
            var files = only ?? Autosave.Git(dir, null, "diff --cached --name-only").outp.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            string hash = null;
            if (files.Count > 0)
            {
                var names = files.Select(Path.GetFileNameWithoutExtension).Where(n => !n.EndsWith(".meta")).Distinct().Take(4);
                var text = string.IsNullOrWhiteSpace(message) ? $"FlexLab: {string.Join(", ", names)}{(files.Count > 4 ? $" and {files.Count - 4} more" : "")}" : message.Trim();
                if (who != null && who != me) text += $"\n\nAsked by {who} in the FlexLab room";
                var msgFile = Path.Combine(Path.GetTempPath(), "flexlab-commit-msg.txt");
                File.WriteAllText(msgFile, text);
                var c = spec != null ? Autosave.Git(dir, lit, $"commit -F \"{msgFile}\" --pathspec-from-file=\"{spec}\"") : Autosave.Git(dir, null, $"commit -F \"{msgFile}\"");
                if (c.code != 0) return "git commit: " + (c.err + c.outp).Trim().Split('\n').Last();
                hash = Autosave.Git(dir, null, "rev-parse --short HEAD").outp.Trim();
            }
            return hash != null ? $"saved to git: {hash} · {files.Count} file{(files.Count == 1 ? "" : "s")}" : "nothing new to save";
        }

        // ── what to commit: the changes in points ──
        public class Item { public string title; public List<string> files = new(); public bool on = true; }
        public class Plan { public List<Item> items = new(); public string message = "", note = ""; }

        /// The changes of the project, grouped by what was done (FlexLab AI names them; without it — by folder). Any thread.
        /// chat — the last lines of the FlexLab AI chat (what was asked and done), so the points speak the person's words.
        public static Plan MakePlan(string root, string chat, string claude, bool windows, List<string> unsavedScenes)
        {
            var plan = new Plan();
            var top = Autosave.Git(root, null, "rev-parse --show-toplevel");
            if (top.code != 0) { plan.note = "the project is not in git"; return plan; }
            var dir = top.outp.Trim();
            var st = Autosave.Git(root, null, "status --porcelain=v1 -z --untracked-files=all -- .");
            var changed = new List<string>(); var parts = st.outp.Split('\0');
            for (int i = 0; i < parts.Length; i++)
            {
                var e = parts[i]; if (e.Length < 4) continue;
                if (!Junk(e.Substring(3))) changed.Add(e.Substring(3));
                if (e[0] == 'R' || e[0] == 'C') { i++; if (i < parts.Length && parts[i].Length > 0 && !Junk(parts[i])) changed.Add(parts[i]); }   // the old name too
            }
            var rel = Path.GetFullPath(root).Length > dir.Length ? Path.GetFullPath(root).Substring(dir.Length).Trim('/', '\\').Replace('\\', '/') : "";
            foreach (var sc in unsavedScenes) { var p = (rel.Length > 0 ? rel + "/" : "") + sc; if (!changed.Contains(p)) changed.Add(p); }
            if (changed.Count == 0) { plan.note = "nothing to commit"; return plan; }
            var set = new HashSet<string>(changed);
            string Meta(string f) => set.Contains(f + ".meta") ? f + ".meta" : null;

            if (!string.IsNullOrEmpty(claude))
            {
                var stat = Autosave.Git(root, null, "diff HEAD --stat=120 -- .").outp;
                var diff = Autosave.Git(root, null, "diff HEAD -U1 -- \"*.cs\"").outp;
                if (diff.Length > 9000) diff = diff.Substring(0, 9000) + "\n…";
                var list = string.Join("\n", changed.Where(f => !f.EndsWith(".meta") || !set.Contains(f.Substring(0, f.Length - 5))).Take(250));
                var prompt = "Group the uncommitted changes of a Unity game project into points for a commit. The developer ticks which points to commit.\n" +
                    "Points: 1–8, by what was DONE (a mechanic, a fix, a tweak, a new model…), short plain words a game developer understands, in the language of the chat " +
                    "(English if there is no chat), e.g. \"Barrel bounces 3× farther\". Every file goes into exactly one point (use the exact paths). Then one short commit message for all of it.\n" +
                    "Answer ONLY with JSON: {\"items\":[{\"title\":\"…\",\"files\":[\"path\"]}],\"message\":\"…\"}\n\n" +
                    "Changed files:\n" + list + "\n\nSummary:\n" + stat + "\n\nCode diff (part):\n" + diff + "\n\nThe chat (last messages):\n" + (string.IsNullOrWhiteSpace(chat) ? "(none)" : chat);
                var answer = LiveAgent.Quick(claude, root, prompt, windows);
                try
                {
                    var j = JObject.Parse(answer.Substring(answer.IndexOf('{'), answer.LastIndexOf('}') - answer.IndexOf('{') + 1));
                    foreach (var it in j["items"])
                    {
                        var item = new Item { title = ((string)it["title"] ?? "").Trim() };
                        foreach (var f in it["files"].Select(x => ((string)x ?? "").Trim()))
                            if (set.Remove(f)) { item.files.Add(f); var m = Meta(f); if (m != null && set.Remove(m)) item.files.Add(m); }
                        if (item.files.Count > 0 && item.title.Length > 0) plan.items.Add(item);
                    }
                    plan.message = ((string)j["message"] ?? "").Trim();
                }
                catch { plan.items.Clear(); set = new HashSet<string>(changed); plan.note = "FlexLab AI didn't answer — grouped by folder"; }
            }
            else plan.note = "grouped by folder (FlexLab AI needs Claude Code to name the points)";

            // a new folder's .meta goes with the files inside it
            bool FolderMeta(string f) => f.EndsWith(".meta") && changed.Any(x => x.StartsWith(f.Substring(0, f.Length - 5) + "/"));
            // what is left: by folder (a file with its .meta)
            foreach (var g in set.Where(f => !FolderMeta(f) && !(f.EndsWith(".meta") && set.Contains(f.Substring(0, f.Length - 5)))).GroupBy(f => Path.GetDirectoryName(f.EndsWith(".meta") ? f.Substring(0, f.Length - 5) : f)?.Replace('\\', '/') ?? ""))
            {
                var item = new Item { title = plan.items.Count > 0 && set.Count < 12 ? "Other changes" : (g.Key.Length > 0 ? g.Key : "(project root)") };
                foreach (var f in g) { item.files.Add(f); var m = Meta(f); if (m != null) item.files.Add(m); }
                var same = plan.items.FirstOrDefault(x => x.title == item.title);
                if (same != null) same.files.AddRange(item.files); else plan.items.Add(item);
            }
            foreach (var fm in set.Where(FolderMeta).ToList())
            {
                var folder = fm.Substring(0, fm.Length - 5) + "/";
                (plan.items.FirstOrDefault(i => i.files.Any(f => f.StartsWith(folder))) ?? plan.items.FirstOrDefault())?.files.Add(fm);
            }
            return plan;
        }
    }
}
