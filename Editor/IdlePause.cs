using UnityEditor;
using UnityEditorInternal;

namespace FlexLab.Live
{
    /// The game in Play is paused while nobody needs it, so an idle game doesn't heat the machine:
    /// - while FlexLab AI works but isn't checking in the game (it thinks or edits) — after 10 s without a check;
    /// - while nobody works and Unity isn't in front — after 60 s.
    /// Never while a check runs, while FlexLab AI enters or leaves Play, or while the person has the Game view in front
    /// (they play). A check resumes the game (the same pause FlexLab keeps between checks), and so does the person coming
    /// back to the Game view. The person's own Pause is never undone.
    [InitializeOnLoad]
    static class IdlePause
    {
        static double next, needed;

        static IdlePause()
        {
            needed = EditorApplication.timeSinceStartup;   // a script reload is no reason to pause at once
            if (!UnityEngine.Application.isBatchMode) EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += _ => needed = EditorApplication.timeSinceStartup;
        }

        static bool Ours { get => SessionState.GetBool(AgentMcp.PausedKey, false); set => SessionState.SetBool(AgentMcp.PausedKey, value); }

        static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now < next) return;
            next = now + 0.5;
            if (!EditorApplication.isPlaying || EditorApplication.isCompiling) return;
            bool active = InternalEditorUtility.isApplicationActive;
            var fw = EditorWindow.focusedWindow;
            bool playing = active && fw != null && fw.GetType().Name == "GameView";   // the person has the game in front
            bool working = AgentMcp.CheckBusy || Hot.HotReload.CheckRunning || AgentPlay.Busy;
            if (playing || working) needed = now;
            if (EditorApplication.isPaused)
            {   // ours, and the person came back to the game: go on
                if (Ours && playing) { EditorApplication.isPaused = false; Ours = false; }
                return;
            }
            double idle = LiveAgent.Busy ? 10 : active ? double.MaxValue : 60;
            if (now - needed > idle) { EditorApplication.isPaused = true; Ours = true; }
        }
    }
}
