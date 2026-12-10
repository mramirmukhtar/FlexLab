using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using static FlexLab.Live.FlexUI;

namespace FlexLab.Live
{
    /// "Game restart needed": a small window with a 12-second countdown, then the game restarts by itself at the same spot
    /// (HotState) with the Scene view camera where it was. "Not now" keeps playing: the agent goes on, told its checks run on the
    /// old code, and the prompt comes back once at its next `run` (or the person's next edit that needs a restart).
    /// The countdown is a static editor timer (not the window's Update): it runs out with Unity unfocused, behind a maximized view
    /// or with the window gone; the window only shows it. A utility window: above the main window in every layout, never modal.
    /// Only in a Play the person started: in the Play an agent started for its checks nobody is playing, and its next `run`
    /// restarts Play by itself before the check (AgentMcp), so there is no window.
    [InitializeOnLoad]
    public class RestartPrompt : EditorWindow
    {
        const float Seconds = 12;
        const string CamKey = "FlexLab.Live.SceneCam";
        static string lastStatus = "";
        static double deadline;          // > 0: counting down to a restart
        static string why = "", what = "";
        static bool closing;             // our own Close (restart, Not now): not the person closing the window
        /// The person said "Not now": what the game still runs old ("Start() of HUD"), until Play is left or restarted.
        public static string Postponed { get; private set; }
        static bool reasked;             // the agent's next run brought it back once for this postponement

