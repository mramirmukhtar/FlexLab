using System;
using UnityEditor;

namespace FlexLab.Live
{
    /// A script reload or a Play switch freezes Unity for seconds, and keys typed then are lost. While someone types in the chat
    /// or dictates — and for a few seconds after, to press Send — script reloads wait, and so do the agent's Play switches.
    /// A click or scroll in the chat holds them 2 s. A pause to think with an unsent message in the chat's input, or with the cursor
    /// in a text field of another FlexLab window, holds them too — up to 30 s after the last key, so an agent never waits for long.
    [InitializeOnLoad]
    public static class TypingHold
    {
        const double Quiet = 5;   // seconds after the last change of the input or the end of dictation
        const double Think = 30;  // seconds a pause may last with text still being written
        const string LockKey = "FlexLabLive.typingHold";
        static double lastAt = -100, holdSince, editSince = -100; static bool dictating, sent, held, editing;

        public static bool Holding => FlexDictation.Active || EditorApplication.timeSinceStartup - lastAt < Quiet
            || Editing && EditorApplication.timeSinceStartup - Math.Max(lastAt, editSince) < Think;
        // a text is being written in a FlexLab window: the chat's input with an unsent message in it, or any other of its text fields
        static bool Editing
        {
            get
            {
                var w = EditorWindow.focusedWindow;
                if (w == null || w.GetType().Assembly != typeof(TypingHold).Assembly) return false;
                if (w is LiveAgentWindow chat && chat.InInput) return chat.HasDraft;
                return EditorGUIUtility.editingTextField;
            }
        }
        /// How long the hold has lasted without a break (0 when not holding).
        public static double HeldSeconds => held && Holding ? EditorApplication.timeSinceStartup - holdSince : 0;
        /// Why a reload waits, for the agent and the chat.
        public const string Reason = "the person is typing in a FlexLab AI chat (or dictating), and Unity holds script reloads and Play switches until they stop — one would freeze their typing";
        public static void Note() { lastAt = EditorApplication.timeSinceStartup; sent = false; Lock(); }   // the input changed (locked at once, not a frame later)
        public static void Release() { lastAt = editSince = -100; sent = true; }                // sent: nothing more to wait for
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
            if (Editing != editing) { editing = !editing; if (editing) editSince = EditorApplication.timeSinceStartup; }
            if (Holding != held) { held = Holding; holdSince = EditorApplication.timeSinceStartup; }
            if (Holding) Lock(); else Unlock();
        }

        static void Lock()
        {
            if (SessionState.GetBool(LockKey, false)) return;
            SessionState.SetBool(LockKey, true); EditorApplication.LockReloadAssemblies();
        }

        static void Unlock()
        {
            if (!SessionState.GetBool(LockKey, false)) return;
            SessionState.SetBool(LockKey, false); EditorApplication.UnlockReloadAssemblies();
        }
    }
}
