using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;

namespace FlexLab.Live
{
    /// What Unity's editor is busy with now (compiling, reloading scripts, entering or leaving Play, importing), since when, and a
    /// heartbeat of its main thread — readable from any thread, so a call or a hook that waits can say why instead of hanging. The
    /// phase is also kept in Library/FlexLabLive/phase.json: it survives the script reload it describes, and the tools front reads it.
    [InitializeOnLoad]
    static class UnityPhase
    {
        static long beatAt = Stopwatch.GetTimestamp();
        /// Unity's main thread ran (FlexLab's step pump calls it every editor frame and after each step).
        public static void Beat() => Interlocked.Exchange(ref beatAt, Stopwatch.GetTimestamp());
        /// Seconds since Unity's main thread last ran FlexLab's pump (a modal dialog, a long import or a step that hangs).
        public static double MainSilentSeconds => (Stopwatch.GetTimestamp() - Interlocked.Read(ref beatAt)) / (double)Stopwatch.Frequency;

        static long stepAt;   // when the FlexLab step running on the main thread now began; 0 between steps
        /// A FlexLab step begins / ends on the main thread (AgentMcp's pump).
        public static void StepBegins() => Interlocked.Exchange(ref stepAt, Stopwatch.GetTimestamp());
        public static void StepEnds() { Interlocked.Exchange(ref stepAt, 0); Beat(); }
        /// Like MainSilentSeconds, but the main thread working on a FlexLab step (a hook's own compile check, a big query) counts
        /// as running for up to 10 s: only a step that long, or no step at all, is "away".
        public static double MainAwaySeconds
        {
            get
            {
                long s = Interlocked.Read(ref stepAt);
                if (s != 0 && (Stopwatch.GetTimestamp() - s) / (double)Stopwatch.Frequency < 10) return 0;
                return MainSilentSeconds;
            }
        }

        static volatile string phase;   // null: idle
        static long phaseAt;            // UTC ticks
        /// "compiling scripts", "reloading scripts", "entering Play", "leaving Play", "importing assets", or null.
        public static string Phase => phase;
        public static double Seconds => (DateTime.UtcNow.Ticks - Interlocked.Read(ref phaseAt)) / (double)TimeSpan.TicksPerSecond;

        static readonly string file = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "phase.json"));
        /// Touched by the main thread every second: FlexLab's tools front (outside Unity) tells a frozen editor by its age.
        static readonly string beatFile = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "main-beat"));
        static double beatWritten;

        static UnityPhase()
        {
            // the reload that just ended may have been part of a longer phase (entering Play): it goes on with its start time
            try
            {
                if (File.Exists(file) && JObject.Parse(File.ReadAllText(file)) is JObject o && (string)o["phase"] is string p && p != "reloading scripts")
                { phase = p; phaseAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds((long)o["since"]).Ticks; }
                else Set(null);
            }
            catch { Set(null); }
            CompilationPipeline.compilationStarted += _ => { if (phase == null || phase == "importing assets") Set("compiling scripts"); };
            CompilationPipeline.compilationFinished += _ => { if (phase == "compiling scripts") Set(null); };
            AssemblyReloadEvents.beforeAssemblyReload += () => { if (phase != "entering Play" && phase != "leaving Play") Set("reloading scripts"); };
            EditorApplication.playModeStateChanged += s => Set(s == PlayModeStateChange.ExitingEditMode ? "entering Play" : s == PlayModeStateChange.ExitingPlayMode ? "leaving Play" : null);
            EditorApplication.update += Tick;
        }

        static void Tick()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now - beatWritten >= 1)
            {
                beatWritten = now;
                try { File.SetLastWriteTimeUtc(beatFile, DateTime.UtcNow); }
                catch (FileNotFoundException) { try { File.WriteAllText(beatFile, ""); } catch { } }
                catch { }
            }
            var p = phase;
            if (p == "entering Play" && EditorApplication.isPlaying || p == "leaving Play" && !EditorApplication.isPlayingOrWillChangePlaymode) Set(null);
            else if (p == null && EditorApplication.isUpdating) Set("importing assets");
            else if (p == "importing assets" && !EditorApplication.isUpdating) Set(null);
            else if (p == "compiling scripts" && !EditorApplication.isCompiling) Set(null);
        }

        static void Set(string p)
        {
            if (phase == p && p != null) return;
            phase = p; Interlocked.Exchange(ref phaseAt, DateTime.UtcNow.Ticks);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, new JObject { ["phase"] = p, ["since"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["pid"] = Process.GetCurrentProcess().Id }.ToString(Newtonsoft.Json.Formatting.None));
            }
            catch { }
        }

        /// What Unity is doing, for a person or an agent: "Unity is compiling scripts — 12 s"; when no phase is known but the main thread
        /// is held, that; null when Unity is idle and answering.
        public static string Now()
        {
            var p = phase; var silent = MainSilentSeconds;
            if (p != null) return $"Unity is {p} — {Math.Max(0, Seconds):0} s";
            if (silent > 2) return $"Unity's editor hasn't run for {silent:0} s (a dialog, a long import or a long step)";
            return null;
        }

        /// The same for a hook or a call that won't wait: never null.
        public static string Describe() => Now() ?? "Unity's editor is busy";
    }
}
