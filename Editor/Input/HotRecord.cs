// A player's input, recorded in Play and played back for checks: keys held, mouse movement, position and buttons per game frame.
// The person records ("Record my input" in the FlexLab AI window's + menu); an agent replays it at 0.25–4x (Hot.Replay, the `input`
// tool). Files: Library/FlexLabLive/input/<name>.json.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace FlexLab.Live
{
    public static class HotRecord
    {
        public static string Dir => Path.Combine("Library", "FlexLabLive", "input");

        sealed class Frame { public float t; public string[] k; public float dx, dy, x, y; public int b; }

        static List<Frame> taking; static float t0; static string takingName;
        public static bool Recording => taking != null;
        public static string RecordingName => takingName;

        /// Start recording the real keyboard and mouse (Play only).
        public static string Record(string name = null)
        {
            if (!Application.isPlaying) return "recording input needs Play";
            if (taking != null) return "already recording " + takingName;
            takingName = Safe(string.IsNullOrWhiteSpace(name) ? "input-" + DateTime.Now.ToString("HHmmss") : name);
            taking = new List<Frame>(); t0 = Time.time;
            InputSystem.onAfterUpdate -= Take; InputSystem.onAfterUpdate += Take;
            EditorApplication.playModeStateChanged -= OnPlay; EditorApplication.playModeStateChanged += OnPlay;
            return "recording " + takingName;
        }

        static void OnPlay(PlayModeStateChange s) { if (s == PlayModeStateChange.ExitingPlayMode) { if (taking != null) Stop(); StopReplay(exiting: true); } }

        static void Take()
        {
            if (taking == null || InputState.currentUpdateType != InputUpdateType.Dynamic || replay != null) return;   // not the replay's own input
            var kb = Keyboard.current; var m = Mouse.current;
            var f = new Frame { t = Time.time - t0, k = kb == null ? new string[0] : kb.allKeys.Where(k => k != null && k.isPressed).Select(k => k.keyCode.ToString()).ToArray() };
            if (m != null)
            {
                var d = m.delta.ReadValue(); var p = m.position.ReadValue();
                f.dx = d.x; f.dy = d.y; f.x = p.x; f.y = p.y;
                f.b = (m.leftButton.isPressed ? 1 : 0) | (m.rightButton.isPressed ? 2 : 0) | (m.middleButton.isPressed ? 4 : 0);
            }
            taking.Add(f);
        }

        /// Stop and save: the file's path, or why not.
        public static string Stop()
        {
            if (taking == null) return null;
            InputSystem.onAfterUpdate -= Take;
            var frames = taking; taking = null;
            Directory.CreateDirectory(Dir);
            var path = Path.GetFullPath(Path.Combine(Dir, takingName + ".json"));
            var keys = frames.SelectMany(f => f.k).Distinct().ToArray();
            var o = new JObject
            {
                ["name"] = takingName, ["seconds"] = frames.Count > 0 ? Math.Round(frames[^1].t, 2) : 0, ["frames"] = frames.Count,
                ["keys"] = new JArray(keys), ["scene"] = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name,
                ["recorded"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                ["input"] = JArray.FromObject(frames),
            };
            File.WriteAllText(path, o.ToString(Formatting.None));
            // the newest 30 are kept
            foreach (var old in Directory.GetFiles(Dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Skip(30)) try { File.Delete(old); } catch { }
            return path;
        }

        /// The recordings: name, length, keys used.
        public static string List()
        {
            if (!Directory.Exists(Dir)) return "no input recordings yet (the person records one in Play: FlexLab AI window → + → Record my input)";
            var lines = Directory.GetFiles(Dir, "*.json").OrderByDescending(File.GetLastWriteTime).Select(f =>
            {
                try { var j = JObject.Parse(File.ReadAllText(f)); return $"{j["name"]} — {j["seconds"]} s, scene {j["scene"]}, keys {string.Join(" ", j["keys"].Select(x => (string)x))}{(((JArray)j["keys"]).Count == 0 ? "none" : "")}, recorded {j["recorded"]}"; }
                catch { return Path.GetFileNameWithoutExtension(f) + " — unreadable"; }
            }).ToList();
            return lines.Count == 0 ? "no input recordings yet" : string.Join("\n", lines);
        }

        // ── replay: the recorded state goes to the game through HotInput, frame by frame of game time ──
        static List<Frame> replay; static int at; static float r0, speedWas = -1;
        public static bool Replaying => replay != null;

        /// Play a recording back (Play only), speed 0.25–4 (game time runs that fast while it plays). Game seconds it lasts.
        public static float Replay(string name, float speed = 1)
        {
            if (!Application.isPlaying) throw new InvalidOperationException("replaying input needs Play");
            var path = Path.Combine(Dir, Safe(name) + ".json");
            if (!File.Exists(path)) throw new ArgumentException($"no input recording \"{name}\" — the recordings: {List()}");
            var frames = JObject.Parse(File.ReadAllText(path))["input"].ToObject<List<Frame>>();
            StopReplay();
            HotInput.SetState(new string[0], Vector2.zero, null, 0);   // hooks the input update
            replay = frames; at = 0; r0 = Time.time;
            speedWas = Time.timeScale; Time.timeScale = Mathf.Clamp(speed, 0.25f, 4f);
            HotInput.ReplayStep = Step;
            EditorApplication.playModeStateChanged -= OnPlay; EditorApplication.playModeStateChanged += OnPlay;
            return (frames.Count > 0 ? frames[^1].t : 0) + 0.1f;
        }

        static void Step()
        {
            if (replay == null) return;
            float now = Time.time - r0;
            float dx = 0, dy = 0; Frame last = null;
            while (at < replay.Count && replay[at].t <= now) { last = replay[at]; dx += last.dx; dy += last.dy; at++; }
            if (last != null) HotInput.SetState(last.k, new Vector2(dx, dy), new Vector2(last.x, last.y), last.b);
            if (at >= replay.Count) StopReplay();
        }

        public static void StopReplay() => StopReplay(false);
        // leaving Play: HotInput has put the Input System settings back already — touching its state now would take them again
        static void StopReplay(bool exiting)
        {
            if (replay == null) return;
            replay = null; HotInput.ReplayStep = null;
            if (!exiting) HotInput.SetState(new string[0], Vector2.zero, null, 0);
            if (speedWas >= 0 && Application.isPlaying) Time.timeScale = speedWas;
            speedWas = -1;
        }

        static string Safe(string s) => new string(s.Trim().Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray());
    }
}
