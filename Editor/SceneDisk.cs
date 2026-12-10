using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FlexLab.Live
{
    /// A shell command of FlexLab AI that changes an open scene's file (git checkout/restore/merge of `Game.unity`) made Unity
    /// stop on "The open scene(s) have been modified externally — Reload?" and wait for a click. After each of its shell commands
    /// the open scenes whose files changed are opened again from disk here, before Unity asks — what Reload would do.
    /// Edits in the editor that weren't saved yet are kept aside first in Library/FlexLabLive/scene-backups.
    [InitializeOnLoad]
    static class SceneDisk
    {
        static readonly Dictionary<string, DateTime> seen = new();   // scene path → file time when it was opened or saved

        static SceneDisk()
        {
            EditorSceneManager.sceneOpened += (s, _) => Note(s);
            EditorSceneManager.sceneSaved += Note;
            EditorApplication.delayCall += () => { for (int i = 0; i < SceneManager.sceneCount; i++) Note(SceneManager.GetSceneAt(i)); };
        }

        static void Note(Scene s)
        {
            if (string.IsNullOrEmpty(s.path) || !File.Exists(s.path)) return;
            seen[s.path] = File.GetLastWriteTimeUtc(s.path);
        }

        /// After a shell command of the agent (main thread): open again the scenes it changed on disk.
        public static void Check()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;   // in Play the scene isn't the file; Unity asks after Play
            var changed = new List<(Scene s, bool active)>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (!s.isLoaded || string.IsNullOrEmpty(s.path) || !File.Exists(s.path)) continue;
                var t = File.GetLastWriteTimeUtc(s.path);
                if (seen.TryGetValue(s.path, out var was) && t != was) changed.Add((s, s == SceneManager.GetActiveScene()));
                else if (!seen.ContainsKey(s.path)) seen[s.path] = t;
            }
            if (changed.Count == 0) return;
            bool single = SceneManager.sceneCount == 1;
            foreach (var (s, active) in changed)
            {
                var path = s.path;
                try
                {
                    if (s.isDirty)
                    {   // unsaved edits in the editor: kept aside, not lost
                        var dir = Path.Combine("Library", "FlexLabLive", "scene-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                        Directory.CreateDirectory(dir);
                        EditorSceneManager.SaveScene(s, Path.Combine(dir, Path.GetFileName(path)), true);
                    }
                    if (single) EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    else
                    {
                        EditorSceneManager.CloseScene(s, true);
                        var n = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                        if (active) SceneManager.SetActiveScene(n);
                    }
                    AssetDatabase.ImportAsset(path);
                    seen[path] = File.GetLastWriteTimeUtc(path);
                    FlexLog.Log("[live] FlexLab AI changed " + path + " on disk: opened it again" + (s.isDirty ? " (unsaved edits kept in Library/FlexLabLive/scene-backups)" : ""));
                }
                catch (Exception e) { FlexLog.LogWarning("[live] couldn't open " + path + " again: " + e.Message); }
            }
        }
    }
}
