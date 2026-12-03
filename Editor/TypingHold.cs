using System;
using UnityEditor;

namespace FlexLab.Live
{
    /// A script reload or a Play switch freezes Unity for seconds, and keys typed then are lost. While someone types in the chat
    /// or dictates — and for a few seconds after, to press Send — script reloads wait, and so do the agent's Play switches.
    [InitializeOnLoad]
    public static class TypingHold
    {
        const double Quiet = 5;   // seconds after the last change of the input or the end of dictation
        const string LockKey = "FlexLabLive.typingHold";
        static double lastAt = -100; static bool dictating, sent;

        public static bool Holding => FlexDictation.Active || EditorApplication.timeSinceStartup - lastAt < Quiet;
        public static void Note() { lastAt = EditorApplication.timeSinceStartup; sent = false; }   // the input changed
        public static void Release() { lastAt = -100; sent = true; }                // sent: nothing more to wait for

        /// Run now, or once typing has stopped.
        public static void When(Action a)
        {
            if (!Holding) { a(); return; }
            void Wait() { if (Holding) return; EditorApplication.update -= Wait; a(); }
            EditorApplication.update += Wait;
        }

        static TypingHold()
        {
            Unlock();   // a lock left by the previous domain
            EditorApplication.update += Tick;
        }

        static void Tick()
        {
            if (dictating && !FlexDictation.Active && !sent) Note();   // the last words are in: time to read and send them
            dictating = FlexDictation.Active;
            if (Holding) { if (!SessionState.GetBool(LockKey, false)) { SessionState.SetBool(LockKey, true); EditorApplication.LockReloadAssemblies(); } }
            else Unlock();
        }

        static void Unlock()
        {
            if (!SessionState.GetBool(LockKey, false)) return;
            SessionState.SetBool(LockKey, false); EditorApplication.UnlockReloadAssemblies();
        }
    }
}
