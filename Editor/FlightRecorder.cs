using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace FlexLab.Live
{
    /// The flight recorder: always on in Play (the person's and the agent's): the last 20 s of the Game view (with UI), 10 frames a
    /// second, and with each frame the state that explains it — where the moving things are, their speed, their animation, what
    /// the console said. "Caught it" freezes it: the game pauses and the Replay window opens on those 20 s.
    [InitializeOnLoad]
    public static class FlightRecorder
    {
        public const float Seconds = 20f, Rate = 10f;
        const int MaxWidth = 1280;

        [Serializable] public class Obj { public string path; public Vector3 pos, vel; public Vector2 view; public bool seen; public string anim; }
        [Serializable] public class Frame { public int frame; public float time, real; [NonSerialized] public byte[] jpg; public int w, h; public List<Obj> objs = new(); public List<string> logs = new(); }
        [Serializable] class Clip { public List<Frame> frames = new(); }

        static readonly List<Frame> ring = new();
        static readonly List<string> logs = new();
        static readonly object logLock = new();
        static double next, rescan;
        static float pausedFor, pausedAt = -1;
        static float Clock => Time.realtimeSinceStartup - pausedFor;   // real time without the pauses
        static RenderTexture small;
        static int reading;   // readbacks in flight (the GPU copies at the request, so the small texture can be reused)
        static readonly List<Component> watched = new();

        /// The 20 s the last clip froze (null until then). Kept on disk for this editor session, so it outlives leaving Play.
        public static List<Frame> Caught
        {
            get
            {
                if (caught == null && SessionState.GetBool(ClipKey, false))
                    try
                    {
                        var c = JsonUtility.FromJson<Clip>(File.ReadAllText(Path.Combine(ClipDir, "clip.json")));
                        for (int i = 0; i < c.frames.Count; i++) { var f = Path.Combine(ClipDir, $"{i:000}.jpg"); if (File.Exists(f)) c.frames[i].jpg = File.ReadAllBytes(f); }
                        caught = c.frames;
                    }
                    catch { SessionState.SetBool(ClipKey, false); }
                return caught;
            }
        }
        static List<Frame> caught;
        /// When the last clip was caught (its file's time), or MinValue.
        public static DateTime ClipTime
        {
            get { try { var f = Path.Combine(ClipDir, "clip.json"); return SessionState.GetBool(ClipKey, false) && File.Exists(f) ? File.GetLastWriteTime(f) : DateTime.MinValue; } catch { return DateTime.MinValue; } }
        }
        const string ClipKey = "FlexLab.Live.ReplayClip";
        static string ClipDir => Path.Combine("Library", "FlexLabLive", "replay-clip");
        /// On by default; off in FlexLab → Advanced (nothing is captured then, the Clip button doesn't show).
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Live.FlightRecorder", true); set { EditorPrefs.SetBool("FlexLab.Live.FlightRecorder", value); if (!value) ring.Clear(); } }
        public static bool Recording => EditorApplication.isPlaying && ring.Count > 0;
        /// After Play: its last seconds, not clipped yet.
        public static bool Fresh => !EditorApplication.isPlaying && ring.Count > 0;
        public static float Span => ring.Count < 2 ? 0 : ring[ring.Count - 1].real - ring[0].real;

        static volatile bool playing;   // EditorApplication.isPlaying for the log thread (Unity throws when it is read off the main thread)

        static FlightRecorder()
        {
            playing = EditorApplication.isPlaying;
            EditorApplication.update += Tick;
            // the last 20 s stay after Play (Clip them then) and go when the next Play starts
            EditorApplication.playModeStateChanged += s =>
            {
                playing = s == PlayModeStateChange.EnteredPlayMode || s == PlayModeStateChange.ExitingPlayMode;
                if (s == PlayModeStateChange.EnteredPlayMode) { ring.Clear(); while (encoded.TryDequeue(out _)) { } pausedFor = 0; pausedAt = -1; }
                if (s == PlayModeStateChange.EnteredPlayMode || s == PlayModeStateChange.ExitingPlayMode) { watched.Clear(); rescan = 0; }
            };
            // a paused game isn't recorded and its pause doesn't count in the 20 s
            EditorApplication.pauseStateChanged += p =>
            {
                if (p == PauseState.Paused) pausedAt = Time.realtimeSinceStartup;
                else if (pausedAt >= 0) { pausedFor += Time.realtimeSinceStartup - pausedAt; pausedAt = -1; }
            };
            Application.logMessageReceivedThreaded += (text, stack, type) =>
            {
                if (type == LogType.Log || text == null || !playing) return;
                var at = System.Text.RegularExpressions.Regex.Match(stack ?? "", @"\(at (Assets/[^:)]+:\d+)\)");
                lock (logLock) if (logs.Count < 40) logs.Add($"{type}: {text.Split('\n')[0].Trim()}{(at.Success ? " — " + at.Groups[1].Value : "")}");
            };
        }

        /// "Caught it": pause the game, keep the last 20 s, open them in the Replay window.
        public static void Catch()
        {
            if (EditorApplication.isPlaying) EditorApplication.isPaused = true;
            caught = ring.ToList();
            if (!EditorApplication.isPlaying) ring.Clear();   // after Play: clipped once
            try
            {   // one clip on disk, replaced by the next
                if (Directory.Exists(ClipDir)) Directory.Delete(ClipDir, true);
                Directory.CreateDirectory(ClipDir);
                for (int i = 0; i < caught.Count; i++) if (caught[i].jpg != null) File.WriteAllBytes(Path.Combine(ClipDir, $"{i:000}.jpg"), caught[i].jpg);
                File.WriteAllText(Path.Combine(ClipDir, "clip.json"), JsonUtility.ToJson(new Clip { frames = caught }));
                SessionState.SetBool(ClipKey, true);
            }
            catch (Exception e) { FlexLog.LogWarning("[flexlab] replay clip not kept: " + e.Message); }
            ReplayWindow.Open();
        }

        // frames encoded on a worker thread, put in the ring here (main thread); pixel buffers reused (no 4 MB of garbage a frame)
        static readonly System.Collections.Concurrent.ConcurrentQueue<Frame> encoded = new();
        static readonly System.Collections.Concurrent.ConcurrentBag<byte[]> buffers = new();

        static void Tick()
        {
            while (encoded.TryDequeue(out var done))
            {
                int at = ring.Count; while (at > 0 && ring[at - 1].real > done.real) at--;
                ring.Insert(at, done);
                while (ring.Count > 0 && done.real - ring[0].real > Seconds) ring.RemoveAt(0);
            }
            if (!EditorApplication.isPlaying || EditorApplication.isPaused || reading > 3 || !Enabled) return;
            var now = EditorApplication.timeSinceStartup;
            if (now < next) return;
            next = now + 1 / Rate;
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || !SystemInfo.supportsAsyncGPUReadback) return;
            try { Capture(); } catch (Exception e) { FlexLog.LogWarning("[flexlab] flight recorder: " + e.Message); next = now + 5; }
        }

        static void Capture()
        {
            var src = GameViewTexture();
            if (src == null) return;   // no Game view to read: nothing recorded (no extra camera render)
            float aspect = (float)src.width / src.height;
            int w = Mathf.Min(MaxWidth, src.width) & ~1, h = Mathf.Max(2, Mathf.RoundToInt(w / aspect) & ~1);
            if (small == null || small.width != w || small.height != h)
            {
                if (small != null) { small.Release(); UnityEngine.Object.DestroyImmediate(small); }
                small = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
            }
            Graphics.Blit(src, small);
            var f = new Frame { frame = Time.frameCount, time = Time.time, real = Clock, w = w, h = h };
            State(f);
            System.Threading.Interlocked.Increment(ref reading);
            bool flip = SystemInfo.graphicsUVStartsAtTop;
            AsyncGPUReadback.Request(small, 0, TextureFormat.RGBA32, r =>
            {
                if (r.hasError || !EditorApplication.isPlaying) { reading--; return; }
                var src2 = r.GetData<byte>();
                byte[] data = null;
                while (buffers.TryTake(out var b)) if (b.Length == src2.Length) { data = b; break; }
                data ??= new byte[src2.Length];
                src2.CopyTo(data);
                System.Threading.Tasks.Task.Run(() =>
                {   // flip and JPG off the main thread (ImageConversion.EncodeArrayToJPG is thread-safe)
                    try
                    {
                        if (flip) Flip(data, w, h);
                        f.jpg = ImageConversion.EncodeArrayToJPG(data, GraphicsFormat.R8G8B8A8_UNorm, (uint)w, (uint)h, 0, 88);
                        encoded.Enqueue(f);
                    }
                    catch { }
                    finally { if (buffers.Count < 6) buffers.Add(data); System.Threading.Interlocked.Decrement(ref reading); }
                });
            });
        }

        static void Flip(byte[] d, int w, int h)
        {
            int row = w * 4; var tmp = new byte[row];   // one row, on the worker thread
            for (int y = 0; y < h / 2; y++)
            {
                Buffer.BlockCopy(d, y * row, tmp, 0, row);
                Buffer.BlockCopy(d, (h - 1 - y) * row, d, y * row, row);
                Buffer.BlockCopy(tmp, 0, d, (h - 1 - y) * row, row);
            }
        }

        // what explains a frame: the bodies, characters and animated things (found again every 2 s), the console since the last frame
        static void State(Frame f)
        {
            var now = EditorApplication.timeSinceStartup;
            if (now > rescan)
            {
                rescan = now + 2;
                watched.Clear();
                watched.AddRange(UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None).Where(r => !r.isKinematic || r.GetComponent<Animator>()).Take(40));
                watched.AddRange(UnityEngine.Object.FindObjectsByType<CharacterController>(FindObjectsSortMode.None).Take(20));
                watched.AddRange(UnityEngine.Object.FindObjectsByType<Animator>(FindObjectsSortMode.None).Where(a => a.isActiveAndEnabled && a.runtimeAnimatorController).Take(30));
            }
            var cam = Camera.main;
            var seen = new HashSet<GameObject>();
            foreach (var c in watched)
            {
                if (!c || !seen.Add(c.gameObject)) continue;
                var go = c.gameObject; var t = go.transform;
                var o = new Obj { path = global::Hot.PathOf(go), pos = t.position };
                var rb = go.GetComponent<Rigidbody>(); var cc = go.GetComponent<CharacterController>();
                o.vel = rb ? rb.linearVelocity : cc ? cc.velocity : Vector3.zero;
                var an = go.GetComponent<Animator>();
                if (an && an.isActiveAndEnabled && an.runtimeAnimatorController)
                {
                    var clips = an.GetCurrentAnimatorClipInfo(0);
                    o.anim = clips.Length > 0 ? clips.OrderByDescending(x => x.weight).First().clip.name : null;
                }
                if (cam)
                {
                    var v = cam.WorldToViewportPoint(t.position);
                    o.view = new Vector2(v.x, v.y); o.seen = v.z > 0 && v.x >= 0 && v.x <= 1 && v.y >= 0 && v.y <= 1;
                }
                f.objs.Add(o);
            }
            lock (logLock) { f.logs.AddRange(logs); logs.Clear(); }
        }

        static FieldInfo gameTex; static Type gameViewType; static UnityEngine.Object gameView;
        /// What the Game view shows (camera and UI), or null when there's no Game view to read.
        internal static RenderTexture GameViewTexture()
        {
            gameViewType ??= typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameViewType == null) return null;
            if (gameTex == null)
                for (var t = gameViewType; t != null && gameTex == null; t = t.BaseType)
                    gameTex = t.GetFields(BindingFlags.Instance | BindingFlags.NonPublic).FirstOrDefault(x => x.FieldType == typeof(RenderTexture) && x.Name.Contains("Target"));
            if (gameTex == null) return null;
            if (gameView && gameTex.GetValue(gameView) is RenderTexture known && known && known.IsCreated()) return known;
            gameView = null;   // looked up again only when the one known closed (not ten times a second)
            foreach (var gv in Resources.FindObjectsOfTypeAll(gameViewType))
                if (gameTex.GetValue(gv) is RenderTexture rt && rt && rt.IsCreated()) { gameView = (UnityEngine.Object)gv; return rt; }
            return null;
        }
    }
}
