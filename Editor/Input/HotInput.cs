// Key and mouse presses in the game for agent checks (Hot.Press, Hot.Hold, Hot.Mouse, Hot.Click), through the Input System.
// Only present when the project has com.unity.inputsystem. Works without focus and in batchmode (virtual devices).
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace FlexLab.Live
{
    public static class HotInput
    {
        static readonly HashSet<Key> keys = new();
        static byte buttons;
        static bool prepared;
        static InputSettings.EditorInputBehaviorInPlayMode prevEditor;
        static InputSettings.BackgroundBehavior prevBackground;

        static void Prepare()
        {
            if (prepared) return;
            var st = InputSystem.settings;
            prevEditor = st.editorInputBehaviorInPlayMode; prevBackground = st.backgroundBehavior;
            // Without this, presses go to editor frames, not game frames (Game window not focused or missing in batchmode); restored after Play.
            // A run.cs check runs in an editor frame and doesn't see the pressed key itself; look at what the game did.
            st.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
            st.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
            prepared = true;
            // Games often expect both devices (if (kb == null || mouse == null) return;); batchmode has none, so add both.
            if (Keyboard.current == null && InputSystem.GetDevice<Keyboard>() == null) InputSystem.AddDevice<Keyboard>();
            if (Mouse.current == null && InputSystem.GetDevice<Mouse>() == null) InputSystem.AddDevice<Mouse>();
            EditorApplication.playModeStateChanged += Restore;
            InputSystem.onBeforeUpdate -= BeforeUpdate; InputSystem.onBeforeUpdate += BeforeUpdate;
        }
        static void Restore(PlayModeStateChange s)
        {
            if (s != PlayModeStateChange.ExitingPlayMode) return;
            EditorApplication.playModeStateChanged -= Restore;
            InputSystem.onBeforeUpdate -= BeforeUpdate;
            keys.Clear(); buttons = 0; pendingDelta = lastDelta = Vector2.zero;
            if (!prepared) return;
            var st = InputSystem.settings;
            st.editorInputBehaviorInPlayMode = prevEditor; st.backgroundBehavior = prevBackground;
            prepared = false;
        }


        public static Key Parse(string name)
        {
            var n = (name ?? "").Trim().Replace(" ", "");
            if (n.Length == 1 && char.IsDigit(n[0])) n = "Digit" + n;
            if (n.Equals("Shift", StringComparison.OrdinalIgnoreCase)) n = "LeftShift";
            if (n.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || n.Equals("Control", StringComparison.OrdinalIgnoreCase)) n = "LeftCtrl";
            if (n.Equals("Alt", StringComparison.OrdinalIgnoreCase)) n = "LeftAlt";
            if (Enum.TryParse<Key>(n, true, out var k) && k != Key.None) return k;
            throw new ArgumentException($"no key \"{name}\" (examples: W, Space, LeftShift, E, Digit1, Escape)");
        }

        public static void Down(string key) { Prepare(); keys.Add(Parse(key)); keysVer++; used = true; }
        public static void Up(string key) { Prepare(); keys.Remove(Parse(key)); keysVer++; }
        public static void UpAll() { keys.Clear(); keysVer++; }
        public static string HeldNames() => string.Join(", ", keys);
        public static void Move(Vector2 delta) { Prepare(); pendingDelta += delta; position += delta; mouseVer++; used = true; }
        static bool used;
        /// Whether simulated input was sent since the last call (a check's result notes an unlocked cursor then).
        public static bool TakeUsed() { var u = used; used = false; return u; }
        public static void Button(int button, bool down)
        { used = true;
            Prepare();
            if (down) buttons |= (byte)(1 << button); else buttons &= (byte)~(1 << button);
            mouseVer++;
        }

        // In the editor the Input System has separate buffers for editor frames and game frames; events without a focused Game
        // window (and in batchmode) never reach the game. So the state is written right at the start of the Input System update,
        // for both game and editor frames: "pressed this frame" (Esc, click) and mouse movement work like a real player's.
        static int keysVer, mouseVer, keysDyn = -1, keysEd = -1, mouseDyn = -1, mouseEd = -1;
        static Vector2 pendingDelta, position = new Vector2(400, 300);
        static void BeforeUpdate()
        {
            var t = InputState.currentUpdateType;
            if (t != InputUpdateType.Dynamic && t != InputUpdateType.Editor) return;
            var kb = Keyboard.current ?? InputSystem.GetDevice<Keyboard>();
            var m = Mouse.current ?? InputSystem.GetDevice<Mouse>();
            ref int kv = ref (t == InputUpdateType.Dynamic ? ref keysDyn : ref keysEd);
            if (kb != null && kv != keysVer) { InputState.Change(kb, new KeyboardState(keys.ToArray()), t); kv = keysVer; }
            if (m == null) return;
            if (t == InputUpdateType.Dynamic)
            {
                // delta lasts exactly one game frame, then zero
                if (mouseDyn != mouseVer || pendingDelta != Vector2.zero || lastDelta != Vector2.zero)
                {
                    InputState.Change(m, new MouseState { delta = pendingDelta, position = position, buttons = buttons }, t);
                    lastDelta = pendingDelta; pendingDelta = Vector2.zero; mouseDyn = mouseVer;
                }
            }
            else if (mouseEd != mouseVer) { InputState.Change(m, new MouseState { position = position, buttons = buttons }, t); mouseEd = mouseVer; }
        }
        static Vector2 lastDelta;
    }
}