        static RestartPrompt()
        {
            EditorApplication.update += Watch;
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.EnteredPlayMode) EditorApplication.delayCall += RestoreCamera;
                if (s == PlayModeStateChange.ExitingPlayMode) { deadline = 0; Postponed = null; reasked = false; }   // leaving Play applies it anyway
            };
        }

        /// A new "RESTART" result while the game runs → ask (once per edit); the countdown runs out here, whatever the window does.
        static double nextLook;
        static string layout;   // the maximized views while counting down
        static void Watch()
        {
            if (!EditorApplication.isPlaying) { lastStatus = ""; deadline = 0; return; }
            var now = EditorApplication.timeSinceStartup;
            if (deadline > 0)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                if (TypingHold.Holding) deadline = System.Math.Max(deadline, now + 1);   // not while someone types in the chat: it freezes Unity
                if (now >= deadline) { RestartNow(); return; }
            }
            if (now < nextLook) return;   // the status is a file: look twice a second, not every frame
            nextLook = now + 0.5;
            if (deadline > 0)
            {
                // a maximized view came or went: the main window was rebuilt on top — the prompt is made again above it
                var max = string.Join(",", Resources.FindObjectsOfTypeAll<EditorWindow>().Where(x => x && x.maximized).Select(x => x.GetType().Name));
                if (max != layout && layout != null) { CloseAll(); Show(); }
                layout = max;
            }
            else layout = null;
            var text = Hot.HotReload.StatusText();
            var first = text.Split('\n')[0];
            if (first == lastStatus) return;
            lastStatus = first;
            if (first.Contains(" RESTART ") && !first.Contains("postponed") && !AgentsPlay) Ask(Reason(text));
        }

        // the first RESTART line of the status, short: "Start() of HUD changed — objects already in the game ran the old one"
        static string Reason(string status)
        {
            var line = status.Split('\n').FirstOrDefault(l => l.StartsWith("RESTART: "))?.Substring(9).Trim() ?? "A code change needs it.";
            return line.Length > 110 ? line.Substring(0, 110) + "…" : line;
        }

        /// Show the countdown (the agent's `flexlab restart` comes here too).
        public static void Ask(string reason)
        {
            if (!EditorApplication.isPlaying) return;
            if (Application.isBatchMode || AgentsPlay) { RestartNow(); return; }   // no one to ask (tests, CI, an agent's own Play): restart without a window
            why = reason ?? "";
            var i = why.IndexOf(" changed — ");
            what = i > 0 ? why.Substring(0, i) : "code (" + why.TrimEnd('.') + ")";
            deadline = EditorApplication.timeSinceStartup + Seconds;
            Hot.HotReload.Wake();   // without focus the editor would barely tick (App Nap, throttling): the countdown must still run out
            Show();
        }

        /// Play an agent entered for its checks (FlexLab leaves it when the agent's request ends), not one the person is playing.
        static bool AgentsPlay => SessionState.GetBool(AgentPlay.AgentPlayKey, false);

        static void Show()
        {
            var w = HasOpenInstances<RestartPrompt>() ? Resources.FindObjectsOfTypeAll<RestartPrompt>()[0] : CreateInstance<RestartPrompt>();
            w.titleContent = new GUIContent("FlexLab");
            var main = EditorGUIUtility.GetMainWindowPosition();
            var size = new Vector2(360, 170);
            w.minSize = w.maxSize = size;
            w.position = new Rect(main.center.x - size.x / 2, main.y + 120, size.x, size.y);
            // Utility: a floating window above the main window on Mac and Windows, not modal, and it doesn't bring Unity in front of
            // another app. When the main window is rebuilt (a view maximized or restored) it can drop behind it: Watch shows it anew then.
            LiveAgentWindow.KeepFocusThrough(w.ShowUtility);   // someone typing in the chat goes on typing there
            w.Repaint();
        }

        /// The agent's `run` in Play: when the person postponed the restart, the prompt comes back once and the result starts with
        /// a line about the old code (the agent is not paused). Null when nothing was postponed.
        public static string AgentRun()
        {
            if (Postponed == null || !EditorApplication.isPlaying) return null;
            if (!reasked && deadline <= 0) { reasked = true; Ask(why); }
            return $"The game still runs the old {Postponed}: the person postponed the restart. Checks of it aren't trustworthy until a restart.";
        }

        /// Restart now: remember the Scene view camera, then the usual state-keeping restart.
        public static void RestartNow()
        {
            deadline = 0; Postponed = null; reasked = false;
            SaveCamera();
            Directory.CreateDirectory(Path.GetDirectoryName(Hot.HotReload.RestartFile));
            File.WriteAllText(Hot.HotReload.RestartFile, "");
            CloseAll();
        }

        static void CloseAll()
        {
            closing = true;
            try { foreach (var w in Resources.FindObjectsOfTypeAll<RestartPrompt>()) w.Close(); } finally { closing = false; }
        }

        static void Cancel(bool close = true)
        {
            deadline = 0; Postponed = what; reasked = false;
            Hot.HotReload.Report("RESTART", "the person postponed the restart (busy in the game) — the game still runs the old " + what, new string[0]);
            lastStatus = Hot.HotReload.StatusText().Split('\n')[0];   // not this edit again
            if (close) CloseAll();
        }

        // the person closed the window itself: "Not now"; Unity dropping it (a layout change) while counting: shown again
        void OnDestroy()
        {
            if (closing || deadline <= 0 || !EditorApplication.isPlaying) return;
            if (focusedWindow == this || mouseOverWindow == this) Cancel(false);
            else EditorApplication.delayCall += () => { if (deadline > 0 && EditorApplication.isPlaying && !HasOpenInstances<RestartPrompt>()) Show(); };
        }

        void Update() { if (!EditorApplication.isPlaying || deadline <= 0) { if (!closing) Close(); return; } Repaint(); }

        void OnGUI()
        {
            Init();
            float W = position.width, H = position.height;
            Box(new Rect(0, 0, W, H), bg, 0);
            var left = deadline - EditorApplication.timeSinceStartup;
            // one short sentence each: there are only a few seconds to read it
            GUI.Label(new Rect(18, 14, W - 36, 30), "New code needs a restart", new GUIStyle(sTitle) { fontSize = 19 });
            GUI.Label(new Rect(18, 44, W - 36, 30), why, new GUIStyle(sSideSub) { fontSize = 11, wordWrap = true });
            var bar = new Rect(18, 84, W - 36 - 50, 5);
            Box(bar, field, 3);
            Box(new Rect(bar.x, bar.y, bar.width * Mathf.Clamp01((float)(left / Seconds)), bar.height), accent, 3);
            GUI.Label(new Rect(bar.xMax + 6, bar.y - 12, 40, 28), Mathf.Max(0, Mathf.CeilToInt((float)left)).ToString(), new GUIStyle(sTitle) { fontSize = 20, alignment = TextAnchor.MiddleRight });
            GUI.Label(new Rect(18, bar.yMax + 6, W - 36, 16), "You'll be back where you were.", new GUIStyle(sSideSub) { fontSize = 11 });
            float bw = (W - 36 - 10) / 2;
            if (Pill(new Rect(18, H - 48, bw, 34), "Restart now", true)) { TypingHold.Release(); RestartNow(); }
            if (Pill(new Rect(18 + bw + 10, H - 48, bw, 34), "✕  Not now", false)) Cancel();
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
