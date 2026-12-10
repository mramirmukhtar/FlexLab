using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// An mp4 of the Game view (with UI), for the person to watch or the agent to pass on: `video {action:"start"}` … `stop` → the file
    /// in Library/FlexLabLive/video. Frames are read from the Game view as the flight recorder reads them (it keeps running) and
    /// piped to ffmpeg (H.264). No ffmpeg on the machine: it says so instead (Unity Recorder isn't driven from here).
    static class AgentVideo
    {
        public const int MaxSeconds = 300;
        const int Fps = 30, MaxWidth = 1280;

        static Process ff; static Stream pipe;
        // frames go to ffmpeg from a thread of their own: a slow encoder drops frames instead of stalling the editor
        static System.Collections.Concurrent.BlockingCollection<byte[]> queue; static System.Threading.Thread writer; static int dropped;
        static string file; static double started, next; static int frames, w, h, inFlight;
        static RenderTexture small;
        public static bool On => ff != null || waiting;
        static bool waiting; static string exe;   // started, the Game view's texture not made yet (right after entering Play)

        public static string Ffmpeg()
        {
            var names = Application.platform == RuntimePlatform.WindowsEditor ? new[] { "ffmpeg.exe" } : new[] { "ffmpeg" };
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            IEnumerable<string> extra;
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {   // Unity started from the Hub keeps the PATH of when the Hub started: read the saved one too, and where winget/scoop/choco put it
                string Env(string n, EnvironmentVariableTarget t) { try { return Environment.GetEnvironmentVariable(n, t) ?? ""; } catch { return ""; } }
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var winget = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                IEnumerable<string> wingetBins = Enumerable.Empty<string>();
                try { if (Directory.Exists(winget)) wingetBins = Directory.GetDirectories(winget, "*FFmpeg*").SelectMany(d => Directory.GetDirectories(d)).Select(d => Path.Combine(d, "bin")); } catch { }
                extra = (Env("PATH", EnvironmentVariableTarget.User) + ";" + Env("PATH", EnvironmentVariableTarget.Machine)).Split(';')
                    .Concat(new[] { Path.Combine(local, "Microsoft", "WinGet", "Links"), Path.Combine(home, "scoop", "shims"), @"C:\ProgramData\chocolatey\bin",
                        Path.Combine(pf, "ffmpeg", "bin"), @"C:\ffmpeg\bin" }).Concat(wingetBins);
            }
            else extra = new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" };
            var dirs = path.Split(Path.PathSeparator).Concat(extra).Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim().Trim('"'));
            return dirs.SelectMany(d => names.Select(n => { try { return Path.Combine(d, n); } catch { return null; } })).FirstOrDefault(p => p != null && File.Exists(p));
        }

        public static (string text, bool error) Call(JObjectArgs a)
        {
            var action = a.action ?? "status";
            if (action == "start") return Start(a.seconds);
            if (action == "stop") return Stop("stopped");
            return (On ? $"recording {file} — {EditorApplication.timeSinceStartup - started:0} s so far ({frames} frames)" : "not recording a video", false);
        }
        public struct JObjectArgs { public string action; public float seconds; }

        static (string, bool) Start(float seconds)
        {
            if (On) return ($"already recording {file}", true);
            lastSaid = null;
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null || !SystemInfo.supportsAsyncGPUReadback) return ("no video: Unity runs without graphics here", true);
            exe = Ffmpeg();
            if (exe == null) return ("no video: ffmpeg isn't installed on this machine (macOS: brew install ffmpeg; Windows: winget install Gyan.FFmpeg, then restart Unity). " +
                "Use screenshots or the flight recorder (`recorder`) instead.", true);
            var gameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameView == null || Resources.FindObjectsOfTypeAll(gameView).Length == 0) return ("no video: no Game view is open to record (open the Game window)", true);
            var dir = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "video"));
            Directory.CreateDirectory(dir);
            // the newest 10 videos are kept (they are big)
            foreach (var old in Directory.GetFiles(dir, "*.mp4").OrderByDescending(File.GetLastWriteTimeUtc).Skip(9)) try { File.Delete(old); } catch { }
            file = Path.Combine(dir, "game-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".mp4");
            limit = Mathf.Clamp(seconds > 0 ? seconds : MaxSeconds, 1, MaxSeconds);
            started = EditorApplication.timeSinceStartup; next = started; frames = 0; waiting = true;
            EditorApplication.update -= Tick; EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload -= Reload; AssemblyReloadEvents.beforeAssemblyReload += Reload;
            return ($"recording the Game view to {file} ({Fps} fps, stops by itself after {limit:0} s) — `video {{action:\"stop\"}}` ends it" +
                (EditorApplication.isPlaying ? "" : ". Not in Play now: entering Play reloads scripts and ends the video there — enter Play first (run {play:true}), then start it"), false);
        }
        static float limit;
        static string lastSaid; static volatile string failed;
        static readonly List<AsyncGPUReadbackRequest> pending = new();   // the last video, for a stop that comes after it ended by itself

        /// ffmpeg starts at the first frame the Game view has (its size is the video's).
        static bool Open(RenderTexture src)
        {
            w = Mathf.Min(MaxWidth, src.width) & ~1; h = Mathf.Max(2, Mathf.RoundToInt(w / ((float)src.width / src.height)) & ~1);
            var flip = SystemInfo.graphicsUVStartsAtTop ? "" : "-vf vflip ";   // the Game view texture is already top-down where UVs start at the top (Metal, D3D)
            ff = new Process
            {
                StartInfo = new ProcessStartInfo(exe, $"-y -loglevel error -f rawvideo -pix_fmt rgba -s {w}x{h} -r {Fps} -i - {flip}-c:v libx264 -preset veryfast -pix_fmt yuv420p -movflags +faststart \"{file}\"")
                { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, CreateNoWindow = true },
            };
            try { ff.Start(); } catch (Exception e) { ff = null; FlexLog.LogWarning("[flexlab] video: ffmpeg didn't start: " + e.Message); return false; }
            pipe = ff.StandardInput.BaseStream;
            var q = queue = new System.Collections.Concurrent.BlockingCollection<byte[]>(8); var into = pipe; dropped = 0;
            writer = new System.Threading.Thread(() =>
            {
                try { foreach (var data in q.GetConsumingEnumerable()) { into.Write(data, 0, data.Length); System.Threading.Interlocked.Increment(ref frames); } }
                catch (Exception e) { failed = e.Message; }
            }) { IsBackground = true, Name = "FlexLab video" };
            writer.Start();
            return true;
        }

        static void Reload() => Stop("a script reload");

        static void Tick()
        {
            if (!On) return;
            var now = EditorApplication.timeSinceStartup;
            if (now - started > limit) { Stop("the time limit"); return; }
            // readbacks finish with the game's frames; an editor in the background renders few — nudge them here
            for (int i = pending.Count - 1; i >= 0; i--) { var pr = pending[i]; if (pr.done) pending.RemoveAt(i); else pr.Update(); }
            if (now < next || inFlight > 4) return;
            var src = FlightRecorder.GameViewTexture();
            if (src == null) return;
            if (waiting) { waiting = false; if (!Open(src)) { EditorApplication.update -= Tick; return; } }
            next = Math.Max(next + 1.0 / Fps, now - 0.5);   // keep the rate; after a stall don't burst
            if (small == null || small.width != w || small.height != h)
                small = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
            Graphics.Blit(src, small);
            inFlight++;
            var into = pipe;
            pending.Add(AsyncGPUReadback.Request(small, 0, TextureFormat.RGBA32, r =>
            {
                inFlight--;
                if (r.hasError || into != pipe || pipe == null || queue == null) return;
                if (failed != null) { FlexLog.LogWarning("[flexlab] video: " + failed); Stop("an error"); return; }
                try { if (!queue.TryAdd(r.GetData<byte>().ToArray())) dropped++; } catch (InvalidOperationException) { }
            }));
        }

        static (string, bool) Stop(string why)
        {
            if (!On) return lastSaid != null ? ("already stopped — " + lastSaid, false) : ("not recording a video", true);
            EditorApplication.update -= Tick;
            if (waiting) { waiting = false; return ($"video ({why}): nothing recorded — the Game view showed no frame", true); }
            AsyncGPUReadback.WaitAllRequests(); pending.Clear();
            var p = ff; var s = pipe; ff = null; pipe = null;
            try { queue?.CompleteAdding(); writer?.Join(10000); } catch { }
            queue = null; writer = null;
            try { s.Flush(); s.Close(); } catch { }
            string err = failed ?? ""; failed = null;
            try { if (!p.WaitForExit(20000)) p.Kill(); err = (err + " " + p.StandardError.ReadToEnd()).Trim(); } catch { }
            try { p.Dispose(); } catch { }
            if (small != null) { small.Release(); UnityEngine.Object.DestroyImmediate(small); small = null; }
            var secs = frames / (float)Fps;
            if (!File.Exists(file) || new FileInfo(file).Length == 0) return ($"video failed ({why}): {err}", true);
            var said = $"video ({why}): {file} — {secs:0.#} s, {frames} frames{(dropped > 0 ? $" ({dropped} dropped: the encoder was slower than the game)" : "")}, {new FileInfo(file).Length / 1024} KB";
            FlexLog.Log("[flexlab] " + said);
            lastSaid = said;
            return (said, false);
        }
    }
}
