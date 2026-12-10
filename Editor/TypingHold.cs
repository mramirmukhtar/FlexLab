using System;
using UnityEditor;

namespace FlexLab.Live
{
    /// A script reload or a Play switch freezes Unity for seconds, and keys typed then are lost. While someone types in the chat
    /// or dictates — and for a few seconds after, to press Send — script reloads wait, and so do the agent's Play switches.
    /// A click or scroll in the chat holds them 2 s.
    [InitializeOnLoad]
    public static class TypingHold
    {
        const double Quiet = 5;   // seconds after the last change of the input or the end of dictation
        const string LockKey = "FlexLabLive.typingHold";
        static double lastAt = -100, holdSince; static bool dictating, sent, held;

        public static bool Holding => FlexDictation.Active || EditorApplication.timeSinceStartup - lastAt < Quiet;
        /// How long the hold has lasted without a break (0 when not holding).
        public static double HeldSeconds => held && Holding ? EditorApplication.timeSinceStartup - holdSince : 0;
        /// Why a reload waits, for the agent and the chat.
        public const string Reason = "the person is typing in a FlexLab AI chat (or dictating), and Unity holds script reloads and Play switches until they stop — one would freeze their typing";
        public static void Note() { lastAt = EditorApplication.timeSinceStartup; sent = false; }   // the input changed
        public static void Release() { lastAt = -100; sent = true; }                // sent: nothing more to wait for
        /// A click or scroll in the chat: a reload waits 2 s more (not the 5 s of typing), so it doesn't freeze the window mid-use.
        public static void Touch() { var t = EditorApplication.timeSinceStartup - Quiet + 2; if (t > lastAt) lastAt = t; }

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
            if (Holding != held) { held = Holding; holdSince = EditorApplication.timeSinceStartup; }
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
