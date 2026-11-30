using System;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live.Hot
{
    /// A "player-like" cursor for agent checks: cursor locking doesn't work in batchmode or when Unity has no focus, and games often
    /// accept input only while the cursor is locked. Hot.LockCursor() — game code sees Cursor.lockState = Locked (and changes it
    /// itself, e.g. on Esc); the real cursor is left alone. Hot.LockCursor(false) or the end of Play — everything back as it was.
    static class HotCursor
    {
        static Action undoGet, undoSet;
        static CursorLockMode mode;

        public static void Lock(bool on)
        {
            if (!on) { Release(); return; }
            if (undoGet == null)
            {
                var p = typeof(Cursor).GetProperty("lockState");
                var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
                if (!Detour.Redirect(p.GetGetMethod(), typeof(HotCursor).GetMethod(nameof(Get), flags), out undoGet)) throw new InvalidOperationException("could not swap the cursor: " + Detour.LastError);
                if (!Detour.Redirect(p.GetSetMethod(), typeof(HotCursor).GetMethod(nameof(Set), flags), out undoSet)) { Release(); throw new InvalidOperationException("could not swap the cursor: " + Detour.LastError); }
                EditorApplication.playModeStateChanged += OnPlay;
            }
            mode = CursorLockMode.Locked;
        }

        static void OnPlay(PlayModeStateChange s) { if (s == PlayModeStateChange.ExitingPlayMode) Release(); }

        static void Release()
        {
            EditorApplication.playModeStateChanged -= OnPlay;
            undoGet?.Invoke(); undoSet?.Invoke(); undoGet = undoSet = null;
        }

        static CursorLockMode Get() => mode;
        static void Set(CursorLockMode m) => mode = m;
    }
}
