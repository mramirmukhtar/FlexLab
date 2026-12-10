using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FlexLab.Live
{
    /// Before the agent says it is done (the Stop hook, once per answer): what the request left broken that it may not have seen —
    /// the project not compiling, missing scripts and Missing references in the prefabs and open scenes it changed, a scene it changed
    /// left unsaved, errors from the scripts it touched logged during the request. Null when there is nothing.
    static class DoneGate
    {
        public static string Audit(string session)
        {
            var (chat, req, _) = LiveAgent.RequestOf(session, null);
            if (chat == null || req == 0) return null;
            var log = RequestChanges.Of(req);
            var files = log?.files.Select(f => f.path).ToList() ?? new List<string>();
            var notes = new List<string>();
            bool playing = EditorApplication.isPlayingOrWillChangePlaymode;
            if (!playing && EditorUtility.scriptCompilationFailed) notes.Add("the project doesn't compile (run with no code shows the errors)");
            // missing scripts and references: only those this request added (what was broken before it isn't its doing)
            foreach (var p in files.Where(p => p.EndsWith(".prefab")).Take(20))
            {
                var root = AssetDatabase.LoadAssetAtPath<GameObject>(p);
                if (root) notes.AddRange(New(req, p, RequestChanges.Broken(PrefabObjects(root), p)));
            }
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var sc = SceneManager.GetSceneAt(i);
                if (!sc.isLoaded || !files.Contains(sc.path)) continue;
                notes.AddRange(New(req, sc.path, RequestChanges.Broken(SceneObjects(sc), sc.path)));
                if (!playing && sc.isDirty) notes.Add($"{sc.path} has unsaved changes — save it (EditorSceneManager.SaveScene)");
            }
            // errors from the scripts it changed — only those logged after the script's last change (a fixed one isn't reported)
            var touched = new HashSet<string>(files.Where(p => p.EndsWith(".cs")));
            long Changed(string p) { try { return System.IO.File.GetLastWriteTime(p).Ticks + TimeSpan.TicksPerSecond * 2; } catch { return 0; } }
            var since = touched.ToDictionary(p => p, p => Math.Max(req, Changed(p)));
            var errs = AgentContext.Errors.Where(e => since.TryGetValue(e.loc.Substring(0, e.loc.LastIndexOf(':')), out var t) && e.at >= t).GroupBy(e => e.text).ToList();
            foreach (var g in errs.Take(4)) notes.Add($"logged during this request, from a script you changed: {Cut(g.Key)} — {g.Last().loc}" + (g.Count() > 1 ? $" ×{g.Count()}" : ""));
            notes = notes.Distinct().ToList();
            if (notes.Count == 0) return null;
            return "FlexLab checked what this request changed and found:\n" + string.Join("\n", notes.Take(12).Select(n => "- " + n)) + (notes.Count > 12 ? $"\n- … {notes.Count - 12} more" : "") +
                "\nFix these before you finish (or, if one is really meant, say so in your answer). Then reply in the language the person writes in, in a line or two about this fix only: your answer before this note, and any question in it, are already in the chat — don't repeat them (a question you asked stays open).";
        }

        // what was already broken when the request first touched a scene or prefab: request → path → notes
        static long baseReq;
        static readonly Dictionary<string, HashSet<string>> baseline = new();

        static IEnumerable<GameObject> SceneObjects(Scene sc) => sc.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Transform>(true)).Select(t => t.gameObject).Take(4000);
        static IEnumerable<GameObject> PrefabObjects(GameObject root) => root.GetComponentsInChildren<Transform>(true).Select(t => t.gameObject).Take(2000);

        /// Before a step of a request that may change the open scenes (a `run`, a `set`; main thread): what is broken in them now.
        public static void Before(long req)
        {
            if (req == 0 || EditorApplication.isPlayingOrWillChangePlaymode) return;
            try
            {
                if (req != baseReq) { baseReq = req; baseline.Clear(); }
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var sc = SceneManager.GetSceneAt(i);
                    if (sc.isLoaded && sc.path.Length > 0 && !baseline.ContainsKey(sc.path))
                        baseline[sc.path] = new HashSet<string>(RequestChanges.Broken(SceneObjects(sc), sc.path));
                }
            }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] done check: " + e.Message); }
        }

        // the notes that weren't there before the request; with no record of before (a prefab), each says it may be older
        static IEnumerable<string> New(long req, string path, List<string> now)
        {
            if (req == baseReq && baseline.TryGetValue(path, out var was)) return now.Where(n => !was.Contains(n));
            return now.Select(n => n + " (it may have been broken before this request — if so, say so instead of fixing it)");
        }

        static string Cut(string s) => s.Length > 200 ? s.Substring(0, 200) + "…" : s;
    }
}
