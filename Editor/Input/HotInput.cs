// Key, mouse and gamepad presses in the game for agent checks (Hot.Press, Hot.Hold, Hot.Mouse, Hot.Click, Hot.Stick), through the Input System.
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
            InputSystem.onActionChange -= OnAction; InputSystem.onActionChange += OnAction;
        }

        // input actions that fired, to tell a check whether the game reacted to what it pressed
        static readonly Dictionary<InputAction, int> fired = new();
        static void OnAction(object o, InputActionChange c)
        {
            if ((c == InputActionChange.ActionStarted || c == InputActionChange.ActionPerformed) && o is InputAction a) fired[a] = fired.TryGetValue(a, out var n) ? n + 1 : 1;
        }
        public static void ResetActions() => fired.Clear();
        static InputControl ControlOf(string name)
        {
            var n = (name ?? "").Replace(" ", "").ToLowerInvariant();
            var m = Mouse.current;
            if (m != null && (n is "mouseleft" or "leftmouse" or "mouse0")) return m.leftButton;
            if (m != null && (n is "mouseright" or "rightmouse" or "mouse1")) return m.rightButton;
            if (m != null && (n is "mousemiddle" or "middlemouse" or "mouse2")) return m.middleButton;
            var g = Gamepad.current ?? InputSystem.GetDevice<Gamepad>();
            if (n == "padleftstickmoved") return g?.leftStick;
            if (n == "padrightstickmoved") return g?.rightStick;
            try { if (PadButton(name) is GamepadButton pb) return g?[pb]; } catch { return null; }
            var kb = Keyboard.current;
            try { return kb?[Parse(name)]; } catch { return null; }
        }
        /// What the game's enabled input actions did with a key or mouse button during the check: "" when the game has no enabled
        /// actions (it may read devices directly — nothing can be told then).
        public static string ActionsFor(string name)
        {
            var ctl = ControlOf(name);
            if (ctl == null) return "";
            var enabled = InputSystem.ListEnabledActions();
            if (enabled.Count == 0) return "";
            var bound = enabled.Where(a => a.controls.Contains(ctl)).ToList();
            if (bound.Count == 0) return $"no enabled input action is bound to it ({enabled.Count} enabled actions; a script may still read the device directly)";
            var went = bound.Where(a => fired.ContainsKey(a)).ToList();
            string Name(InputAction a) => (a.actionMap != null ? a.actionMap.name + "/" : "") + a.name;
            return went.Count > 0 ? "fired " + string.Join(", ", went.Select(a => $"{Name(a)} ×{fired[a]}"))
                                  : "bound to " + string.Join(", ", bound.Select(Name)) + ", which did not fire";
        }
        /// The project's input actions with their bindings, short: "Player/Move <Keyboard>/w,a,s,d · Player/Interact <Keyboard>/e" (400 chars).
        public static string MapText()
        {
            var parts = new List<string>();
            foreach (var guid in AssetDatabase.FindAssets("t:InputActionAsset").Take(4))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.StartsWith("Assets/")) continue;
                var asset = AssetDatabase.LoadAssetAtPath<InputActionAsset>(path);
                if (!asset) continue;
                foreach (var map in asset.actionMaps)
                    foreach (var a in map.actions)
                    {
                        var b = a.bindings.Where(x => !x.isComposite).Select(x => x.effectivePath.Replace("<Keyboard>/", "").Replace("<Mouse>/", "mouse ").Replace("<Gamepad>/", "pad ")).Distinct().Take(5);
                        parts.Add($"{map.name}/{a.name} {string.Join(",", b)}");
                    }
            }
            var text = string.Join(" · ", parts);
            return text.Length > 400 ? text.Substring(0, 400) + "…" : text;
        }
        static void Restore(PlayModeStateChange s)
        {
            if (s != PlayModeStateChange.ExitingPlayMode) return;
            EditorApplication.playModeStateChanged -= Restore;
            InputSystem.onBeforeUpdate -= BeforeUpdate;
            InputSystem.onActionChange -= OnAction; fired.Clear();
            keys.Clear(); buttons = 0; pendingDelta = lastDelta = Vector2.zero;
            pad.Clear(); leftStick = rightStick = Vector2.zero;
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
            var all = Enum.GetNames(typeof(Key)).Where(x => x != "None" && !x.StartsWith("OEM", StringComparison.OrdinalIgnoreCase)).Distinct();
            throw new ArgumentException($"no key \"{name}\". Mouse buttons: LeftMouse, RightMouse, MiddleMouse (or Mouse0/1/2). Keys: {string.Join(", ", all)}");
        }

        public static void Down(string key)
        {
            Prepare();
            if (PadButton(key) is GamepadButton b) { PadReady(); pad.Add(b); padVer++; used = true; return; }
            keys.Add(Parse(key)); keysVer++; used = true;
        }
        public static void Up(string key)
        {
            Prepare();
            if (PadButton(key) is GamepadButton b) { pad.Remove(b); padVer++; return; }
            keys.Remove(Parse(key)); keysVer++;
        }
        public static void UpAll() { keys.Clear(); keysVer++; if (buttons != 0) { buttons = 0; mouseVer++; } if (pad.Count > 0 || leftStick != Vector2.zero || rightStick != Vector2.zero) { pad.Clear(); leftStick = rightStick = Vector2.zero; padVer++; } }
        public static string HeldNames() => string.Join(", ", keys.Select(k => k.ToString()).Concat(pad.Select(b => "Pad" + b))
            .Concat(leftStick != Vector2.zero ? new[] { "left stick" } : new string[0]).Concat(rightStick != Vector2.zero ? new[] { "right stick" } : new string[0]));

        // ── a virtual gamepad, added only when a check first uses one (a pad present can change what a game shows) ──
        static readonly HashSet<GamepadButton> pad = new();
        static Vector2 leftStick, rightStick;
        static int padVer, padDyn = -1, padEd = -1;
        static void PadReady() { if (Gamepad.current == null && InputSystem.GetDevice<Gamepad>() == null) InputSystem.AddDevice<Gamepad>(); }
        /// A gamepad button by name: "PadA" / "PadSouth", PadB/East, PadX/West, PadY/North, PadStart, PadSelect, PadLB / PadLeftShoulder,
        /// PadRB, PadLT / PadLeftTrigger, PadRT, PadL3 / PadLeftStick, PadR3, PadUp / PadDpadUp, PadDown, PadLeft, PadRight. null: not a pad name.
        public static GamepadButton? PadButton(string name)
        {
            var n = (name ?? "").Replace(" ", "").ToLowerInvariant();
            if (n.StartsWith("gamepad")) n = n.Substring(7); else if (n.StartsWith("pad")) n = n.Substring(3); else return null;
            n = n.TrimStart('.', '/', '_');
            switch (n)
            {
                case "a": return GamepadButton.South; case "b": return GamepadButton.East; case "x": return GamepadButton.West; case "y": return GamepadButton.North;
                case "lb": return GamepadButton.LeftShoulder; case "rb": return GamepadButton.RightShoulder;
                case "lt": return GamepadButton.LeftTrigger; case "rt": return GamepadButton.RightTrigger;
                case "l3": return GamepadButton.LeftStick; case "r3": return GamepadButton.RightStick;
                case "up": return GamepadButton.DpadUp; case "down": return GamepadButton.DpadDown; case "left": return GamepadButton.DpadLeft; case "right": return GamepadButton.DpadRight;
                case "back": return GamepadButton.Select;
            }
            if (Enum.TryParse<GamepadButton>(n, true, out var b)) return b;
            throw new ArgumentException($"no gamepad button \"{name}\". Pad buttons: PadA, PadB, PadX, PadY (or PadSouth/East/West/North), PadStart, PadSelect, PadLB, PadRB, PadLT, PadRT, PadL3, PadR3, PadUp, PadDown, PadLeft, PadRight");
        }
        /// A stick held at (x, y), each -1..1, until set back to (0, 0) or the check ends: side "left" or "right".
        public static void Stick(string side, Vector2 value)
        {
            Prepare(); PadReady();
            var v = Vector2.ClampMagnitude(value, 1);
            if ((side ?? "").Trim().ToLowerInvariant().StartsWith("r")) rightStick = v; else leftStick = v;
            padVer++; used = true;
        }
        static GamepadState PadState()
        {
            var st = new GamepadState { leftStick = leftStick, rightStick = rightStick };
            foreach (var b in pad)
                if (b == GamepadButton.LeftTrigger) st.leftTrigger = 1; else if (b == GamepadButton.RightTrigger) st.rightTrigger = 1; else st = st.WithButton(b);
            return st;
        }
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
        /// A recording playing back (HotRecord): advanced at the start of each game frame's input update.
        internal static Action ReplayStep;
        /// The whole state at once (a replayed frame): keys held, mouse movement this frame, position (null: as it is), buttons (bits).
        internal static void SetState(string[] held, Vector2 delta, Vector2? pos, int mouseButtons)
        {
            Prepare();
            keys.Clear(); foreach (var k in held) if (Enum.TryParse<Key>(k, out var key)) keys.Add(key);
            keysVer++;
            pendingDelta += delta; if (pos is Vector2 p) position = p; else position += delta;
            buttons = (byte)mouseButtons; mouseVer++; used = true;
        }

        static void BeforeUpdate()
        {
            var t = InputState.currentUpdateType;
            if (t != InputUpdateType.Dynamic && t != InputUpdateType.Editor) return;
            if (t == InputUpdateType.Dynamic) ReplayStep?.Invoke();
            var kb = Keyboard.current ?? InputSystem.GetDevice<Keyboard>();
            var m = Mouse.current ?? InputSystem.GetDevice<Mouse>();
            ref int kv = ref (t == InputUpdateType.Dynamic ? ref keysDyn : ref keysEd);
            if (kb != null && kv != keysVer) { InputState.Change(kb, new KeyboardState(keys.ToArray()), t); kv = keysVer; }
            ref int pv = ref (t == InputUpdateType.Dynamic ? ref padDyn : ref padEd);
            if (pv != padVer && (Gamepad.current ?? InputSystem.GetDevice<Gamepad>()) is Gamepad g) { InputState.Change(g, PadState(), t); pv = padVer; }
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
