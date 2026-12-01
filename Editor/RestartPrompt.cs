using System.IO;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// "Game restart needed": a small window with a 10-second countdown, then the game restarts by itself at the same spot
    /// (HotState) with the Scene view camera where it was. "Not now" keeps playing (the agent is told to wait). Shown when an edit
    /// needs a restart and when the agent asks for one; the person's own "Restart the game" button restarts right away.
    [InitializeOnLoad]
    public class RestartPrompt : EditorWindow
    {
        const float Seconds = 12;
        const string CamKey = "FlexLab.Live.SceneCam";
        static string lastStatus = "";
        double until; string why = "";

        static RestartPrompt()
        {
            EditorApplication.update += Watch;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredPlayMode) EditorApplication.delayCall += RestoreCamera; };
        }

        /// A new "RESTART" result while the game runs → ask (once per edit).
        static double nextLook;
        static void Watch()
        {
            if (!EditorApplication.isPlaying) { lastStatus = ""; return; }
            if (EditorApplication.timeSinceStartup < nextLook) return;   // the status is a file: look twice a second, not every frame
            nextLook = EditorApplication.timeSinceStartup + 0.5;
            var first = Hot.HotReload.StatusText().Split('\n')[0];
            if (first == lastStatus) return;
            lastStatus = first;
            if (first.Contains(" RESTART ")) Ask("A code change needs it.");
        }

        /// Show the countdown (the agent's `flexlab restart` comes here too).
        public static void Ask(string reason)
        {
            if (!EditorApplication.isPlaying) return;
            if (Application.isBatchMode) { RestartNow(); return; }   // no one to ask (tests, CI): restart without a window on someone's screen
            var w = HasOpenInstances<RestartPrompt>() ? GetWindow<RestartPrompt>() : CreateInstance<RestartPrompt>();
            w.why = reason; w.until = EditorApplication.timeSinceStartup + Seconds;
            w.titleContent = new GUIContent("FlexLab");
            var main = EditorGUIUtility.GetMainWindowPosition();
            var size = new Vector2(340, 150);
            w.position = new Rect(main.center.x - size.x / 2, main.y + 120, size.x, size.y);
            w.minSize = w.maxSize = size;
            w.ShowUtility();
        }

        /// Restart now: remember the Scene view camera, then the usual state-keeping restart.
        public static void RestartNow()
        {
            SaveCamera();
            Directory.CreateDirectory(Path.GetDirectoryName(Hot.HotReload.RestartFile));
            File.WriteAllText(Hot.HotReload.RestartFile, "");
            if (HasOpenInstances<RestartPrompt>()) GetWindow<RestartPrompt>().Close();
        }

        void Cancel()
        {
            Hot.HotReload.Report("RESTART", "the person postponed the restart (busy in the game) — don't restart now; ask them or try again later", new string[0]);
            lastStatus = Hot.HotReload.StatusText().Split('\n')[0];   // not this edit again
            Close();
        }

        void Update()
        {
            if (!EditorApplication.isPlaying) { Close(); return; }
            if (EditorApplication.timeSinceStartup >= until) { RestartNow(); return; }
            Repaint();
        }

        void OnGUI()
        {
            Init();
            float W = position.width, H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);
            int left = Mathf.Max(0, Mathf.CeilToInt((float)(until - EditorApplication.timeSinceStartup)));
            // short: there are only 10 seconds to read it
            // one short sentence: there are only a few seconds to read it
            GUI.Label(new Rect(18, 16, W - 36, 30), "New code needs a restart", new GUIStyle(sTitle) { fontSize = 19 });
            var bar = new Rect(18, 62, W - 36 - 50, 5);
            Box(bar, field, 3);
            Box(new Rect(bar.x, bar.y, bar.width * Mathf.Clamp01((float)((until - EditorApplication.timeSinceStartup) / Seconds)), bar.height), accent, 3);
            GUI.Label(new Rect(bar.xMax + 6, bar.y - 12, 40, 28), left.ToString(), new GUIStyle(sTitle) { fontSize = 20, alignment = TextAnchor.MiddleRight });
            GUI.Label(new Rect(18, bar.yMax + 6, W - 36, 16), "You'll be back where you were.", new GUIStyle(sSideSub) { fontSize = 11 });
            float bw = (W - 36 - 10) / 2;
            if (Pill(new Rect(18, H - 50, bw, 34), "Restart now", true)) RestartNow();
            if (Pill(new Rect(18 + bw + 10, H - 50, bw, 34), "✕  Not now", false)) Cancel();
        }

        // ── the Scene view camera stays where it was ──
        static void SaveCamera()
        {
            var sv = SceneView.lastActiveSceneView;
            if (!sv) return;
            SessionState.SetString(CamKey, JsonUtility.ToJson(new Cam { pivot = sv.pivot, rotation = sv.rotation, size = sv.size, ortho = sv.orthographic }));
        }
        static void RestoreCamera()
        {
            var j = SessionState.GetString(CamKey, "");
            if (j.Length == 0) return;
            SessionState.EraseString(CamKey);
            var c = JsonUtility.FromJson<Cam>(j); var sv = SceneView.lastActiveSceneView;
            if (!sv) return;
            sv.orthographic = c.ortho; sv.pivot = c.pivot; sv.rotation = c.rotation; sv.size = c.size; sv.Repaint();
        }
        [System.Serializable] class Cam { public Vector3 pivot; public Quaternion rotation; public float size; public bool ortho; }
    }
}
