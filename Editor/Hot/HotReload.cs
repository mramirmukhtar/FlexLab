using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;
using UnityEngine.LowLevel;
using Object = UnityEngine.Object;

namespace FlexLab.Live.Hot
{
    /// Code editing in Play without a Unity recompile. Save a .cs — the changed files are compiled in memory (Roslyn),
    /// and methods of running classes are redirected to the new ones. You can: change methods, add fields, methods, properties,
    /// classes and components. Unity compiles everything for real after leaving Play.
    [InitializeOnLoad]
    public static class HotReload
    {
        const string LockKey = "FlexLab.Hot.Locked";
        public static bool Enabled { get => EditorPrefs.GetBool("FlexLab.Hot.On", true); set => EditorPrefs.SetBool("FlexLab.Hot.On", value); }
        public static bool Active { get; private set; }
        public static string Status = "";
        public static int Applied, Failed;
        public static event Action<string, bool> Done; // file(s), success
        /// Per-file result of an edit: compiled / with errors (for FlexLab: only working code goes to teammates).
        public static event Action<string[], Dictionary<string, string>> FilesChecked;
        /// The agent's in-game check (run.cs) passed without errors.
        public static event Action RunPassed;
        /// Extra lines in hot-status.txt (e.g. what wasn't sent to teammates).
        /// Extra lines in hot-status (SHARE, VERSION…): each module adds its own source.
        public static readonly List<Func<IEnumerable<string>>> ExtraStatus = new();

        static FileSystemWatcher watcher;
        static readonly ConcurrentQueue<string> queue = new();
        static readonly Dictionary<string, string> sources = new();   // path → code (everything changed since Play started)
        static readonly Dictionary<string, string> hashes = new();
        static readonly HashSet<string> pending = new();
        // files of an edit that did not compile (often: they use something a later edit adds) — tried again after the next edit that does
        static readonly HashSet<string> failed = new();
        static double due;
        static int gen;
        static readonly Dictionary<Type, Type> latest = new();        // old type → latest new version
        static readonly List<string> hotDlls = new();
        static readonly Dictionary<(Type, string), Action<object>> runners = new();
        static readonly Dictionary<Type, (double at, Object[] list)> instances = new();

        static double nextRunLook;
        /// run.cs written by an agent outside Play (no Unity CLI): run it in the editor too, not only in the game.
        static void WatchRunOutsidePlay()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || runTcs != null) return;
            var now = EditorApplication.timeSinceStartup;
            if (running == null && now < nextRunLook) return;
            nextRunLook = now + 0.3;
            WatchRun();
        }

        static HotReload()
        {
            EditorApplication.update += WatchRunOutsidePlay;
            UnityEditor.Compilation.CompilationPipeline.compilationStarted += CompileStarted;
            UnityEditor.Compilation.CompilationPipeline.assemblyCompilationFinished += AssemblyCompiled;
            UnityEditor.Compilation.CompilationPipeline.compilationFinished += CompileFinished;
            EditorApplication.update += WatchRestart;
            EditorApplication.update += WatchPersonPause;
            EditorApplication.pauseStateChanged += p => { if (p == PauseState.Unpaused) OwnPause = false; };
            if (!EditorApplication.isPlayingOrWillChangePlaymode) RestoreOptions();   // an entry that never happened (failed, Unity closed)
            if (Enabled && EditorApplication.isPlayingOrWillChangePlaymode) Inlining(false);   // a reload on the way into Play
            // Script reload after Play — keep ticking until the work is done (window without focus).
            if (!EditorApplication.isPlaying && SessionState.GetFloat(TickUntilKey, 0) > EditorApplication.timeSinceStartup) { exitedTickAt = EditorApplication.timeSinceStartup; Later.Run(BindPump); }
            else if (!EditorApplication.isPlaying && LiveAgent.Busy) Later.Run(KeepAwakeForAgent);   // a script reload while FlexLab AI works
            if (!LiveAgent.Busy) ScreenOn(false);   // it finished during a script reload
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingEditMode && Enabled) { BackupScenes(); Inlining(false); }
                if (s == PlayModeStateChange.EnteredEditMode) Inlining(true);
                if (s == PlayModeStateChange.EnteredPlayMode) { RestoreOptions(); Begin(); HotState.BeginRestore(); }
                else if (s == PlayModeStateChange.EnteredEditMode) RestoreOptions();
                else if (s == PlayModeStateChange.ExitingPlayMode) { DropCheck("ERROR Play ended during the check — it did not finish. If you didn't end it, the person stopped Play: don't start Play again on your own — ask them, or go on without the game."); HotKeep.Exiting(); End(); named.Clear(); namedOrder.Clear(); sinceRun.Clear(); }
                else if (s == PlayModeStateChange.EnteredEditMode && SessionState.GetBool(ReenterKey, false))
                {
                    // Unity compiles the scripts changed in Play now; enter Play after compiling (or after 2 s if there's nothing to compile).
                    exitedAt = EditorApplication.timeSinceStartup;
                    AssetDatabase.Refresh(); // Unity compiles only the changed assemblies
                }
            };
            if (EditorApplication.isPlaying) Later.Run(Begin);
            else if (SessionState.GetBool(LockKey, false)) { SessionState.SetBool(LockKey, false); EditorApplication.UnlockReloadAssemblies(); }
        }

        // Mono's JIT inlines short methods (get => x, Damage() => 10) into the caller — then a swapped method isn't seen
        // by old code. Inlining is off only for Play (turned off before Play loads the game code, back on in Edit mode):
        // code without it runs about a quarter slower, so the editor keeps it the rest of the time. Game builds are unaffected.
        static void Inlining(bool on)
        {
            try
            {
                var opt = new[] { on ? "--optimize=inline" : "--optimize=-inline" };
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) MonoWin(1, opt); else MonoUnix(1, opt);
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] could not switch Mono inlining: " + e.Message); }
        }
        [DllImport("mono-2.0-bdwgc", EntryPoint = "mono_jit_parse_options")] static extern void MonoWin(int argc, string[] argv);
        [DllImport("libmonobdwgc-2.0", EntryPoint = "mono_jit_parse_options")] static extern void MonoUnix(int argc, string[] argv);

        /// Safety net: copies of unsaved scenes before entering Play (if the editor crashes, scene edits aren't lost).
        public const string SceneBackupDir = "Library/FlexLabLive/SceneBackups";
        static void BackupScenes()
        {
            try
            {
                for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                {
                    var sc = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                    if (!sc.isLoaded || !sc.isDirty) continue;
                    Directory.CreateDirectory(SceneBackupDir);
                    var name = (sc.path.Length > 0 ? Path.GetFileNameWithoutExtension(sc.path) : "Untitled") + ".unity";
                    UnityEditor.SceneManagement.EditorSceneManager.SaveScene(sc, Path.Combine(SceneBackupDir, name), true);
                }
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] scene backup before Play: " + e.Message); }
        }

        // ── the game doesn't freeze without focus: the editor ticks (SignalTick), Run In Background — during Play ──
        public static bool KeepTicking { get => EditorPrefs.GetBool("FlexLab.Hot.KeepTicking", true); set => EditorPrefs.SetBool("FlexLab.Hot.KeepTicking", value); }
        static Action signalTick; static double tickAt;
        static bool pumping;
        const string TickUntilKey = "FlexLab.Hot.TickUntil";
        static void Pump()
        {
            var now = EditorApplication.timeSinceStartup;
            if (screenToken != IntPtr.Zero && !LiveAgent.Busy) ScreenOn(false);   // FlexLab AI is done: the usual power settings
            // After Play — keep ticking while FlexLab finishes its work (compile, "keep after Play", restart), but no longer than 2 min.
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
            {
                bool agent = LiveAgent.Busy;   // FlexLab AI is working: its commands and compiles don't stall in a background Unity
                bool busy = agent || EditorApplication.isCompiling || EditorApplication.isUpdating || SessionState.GetString("FlexLab.Hot.KeepData", "").Length > 0
                            || SessionState.GetBool(ReenterKey, false) || SessionState.GetBool("FlexLab.Hot.KeepReenter", false);
                var until = SessionState.GetFloat(TickUntilKey, 0);
                if ((now > until && !agent) || (!busy && now - exitedTickAt > 15)) { StopPump(); return; }
            }
            // SignalTick runs an editor frame right away (and calls us again) — no more often than 16 ms and without re-entry.
            if (signalTick == null || pumping || now - tickAt < 0.016) return;
            tickAt = now;
            pumping = true;
            try
            {
                if (EditorApplication.isPlaying) EditorApplication.QueuePlayerLoopUpdate();   // a game frame — even if the window has never had focus
                signalTick();
            }
            catch { } finally { pumping = false; }
        }
        static double exitedTickAt;
        static void BindPump()
        {
            try
            {
                var m = typeof(EditorApplication).GetMethod("SignalTick", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (m != null) { signalTick = (Action)Delegate.CreateDelegate(typeof(Action), m); EditorApplication.update -= Pump; EditorApplication.update += Pump; }
            }
            catch { }
        }
        static void StopPump()
        {
            EditorApplication.update -= Pump; signalTick = null;
            SessionState.SetFloat(TickUntilKey, 0);
            NoNap(false); ScreenOn(false);
        }

        // macOS App Nap: the system nearly stops waking a background app on timers — and editor frames stall.
        // During Play — a "user activity", like a foreground app.
        static IntPtr napToken, screenToken;
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr objc_getClass(string name);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr sel_registerName(string name);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr Msg(IntPtr o, IntPtr sel);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr Msg(IntPtr o, IntPtr sel, ulong opts, IntPtr reason);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr Msg(IntPtr o, IntPtr sel, IntPtr arg);
        [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr MsgStr(IntPtr o, IntPtr sel, string utf8);
        // NSActivityUserInitiatedAllowingIdleSystemSleep | NSActivityLatencyCritical: no App Nap, but the Mac can still sleep.
        const ulong UserInitiatedAllowingSleep = 0x00EFFFFFUL, LatencyCritical = 0xFF00000000UL, IdleDisplaySleepDisabled = 1UL << 40;
        static void NoNap(bool on) => napToken = Activity(napToken, "FlexLab.Hot.NapToken", on, UserInitiatedAllowingSleep | LatencyCritical, "FlexLab: Play");
        // While FlexLab AI works the screen doesn't go dark when idle either: a Unity window on a dark screen stops drawing frames,
        // and the agent's checks in the game stall (the person stepped away). The usual power settings come back when it is done.
        static void ScreenOn(bool on) => screenToken = Activity(screenToken, "FlexLab.Hot.ScreenToken", on, UserInitiatedAllowingSleep | LatencyCritical | IdleDisplaySleepDisabled, "FlexLab AI is working");
        static IntPtr Activity(IntPtr token, string key, bool on, ulong options, string why)
        {
            if (Application.platform != RuntimePlatform.OSXEditor) return token;
            if (token == IntPtr.Zero) token = new IntPtr(long.TryParse(SessionState.GetString(key, "0"), out var t) ? t : 0);   // after a script reload
            try
            {
                var info = Msg(objc_getClass("NSProcessInfo"), sel_registerName("processInfo"));
                if (on && token == IntPtr.Zero)
                {
                    var reason = MsgStr(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), why);
                    token = Msg(info, sel_registerName("beginActivityWithOptions:reason:"), options, reason);
                    if (token != IntPtr.Zero) { Msg(token, sel_registerName("retain")); SessionState.SetString(key, token.ToInt64().ToString()); }
                }
                else if (!on && token != IntPtr.Zero)
                {
                    Msg(info, sel_registerName("endActivity:"), token);
                    Msg(token, sel_registerName("release"));
                    token = IntPtr.Zero; SessionState.SetString(key, "0");
                }
            }
            catch { }
            return token;
        }
        /// FlexLab AI started working (in or out of Play): the editor keeps ticking and App Nap is off until it is done.
        public static void KeepAwakeForAgent() { if (!KeepTicking) return; BindPump(); NoNap(true); ScreenOn(true); }

        static void StartTicking()
        {
            if (!KeepTicking) return;
            BindPump();
            // Only for this Play: project settings on disk are untouched (after Play Unity restores the value from PlayerSettings).
            Application.runInBackground = true;
            NoNap(true);
        }
        static void StopTicking()
        {
            // Not right away: after Play FlexLab still compiles code and restores what was made — without focus that would stall otherwise.
            if (!KeepTicking) { StopPump(); return; }
            SessionState.SetFloat(TickUntilKey, (float)(EditorApplication.timeSinceStartup + 120));
            exitedTickAt = EditorApplication.timeSinceStartup;
        }

        static void Begin()
        {
            if (Active || !Enabled || !EditorApplication.isPlaying) return;
            Active = true;
            StartTicking();
            if (!SessionState.GetBool(LockKey, false)) { EditorApplication.LockReloadAssemblies(); SessionState.SetBool(LockKey, true); }
            try
            {
                watcher = new FileSystemWatcher(Application.dataPath, "*.*") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
                FileSystemEventHandler h = (_, e) => queue.Enqueue(e.FullPath);
                watcher.Changed += h; watcher.Created += h;
                watcher.Renamed += (_, e) => queue.Enqueue(e.FullPath);
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] not watching files: " + e.Message); }
            EditorApplication.update += Tick;
            Application.logMessageReceivedThreaded += OnLog;
            InstallLoop(true);
            Snapshot();
            Later.Run(() => { NetBridge(); Prewarm(); });
            Status = "Play: live code editing (no recompile) is on";
            Report("OK", Status, new string[0]);
        }

        static void End()
        {
            StopTicking();
            if (!Active) return;
            Active = false;
            watcher?.Dispose(); watcher = null;
            EditorApplication.update -= Tick;
            Application.logMessageReceivedThreaded -= OnLog;
            lock (gameErrors) { gameErrors.Clear(); errorsBefore.Clear(); }
            InstallLoop(false);
            assetsChanged.Clear();
            messages.Clear(); attached.Clear(); proxyTargets.Clear(); proxyStarted.Clear();
            runners.Clear(); instances.Clear(); sources.Clear(); hashes.Clear(); pending.Clear(); failed.Clear(); latest.Clear(); history.Clear();
            rpcRecv.Clear(); ifaceNames.Clear(); undoStack.Clear(); prevText.Clear();
            editorFiles.Clear();
            refAsms.Clear(); refTried.Clear(); snapshot = null; snapshotTask = null; asmInfo = null; baseHooks.Clear();
            HotFields.Clear();
            memoryBase.Clear(); memoryPrev.Clear(); memoryApply = false;
            foreach (var cb in memoryDone.ToList()) try { cb("Play ended"); } catch { }
            memoryDone.Clear();
            bool had = Applied > 0;
            if (SessionState.GetBool(LockKey, false)) { SessionState.SetBool(LockKey, false); EditorApplication.UnlockReloadAssemblies(); }
            if (had)
            {
                FlexLog.Log("[hot] Play ended — Unity will compile the changed code as usual");
                // Without focus (agent) and in batchmode Unity won't notice changed files by itself — ask it to compile right away.
                // (End runs while Play is still exiting — wait until it has fully exited, then ask)
                EditorApplication.CallbackFunction after = null;
                after = () =>
                {
                    if (EditorApplication.isPlayingOrWillChangePlaymode) return;
                    EditorApplication.update -= after;
                    AssetDatabase.Refresh();
                };
                EditorApplication.update += after;
            }
            Applied = Failed = 0;
            Status = "";
            Report("OK", "Not in Play: Unity compiles .cs changes as usual (the compile result will appear here)", new string[0]);
        }

        public static string StatusText() { try { return File.Exists(StatusFile) ? File.ReadAllText(StatusFile) : "no result yet"; } catch { return ""; } }
        /// Nothing is waiting to be applied (for "wait until the edit is applied").
        /// A check is running (it may wait on game time: the game must not be paused under it).
        public static bool CheckRunning => running != null;
        public static bool Idle => queue.IsEmpty && pending.Count == 0 && assetsChanged.Count == 0 && running == null;

        /// A file changed (saved, or arrived from a teammate) — pick it up. Works without the file watcher too.
        static List<string> lastErrors = new();
        /// The errors of the last failed hot compile that are in this file.
        public static IEnumerable<string> LastErrors(string full) { var rel = Rel(full); return rel == null ? Enumerable.Empty<string>() : lastErrors.Where(l => l.StartsWith(rel + "(")); }

        public static void Touch(string path) { if (Active) queue.Enqueue(Path.GetFullPath(path)); }

        static void Tick()
        {
            while (queue.TryDequeue(out var full))
            {
                var rel = Rel(full);
                if (rel != null && !rel.EndsWith(".cs") && DataAsset(rel) && File.Exists(full)) { assetsChanged.Add(rel); assetsDue = EditorApplication.timeSinceStartup + 0.3; continue; }
                // Assets/FlexLabRoom — room scripts of the FlexLab sandbox; the room compiles them itself.
                if (rel == null || !rel.EndsWith(".cs") || rel.StartsWith("Assets/FlexLabRoom") || !File.Exists(full)) continue;
                string text;
                try { text = File.ReadAllText(full); } catch { due = EditorApplication.timeSinceStartup + 0.3; queue.Enqueue(full); break; }
                var h = Hash(text);
                // a pause point's version runs from memory: the same disk text keeps it; a saved edit replaces it
                if (memoryBase.TryGetValue(rel, out var mb)) { if (mb == h) continue; memoryBase.Remove(rel); }
                if (hashes.TryGetValue(rel, out var old) && old == h && !failed.Contains(rel)) continue;   // a failed file saved again is retried
                memoryApply = false;
                if (!prevText.ContainsKey(rel)) prevText[rel] = sources.TryGetValue(rel, out var was) ? was : snapshot != null && snapshot.TryGetValue(rel, out var orig0) ? orig0 : null;
                hashes[rel] = h; sources[rel] = text; pending.Add(rel);
                foreach (var sib in PartialSiblings(rel, text)) { if (!sources.ContainsKey(sib)) sources[sib] = File.ReadAllText(sib); pending.Add(sib); }
                due = EditorApplication.timeSinceStartup + 0.25;
            }
            if (pending.Count > 0 && EditorApplication.timeSinceStartup >= due) Apply();
            if (assetsChanged.Count > 0 && EditorApplication.timeSinceStartup >= assetsDue) ReimportAssets();
            if (EditorApplication.isPaused) HotFields.NewFrame();
            FlushGameErrors();
            CheckRollback();
            WatchRun();
            if (LookAtFiles(ref undoLookAt) && File.Exists(UndoFile)) { try { File.Delete(UndoFile); } catch { } UndoLast(); }
        }

        // a partial class across several files — compile all its parts.
        static IEnumerable<string> PartialSiblings(string rel, string text)
        {
            var names = System.Text.RegularExpressions.Regex.Matches(text, @"\bpartial\s+(?:class|struct)\s+(\w+)").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value).Distinct().ToList();
            if (names.Count == 0) yield break;
            var re = new System.Text.RegularExpressions.Regex(@"\bpartial\s+(?:class|struct)\s+(?:" + string.Join("|", names) + @")\b");
            // Only files of the same assembly (parts of one class can't be in different assemblies).
            var same = asmInfo?.Values.Select(v => v.files).FirstOrDefault(fs => fs.Contains(rel));
            foreach (var f in same ?? Directory.EnumerateFiles("Assets", "*.cs", SearchOption.AllDirectories))
            {
                var r = f.Replace('\\', '/');
                if (r == rel || r.StartsWith("Assets/FlexLabRoom")) continue;
                string t;
                try { t = File.ReadAllText(f); } catch { continue; }
                if (re.IsMatch(t)) yield return r;
            }
        }

        // ── agent checks: Library/FlexLabLive/run.cs (C# lines) → run in the game → run-result.txt ──
        public const string RunFile = "Library/FlexLabLive/run.cs", RunResult = "Library/FlexLabLive/run-result.txt";
        static int runGen;
        static float runWaitGame = -1;
        // render pipeline and Input System namespaces in a check when the project has them (volumes, cameras, keys without full names)
        static string extraUsings;
        static string ExtraUsings => extraUsings ??= string.Concat(new[] { ("Unity.RenderPipelines.Core.Runtime", "UnityEngine.Rendering"),
            ("Unity.RenderPipelines.Universal.Runtime", "UnityEngine.Rendering.Universal"), ("Unity.RenderPipelines.HighDefinition.Runtime", "UnityEngine.Rendering.HighDefinition"),
            ("Unity.InputSystem", "UnityEngine.InputSystem"), ("UnityEngine.UI", "UnityEngine.UI"), ("Unity.TextMeshPro", "TMPro") }
            .Where(x => AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == x.Item1)).Select(x => " using " + x.Item2 + ";"));
        static System.Collections.IEnumerator running; static double runWaitUntil, runStarted; static readonly List<string> runLog = new();

        // the checker's own time and garbage in each step of a check: kept out of the frame numbers the check reports
        static void WatchRun()
        {
            long a = System.Diagnostics.Stopwatch.GetTimestamp(), b = GC.GetAllocatedBytesForCurrentThread();
            try { WatchRunCore(); }
            finally { global::Hot.World.Own(System.Diagnostics.Stopwatch.GetTimestamp() - a, GC.GetAllocatedBytesForCurrentThread() - b); }
        }
        static double restoreS, compileS, lastSecs;
        static bool checkOn; static string waitWhat;
        /// A check is between its start and its result: what the console gets now happened during it.
        internal static bool CheckOn => checkOn;
        /// The wait the check stands in now ("until \"door open\"", "a 2 s wait"), or null.
        internal static string WaitingFor => checkOn ? waitWhat : null;
        /// How the last check's time went, for the `time:` line: "restore 0.6 · compile 0.8 · check 9.9 (160 frames, 16 fps; checker 1.3 ms/frame)".
        internal static string LastTiming = "";
        static void WatchRunCore()
        {
            if (running != null) { StepRun(); return; }
            if (!LookAtFiles(ref runLookAt) || !File.Exists(RunFile)) return;
            string code;
            try { code = File.ReadAllText(RunFile); File.Delete(RunFile); } catch { return; }
            runBody = "";
            bool fresh = nextFresh; runName = nextName; runStage = nextStage; nextFresh = false; nextName = null; nextStage = null;
            runLog.Clear(); global::Hot.Out.Clear(); global::Hot.ClearChecks(); global::Hot.PendingShots.Clear(); global::Hot.Shots.Clear(); global::Hot.VarsSet.Clear(); HotFields.NewFrame(); HotFields.LoopSeconds = 0; runFrame0 = Time.frameCount; global::Hot.ResetFast(); fastSlowAt = -1; handS = 0; nullAt = -1;
            runHead = ""; restoreS = compileS = 0; var restore0 = EditorApplication.timeSinceStartup;
            if (fresh)
            {
                // the check starts from the savepoint: the scene as it was, not as the previous check left it
                if (!EditorApplication.isPlaying) runHead = "fresh: not in Play — nothing to restore";
                else if (global::Hot.HasSave) { runHead = "fresh: " + global::Hot.RestoreCore(); places.Clear(); lastCheckEnd = -1000; }
                else runHead = "fresh: no savepoint yet — took one now, later fresh runs start from it: " + global::Hot.SaveCore();
            }
            if (runName != null)
            {
                if (!named.TryGetValue(runName, out var nc)) { named[runName] = nc = new NamedCheck(); namedOrder.Add(runName); }
                nc.Code = code; nc.Fresh = fresh;
                KeepCheck(runName, nc);
            }
            restoreS = EditorApplication.timeSinceStartup - restore0;
            NotePlaces();
            global::Hot.World.Begin();
            checkOn = true; waitWhat = null; failWait = null; failWhat = null;
            lock (HotFields.Hits) HotFields.Hits.Clear(); HotFields.Counting = true;
            waited = false;
            runStarted = EditorApplication.timeSinceStartup;
            try
            {
                var lines = code.Replace("\r", "").Split('\n').ToList();
                var usings = lines.TakeWhile(l => l.TrimStart().StartsWith("using ") || l.Trim().Length == 0).ToList();
                var body = string.Join("\n", lines.Skip(usings.Count));
                bool iter = System.Text.RegularExpressions.Regex.IsMatch(body, @"\byield\s+(return|break)\b");
                // in a check that waits, a screenshot holds the check until it is written: a UI shot is taken when the frame is
                // drawn, so without this the lines after it (a teleport, another LookAt) were already in the picture
                body = System.Text.RegularExpressions.Regex.Replace(body, @"\bHot\.Path\(", "Hot.PathOf(");   // the name agents guess for PathOf
                runBody = body; stagesUsed.Clear(); body = InlineStages(body, stagesUsed);
                var plainBody = body;
                if (iter) body = System.Text.RegularExpressions.Regex.Replace(body, @"(?m)(^[ \t]*|;[ \t]*)(global::)?Hot\.Shot\(", "$1yield return $2Hot.Shot(");
                var cls = "__HotRun" + (++runGen);
                var src = "using System; using System.Linq; using System.Collections; using System.Collections.Generic; using UnityEngine; using UnityEditor; using UnityEditor.SceneManagement;" + ExtraUsings + "\nusing Object = UnityEngine.Object; using Random = UnityEngine.Random;\n" +
                          string.Join("\n", usings) + "\npublic static class " + cls + " { public static " + (iter ? "IEnumerator" : "object") + " Run() {\n#line 1 \"run.cs\"\n" +
                          body + "\n#line default\n" + (iter ? "yield break;" : "return null;") + " } }";
                var compile0 = EditorApplication.timeSinceStartup;
                var compile = Compiler();
                var dir = Path.Combine("Library", "FlexLabLive", "Hot");
                Directory.CreateDirectory(dir);
                var dll = Path.GetFullPath(Path.Combine(dir, $"run{runGen}_{Guid.NewGuid().ToString("N").Substring(0, 6)}.dll"));
                var known = latest.Select(kv => kv.Key.FullName + "|" + kv.Value.FullName).Concat(ifaceNames.Select(n => "iface|" + n)).ToArray();
                var args = new object[] { "FlexLabRun" + runGen, new[] { "run.cs" }, new[] { src }, References().ToArray(),
                    EditorUserBuildSettings.activeScriptCompilationDefines, "__run" + runGen, dll, Path.ChangeExtension(dll, ".pdb"), known, null, null };
                var err = (string)compile.Invoke(null, args);
                if (err != null && err.Contains("CS0104") && ExtraUsings.Length > 0)
                {   // a name both in the project's packages and in Unity's (rare): the check without the extra usings
                    src = src.Replace(ExtraUsings, ""); args[2] = new[] { src }; args[9] = args[10] = null;
                    err = (string)compile.Invoke(null, args);
                }
                if (err != null && (err.Contains("CS0246") || err.Contains("CS0103")))
                {
                    // a type of the project written without its namespace (PortalGun for Game.PortalGun, Portal.Size): add that using, as an IDE would —
                    // only when exactly one namespace has a type of that name
                    var adds = new List<string>();
                    foreach (var name in System.Text.RegularExpressions.Regex.Matches(err, @"error CS0(?:246: The type or namespace name|103: The name) '(\w+)'").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value).Distinct())
                    {
                        var ns = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).SelectMany(a => { try { return a.GetTypes(); } catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); } })
                            .Where(t => t.Name == name && !t.IsNested && !string.IsNullOrEmpty(t.Namespace) && !t.Name.Contains("__hot")).Select(t => t.Namespace).Distinct().ToList();
                        if (ns.Count == 1 && !src.Contains("using " + ns[0] + ";")) adds.Add("using " + ns[0] + ";");
                    }
                    if (adds.Count > 0)
                    {
                        src = string.Join(" ", adds) + " " + src;
                        args[2] = new[] { src }; args[9] = args[10] = null;
                        err = (string)compile.Invoke(null, args);
                    }
                }
                if (err != null && err.Contains("CS1621") && body != plainBody)
                {   // a shot inside a lambda can't wait (yield isn't allowed there): leave the shots as written
                    src = src.Replace(body, plainBody); body = plainBody;
                    args[2] = new[] { src }; args[9] = args[10] = null;
                    err = (string)compile.Invoke(null, args);
                }
                if (err != null && iter && err.Contains("CS1622"))
                {
                    // `return x;` in a check that also waits: only the one-line returns the compiler points at become Hot.Say(x) + yield break
                    // the line number may count the whole wrapped source or only the check's lines: take the one that holds the return
                    var sl = src.Split('\n'); int first = Array.FindIndex(sl, l => l.StartsWith("#line 1")) + 1; bool changed = false;
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(err, @"run\.cs\((\d+),(\d+)\): error CS1622"))
                    {
                        // the statement that ends the named line (the column the compiler gives isn't always where `return` starts)
                        int n = int.Parse(m.Groups[1].Value) - 1;
                        foreach (var ln in new[] { first + n, n })
                        {
                            if (ln < first || ln >= sl.Length) continue;
                            var r = System.Text.RegularExpressions.Regex.Match(sl[ln], @"(?<!\byield\s+)\breturn\s+(.+);\s*$");
                            if (!r.Success) continue;
                            sl[ln] = sl[ln].Substring(0, r.Index) + "{ Hot.Say(" + r.Groups[1].Value + "); yield break; }"; changed = true; break;
                        }
                    }
                    if (changed)
                    {
                        args[2] = new[] { string.Join("\n", sl) }; args[9] = args[10] = null;
                        err = (string)compile.Invoke(null, args);
                    }
                }
                if (err != null && body.Contains("Until("))
                {   // a wait whose probes don't compile (an unusual condition): the check as written, without them
                    var a2 = (object[])args.Clone(); a2[8] = known.Concat(new[] { "noprobe|1" }).ToArray(); a2[9] = a2[10] = null;
                    if ((string)compile.Invoke(null, a2) == null) err = null;
                }
                compileS = EditorApplication.timeSinceStartup - compile0;
                if (err != null) { WriteRun("ERROR", "did not compile:\n" + err); return; }
                var asm = Assembly.Load(File.ReadAllBytes(dll), File.ReadAllBytes(Path.ChangeExtension(dll, ".pdb")));
                Application.logMessageReceived += RunLog;
                object result;
                ConsoleWatch.InCheck = true;
                HotFields.LoopClock();   // the compile above is not the check's loop
                bool wasPlaying = EditorApplication.isPlayingOrWillChangePlaymode;
                try { result = asm.GetType(cls).GetMethod("Run").Invoke(null, null); }
                finally
                {
                    Application.logMessageReceived -= RunLog; ConsoleWatch.InCheck = false; global::Hot.World.Absorb();
                    // the agent's own code entered Play (EditorApplication.EnterPlaymode / isPlaying = true): an agent's Play, not the
                    // person's — no restart window there, left when the agents are done, like a Play FlexLab entered for them
                    if (!wasPlaying && EditorApplication.isPlayingOrWillChangePlaymode) SessionState.SetBool(AgentPlay.AgentPlayKey, true);
                }
                if (result is System.Collections.IEnumerator e) { running = e; runWaitUntil = 0; runWaitGame = -1; return; }
                WriteRun("OK", Show(result));
            }
            catch (Exception e) { if (Setup(e) is string su) WriteRun("SETUP", su); else if (NeedStop(e) is string nd) WriteRun("OK", nd); else WriteRun("ERROR", Exc(e)); }
        }

        static object waitToken; static double waitStarted; static int stepsLeft, runFrame0;
        // Hot.Step: the game was paused when it started (by the person or Hot.Pause) — then it stays paused after it
        static bool pausedAtStep, waited;   // waited: the check yielded (a frame, time, Step, Until) — frames were expected
        static System.Threading.Tasks.TaskCompletionSource<string> runTcs;
        static bool nextFresh; static string nextName, runName, runHead = "";

        // ── start-up code changed in Play: objects that already exist ran the old version and won't run the new one ──
        static readonly Dictionary<string, (string what, int live)> stale = new();
        static readonly HashSet<string> startupChanged = new();
        // the text of every `<name>(…) { … }` method body in a file (brace-matched), to tell whether an edit changed it
        static string Bodies(string text, string name)
        {
            var sb = new StringBuilder();
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"\b(void|IEnumerator)\s+" + name + @"\s*\([^)]*\)\s*\{"))
            {
                int depth = 0, i = m.Index + m.Length - 1;
                for (; i < text.Length; i++) { if (text[i] == '{') depth++; else if (text[i] == '}' && --depth == 0) break; }
                sb.Append(System.Text.RegularExpressions.Regex.Replace(text.Substring(m.Index, Math.Min(i + 1, text.Length) - m.Index), @"\s+", " ")).Append('\n');
            }
            return sb.ToString();
        }
        // instance field initializers per class (`float speed = 5;` at class level, not static/const): objects already made keep the old values
        // "Class|field" → its initializer: only a field kept with another initializer is stale (a new field gets its own value at once)
        static Dictionary<string, string> Defaults(string text)
        {
            var found = new Dictionary<string, string>(); var classes = new Stack<(string name, int depth)>(); string next = null; int depth = 0;
            foreach (var raw in text.Split('\n'))
            {
                var line = System.Text.RegularExpressions.Regex.Replace(raw.Split(new[] { "//" }, StringSplitOptions.None)[0], @"\s+", " ").Trim();
                System.Text.RegularExpressions.Match f;
                if (classes.Count > 0 && depth == classes.Peek().depth + 1 && line.EndsWith(";") && !line.Contains("=>")
                    && (f = System.Text.RegularExpressions.Regex.Match(System.Text.RegularExpressions.Regex.Replace(line, @"^(\[[^\]]*\]\s*)*", ""), @"^[\w<>\[\],.? ]+\s(\w+)\s*=(?!=)(.*)$")).Success
                    && !System.Text.RegularExpressions.Regex.IsMatch(line, @"\b(static|const)\b"))
                    found[classes.Peek().name + "|" + f.Groups[1].Value] = f.Groups[2].Value.Trim();
                var c = System.Text.RegularExpressions.Regex.Match(line, @"\bclass\s+(\w+)");
                if (c.Success) next = c.Groups[1].Value;
                foreach (var ch in line)
                    if (ch == '{') { if (next != null) { classes.Push((next, depth)); next = null; } depth++; }
                    else if (ch == '}') { depth--; if (classes.Count > 0 && classes.Peek().depth == depth) classes.Pop(); }
            }
            return found;
        }
        static void NoteStale(Type t, string what)
        {
            int live = 0;
            try
            {
                // only objects that really ran it: Start/OnEnable — enabled and active; Awake — active; field defaults — any
                if (typeof(UnityEngine.Object).IsAssignableFrom(t))
                    live = UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None).Count(o =>
                        what == "fields" || !(o is Component co) || (what == "Awake" ? co.gameObject.activeInHierarchy : !(co is Behaviour b) || b.isActiveAndEnabled));
            }
            catch { }
            if (live == 0) return;
            var key = t.Name + "." + what;
            stale[key] = (what, live);
        }
        /// Stale start-up code is a restart reason (the same as RESTART): one line per class, then forgotten (once per edit).
        static IEnumerable<string> StaleRestart()
        {
            var lines = stale.Select(kv => kv.Value.what == "fields"
                ? $"field defaults of {kv.Key.Split('.')[0]} changed — objects already in the game keep the old values"
                : $"{kv.Value.what}() of {kv.Key.Split('.')[0]} changed — objects already in the game ran the old one").ToList();
            stale.Clear();
            return lines;
        }
        /// The editor keeps ticking (and App Nap is off) while something must happen on time without focus — the restart countdown.
        internal static void Wake() { BindPump(); NoNap(true); }
        static string StaleNote()
        {
            if (stale.Count == 0) return "";
            var lines = stale.Select(kv => $"{kv.Key.Split('.')[0]}: {kv.Value.what} changed — the {kv.Value.live} {kv.Key.Split('.')[0]} already in the game ran the old version and won't run the new one").ToList();
            stale.Clear();
            return "start-up code changed in Play: " + string.Join("; ", lines) + ". If the game doesn't follow the new code, restart Play (mcp__flexlab__run {play:\"restart\"}) before changing more code.\n";
        }

        // ── code saved since the previous check, per file: applied / failed / pending (the last line of every result) ──
        static readonly Dictionary<string, string> sinceRun = new();
        static string CodeFooter()
        {
            if (!EditorApplication.isPlaying)
                return "code: not in Play — Unity compiles saved .cs itself" + (EditorUtility.scriptCompilationFailed ? "; its last compile has errors (the Console lists them)" : "; its last compile succeeded");
            var parts = sinceRun.Select(kv => (file: kv.Key, state: kv.Value)).ToList();
            foreach (var f in pending.Concat(queue.ToArray().Select(Rel)).Where(f => f != null && f.EndsWith(".cs")).Distinct().ToList())
            { parts.RemoveAll(p => p.file == f); parts.Add((f, "pending (not applied yet)")); }
            sinceRun.Clear();
            var staleNote = StaleNote();
            if (parts.Count == 0) return staleNote + "code saved since the previous check: none";
            return staleNote + "code saved since the previous check: " + string.Join("; ", parts.Take(8).Select(p => Path.GetFileName(p.file) + " " + (p.state.Length > 160 ? p.state.Substring(0, 160) + "…" : p.state)))
                   + (parts.Count > 8 ? $"; +{parts.Count - 8} more" : "");
        }

        // ── stages: a named state a check starts from (FlexLabChecks/stages/<name>.cs) — check code that brings the game there ──
        public const string StagesDir = ChecksDir + "/stages";
        static string StageFile(string name) => Path.Combine(StagesDir, string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '-' : ch)) + ".cs");
        /// The saved stages for the game map: "in-flight — airborne at 1600 m, 2.3 s".
        public static List<string> StageList()
        {
            try
            {
                if (!Directory.Exists(StagesDir)) return new List<string>();
                return Directory.GetFiles(StagesDir, "*.cs").OrderBy(f => f).Take(12).Select(f =>
                {
                    var first = File.ReadLines(f).FirstOrDefault() ?? "";
                    var m = System.Text.RegularExpressions.Regex.Match(first, @"^// FlexLab stage ""(.+?)"" — (.*?); ([\d.]+ s);");
                    return m.Success ? $"{m.Groups[1].Value} — {m.Groups[2].Value}, {m.Groups[3].Value}" : Path.GetFileNameWithoutExtension(f);
                }).ToList();
            }
            catch { return new List<string>(); }
        }
        /// The saved checks for the game map: "dash (4 rows, 3 s) · wave-spawner (6 rows, 41 s, stage raid)".
        public static List<string> CheckList()
        {
            try
            {
                if (!Directory.Exists(ChecksDir)) return new List<string>();
                return Directory.GetFiles(ChecksDir, "*.check").OrderBy(f => f).Take(15).Select(f =>
                {
                    var first = File.ReadLines(f).FirstOrDefault() ?? "";
                    var n = System.Text.RegularExpressions.Regex.Match(first, @"^// FlexLab check ""(.+?)"" — passed (\d+) rows");
                    var took = System.Text.RegularExpressions.Regex.Match(first, @"; took ([\d.]+ s)");
                    var st = System.Text.RegularExpressions.Regex.Match(first, @"; stage ([^;]+)");
                    return n.Success ? $"{n.Groups[1].Value} ({n.Groups[2].Value} rows{(took.Success ? ", " + took.Groups[1].Value : "")}{(st.Success ? ", stage " + st.Groups[1].Value.Trim() : "")})" : Path.GetFileNameWithoutExtension(f);
                }).ToList();
            }
            catch { return new List<string>(); }
        }
        // `yield return Hot.Stage("name");` → the stage's code inlined in a block of its own, with its own file name and line numbers
        static readonly System.Text.RegularExpressions.Regex StageCall = new System.Text.RegularExpressions.Regex(@"yield\s+return\s+(?:global::)?Hot\.Stage\(\s*""([^""]+)""\s*\)\s*;");
        static string InlineStages(string body, List<string> used, int depth = 0)
        {
            if (depth >= 3) return body;
            var ms = StageCall.Matches(body).Cast<System.Text.RegularExpressions.Match>().Reverse().ToList();
            foreach (var m in ms)
            {
                var name = m.Groups[1].Value; var f = StageFile(name);
                if (!File.Exists(f)) continue;   // Hot.Stage itself then says there is no such stage
                var lines = File.ReadAllText(f).Replace("\r", "").Split('\n');
                var code = InlineStages(string.Join("\n", lines.Skip(1)), used, depth + 1);
                int line = body.Substring(0, m.Index).Count(ch => ch == '\n') + 1;
                if (!used.Contains(name)) used.Add(name);
                // the stage's lines get run.cs line numbers of their own (10000 × its index + its line): the result maps them back
                int baseLine = (used.IndexOf(name) + 1) * 10000;
                body = body.Substring(0, m.Index) + $"{{ global::Hot.StageBegin(\"{name}\");\n#line {baseLine + 2}\n{code}\n#line {line}\n}} global::Hot.StageDone(\"{name}\");" + body.Substring(m.Index + m.Length);
            }
            return body;
        }
        /// run.cs:20002 → stage-in-zone.cs:2 (and "line 20002" in the why block)
        static string StageLines(string text)
        {
            if (stagesUsed.Count == 0) return text;
            string Map(int n) => n / 10000 - 1 < stagesUsed.Count ? $"stage-{Path.GetFileNameWithoutExtension(StageFile(stagesUsed[n / 10000 - 1]))}.cs" : "run.cs";
            text = System.Text.RegularExpressions.Regex.Replace(text, @"run\.cs([:(])(\d{5,})", m => { int n = int.Parse(m.Groups[2].Value); return Map(n) + m.Groups[1].Value + (n % 10000); });
            return System.Text.RegularExpressions.Regex.Replace(text, @"\bline (\d{5,})\b", m => { int n = int.Parse(m.Groups[1].Value); return $"line {n % 10000} of {Map(n)}"; });
        }
        static string SaveStage(string name, string code, double secs)
        {
            try
            {
                Directory.CreateDirectory(StagesDir);
                var said = code.Replace("\r", "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("//"))?.TrimStart('/').Trim() ?? "";
                var f = StageFile(name);
                File.WriteAllText(f, $"// FlexLab stage \"{name}\" — {(said.Length > 0 ? said : "(no description: start the code with a // line)")}; {secs:0.0} s; saved {DateTime.Now:yyyy-MM-dd}\n" + code.TrimEnd() + "\n");
                return f.Replace('\\', '/');
            }
            catch { return null; }
        }

        // ── saved checks: a named check that passed, in FlexLabChecks/<name>.check (project root, for git): the mechanics' regression suite ──
        public const string ChecksDir = "FlexLabChecks";
        // a named check outlives a Play restart (its script reload empties the list of kept checks): its latest code is kept beside the run logs
        const string KeptDir = "Library/FlexLabLive/checks-kept";
        static void KeepCheck(string name, NamedCheck c)
        {
            try
            {
                Directory.CreateDirectory(KeptDir);
                File.WriteAllText(Path.Combine(KeptDir, Path.GetFileName(CheckFile(name))), $"// FlexLab check \"{name}\" — kept; fresh: {(c.Fresh ? "true" : "false")}\n" + c.Code.TrimEnd() + "\n");
            }
            catch { }
        }
        static string CheckFile(string name) => Path.Combine(ChecksDir, string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '-' : ch)) + ".check");
        static string SaveCheck(string name, NamedCheck c)
        {
            try
            {
                var f = CheckFile(name);
                Directory.CreateDirectory(ChecksDir);
                var lag = (lastSecs > 0 ? $"; took {lastSecs:0.0} s" : "") + (stagesUsed.Count > 0 ? "; stage " + string.Join(", ", stagesUsed) : "")
                          + (global::Hot.World.LastLag is global::Hot.LagStat l ? $"; lag: usual {l.usual:0.0} worst {l.worst:0} hitches {l.hitches}" : "");
                File.WriteAllText(f, $"// FlexLab check \"{name}\" — passed {c.Last.Count} rows on {DateTime.Now:yyyy-MM-dd HH:mm}; fresh: {(c.Fresh ? "true" : "false")}{lag}\n" + c.Code.TrimEnd() + "\n");
                return f.Replace('\\', '/');
            }
            catch { return null; }
        }
        /// The saved checks' names (FlexLabChecks/*.check).
        public static List<string> SavedChecks()
        {
            try { return Directory.Exists(ChecksDir) ? Directory.GetFiles(ChecksDir, "*.check").Select(f => LoadCheck(f).name).Where(n => n != null).OrderBy(n => n).ToList() : new List<string>(); }
            catch { return new List<string>(); }
        }
        static (string name, NamedCheck check) LoadCheck(string file)
        {
            try
            {
                var text = File.ReadAllText(file).Replace("\r", "");
                var first = text.Split('\n')[0];
                var m = System.Text.RegularExpressions.Regex.Match(first, @"^// FlexLab check ""(.+?)"".*fresh: (true|false)");
                if (!m.Success) return (Path.GetFileNameWithoutExtension(file), new NamedCheck { Code = text, Fresh = true });
var h = System.Text.RegularExpressions.Regex.Match(first, @"hitches (\d+)");
                return (m.Groups[1].Value, new NamedCheck { Code = text.Substring(first.Length + 1), Fresh = m.Groups[2].Value == "true", SavedHitches = h.Success ? int.Parse(h.Groups[1].Value) : -1 });
            }
            catch { return (null, null); }
        }

        // ── named checks: kept for this Play, rerun together against the current code ──
        sealed class NamedCheck { public string Code, Kind; public bool Fresh; public int Runs, SavedHitches = -1; public List<(string name, bool ok, string detail)> Last, Prev; }
        static readonly Dictionary<string, NamedCheck> named = new();
        static readonly List<string> namedOrder = new();
        public static IReadOnlyList<string> NamedChecks => namedOrder;

        /// Rerun the checks kept by name (all, or those named) one after another, each as it was run (fresh or not), and give one table:
        /// per check its Hot.Expect rows, marking rows that differ from that check's previous run.
        public static async System.Threading.Tasks.Task<string> RecheckAsync(IEnumerable<string> names = null, bool saved = false)
        {
            var want = names?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
            var onDisk = SavedChecks();
            var list = want != null && want.Count > 0 ? want : saved ? onDisk : namedOrder.ToList();
            // a Play restart forgets the checks kept by name: the saved ones stand in for them
            if (list.Count == 0 && !saved && onDisk.Count > 0 && EditorApplication.isPlaying) { list = onDisk; saved = true; }
            if (list.Count == 0) return saved ? $"recheck: no saved checks ({ChecksDir}/ is empty: a named check that fully passes in Play is saved there)"
                                              : "recheck: no named checks in this Play yet (run with a name keeps one)" + (onDisk.Count > 0 ? $"; {onDisk.Count} saved: `saved:true` reruns them" : "");
            // a saved check not kept in this Play is taken from its file
            foreach (var n in list.Where(n => !named.ContainsKey(n)).ToList())
            {
                // the newer of the saved one (its last full pass) and the kept one (its latest code, passing or not)
                // (every saved one: the saved proof only — a later attempt that failed is not the mechanic's check)
                var f = (saved ? new[] { ChecksDir } : new[] { ChecksDir, KeptDir }).Where(Directory.Exists).SelectMany(dir => Directory.GetFiles(dir, "*.check")).Where(x => LoadCheck(x).name == n)
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (f == null) continue;
                named[n] = LoadCheck(f).check; namedOrder.Add(n);
            }
            if (list.Any(n => named.ContainsKey(n)) && !EditorApplication.isPlaying && saved) return "recheck: saved checks run in the game — enter Play first (run {play:\"on\"}), then recheck";
            var blocks = new List<string>(); int rows = 0, pass = 0, changed = 0, notPassing = 0;
            foreach (var n in list)
            {
                if (!named.TryGetValue(n, out var c)) { blocks.Add($"{n}: no check by this name (kept: {(namedOrder.Count > 0 ? string.Join(", ", namedOrder) : "none")})"); notPassing++; continue; }
                var text = await RunAsync(c.Code, c.Fresh, n);
                var head = text.Split('\n')[0];
                var kind = head.Split(' ').Skip(1).FirstOrDefault() ?? "?";
                var last = c.Last ?? new List<(string name, bool ok, string detail)>();
                var prev = c.Runs > 1 ? c.Prev : null;
                int cp = last.Count(r => r.ok), cc = 0;
                var rowLines = new List<string>();
                foreach (var r in last.OrderBy(r => r.ok))
                {
                    string mark = "";
                    if (prev != null)
                    {
                        var before = prev.FirstOrDefault(p => p.name == r.name);
                        if (before.name == null) mark = " [new row]";
                        else if (before.ok != r.ok) mark = $" [changed: was {(before.ok ? "✓" : "✗")}{(string.IsNullOrEmpty(before.detail) ? "" : " " + before.detail)}]";
                        else if ((before.detail ?? "") != (r.detail ?? "")) mark = $" [changed: was {before.detail}]";
                    }
                    if (mark.Length > 0) cc++;
                    rowLines.Add($"  {(r.ok ? "✓" : "✗")} {r.name}{(string.IsNullOrEmpty(r.detail) ? "" : " — " + r.detail)}{mark}");
                }
                if (prev != null) foreach (var p in prev.Where(p => !last.Any(r => r.name == p.name))) { rowLines.Add($"  · {p.name} — no longer checked [changed: was {(p.ok ? "✓" : "✗")}]"); cc++; }
                rows += last.Count; pass += cp; changed += cc;
                if (kind != "OK" || cp < last.Count) notPassing++;
                var took = System.Text.RegularExpressions.Regex.Match(head, @"took ([\d.]+ s), game frames: (\d+)");
                var sb = new StringBuilder($"{n} — {kind}{(took.Success ? $" in {took.Groups[1].Value}, {took.Groups[2].Value} frames" : "")}, {cp}/{last.Count} rows pass"
                    + (prev == null ? " (no earlier run to compare)" : cc > 0 ? $", {cc} changed since its previous run" : ", same as its previous run")
                    + (c.SavedHitches >= 0 && System.Text.RegularExpressions.Regex.Match(text, @"lag: .*? · (\d+) hitch") is var hm && hm.Success && int.Parse(hm.Groups[1].Value) != c.SavedHitches
                        ? $"; hitches {c.SavedHitches} → {hm.Groups[1].Value} since it was saved" : ""));
                foreach (var l in rowLines) sb.Append("\n" + l);
                if (kind != "OK" || last.Count == 0)
                {   // no rows to show, or it failed: what the check said or how it failed
                    var said = text.Split('\n').Skip(1).Select(l => l.TrimEnd())
                        .Where(l => l.Length > 0 && !l.StartsWith("code saved since") && !l.StartsWith("code: ") && !l.StartsWith("world during") && !l.StartsWith("  ") && !l.StartsWith("fresh: ")).Take(6);
                    foreach (var l in said) sb.Append("\n  " + l);
                }
                if (kind != "OK" || cp < last.Count)
                {   // a failing check keeps its why: block — what it tried, read and saw
                    var wl = text.Split('\n'); int wi = Array.FindIndex(wl, l => l.StartsWith("why ("));
                    if (wi >= 0) { sb.Append("\n  " + wl[wi].TrimEnd()); for (int k = wi + 1; k < wl.Length && wl[k].StartsWith("  "); k++) sb.Append("\n  " + wl[k].TrimEnd()); }
                }
                blocks.Add(sb.ToString());
            }
            return $"recheck {DateTime.Now:HH:mm:ss}: {list.Count} check(s), {list.Count - notPassing} fully pass; rows {pass}/{rows} pass, {changed} changed since each check's previous run\n" + string.Join("\n", blocks);
        }

        /// For commands (unity command flexlab run): run C# lines in the game and wait for the result.
        /// fresh: the scene is put back to the savepoint first (Hot.Save; the first fresh run takes it). name: the check is kept under
        /// this name for this Play, for RecheckAsync.
        /// Ends the check in progress with this answer (Play ended under it, or it hung): whoever waits for it goes on.
        /// The game was paused by FlexLab itself (a check's Hot.Pause, a pause point, a step wait) — not by the person.
        public static bool OwnPause;
        static double personPausedAt = -1;
        /// The person paused the game while a check waits on it: the check would wait for frames that never come — it stops here
        /// and says so (their pause stays).
        static void WatchPersonPause()
        {
            bool personPause = running != null && EditorApplication.isPlaying && EditorApplication.isPaused && !OwnPause && !SessionState.GetBool(AgentMcp.PausedKey, false);
            if (!personPause) { personPausedAt = -1; return; }
            if (personPausedAt < 0) { personPausedAt = EditorApplication.timeSinceStartup; return; }
            if (EditorApplication.timeSinceStartup - personPausedAt < 2) return;
            personPausedAt = -1;
            DropCheck("ERROR the person paused the game during the check — it stopped here. Their pause stays: don't unpause it; ask them, or go on without the game.");
        }

        /// "No space left on device" (macOS ENOSPC 28) / "There is not enough space on the disk" (Windows 0x70).
        internal static bool IsDiskFull(Exception e)
        {
            for (; e != null; e = e.InnerException)
                if (e is IOException io && ((io.HResult & 0xFFFF) is 28 or 0x70 or 0x27) || (e.Message ?? "").IndexOf("space", StringComparison.OrdinalIgnoreCase) >= 0 && (e.Message.Contains("No space") || e.Message.Contains("not enough space"))) return true;
            return false;
        }

        internal static bool DropCheck(string why)
        {
            if (running == null && runTcs == null) return false;
            why += StoodAt();
            running = null; waitToken = null; checkOn = false; HotFields.Counting = false;
            try { global::Hot.FilmWait.AbortAll(); global::Hot.ResetTime(); global::Hot.PutBack(); } catch { }   // a dropped check doesn't leave the game fast or slow
            var tcs = runTcs; runTcs = null; tcs?.TrySetResult(why);
            return true;
        }

        public static System.Threading.Tasks.Task<string> RunAsync(string code, bool fresh = false, string name = null, string stage = null)
        {
            if ((running != null || runTcs != null) && EditorApplication.timeSinceStartup - runStarted > 150) DropCheck("ERROR the previous check hung — dropped it");   // never stuck for good
            if (running != null || runTcs != null) return System.Threading.Tasks.Task.FromResult("ERROR another check is already running");
            runTcs = new System.Threading.Tasks.TaskCompletionSource<string>();
            nextFresh = fresh; nextName = string.IsNullOrWhiteSpace(name) ? null : name.Trim(); nextStage = string.IsNullOrWhiteSpace(stage) ? null : stage.Trim();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RunFile));
                File.WriteAllText(RunFile, code);
            }
            catch (Exception e)
            {   // the check never started: free it at once (else every next check is "already running" until it times out)
                runTcs = null;
                return System.Threading.Tasks.Task.FromResult(IsDiskFull(e)
                    ? "ERROR the disk is full — Unity can't write files (" + e.Message + "). Tell the person to free disk space; nothing works until then."
                    : "ERROR the check couldn't start: " + e.GetType().Name + ": " + e.Message);
            }
            var t = runTcs.Task;
            if (!Active)   // outside Play — run in the editor (no game), waits go by editor frames
            {
                EditorApplication.CallbackFunction step = null;
                step = () => { if (runTcs == null) { EditorApplication.update -= step; return; } WatchRun(); };
                EditorApplication.update += step;
            }
            return t;
        }

        static bool StepWaitDone()
        {
            if (waitToken is global::Hot.UntilWait u)
            {
                bool ok = false;
                try { ok = u.Cond(); } catch (Exception e) { global::Hot.Out.Add("until: condition threw " + e.GetType().Name + ": " + e.Message); ok = false; waitToken = null; global::Hot.Ok = false; return true; }
                bool gameClock = untilGame0 >= 0 && EditorApplication.isPlaying;   // a stepped wait counts game time
                var el = gameClock ? Time.timeAsDouble - untilGame0 : EditorApplication.timeSinceStartup - waitStarted;
                if (gameClock && EditorApplication.timeSinceStartup - waitStarted > u.Timeout) el = Math.Max(el, u.Timeout + 1e-3);   // a game that paused itself: real time ends it
                bool over = overEnd >= 0;
                if (u.Leaves != null && !over) foreach (var lf in u.Leaves) lf.Read(global::Hot.World.T);
                // the row fails at its timeout; in Play the wait watches on a little (to 3x, at most 30 s more) so the result
                // tells the time it really needs, instead of a rerun to find it. The why block keeps the values at the timeout.
                if (!ok && !over && el > u.Timeout && EditorApplication.isPlaying && u.Timeout > 0)
                {
                    global::Hot.Did($"until \"{u.What ?? "condition"}\" NOT reached");
                    if (failWait == null) { failWait = u; failWhat = $"until \"{u.What ?? u.Text ?? "condition"}\" NOT reached in {u.Timeout:0.##} s"; failT = global::Hot.World.T; failF = global::Hot.World.F; }
                    overEnd = Math.Min(u.Timeout * 3, u.Timeout + 30); return false;
                }
                if (over && (ok || el > overEnd || EditorApplication.timeSinceStartup - waitStarted > overEnd))
                {
                    var how0 = gameClock ? " of game time, stepped" : "";
                    global::Hot.Ok = false; overEnd = -1;
                    if (ok && failWait == u) failWhat += $"; it became true at {el:F2} s";
                    global::Hot.Out.Add($"until: {u.What ?? "condition"} — NOT reached in {u.Timeout:0.##} s; " + (ok ? $"it became true at {el:F2} s{how0}" : $"still not true at {el:F1} s{how0}") +
                        $" (FlexLab watched on to tell the time it needs; the check went on from there, {Time.frameCount - untilFrame0} frames)");
                    waitToken = null; return true;
                }
                if (over) return false;
                if (ok || el > u.Timeout)
                {
                    global::Hot.Ok = ok;
                    global::Hot.Did($"until \"{u.What ?? "condition"}\" {(ok ? "yes" : "NOT reached")}");
                    if (!ok && failWait == null) { failWait = u; failWhat = $"until \"{u.What ?? u.Text ?? "condition"}\" NOT reached in {u.Timeout:0.##} s"; failT = global::Hot.World.T; failF = global::Hot.World.F; }
                    var how = gameClock ? " of game time, stepped (±0.05 s)" : "";
                    global::Hot.Out.Add(ok ? $"until: {u.What ?? "condition"} — yes, after {el:F2} s{how} ({Time.frameCount - untilFrame0} frames)" : $"until: {u.What ?? "condition"} — NOT reached in {u.Timeout:0.##} s{how} ({Time.frameCount - untilFrame0} frames)");
                    waitToken = null; return true;
                }
                return false;
            }
            if (waitToken is string shot) { if (!File.Exists(shot) && EditorApplication.timeSinceStartup - waitStarted < 3) return false; waitToken = null; return true; }
            if (waitToken is global::Hot.FilmWait fw) { if (!fw.Tick()) return false; waitToken = null; return true; }
            if (waitToken is global::Hot.StepWait)
            {
                if (!EditorApplication.isPlaying) { waitToken = null; return true; }
                // Exactly n frames from the yield: the game runs at its own speed, with real frame times (no pause and no
                // EditorApplication.Step, which is about one frame a second in a background Unity); the end-of-frame hook goes on
                // with the check right after the n-th frame. A game that was paused is paused again after them.
                if (Time.frameCount >= stepsLeft) { if (pausedAtStep) { OwnPause = true; EditorApplication.isPaused = true; } waitToken = null; return true; }
                if (EditorApplication.isPaused) EditorApplication.isPaused = false;
                return false;
            }
            return true;
        }
        static int untilFrame0; static double overEnd = -1;   // a failed Until watching on past its timeout, up to this many seconds
        static double untilGame0 = -1, fastSlowAt = -1, waitGame0; static bool fastPending; static int fastPendFrame;   // a fast Until's game-time start; a fast seconds wait goes back to 1x for its last second
        // real time spent in `yield return null` loops (a hand-made wait): over 10 s the result points at Hot.Until / Hot.Wait
        static double handS, nullAt = -1; static int handLine;
        static bool Stepped(bool? fast, double seconds) => fast == true ? seconds > 1.5 : fast == null && seconds >= 5;

        static void StepRun()
        {
            if (fastSlowAt >= 0 && Time.timeAsDouble >= fastSlowAt) { global::Hot.WaitFastOff(); fastSlowAt = -1; }
            if (fastPending && Time.frameCount - fastPendFrame >= 10)
            {   // the wait's first 10 frames ran at 1x: now the editor's real pace is known
                fastPending = false;
                if (waitToken is global::Hot.UntilWait) { if (global::Hot.WaitFastOn()) untilGame0 = waitGame0; }
                else if (runWaitGame >= 0 && runWaitGame - Time.time > 1 && global::Hot.WaitFastOn()) fastSlowAt = Time.timeAsDouble + (runWaitGame - Time.time) - 1;
            }
            if (nullAt >= 0 && waitToken == null) { handS += EditorApplication.timeSinceStartup - nullAt; nullAt = -1; }
            if (waitToken != null && !StepWaitDone()) return;
            // a wait in seconds is game time while the game runs (a slow frame doesn't make "1 s" shorter in the game), capped in real time
            if (runWaitGame >= 0) { if (Time.time < runWaitGame && EditorApplication.isPlaying && EditorApplication.timeSinceStartup < runWaitUntil) return; runWaitGame = -1; runWaitUntil = 0; }   // done: its real-time cap must not hold up a later Until or Step
            else if (EditorApplication.timeSinceStartup < runWaitUntil) return;
            global::Hot.WaitFastOff(); fastSlowAt = -1; untilGame0 = -1; fastPending = false;   // the wait is over: what follows runs at 1x
            if (EditorApplication.timeSinceStartup - runStarted > 120) { running = null; waitToken = null; try { global::Hot.FilmWait.AbortAll(); } catch { } WriteRun("ERROR", "check ran longer than 120 s — stopped it" + StoodAt()); return; }
            global::Hot.World.Frame();
            Application.logMessageReceived += RunLog; ConsoleWatch.InCheck = true;
            try
            {
                waitWhat = null;
                HotFields.LoopClock();
                if (!running.MoveNext()) { running = null; WriteRun("OK", ""); return; }
                var c = running.Current; waited = true;
                if (c is global::Hot.UntilWait || c is global::Hot.StepWait || c is global::Hot.FilmWait)
                {
                    waitToken = c; waitStarted = EditorApplication.timeSinceStartup; untilFrame0 = Time.frameCount; overEnd = -1;
                    waitWhat = c is global::Hot.UntilWait uw0 ? $"until \"{uw0.What ?? "condition"}\"" : c is global::Hot.StepWait sw0 ? $"Hot.Step({sw0.Frames})" : "a film";
                    if (c is global::Hot.StepWait sw) { pausedAtStep = EditorApplication.isPaused; stepsLeft = Time.frameCount + sw.Frames; EditorApplication.isPaused = false; }
                    if (c is global::Hot.UntilWait uw && Stepped(uw.Fast, uw.Timeout) && EditorApplication.isPlaying) { fastPending = true; fastPendFrame = Time.frameCount; waitGame0 = Time.timeAsDouble; }
                    return;
                }
                double wait = c is float f ? f : c is double d ? d : c is int i ? i : c is global::Hot.SecondsWait sec ? sec.Seconds : 0;
                if (c is WaitForSeconds w) wait = typeof(WaitForSeconds).GetField("m_Seconds", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(w) is float ws ? ws : 0;
                bool gameTime = wait > 0 && EditorApplication.isPlaying && !EditorApplication.isPaused;
                if (wait > 0) { waitWhat = $"a {wait:0.##} s wait"; global::Hot.Did($"wait {wait:0.##} s"); }
                runWaitGame = gameTime ? Time.time + (float)wait : -1;
                runWaitUntil = EditorApplication.timeSinceStartup + (gameTime ? wait * 4 + 2 : wait);
                if (gameTime && Stepped(c is global::Hot.SecondsWait sw2 ? sw2.Fast : null, wait)) { fastPending = true; fastPendFrame = Time.frameCount; }
                if (c == null) { nullAt = EditorApplication.timeSinceStartup; handLine = global::Hot.Line; }
                if (c is string shot && global::Hot.Shots.Contains(shot)) { if (!File.Exists(shot)) { waitToken = shot; waitStarted = EditorApplication.timeSinceStartup; } }
                else if (c is string str) global::Hot.Out.Add(str);
            }
            catch (Exception e) { running = null; if (Setup(e) is string su) WriteRun("SETUP", su); else if (NeedStop(e) is string nd) WriteRun("OK", nd); else WriteRun("ERROR", Exc(e)); }
            finally { Application.logMessageReceived -= RunLog; ConsoleWatch.InCheck = false; global::Hot.World.Absorb(); }
        }

        // where the moving things were when a check started (players, physics bodies), to say what it left moved
        static readonly Dictionary<Transform, Vector3> places = new();
        static double lastCheckEnd = -1000;
        static void NotePlaces()
        {
            // a check soon after another keeps the starting places of the first: a check that puts things back isn't "moving" them
            if (EditorApplication.timeSinceStartup - lastCheckEnd < 60 && places.Count > 0) return;
            places.Clear();
            if (!EditorApplication.isPlaying) return;
            foreach (var c in UnityEngine.Object.FindObjectsByType<CharacterController>(FindObjectsSortMode.None).Take(50)) places[c.transform] = c.transform.position;
            foreach (var r in UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None).Take(200)) places[r.transform] = r.transform.position;
        }
        static string lastMoved;
        static string MovedSince()
        {
            lastCheckEnd = EditorApplication.timeSinceStartup;
            // an animated character's bones move with it: only the objects themselves count
            static bool Bone(Transform t) => t.GetComponentInParent<Animator>() is Animator a && a.transform != t && !t.GetComponent<Collider>() && !t.GetComponent<CharacterController>();
            var moved = places.Where(kv => kv.Key && Vector3.Distance(kv.Value, kv.Key.position) > 0.5f && !Bone(kv.Key))
                .Select(kv => $"{(global::Hot.PathOf(kv.Key.gameObject))} {kv.Value:F1}→{kv.Key.position:F1}").Take(5).ToList();
            return string.Join("; ", moved);
        }

        // a player or body that ended far below every static surface fell out of the world — usually the test put it inside or behind geometry
        static string Fell()
        {
            if (!EditorApplication.isPlaying) return "";
            var bodies = places.Keys.Concat(global::Hot.Placed).Concat(UnityEngine.Object.FindObjectsByType<CharacterController>(FindObjectsSortMode.None).Take(50).Select(c => c.transform))
                .Where(t => t).Distinct().ToList();
            if (bodies.Count == 0) return "";
            float floor = float.MaxValue;
            foreach (var c in UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsSortMode.None))
                if (c.enabled && !c.isTrigger && !c.attachedRigidbody && !(c is CharacterController)) floor = Mathf.Min(floor, c.bounds.min.y);
            if (floor == float.MaxValue) return "";
            var fell = bodies.Where(t => t.position.y < floor - 2).Take(3).Select(t => $"{t.name} fell to y {t.position.y:0.#}").ToList();
            return fell.Count == 0 ? "" : $"{string.Join("; ", fell)}: below every floor (lowest surface y {floor:0.#}); the test likely put it inside/behind geometry";
        }

        // keys a check held and didn't release (it threw, or forgot): they would keep the player walking after the check
        static bool InputUsed()
        {
            var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(x => x != null);
            try { return t != null && (bool)t.GetMethod("TakeUsed").Invoke(null, null); } catch { return false; }
        }

        static string ReleaseHeldInput()
        {
            var t = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(x => x != null);
            if (t == null) return "";
            try { var held = (string)t.GetMethod("HeldNames")?.Invoke(null, null) ?? ""; if (held.Length > 0) t.GetMethod("UpAll")?.Invoke(null, null); return held; }
            catch { return ""; }
        }

        static void RunLog(string m, string st, LogType t) { if (!m.StartsWith("[hot]")) runLog.Add((t == LogType.Log ? "log: " : t + ": ") + m.Split('\n')[0]); }

        // ── why a check failed: what it tried, what its wait read, the steps before, input nothing took, the game's code, the console ──
        static string runStage, nextStage; static readonly List<string> stagesUsed = new();
        static string runBody = "", failWhat; static float failT; static int failF; static global::Hot.UntilWait failWait;
        static string SrcLine(int n) { var ls = runBody.Replace("\r", "").Split('\n'); return n >= 1 && n <= ls.Length ? Cut(ls[n - 1].Trim(), 160) : null; }
        static string Cut(string s, int n) => s.Length > n ? s.Substring(0, n) + "…" : s;
        static string StoodAt() => running != null || runTcs != null ? (global::Hot.Line > 0 && SrcLine(global::Hot.Line) is string l ? $" — it stood at line {(global::Hot.Line)}: {l}" : "") : "";
        static int LineOf(string row)
        {
            var ls = runBody.Replace("\r", "").Split('\n');
            for (int i = 0; i < ls.Length; i++) if (ls[i].Contains("Expect(\"" + row + "\"") || ls[i].Contains("Need(\"" + row + "\"")) return i + 1;
            return -1;
        }
        /// A Hot.Need that failed: the check ends there, with the rows it didn't reach.
        static string NeedStop(Exception e)
        {
            e = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            if (!(e is global::Hot.NeedNotMet)) return null;
            var rest = System.Text.RegularExpressions.Regex.Matches(runBody, "Hot\\.(?:Expect|Need)\\(\\s*\"([^\"]+)\"").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value)
                .Distinct().Where(n => !global::Hot.Checks.Any(c => c.name == n)).ToList();
            return $"stopped at \"{e.Message}\" (Hot.Need)" + (rest.Count > 0 ? " — not reached: " + string.Join(", ", rest) : "");
        }
        static bool ProjectType(Type t)
        {
            if (t.Assembly.IsDynamic) return false;
            var n = t.Assembly.GetName().Name;
            if (n.StartsWith("Unity") || n.StartsWith("FlexLab") || n.StartsWith("com.") || n.StartsWith("FishNet") || n.StartsWith("Mirror") || n.StartsWith("__")) return false;
            try { return t.Assembly.Location.Replace('\\', '/').Contains("Library/ScriptAssemblies"); } catch { return false; }
        }
        // the game's types the check names, and those changed in this Play: how many objects have them, which of their methods ran
        static IEnumerable<string> YourCode()
        {
            var types = new List<Type>(latest.Keys.Where(t => t != null));
            foreach (var t in TypeCache.GetTypesDerivedFrom<MonoBehaviour>())
                if (types.Count < 12 && !types.Contains(t) && ProjectType(t) && System.Text.RegularExpressions.Regex.IsMatch(runBody, "\\b" + System.Text.RegularExpressions.Regex.Escape(t.Name) + "\\b")) types.Add(t);
            Dictionary<string, int> hits; lock (HotFields.Hits) hits = new Dictionary<string, int>(HotFields.Hits);
            foreach (var t in types.Take(6))
            {
                string census = "";
                if (typeof(Component).IsAssignableFrom(t))
                {
                    var objs = UnityEngine.Object.FindObjectsByType(t, FindObjectsInactive.Include, FindObjectsSortMode.None);
                    if (objs.Length == 0) census = "no object in the scene has it";
                    else
                    {
                        int on = objs.Count(o => o is Behaviour b ? b && b.isActiveAndEnabled : o is Component c && c && c.gameObject.activeInHierarchy);
                        census = $"{objs.Length} object{(objs.Length == 1 ? "" : "s")} ({(global::Hot.PathOf(((Component)objs[0]).gameObject))}{(objs.Length > 1 ? ", …" : "")})" + (on < objs.Length ? $", {on} enabled and active" : ", enabled");
                    }
                }
                string calls = "";
                if (latest.TryGetValue(t, out var hot) && hot != null)
                {
                    var ms = hot.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        .Where(m => !m.IsSpecialName && !m.Name.Contains("<") && !m.Name.Contains("__")).Select(m => m.Name).Distinct()
                        .Select(m => (m, n: hits.TryGetValue(t.Name + "." + m, out var c) ? c : 0)).OrderBy(x => x.n > 0).Take(8).ToList();
                    if (ms.Count > 0) calls = ": " + string.Join(" · ", ms.Select(x => x.n == 0 ? $"{x.m} ×0 never ran" : $"{x.m} ×{x.n}"));
                }
                else if (census.Length > 0) calls = " (call counts only for code changed in this Play)";
                yield return $"{t.Name} — {(census.Length > 0 ? census : "not a component")}{calls}";
            }
        }
        static string Why(string kind, string text)
        {
            try
            {
                var rows = global::Hot.Checks; var at = global::Hot.CheckAt;
                string head = null; float t = global::Hot.World.T; int f = global::Hot.World.F, line = -1; global::Hot.UntilWait u = null;
                if (failWait != null) { head = failWhat; t = failT; f = failF; line = failWait.Line; u = failWait; }
                int bad = rows.FindIndex(r => !r.ok);
                if (bad >= 0 && bad < at.Count && (head == null || at[bad].t < t))
                { head = $"row \"{rows[bad].name}\" ✗{(string.IsNullOrEmpty(rows[bad].detail) ? "" : " — " + Cut(rows[bad].detail, 100))}"; t = at[bad].t; f = at[bad].f; line = LineOf(rows[bad].name); u = null; }
                if (head == null && (kind == "SETUP" || kind == "ERROR" && !text.StartsWith("did not compile")))
                {
                    head = Cut(text.Split('\n')[0], 200);
                    var m = System.Text.RegularExpressions.Regex.Match(text, "run\\.cs:(\\d+)");
                    line = m.Success ? int.Parse(m.Groups[1].Value) : global::Hot.Line;
                }
                if (head == null) return "";
                var src = line > 0 ? SrcLine(line) : null;
                var lines = new List<string>();
                if (src != null) lines.Add("tried: " + src);
                if (u?.Leaves != null && u.Leaves.Length > 0)
                    for (int i = 0; i < u.Leaves.Length; i++) lines.Add((i == 0 ? "watched: " : "         ") + u.Leaves[i].Line());
                var steps = global::Hot.Steps.Where(s => s.t <= t + 0.01f).ToList();
                if (u != null && steps.Count > 0 && steps[steps.Count - 1].s.StartsWith("until ")) steps.RemoveAt(steps.Count - 1);   // the failure itself
                if (steps.Count > 0) lines.Add("before it: " + string.Join(" · ", steps.Skip(Math.Max(0, steps.Count - 6)).Select(s => $"{s.s} {s.t:0.0}s")));
                foreach (var h in global::Hot.World.InputHints().Where(h => h.Contains("did not fire") || h.Contains("nothing visible followed") || h.Contains("no enabled input action")).Take(2))
                    lines.Add("input: " + h);
                var code = YourCode().ToList();
                for (int i = 0; i < code.Count; i++) lines.Add((i == 0 ? "your code: " : "           ") + code[i]);
                var around = ConsoleWatch.Around(t).ToList();
                for (int i = 0; i < around.Count; i++) lines.Add((i == 0 ? "console around it: " : "                   ") + around[i]);
                if (global::Hot.World.HitchesNear(t) is string lag) lines.Add("lag near it: " + lag);
                var sb = new StringBuilder($"why (first failure: {head}, at {t:0.00}s f{f}{(line > 0 ? $", line {line}" : "")}):\n");
                foreach (var l in lines.Take(24)) { if (sb.Length + l.Length > 1800) { sb.AppendLine("  …"); break; } sb.AppendLine("  " + l); }
                return sb.ToString();
            }
            catch (Exception e) { return "why: could not be read (" + e.GetType().Name + ": " + e.Message + ")\n"; }
        }

        /// A Hot.Require that wasn't met: the setup, not the game, needs fixing.
        static string Setup(Exception e)
        {
            e = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            if (e is global::Hot.SetupNotMet && global::Hot.CurrentStage is string st)
                return $"stage {st} no longer reaches its state — fix it: run {{stage:\"{st}\", code}} — setup not met: {e.Message}\nThe game was NOT tested past the stage.";
            return e is global::Hot.SetupNotMet ? "setup not met: " + e.Message + "\nThe game was NOT tested — none of the Expect rows ran. Fix the check's setup (where the player stands, what is spawned, what state comes first), not the game's code." : null;
        }
        static string Exc(Exception e)
        {
            e = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            var at = System.Text.RegularExpressions.Regex.Matches(e.StackTrace ?? "", @"in (?:.*/)?(run\.cs|stage-[\w-]+\.cs|Assets/[^:]+):(\d+)").Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value + ":" + m.Groups[2].Value).FirstOrDefault();
            return System.Text.RegularExpressions.Regex.Replace(e.GetType().Name + ": " + e.Message + (at != null ? " — " + at : ""), @"__hot\d+", "");
        }

        static string Show(object o)
        {
            if (o == null) return "";
            if (o is string s) return "return: " + s;
            if (o is System.Collections.IEnumerable list) return "return:\n" + string.Join("\n", list.Cast<object>().Take(200).Select(x => "  " + (x?.ToString() ?? "null")));
            return "return: " + o;
        }

        static float? fastWas;   // Hot.Fast's speed of the check being written (kept over the wait for screenshots)
        static void WriteRun(string kind, string text)
        {
            checkOn = false;
            fastWas = global::Hot.FastNow ?? fastWas;
            global::Hot.ResetTime(); fastSlowAt = -1; untilGame0 = -1; fastPending = false;   // Hot.Fast / Hot.Fixed last only for their check
            // A screenshot with UI is written at the end of the frame — wait for the files (up to 3 s).
            if (global::Hot.PendingShots.Any(p => !File.Exists(p)) && EditorApplication.timeSinceStartup - runStarted < 60)
            {
                var until = EditorApplication.timeSinceStartup + 3;
                EditorApplication.CallbackFunction w = null;
                w = () => { if (global::Hot.PendingShots.All(File.Exists) || EditorApplication.timeSinceStartup > until) { EditorApplication.update -= w; global::Hot.PendingShots.Clear(); WriteRun(kind, text); } };
                EditorApplication.update += w;
                return;
            }
            if (kind == "OK" && global::Hot.Checks.All(c => c.ok)) Later.Run(() => RunPassed?.Invoke());   // a failed Hot.Expect isn't a pass
            var held = ReleaseHeldInput();
            bool unlockedInput = EditorApplication.isPlaying && InputUsed() && Cursor.lockState != CursorLockMode.Locked;
            int frames = Time.frameCount - runFrame0;
            var secs = EditorApplication.timeSinceStartup - runStarted; lastSecs = secs;
            {
                var checkS = Math.Max(0, secs - compileS);
                LastTiming = (restoreS >= 0.05 ? $"restore {restoreS:0.0} · " : "") + $"compile {compileS:0.0} · check {checkS:0.0}"
                    + (frames > 0 ? $" ({frames} frames, {frames / Math.Max(checkS, 1e-3):0} fps; checker {(global::Hot.World.CheckerMs):0.0} ms/frame)" : "");
            }
            bool still = EditorApplication.isPlaying && frames == 0 && secs > 0.3 && waited;
            var sb = new StringBuilder($"{DateTime.Now:HH:mm:ss} {kind} check took {secs:F1} s, game frames: {frames}" +
                (still && EditorApplication.isPaused ? " — the game is paused (Unity's Pause button): no game time ran; Hot.Resume() continues it"
                 : still ? " — WARNING: the game is frozen (no frames ran), result is unreliable" : "") +
                (fastWas is float fx ? $" — ran at {fx:0.#}x game speed (Hot.Fast): a FAIL here may come from the speed, check it again without" : "") +
(fastWas == null ? global::Hot.FastHeader() : "") +
                (frames > 20 && secs > 0.5 && frames / secs < 20 && fastWas == null && global::Hot.FastReal == 0 ? $" — the editor ran at {frames / secs:0} fps: per-frame values (speed, distance per frame) are coarse; for them Hot.Fixed() steps physics evenly" : "") + "\n");
            fastWas = null;
            var kept = HotKeep.TakeReceipt();   // what the last Play's end saved (Hot.Keep)
            if (kept.Length > 0) sb.AppendLine(kept);
            if (runHead.Length > 0) sb.AppendLine(runHead);
            sb.Append(global::Hot.CheckRows());
            sb.Append(Why(kind, text));
            HotFields.Counting = false;
            foreach (var l in global::Hot.Out) sb.AppendLine("say: " + l);
            var vars = global::Hot.VarsLine();
            if (vars.Length > 0) sb.AppendLine(vars);
            // screenshots taken in the check — even when it didn't print their paths (open them with Read)
            var shots = global::Hot.Shots.Distinct().Where(File.Exists).ToList();
            foreach (var s in shots) if (!global::Hot.Out.Any(l => l.Contains(s))) sb.AppendLine("shot: " + s);
            if (shots.Count > 1) { var sheet = global::Hot.Sheet(shots); if (sheet != null) sb.AppendLine($"sheet: {sheet} (all {shots.Count} shots above in one image, in that order — open this one)"); }
            if (held.Length > 0) sb.AppendLine("released keys the check left held: " + held);
            if (handS > 10) sb.AppendLine($"{handS:0} s went by in a hand loop{(handLine > 0 ? $" (line {handLine})" : "")}: Hot.Until or Hot.Wait can run long waits stepped, faster");
            if (unlockedInput) sb.AppendLine("note: keys/mouse were sent while the cursor wasn't locked — many games ignore movement and look then; Hot.LockCursor() first");
            var fell = Fell();
            if (fell.Length > 0) sb.AppendLine(fell);
            var back = global::Hot.PutBack();   // after the fall check: where the test left them is what counts there
            if (back.Length > 0) sb.AppendLine(back);
            var moved = MovedSince();
            // said once: not after a check that ran no game frame or didn't compile, and not again while it is the same list
            bool ran = frames > 0 && !text.StartsWith("did not compile");
            if (moved.Length > 0 && ran && moved == lastMoved) sb.AppendLine("moved since the checks began: the same objects as in the last result");
            else if (moved.Length > 0 && ran) sb.AppendLine("moved since the checks began (" + (global::Hot.HasSave ? "if only a test moved them, rerun with `fresh:true` to put them back — no Play restart needed" : "if only a test moved them: a test that disturbs things runs with `fresh:true` — its first run takes a savepoint, each later one puts the scene back to it") + "): " + moved);
            if (ran) lastMoved = moved;
            sb.Append(global::Hot.World.End());
            foreach (var l in runLog.Take(100)) sb.AppendLine(l);
            if (text.Length > 0) sb.AppendLine(text);
            int newErrors = ConsoleWatch.NewErrors;
            sb.Append(ConsoleWatch.Take());
            sb.AppendLine(CodeFooter());
            if (runName != null && named.TryGetValue(runName, out var nc))
            {
                nc.Prev = nc.Last; nc.Last = global::Hot.Checks.ToList(); nc.Kind = kind; nc.Runs++;
                // a named check that fully passes in Play is saved beside the project: the mechanic keeps its proof after this Play
                bool passed = kind == "OK" && EditorApplication.isPlaying && nc.Last.Count > 0 && nc.Last.All(r => r.ok);
                if (passed && newErrors > 0) sb.AppendLine("not saved: an error was logged while it ran (console during the check) — a check that passes over an error is no proof");
                else if (passed && SaveCheck(runName, nc) is string saved)
                    sb.AppendLine($"saved as {saved} — `run {{recheck:true, saved:true}}` reruns every saved check (commit it with the mechanic)");
            }
            if (runStage != null)
            {   // run {stage, code}: a fresh run that ends OK, with a Hot.Require that held and no new error, is saved as the stage
                bool good = kind == "OK" && EditorApplication.isPlaying && global::Hot.RequiresMet > 0 && newErrors == 0 && global::Hot.Checks.All(c => c.ok);
                if (good && SaveStage(runStage, runBody, secs) is string sf) sb.AppendLine($"saved stage {sf} — a check starts in this state with `yield return Hot.Stage(\"{runStage}\");`");
                else sb.AppendLine($"stage {runStage} not saved: it must end OK in Play, with at least one Hot.Require that held and no new error");
            }
            runName = null; runStage = null;
            var final = StageLines(sb.ToString());
            try { File.WriteAllText(RunResult, final); } catch { }
            var tcs = runTcs; runTcs = null; tcs?.TrySetResult(final);
        }

        // ── data in Play: assets changed on disk (.asset settings, prefabs, materials…) are reimported by Unity right away ──
        static readonly HashSet<string> assetsChanged = new();
        static double assetsDue;
        static readonly string[] DataExt = { ".asset", ".prefab", ".mat", ".json", ".txt", ".csv", ".bytes", ".xml", ".anim", ".controller", ".physicMaterial", ".shadergraph", ".shader", ".png", ".jpg", ".wav", ".ogg", ".mp3" };
        static bool DataAsset(string rel) => rel.StartsWith("Assets/") && !rel.StartsWith("Assets/FlexLabRoom") && !rel.EndsWith(".unity") && DataExt.Any(e => rel.EndsWith(e, StringComparison.OrdinalIgnoreCase));

        static void ReimportAssets()
        {
            var list = assetsChanged.ToList(); assetsChanged.Clear();
            // a sound reimported while the game plays it: Unity's audio mixer thread may still read the clip being replaced
            // (Dear-Passanger, 2026-12-10: thousands of ALLOC_TEMP_AUDIO errors after .wav reimports in Play, then a crash).
            // Sources that have that clip under way (playing or paused partway) stop first and are put back after, as they were.
            // Not covered: a PlayOneShot of the clip on a source whose own clip is another one (Unity doesn't tell which clip a
            // one-shot plays); a source playing only a one-shot, or scheduled and not yet started, is left alone.
            var clips = new HashSet<string>(list.Where(a => AssetDatabase.GetMainAssetTypeAtPath(a) == typeof(AudioClip)));
            var held = new List<(AudioSource s, int at, bool paused)>();
            if (clips.Count > 0 && EditorApplication.isPlaying)
                foreach (var s in UnityEngine.Object.FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                    if (s.clip != null && s.timeSamples > 0 && clips.Contains(AssetDatabase.GetAssetPath(s.clip)))
                    { held.Add((s, s.timeSamples, !s.isPlaying)); s.Stop(); }
            foreach (var a in list)
                try { AssetDatabase.ImportAsset(a, ImportAssetOptions.ForceUpdate); } catch (Exception e) { FlexLog.LogWarning("[hot] could not reimport " + a + ": " + e.Message); }
            foreach (var (s, at, paused) in held)
                try
                {
                    if (s == null || s.clip == null) continue;
                    if (at >= s.clip.samples) { if (s.loop) { s.Play(); if (paused) s.Pause(); } continue; }   // shorter now: a sound that would have ended stays ended
                    s.Play(); s.timeSamples = at; if (paused) s.Pause();
                }
                catch { }
            var label = string.Join(", ", list.Select(Path.GetFileName));
            Status = $"✓ data reloaded in the game: {label}";
            FlexLog.Log("[hot] " + Status);
            Report("OK", Status, new string[0]);
        }

        static string Rel(string full)
        {
            var root = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/').TrimEnd('/') + "/";
            var f = full.Replace('\\', '/');
            return f.StartsWith(root) ? f.Substring(root.Length) : null;
        }

        // ── compile and swap ──
        // ── undo: "as it was before the last edit" (button in the FlexLab window or the file Library/FlexLabLive/undo) ──
        public const string UndoFile = "Library/FlexLabLive/undo";
        static readonly Dictionary<string, string> prevText = new();            // file text before the current (not yet applied) edit
        static readonly Stack<Dictionary<string, string>> undoStack = new();    // per edit: file → text before it
        static bool undoing, undoingApplied;

        public static bool CanUndo => undoStack.Count > 0;
        public static void UndoLast()
        {
            if (undoStack.Count == 0) { Report("OK", "nothing to undo", new string[0]); return; }
            var step = undoStack.Pop();
            undoing = true;
            foreach (var kv in step.Where(kv => kv.Value != null))
            {   // a file saved with a BOM (Visual Studio's default) keeps it: otherwise git shows the undone file as changed
                bool bom = false;
                try { using var f = File.OpenRead(kv.Key); var b = new byte[3]; bom = f.Read(b, 0, 3) == 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF; } catch { }
                File.WriteAllText(kv.Key, kv.Value, new System.Text.UTF8Encoding(bom)); queue.Enqueue(Path.GetFullPath(kv.Key));
            }
            FlexLog.Log("[hot] undid the last edit: " + string.Join(", ", step.Keys.Select(Path.GetFileName)));
        }

        static void Apply()
        {
            bool quiet = memoryApply; memoryApply = false;   // only pause-point text: not an edit (no undo step, status, teammates, rollback)
            var memoryCallbacks = memoryDone.ToList(); memoryDone.Clear();
            string memoryResult = "not applied";
            if (!quiet) ResetGameErrors();
            if (!undoing && !quiet) { var step = new Dictionary<string, string>(); foreach (var p in pending) if (prevText.TryGetValue(p, out var t)) step[p] = t; if (step.Count > 0) undoStack.Push(step); }
            // which start-up methods this edit really changed (by their text), per class in the file
            startupChanged.Clear();
            foreach (var p in pending)
                if (prevText.TryGetValue(p, out var before) && before != null && sources.TryGetValue(p, out var after))
                {
                    foreach (var life in new[] { "Awake", "Start", "OnEnable" })
                        if (Bodies(before, life) != Bodies(after, life))
                            foreach (System.Text.RegularExpressions.Match c in System.Text.RegularExpressions.Regex.Matches(after, @"\bclass\s+(\w+)"))
                                startupChanged.Add(c.Groups[1].Value + "." + life);
                    var d0 = Defaults(before); var d1 = Defaults(after);
                    foreach (var d in d0.Where(kv => d1.TryGetValue(kv.Key, out var v) && v != kv.Value)) startupChanged.Add(d.Key.Split('|')[0] + ".fields");
                }
            undoingApplied = undoing; undoing = false; prevText.Clear();
            var files = pending.ToList(); pending.Clear();
            var label = string.Join(", ", files.Select(Path.GetFileName));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                warmTask?.Wait(20000); warmTask = null;
                var compile = Compiler();
                gen++;
                var dir = Path.Combine("Library", "FlexLabLive", "Hot");
                Directory.CreateDirectory(dir);
                var name = $"FlexLabHot{gen}"; // name without a random part: the game's reference assembly grants internal access to exactly these names
                var dll = Path.GetFullPath(Path.Combine(dir, $"{name}_{Guid.NewGuid().ToString("N").Substring(0, 6)}.dll"));
                var pdb = Path.ChangeExtension(dll, ".pdb");
                // Only this edit's files are compiled; previous hot versions are then redirected to the new ones.
                var paths = files.Where(sources.ContainsKey).ToArray();
                var known = latest.Select(kv => kv.Key.FullName + "|" + kv.Value.FullName).Concat(baseHooks.Values)
                    .Concat(NetBridge() != null ? new[] { "net|1" } : new string[0]).Concat(ifaceNames.Select(n => "iface|" + n)).ToArray();
                var args = new object[] { name, paths, paths.Select(p => sources[p]).ToArray(), References().ToArray(),
                    EditorUserBuildSettings.activeScriptCompilationDefines, "__hot" + gen, dll, pdb, known, null, null };
                var err = (string)compile.Invoke(null, args);
                // Files that didn't compile before often belong to this edit (a class saved first, the member or class it needs a
                // moment later): when this edit fails alone, compile them all together — and report what still fails among all of them.
                var earlier = failed.Where(f => !paths.Contains(f) && File.Exists(f)).ToList();
                if (err != null && !err.StartsWith("NEEDBASE|") && earlier.Count > 0 && !quiet)
                {
                    foreach (var f in earlier) { var t = File.ReadAllText(f); sources[f] = t; hashes[f] = Hash(t); }
                    paths = paths.Concat(earlier).ToArray();
                    files = files.Concat(earlier).ToList();
                    label = string.Join(", ", files.Select(Path.GetFileName));
                    args[1] = paths; args[2] = paths.Select(x => sources[x]).ToArray(); args[9] = args[10] = null;
                    err = (string)compile.Invoke(null, args);
                }
                // New override of a non-empty method: compile the base class too (its source comes from the snapshot taken on entering Play).
                for (int tries = 0; err != null && err.StartsWith("NEEDBASE|") && tries < 3; tries++)
                {
                    var add = new List<string>();
                    foreach (var meta in err.Substring(9).Split(','))
                    {
                        var file = SourceOf(meta);
                        if (file == null) continue;
                        if (!sources.ContainsKey(file)) sources[file] = File.ReadAllText(file);
                        add.Add(file);
                    }
                    // No base source (class from a package/DLL) — compile without it; such an override needs a restart.
                    if (add.Count == 0) known = known.Concat(err.Substring(9).Split(',').Select(m => "nobase|" + m)).ToArray();
                    args[8] = known;
                    paths = paths.Concat(add).Distinct().ToArray();
                    args[1] = paths; args[2] = paths.Select(p => sources[p]).ToArray(); args[9] = args[10] = null;
                    err = (string)compile.Invoke(null, args);
                }
                // game internal classes in new code: build a reference assembly with internal access and retry.
                if (err != null && System.Text.RegularExpressions.Regex.IsMatch(err, @"error CS00(5\d|6[01])") && BuildRefs(paths))
                {
                    args[3] = References().ToArray(); args[9] = args[10] = null;
                    err = (string)compile.Invoke(null, args);
                }
                // An override whose base method a code weaver made public in the built game (FishNet does it to Awake/OnStartServer…
                // of NetworkBehaviours): `protected override` doesn't compile against it (CS0507) — this compile gives it the base's access
                for (int tries = 0; err != null && err.Contains("error CS0507") && tries < 2; tries++)
                {
                    var texts = (string[])args[2]; bool any = false;
                    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(err, @"([^\r\n(]+)\((\d+),\d+\): error CS0507: .*?overriding '(public|protected internal|internal|protected)' inherited"))
                    {
                        int i = Array.FindIndex(paths, x => x.Replace('\\', '/').EndsWith(m.Groups[1].Value.Trim().Replace('\\', '/')));
                        if (i < 0) continue;
                        var rows = texts[i].Split('\n'); int row = int.Parse(m.Groups[2].Value) - 1;
                        if (row < 0 || row >= rows.Length) continue;
                        var fixedRow = System.Text.RegularExpressions.Regex.Replace(rows[row], @"\b(?:(?:public|protected|internal|private)\s+)+(?=(?:\w+\s+)*override\b)", m.Groups[3].Value + " ");
                        if (fixedRow == rows[row]) continue;
                        rows[row] = fixedRow; texts[i] = string.Join("\n", rows); any = true;
                    }
                    if (!any) break;
                    args[9] = args[10] = null;
                    err = (string)compile.Invoke(null, args);
                }
                if (err != null)
                {
                    memoryResult = err.Trim();
                    RevertMemory();
                    if (quiet) return;
                    Failed++;
                    var lines = err.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                    // a FlexLab AI chat is in the middle of changing these files: it gets the errors itself — a warning, not a red error
                    bool agentMid = files.Intersect(FlexLab.Live.AgentMcp.ProjectFiles()).Any();
                    foreach (var line in lines) { if (agentMid) FlexLog.LogWarning("[hot] " + line); else FlexLog.LogError("[hot] " + line); }
                    lastErrors = lines;
                    var broken = new Dictionary<string, string>();
                    foreach (var line in lines) { var m = System.Text.RegularExpressions.Regex.Match(line, @"^(Assets/[^(]+)\("); if (m.Success && !broken.ContainsKey(m.Groups[1].Value)) broken[m.Groups[1].Value] = line; }
                    try { FilesChecked?.Invoke(files.Where(f => !broken.ContainsKey(f)).ToArray(), broken.Count > 0 ? broken : files.ToDictionary(f => f, f => lines.FirstOrDefault() ?? "error")); } catch { }
                    failed.UnionWith(files);
                    foreach (var f in files) sinceRun[f] = broken.TryGetValue(f, out var bl) ? "failed (" + bl + ")" : broken.Count > 0 ? "not applied (saved with a file that failed)" : "failed (" + (lines.FirstOrDefault() ?? "error") + ")";
                    Status = $"✗ {label}: error — the game keeps running the old code";
                    Report("ERROR", Status, lines);
                    Done?.Invoke(label, false);
                    return;
                }
                var map = (string[])args[9];
                var notes = (string[])args[10];
                Assembly asm;
                try { asm = Assembly.Load(File.ReadAllBytes(dll), File.ReadAllBytes(pdb)); }
                catch { asm = Assembly.Load(File.ReadAllBytes(dll)); }
                hotDlls.Add(dll);

                int methods = 0, types = 0; var bad = new List<string>();
                // "old type → new" pairs of this assembly: needed so nested types count as the same.
                twins.Clear();
                var pairs = new List<(Type orig, Type hot, string name)>();
                foreach (var line in map)
                {
                    var parts = line.Split('|');
                    bool twinOnly = parts[0] == "twin";
                    if (parts[0] is "copy" or "rpc" or "keep" or "override" or "iface" or "generic" or "uievent") continue;
                    var on = twinOnly ? parts[1] : parts[0];
                    var hn = twinOnly ? parts[2] : parts[1];
                    var orig = FindType(on, asm);
                    var hot = asm.GetType(hn);
                    if (orig == null || hot == null) { bad.Add(on + ": not found"); continue; }
                    twins[orig] = hot;
                    if (!twinOnly) pairs.Add((orig, hot, on));
                }
                foreach (var (orig, hot, on) in pairs)
                {
                    if (!SameLayout(orig, hot, out var why) || (why = VirtualSlotsOff(orig, hot, asm)) != null) { bad.Add($"RESTART: {orig.Name}: {why} — this edit will work after restarting Play"); continue; }
                    latest.TryGetValue(orig, out var prev);
                    CopyStatics(prev ?? orig, hot, map, on);
                    methods += Redirect(orig, hot, map, on);
                    // Previous hot versions (called by code from earlier edits) — redirect them to the new one too.
                    if (!history.TryGetValue(orig, out var olds)) history[orig] = olds = new List<Type>();
                    foreach (var o in olds) RedirectHot(o, hot);
                    olds.Add(hot);
                    latest[orig] = hot;
                    types++;
                }
                foreach (var line in map.Where(l => l.StartsWith("override|"))) methods += HookOverride(line.Split('|'), asm, bad);
                // New interface on a class whose objects are already in the game: adapter; files that already mention the interface get recompiled.
                foreach (var line in map.Where(l => l.StartsWith("iface|")))
                {
                    var q = line.Split('|'); // iface|old type|interface|adapter
                    var orig = FindType(q[1], asm); var at = asm.GetType(q[3]);
                    var ctor = at?.GetConstructor(new[] { typeof(object) });
                    if (orig == null || ctor == null) continue;
                    HotFields.adapters[(orig, q[2])] = o => ctor.Invoke(new[] { o });
                    if (ifaceNames.Add(q[2])) Dependents(q[2], files);
                }
                // New UI event interface (IPointerClickHandler…) on a MonoBehaviour already in the game: its methods go through a hidden relay
                foreach (var line in map.Where(l => l.StartsWith("uievent|")))
                {
                    var q = line.Split('|');   // uievent|old type|interface|methods
                    var orig = FindType(q[1], asm);
                    if (orig == null || !latest.TryGetValue(orig, out var hot)) continue;
                    var relay = EventRelay(q[2]);
                    if (relay == null) { bad.Add($"RESTART: {orig.Name}: new {q[2]} — the UI event relay isn't available, it works after restarting Play"); continue; }
                    if (!messages.TryGetValue(orig, out var reg)) messages[orig] = reg = new Dictionary<string, Action<object, object>>();
                    foreach (var mn in q[3].Split(','))
                    {
                        var hm = hot.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(x => x.Name == mn && x.GetParameters().Length == 1);
                        if (hm != null) { reg[mn] = Invoker2(hm); methods++; }
                    }
                    if (!uiRelays.TryGetValue(orig, out var rs)) uiRelays[orig] = rs = new HashSet<Type>();
                    rs.Add(relay);
                }
                var restart = bad.Where(b => b.StartsWith("RESTART")).Concat(notes.Where(n => n.StartsWith("RESTART"))).Select(r => r.Replace("RESTART: ", "")).ToList();
                memoryResult = restart.Count > 0 ? string.Join("; ", restart) : null;
                memoryPrev.Clear();
                if (quiet) { FlexLog.Log($"[hot] pause point: {label} applied in memory ({methods} methods) · {sw.ElapsedMilliseconds} ms"); return; }
                foreach (var b in bad) FlexLog.LogWarning("[hot] " + b);
                foreach (var n in notes) FlexLog.Log("[hot] " + n);
                var newTypes = asm.GetTypes().Count(t => t.Namespace != "System.Runtime.CompilerServices" && !t.Name.Contains("__hot") && t.DeclaringType == null && !t.Name.StartsWith("<"));
                // Brand-new network class: FishNet generates RPC/SyncVar code and registers spawning only during a Unity compile.
                foreach (var nt in asm.GetTypes().Where(t => !t.Name.Contains("__hot") && t.DeclaringType == null && !t.Name.StartsWith("<")))
                {
                    bool net = false;
                    for (var b = nt.BaseType; b != null; b = b.BaseType) if (b.FullName == "FishNet.Object.NetworkBehaviour") { net = true; break; }
                    if (net && !latest.Values.Contains(nt) && NetBridge() == null)
                        restart.Add($"{nt.Name}: new network class — the FlexLab bridge to FishNet did not compile, so networked RPC/SyncVar work after restarting Play");
                }
                restart.AddRange(StaleRestart());
                Applied++;
                foreach (var f in files) sinceRun[f] = restart.Count > 0 ? "applied, part only after restarting Play" : "applied";
                Status = $"✓ {label}: {methods} methods in {types} classes" + (newTypes > 0 ? $", {newTypes} new classes" : "") + $" · {sw.ElapsedMilliseconds} ms";
                FlexLog.Log("[hot] " + Status);
                if (restart.Count > 0) Status += " · some of it only after restarting Play";
                try { FilesChecked?.Invoke(files.ToArray(), new Dictionary<string, string>()); } catch { }
                appliedAt = EditorApplication.timeSinceStartup; newErrors = 0; firstNew = null; rollbackArmed = !undoingApplied;
                if (undoingApplied && rollbackReason != null) { Report("ROLLBACK", Status, new[] { rollbackReason }); rollbackReason = null; undoingApplied = false; goto reported; }
                undoingApplied = false;
                Report(restart.Count > 0 ? "RESTART" : "OK", Status, restart.Select(r => "RESTART: " + r).Concat(bad.Where(b => !b.StartsWith("RESTART"))).Concat(notes.Where(n => !n.StartsWith("RESTART"))));
                reported:
                Done?.Invoke(label, bad.Count == 0);
                failed.ExceptWith(files);
                if (failed.Count > 0)
                {
                    foreach (var f in failed.Where(File.Exists)) { var text = File.ReadAllText(f); sources[f] = text; hashes[f] = Hash(text); pending.Add(f); }
                    FlexLog.Log("[hot] trying again what did not compile before: " + string.Join(", ", failed.Select(Path.GetFileName)));
                    failed.Clear(); due = EditorApplication.timeSinceStartup + 0.05;
                }
            }
            catch (Exception e)
            {
                memoryResult = e.GetBaseException().Message;
                RevertMemory();
                if (quiet) return;
                Failed++;
                Status = $"✗ {label}: {e.GetBaseException().Message}";
                FlexLog.LogError("[hot] " + e);
                Report("ERROR", Status, new[] { e.ToString() });
                Done?.Invoke(label, false);
            }
            finally { foreach (var cb in memoryCallbacks) try { cb(memoryResult); } catch (Exception e) { FlexLog.LogException(e); } }
        }

        // ── pause points (AgentProbePoint): a file's text applied from memory, never written to disk ──
        static readonly Dictionary<string, string> memoryBase = new();                     // file → hash of the disk text its in-memory version was made from
        static readonly Dictionary<string, (string prev, string text)> memoryPrev = new();  // to put back when that version doesn't compile
        static readonly List<Action<string>> memoryDone = new();
        static bool memoryApply;
        /// The text the game runs for this file now, if it changed in this Play (null otherwise).
        public static string SourceText(string rel) => sources.TryGetValue(rel, out var t) ? t : null;
        public static string[] ReferencePaths() => References().ToArray();
        /// Hot-apply `text` for this file from memory, the same way as a saved edit. probe: it's a pause point's version (the file on disk
        /// stays as it is; a later saved edit replaces it); false: it's the file's own text again. done(null) once applied, else why not.
        public static void ApplyInMemory(string rel, string text, bool probe, Action<string> done)
        {
            if (!Active) { done?.Invoke("not in Play"); return; }
            if (probe) memoryBase[rel] = Hash(File.ReadAllText(rel)); else memoryBase.Remove(rel);
            memoryPrev[rel] = (memoryPrev.TryGetValue(rel, out var mp) ? mp.prev : sources.TryGetValue(rel, out var was) ? was : null, text);
            sources[rel] = text; hashes[rel] = Hash(text); pending.Add(rel); memoryApply = true;
            if (done != null) memoryDone.Add(done);
            foreach (var sib in PartialSiblings(rel, text)) { if (!sources.ContainsKey(sib)) sources[sib] = File.ReadAllText(sib); pending.Add(sib); }
            due = EditorApplication.timeSinceStartup;
        }
        static void RevertMemory()
        {
            foreach (var kv in memoryPrev)
                if (sources.TryGetValue(kv.Key, out var now) && now == kv.Value.text)
                {
                    if (kv.Value.prev == null) { sources.Remove(kv.Key); hashes.Remove(kv.Key); memoryBase.Remove(kv.Key); }
                    else { sources[kv.Key] = kv.Value.prev; hashes[kv.Key] = Hash(kv.Value.prev); }
                }
            memoryPrev.Clear();
        }

        // ── warm-up: the first edit in a Play session is as fast as the next ones (Roslyn and references are prepared in the background) ──
        static System.Threading.Tasks.Task warmTask;
        static void Prewarm()
        {
            if (!Active) return;
            try
            {
                var compile = Compiler();
                var refs = References().ToArray();
                var defines = EditorUserBuildSettings.activeScriptCompilationDefines;
                var dir = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "Hot"));
                Directory.CreateDirectory(dir);
                warmTask = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        compile.Invoke(null, new object[] { "FlexLabWarm", new[] { "warm.cs" }, new[] { "public static class __FlexLabWarm { public static int X() => 1; }" }, refs,
                            defines, "__warm", Path.Combine(dir, "warm.dll"), Path.Combine(dir, "warm.pdb"), new string[0], null, null });
                    }
                    catch { }
                });
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] warm-up: " + e.Message); }
        }

        static Type FindType(string name, Assembly except)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a == except || a.IsDynamic) continue;
                var t = a.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        static bool SameLayout(Type a, Type b, out string why)
        {
            why = null;
            if (!Equivalent(a.BaseType, b.BaseType)) { why = $"base class changed ({a.BaseType?.Name} → {b.BaseType?.Name})"; return false; }
            var fa = a.GetFields(All).Where(f => !f.IsStatic).Select(f => (UnsafeUtility.GetFieldOffset(f), f.FieldType, f.Name)).OrderBy(x => x.Item1).ToList();
            var fb = b.GetFields(All).Where(f => !f.IsStatic).Select(f => (UnsafeUtility.GetFieldOffset(f), f.FieldType, f.Name)).OrderBy(x => x.Item1).ToList();
            if (fa.Count != fb.Count) { why = $"fields {fa.Count} → {fb.Count}"; return false; }
            for (int i = 0; i < fa.Count; i++)
                if (fa[i].Item1 != fb[i].Item1 || !SameSlot(fa[i].FieldType, fb[i].FieldType)) { why = $"field {fa[i].Name} changed type"; return false; }
            return true;
        }

        // The object in the game keeps the old class's method table. Its slot numbers come from the virtual methods the class declares,
        // and a generator can add some to the running class (FishNet: Awake_UserLogic_… for a virtual Awake) that the new version lacks —
        // then the new version's own slot numbers are off by those, and a call through one of its virtual methods lands in a neighbouring
        // method of the object (garbage, NaN, endless recursion — a crashed Unity). The compiler calls them through the old class; if a
        // call like that is still in the new code (callvirt/ldvirtftn on the new version's own virtual), the swap is refused.
        static string VirtualSlotsOff(Type orig, Type hot, Assembly asm)
        {
            List<MethodInfo> Slots(Type t) => t.GetMethods(All).Where(m => m.IsVirtual && !m.IsStatic && m.GetBaseDefinition().DeclaringType == t).OrderBy(m => m.MetadataToken).ToList();
            string Sig(MethodInfo m) => m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")";
            var a = Slots(orig).Select(Sig).ToList(); var b = Slots(hot);
            if (a.SequenceEqual(b.Select(Sig))) return null;
            var own = new HashSet<int>(b.Select(m => m.MetadataToken));
            foreach (var t in asm.GetTypes())
                foreach (var m in t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)))
                {
                    var target = VirtualCalls(m).FirstOrDefault(c => c.Module == hot.Module && own.Contains(c.MetadataToken));
                    if (target == null) continue;
                    var extra = a.Except(b.Select(Sig)).Take(3).ToList();
                    return $"its virtual methods sit in other slots than in the running class{(extra.Count > 0 ? " (the running class also has " + string.Join(", ", extra) + ", added by a code generator)" : "")}, "
                         + $"and {t.Name}.{m.Name} calls {target.Name} through the new version — it would land in the wrong method, so it was not swapped";
                }
            return null;
        }

        static OpCode[] ops1, ops2;
        /// Methods called virtually (callvirt, ldvirtftn) in a method's IL.
        static IEnumerable<MethodBase> VirtualCalls(MethodBase m)
        {
            byte[] il;
            try { il = m.GetMethodBody()?.GetILAsByteArray(); } catch { il = null; }
            if (il == null) yield break;
            if (ops1 == null)
            {
                ops1 = new OpCode[256]; ops2 = new OpCode[256];
                foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    var o = (OpCode)f.GetValue(null);
                    if (o.Size == 1) ops1[(byte)o.Value] = o; else ops2[(byte)((ushort)o.Value & 0xFF)] = o;
                }
            }
            Type[] targs = null, margs = null;
            try { targs = m.DeclaringType != null && m.DeclaringType.IsGenericType ? m.DeclaringType.GetGenericArguments() : null; margs = m.IsGenericMethod ? m.GetGenericArguments() : null; } catch { }
            for (int i = 0; i < il.Length;)
            {
                var op = il[i] == 0xFE && i + 1 < il.Length ? ops2[il[++i]] : ops1[il[i]];
                i++;
                int size = op.OperandType switch
                {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => 4 + 4 * (i + 4 <= il.Length ? BitConverter.ToInt32(il, i) : 0),
                    _ => 4,
                };
                if ((op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn) && i + 4 <= il.Length)
                {
                    MethodBase c = null;
                    try { c = m.Module.ResolveMethod(BitConverter.ToInt32(il, i), targs, margs); } catch { }
                    if (c != null) yield return c;
                }
                i += size;
            }
        }

        // Same slot in memory: the same (or paired) type; any two reference types (a pointer); an enum and its number.
        static bool SameSlot(Type a, Type b)
        {
            if (Equivalent(a, b)) return true;
            if (!a.IsValueType && !b.IsValueType) return true;
            Type U(Type t) => t.IsEnum ? Enum.GetUnderlyingType(t) : t;
            return (a.IsEnum || b.IsEnum) && U(a) == U(b);
        }

        static void CopyStatics(Type from, Type to, string[] map, string origName)
        {
            foreach (var line in map.Where(l => l.StartsWith("copy|" + origName + "|")))
            {
                var field = line.Substring(line.LastIndexOf('|') + 1);
                var a = from.GetField(field, All); var b = to.GetField(field, All);
                if (a != null && b != null && SameSlot(a.FieldType, b.FieldType) && a.IsStatic && b.IsStatic)
                    try { b.SetValue(null, a.GetValue(null)); } catch { }
            }
        }

        static readonly string[] Loops = { "Update", "LateUpdate", "FixedUpdate" };

        static int Redirect(Type orig, Type hot, string[] map, string origName)
        {
            int n = 0;
            var keep = new HashSet<string>(map.Where(l => l.StartsWith("keep|" + origName + "|")).Select(l => l.Substring(l.LastIndexOf('|') + 1)));
            var rpcs = new HashSet<string>(map.Where(l => l.StartsWith("rpc|" + origName + "|")).Select(l => l.Substring(l.LastIndexOf('|') + 1)));
            var hotMethods = hot.GetMethods(All).Where(m => !m.IsAbstract && !m.ContainsGenericParameters).ToList();
            var origMethods = orig.GetMethods(All);
            MethodInfo Twin(string name, MethodInfo like) => hotMethods.FirstOrDefault(h => h.Name == name && h.IsStatic == like.IsStatic && Equivalent(like.ReturnType, h.ReturnType) && Same(like.GetParameters(), h.GetParameters()));
            foreach (var m in origMethods)
            {
                if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null || keep.Contains(m.Name)) continue;
                // Code added by a generator at build time (FishNet: RpcWriter___, RpcReader___, NetworkInitialize___…) is left alone.
                if (m.Name.Contains("___") || m.Name.StartsWith("Awake_UserLogic_")) continue;
                MethodBase target = m;
                MethodInfo twin;
                if (rpcs.Contains(m.Name))
                {
                    // RPC: the old method sends over the network — it stays; we swap its logic (RpcLogic___…) with the new body.
                    target = origMethods.FirstOrDefault(x => x.Name.StartsWith("RpcLogic___" + m.Name + "___") && Same(x.GetParameters(), m.GetParameters()));
                    twin = Twin("__rpclogic_" + m.Name, m);
                }
                else
                {
                    // FishNet moves the user's Awake into Awake_UserLogic_… and keeps Awake itself for network initialization.
                    if (m.Name == "Awake") target = origMethods.FirstOrDefault(x => x.Name.StartsWith("Awake_UserLogic_") && x.GetParameters().Length == 0) ?? (MethodBase)m;
                    twin = Twin(m.Name, m);
                }
                if (target != null && twin != null && Detour.Redirect(target, twin))
                {
                    n++;
                    if ((m.Name == "Awake" || m.Name == "Start" || m.Name == "OnEnable") && startupChanged.Contains(orig.Name + "." + m.Name)) NoteStale(orig, m.Name);
                }
            }
            if (startupChanged.Contains(orig.Name + ".fields")) NoteStale(orig, "fields");
            // Constructors of network objects (FishNet) are left alone: the generator adds to them.
            if (!Networked(orig))
                foreach (var c in orig.GetConstructors(All))
                {
                    if (c.IsStatic || c.GetMethodBody() == null) continue;
                    var twin = hot.GetConstructors(All).FirstOrDefault(h => !h.IsStatic && Same(h.GetParameters(), c.GetParameters()));
                    if (twin != null && Detour.Redirect(c, twin)) n++;
                }
            // New messages (Start, Awake, OnTriggerEnter…): via the hidden HotMessages relay on the object.
            if (typeof(MonoBehaviour).IsAssignableFrom(orig))
            {
                if (!messages.TryGetValue(orig, out var reg)) messages[orig] = reg = new Dictionary<string, Action<object, object>>();
                var before = new HashSet<string>(reg.Keys);
                reg.Clear();
                foreach (var msg in Messages)
                {
                    if (HasMessage(orig, msg)) continue;
                    var hm = hot.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                        .FirstOrDefault(x => x.Name == msg && x.GetParameters().Length <= 1);
                    if (hm == null) continue;
                    reg[msg] = Invoker2(hm);
                    n++;
                }
                if (reg.Count == 0) messages.Remove(orig);
                // Awake/OnEnable/Start was added and the relay is already there — call it now, since Unity won't call it anymore.
                foreach (var kv in proxyTargets.ToArray())
                {
                    if (!kv.Key) continue;
                    foreach (var c in kv.Value.Where(c => c && orig.IsInstanceOfType(c)).ToArray())
                        foreach (var life in new[] { "Awake", "OnEnable", "Start" })
                            if (reg.ContainsKey(life) && !before.Contains(life) && (life != "Start" || proxyStarted.Contains(kv.Key)) && (life != "OnEnable" || ((Behaviour)c).isActiveAndEnabled))
                                Call(reg[life], c, null);
                }
            }
            // New Update/LateUpdate/FixedUpdate: Unity doesn't know about them — we call them ourselves.
            if (typeof(MonoBehaviour).IsAssignableFrom(orig))
                foreach (var loop in Loops)
                {
                    if (HasMessage(orig, loop)) continue;
                    var hm = hot.GetMethod(loop, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (hm == null) { runners.Remove((orig, loop)); continue; }
                    runners[(orig, loop)] = Invoker(hm);
                    n++;
                }
            return n;
        }

        static readonly Dictionary<Type, List<Type>> history = new();
        static readonly HashSet<string> ifaceNames = new();

        /// Game files that mention the name (interface, generic class) go into the next edit: their code will go through the new versions.
        static void Dependents(string meta, IEnumerable<string> already)
        {
            if (snapshot == null) { snapshotTask?.Wait(10000); if (snapshot == null) return; }
            var name = meta.Substring(meta.LastIndexOf('.') + 1).Split('`')[0];
            var re = new System.Text.RegularExpressions.Regex(@"\b" + name + @"\b");
            int n = 0;
            foreach (var kv in snapshot)
            {
                if (already.Contains(kv.Key) || editorFiles.Contains(kv.Key) || !File.Exists(kv.Key)) continue;
                var text = File.ReadAllText(kv.Key);
                if (!re.IsMatch(text)) continue;
                sources[kv.Key] = text; hashes[kv.Key] = Hash(text); pending.Add(kv.Key); n++;
            }
            if (n > 0) { due = EditorApplication.timeSinceStartup + 0.05; FlexLog.Log($"[hot] {name}: recompiling {n} more file(s) that mention it"); }
        }

        // FishNet: new OnStart* on already spawned objects — call once (as Unity would at startup).
        static readonly Dictionary<string, string> startLike = new()
        {
            ["OnStartNetwork"] = "IsSpawned", ["OnStartServer"] = "IsServerInitialized", ["OnStartClient"] = "IsClientInitialized",
        };

        static readonly Dictionary<string, string> baseHooks = new(); // key → "hook|base|method|key|n" (base with an override check)

        /// The file that declares the type (from the source snapshot taken on entering Play).
        static string SourceOf(string meta)
        {
            if (snapshot == null) { snapshotTask?.Wait(10000); if (snapshot == null) return null; }
            var name = meta.Substring(meta.LastIndexOf('.') + 1).Split('`')[0];
            var ns = meta.Contains(".") ? meta.Substring(0, meta.LastIndexOf('.')) : "";
            var re = new System.Text.RegularExpressions.Regex(@"\b(class|struct)\s+" + name + @"\b");
            // First the file named after the class, then game code, editor files last (there the class may just appear in a string).
            return snapshot.Where(kv => re.IsMatch(kv.Value) && (ns.Length == 0 || kv.Value.Contains(ns)))
                .OrderBy(kv => Path.GetFileNameWithoutExtension(kv.Key) == name ? 0 : editorFiles.Contains(kv.Key) ? 2 : 1)
                .Select(kv => kv.Key).FirstOrDefault();
        }

        static int HookOverride(string[] p, Assembly asm, List<string> bad)
        {
            // override|old type|method|key|dispatcher class (empty — the base checks itself)|parameter count[|base]
            var orig = FindType(p[1], asm); var mn = p[2]; var key = p[3]; int argc = int.Parse(p[5]);
            var hot = orig != null && latest.TryGetValue(orig, out var h) ? h : null;
            if (orig == null || hot == null) return 0;
            if (p[4].Length == 0)
            {
                var w = hot.GetMethod("__ovr_" + mn, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (w == null) { bad.Add($"RESTART: {orig.Name}.{mn}: new override — after restarting Play"); return 0; }
                var ts = w.GetParameters().Select(x => x.ParameterType).Concat(new[] { w.ReturnType }).ToArray();
                var d = Delegate.CreateDelegate(System.Linq.Expressions.Expression.GetDelegateType(ts), w);
                if (!HotFields.overrides.TryGetValue(key, out var l)) HotFields.overrides[key] = l = new List<(Type, Delegate)>();
                l.RemoveAll(x => x.type == orig); l.Add((orig, d));
                baseHooks[key] = $"hook|{p[6]}|{mn}|{key}|{argc}";
                return 1;
            }
            MethodInfo baseImpl = null;
            for (var t = orig.BaseType; t != null && baseImpl == null; t = t.BaseType)
                baseImpl = t.GetMethods(All).FirstOrDefault(m => m.Name == mn && m.IsVirtual && m.GetParameters().Length == argc);
            var wrapper = hot.GetMethod("__ovr_" + mn, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (baseImpl == null || wrapper == null) { bad.Add($"RESTART: {orig.Name}.{mn}: new override — after restarting Play"); return 0; }
            var il = baseImpl.GetMethodBody()?.GetILAsByteArray();
            bool empty = il != null && il.All(b => b == 0x00 || b == 0x2A); // only nop and ret
            if (!empty && !HotFields.hooked.Contains(key))
            {
                bad.Add($"RESTART: {orig.Name}.{mn}: new override, but {baseImpl.DeclaringType.Name}.{mn} is not empty — calls through the base class work after restarting Play (direct calls work now)");
                return 0;
            }
            var types = wrapper.GetParameters().Select(x => x.ParameterType).Concat(new[] { typeof(void) }).ToArray();
            var call = Delegate.CreateDelegate(System.Linq.Expressions.Expression.GetDelegateType(types), wrapper);
            if (!HotFields.overrides.TryGetValue(key, out var list)) HotFields.overrides[key] = list = new List<(Type, Delegate)>();
            bool fresh = !list.Any(x => x.type == orig);
            list.RemoveAll(x => x.type == orig);
            list.Add((orig, call));
            if (HotFields.hooked.Add(key))
            {
                var disp = asm.GetType(p[4])?.GetMethod("D");
                if (disp == null || !Detour.Redirect(baseImpl, disp)) { HotFields.hooked.Remove(key); bad.Add($"RESTART: {orig.Name}.{mn}: could not hook up the override"); return 0; }
            }
            // Objects already running: new OnStartClient/OnStartServer — once, now.
            if (fresh && argc == 0 && startLike.TryGetValue(mn, out var cond))
                foreach (var o in Object.FindObjectsByType(orig, FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (orig.GetProperty(cond)?.GetValue(o) is bool b && b)
                        try { call.DynamicInvoke(o); } catch (Exception e) { FlexLog.LogException(e.InnerException ?? e, o); }
            return 1;
        }

        // ── Play restart on request from the agent (or a button): exit, let Unity compile, enter again ──
        public const string RestartFile = "Library/FlexLabLive/restart-play";
        const string ReenterKey = "FlexLab.Hot.Reenter", ReenterAgentKey = "FlexLab.Hot.ReenterAgent", OptionsKey = "FlexLab.Hot.PlayOptions";

        /// The domain was just reloaded by a compile — a second reload on entering Play adds nothing: skip it
        /// (only for the next entry; project settings are restored once Play is on).
        public static void SkipNextReload()
        {
            if (EditorSettings.enterPlayModeOptionsEnabled && (EditorSettings.enterPlayModeOptions & EnterPlayModeOptions.DisableDomainReload) != 0) return;
            var was = (EditorSettings.enterPlayModeOptionsEnabled ? "1" : "0") + "|" + (int)EditorSettings.enterPlayModeOptions;
            SessionState.SetString(OptionsKey, was);
            try { Directory.CreateDirectory(Path.GetDirectoryName(OptionsFile)); File.WriteAllText(OptionsFile, was); } catch { }
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions |= EnterPlayModeOptions.DisableDomainReload;
        }

        // the project's own Play options while one entry skips its reload — also in a file, so a crash or a failed entry can't leave them changed
        const string OptionsFile = "Library/FlexLabLive/play-options";
        /// The project's Play options back as they were (after the entry that skipped its reload, or after it failed). Safe to call any time.
        public static void RestoreOptions()
        {
            var o = SessionState.GetString(OptionsKey, "");
            if (o.Length == 0) try { if (File.Exists(OptionsFile)) o = File.ReadAllText(OptionsFile).Trim(); } catch { }
            if (o.Length == 0) return;
            SessionState.EraseString(OptionsKey);
            try { File.Delete(OptionsFile); } catch { }
            var q = o.Split('|');
            if (q.Length < 2) return;
            EditorSettings.enterPlayModeOptionsEnabled = q[0] == "1";
            EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)int.Parse(q[1]);
        }

        // the files FlexLab AI drops (run, restart, undo) are looked for 10 times a second, not every editor frame
        static double runLookAt, undoLookAt, restartLookAt;
        static bool LookAtFiles(ref double at) { var now = EditorApplication.timeSinceStartup; if (now < at) return false; at = now + 0.1; return true; }

        static void WatchRestart()
        {
            if (LookAtFiles(ref restartLookAt) && !TypingHold.Holding && File.Exists(RestartFile))   // not while someone types in the chat: it freezes Unity
            {
                try { File.Delete(RestartFile); } catch { }
                if (EditorApplication.isPlaying)
                {
                    try { HotState.Capture(); } catch (Exception e) { FlexLog.LogWarning("[hot] could not save the game state: " + e.Message); }
                    SessionState.SetBool(ReenterKey, true);
                    SessionState.SetBool(ReenterAgentKey, SessionState.GetBool(AgentPlay.AgentPlayKey, false));   // FlexLab's own Play stays its own
                    Report("RESTARTING", "restarting Play: exiting, Unity compiles the code, entering again", new string[0]);
                    EditorApplication.ExitPlaymode();
                }
                else AgentPlay.EnterQuiet();
            }
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode && SessionState.GetBool(ReenterKey, false)
                && !EditorApplication.isCompiling && !EditorApplication.isUpdating && EditorApplication.timeSinceStartup - exitedAt > 2 && !TypingHold.Holding)
            {
                SessionState.SetBool(ReenterKey, false);
                if (compileFailed) Report("ERROR", "Play not started: Unity could not compile the code (errors below)", compileErrors);
                else
                {
                    SkipNextReload();
                    if (SessionState.GetBool(ReenterAgentKey, false)) { SessionState.SetBool(ReenterAgentKey, false); SessionState.SetBool(AgentPlay.AgentPlayKey, true); }
                    AgentPlay.EnterQuiet();
                }
            }
        }

        // ── result of a normal Unity compile (outside Play) — into the same file for the agent ──
        static readonly List<string> compileErrors = new();
        static bool compileFailed; static double lastCompile, exitedAt;
        static void CompileStarted(object _) { compileErrors.Clear(); compileFailed = false; }
        static void AssemblyCompiled(string asm, UnityEditor.Compilation.CompilerMessage[] msgs)
        {
            foreach (var m in msgs.Where(m => m.type == UnityEditor.Compilation.CompilerMessageType.Error)) { compileErrors.Add(m.message); compileFailed = true; }
        }
        static void CompileFinished(object _)
        {
            lastCompile = EditorApplication.timeSinceStartup;
            if (EditorApplication.isPlaying) return;
            if (compileFailed) Report("ERROR", "Unity could not compile the code — fix the errors (Unity will recompile by itself)", compileErrors.Take(30));
            else Report("OK", "Unity compiled the code" + (SessionState.GetBool(ReenterKey, false) ? ", entering Play" : ""), new string[0]);
        }

        static void RedirectHot(Type old, Type hot)
        {
            var hm = hot.GetMethods(All).Where(m => !m.IsAbstract && !m.ContainsGenericParameters).ToList();
            foreach (var m in old.GetMethods(All))
            {
                if (m.IsAbstract || m.ContainsGenericParameters || m.Name.StartsWith("<") || m.GetMethodBody() == null) continue;
                var twin = hm.FirstOrDefault(h => h.Name == m.Name && h.IsStatic == m.IsStatic && Equivalent(m.ReturnType, h.ReturnType) && Same(m.GetParameters(), h.GetParameters()));
                if (twin != null) Detour.Redirect(m, twin);
            }
        }

        static bool Networked(Type t)
        {
            for (; t != null; t = t.BaseType) if (t.FullName == "FishNet.Object.NetworkBehaviour") return true;
            return false;
        }

        // Old and new type are "the same" for layout and signatures: equal, a pair from this assembly, or built from such.
        static readonly Dictionary<Type, Type> twins = new();
        static bool Equivalent(Type a, Type b)
        {
            if (a == b) return true;
            if (a == null || b == null) return false;
            if (twins.TryGetValue(a, out var t) && t == b) return true;
            if ((a.IsByRef && b.IsByRef) || (a.IsPointer && b.IsPointer) || (a.IsArray && b.IsArray && a.GetArrayRank() == b.GetArrayRank()))
                return Equivalent(a.GetElementType(), b.GetElementType());
            if (a.IsGenericType && b.IsGenericType && !a.IsGenericTypeDefinition && !b.IsGenericTypeDefinition)
            {
                if (a.GetGenericTypeDefinition() != b.GetGenericTypeDefinition()) return false;
                var x = a.GetGenericArguments(); var y = b.GetGenericArguments();
                return x.Length == y.Length && x.Zip(y, Equivalent).All(z => z);
            }
            return false;
        }

        static readonly string[] Messages =
        {
            "Awake", "OnEnable", "Start", "OnDisable", "OnDestroy",
            "OnTriggerEnter", "OnTriggerStay", "OnTriggerExit", "OnCollisionEnter", "OnCollisionStay", "OnCollisionExit",
            "OnTriggerEnter2D", "OnTriggerStay2D", "OnTriggerExit2D", "OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D",
            "OnControllerColliderHit", "OnParticleCollision", "OnJointBreak",
            "OnMouseDown", "OnMouseUp", "OnMouseUpAsButton", "OnMouseEnter", "OnMouseExit", "OnMouseOver", "OnMouseDrag",
            "OnBecameVisible", "OnBecameInvisible", "OnApplicationFocus", "OnApplicationPause", "OnTransformParentChanged", "OnTransformChildrenChanged",
        };
        static readonly Dictionary<Type, Dictionary<string, Action<object, object>>> messages = new();
        static readonly HashSet<Component> attached = new();
        static readonly Dictionary<MonoBehaviour, List<Component>> proxyTargets = new();
        static readonly HashSet<MonoBehaviour> proxyStarted = new();
        static double proxyAt;
        static Type proxyType;

        /// The relay (FlexLab.Live.HotRuntime.HotMessages) got a message — pass it to the new class versions on this object.
        public static void Send(MonoBehaviour p, string msg, object arg)
        {
            if (msg == "Start") proxyStarted.Add(p);
            if (!proxyTargets.TryGetValue(p, out var targets)) return;
            foreach (var c in targets)
            {
                if (!c) continue;
                for (var t = c.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    if (messages.TryGetValue(t, out var reg) && reg.TryGetValue(msg, out var a)) { Call(a, c, arg); break; }
            }
        }

        static void Call(Action<object, object> a, object target, object arg)
        {
            try { a(target, arg); }
            catch (Exception e) { if (EditorApplication.timeSinceStartup - lastError > 1) { lastError = EditorApplication.timeSinceStartup; FlexLog.LogException(e, target as Object); } }
        }

        // ── UI event relays (Compiler~/HotEvents.cs): one hidden component per EventSystems interface a class got in Play ──
        static readonly Dictionary<Type, HashSet<Type>> uiRelays = new();
        static readonly HashSet<(Component, Type)> uiAttached = new();
        static Assembly eventsAsm; static bool eventsTried;
        static Type EventRelay(string iface)
        {
            if (eventsAsm == null && !eventsTried)
            {
                eventsTried = true;
                try
                {
                    if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "UnityEngine.UI")) return null;
                    var src = File.ReadAllText(Path.Combine(PackageDir(), "Editor", "Hot", "Compiler~", "HotEvents.cs"));
                    var dll = Path.Combine("Library", "FlexLabLive", "HotEvents-" + Hash(src + Application.unityVersion) + ".dll");
                    if (!File.Exists(dll))
                    {
                        Roslyn.Load();
                        var err = Roslyn.Build(src, Roslyn.With(References()), dll, "FlexLabHotEvents");
                        if (err != null) { FlexLog.LogWarning("[hot] UI event relay did not compile: " + err); return null; }
                    }
                    eventsAsm = Assembly.Load(File.ReadAllBytes(dll));
                }
                catch (Exception e) { FlexLog.LogWarning("[hot] UI event relay: " + e.Message); }
            }
            return eventsAsm?.GetType("FlexLab.Live.HotRuntime.HotEvt_" + iface);
        }
        static void AttachUiRelays()
        {
            foreach (var kv in uiRelays.ToArray())
                foreach (var o in Object.FindObjectsByType(kv.Key, FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    var c = (Component)o;
                    if (!c) continue;
                    foreach (var rt in kv.Value)
                    {
                        if (!uiAttached.Add((c, rt))) continue;
                        var p = (MonoBehaviour)c.GetComponent(rt);
                        if (!p) { p = (MonoBehaviour)c.gameObject.AddComponent(rt); p.hideFlags = HideFlags.HideInInspector | HideFlags.DontSave; }
                        if (!proxyTargets.TryGetValue(p, out var list)) proxyTargets[p] = list = new List<Component>();
                        if (!list.Contains(c)) list.Add(c);
                    }
                }
        }

        // Objects with new messages (and ones created later) get the relay; new Awake/OnEnable run right away, Start comes from the relay.
        static void AttachProxies()
        {
            if (messages.Count == 0 || EditorApplication.timeSinceStartup - proxyAt < 0.1) return;
            proxyAt = EditorApplication.timeSinceStartup;
            if (uiRelays.Count > 0) AttachUiRelays();
            foreach (var kv in messages.ToArray())
                foreach (var o in Object.FindObjectsByType(kv.Key, FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    var c = (Component)o;
                    if (!c || !attached.Add(c)) continue;
                    var pt = ProxyType();
                    if (pt == null) return;
                    var p = (MonoBehaviour)c.GetComponent(pt);
                    if (!p) { p = (MonoBehaviour)c.gameObject.AddComponent(pt); p.hideFlags = HideFlags.HideInInspector | HideFlags.DontSave; proxyTargets[p] = new List<Component>(); }
                    proxyTargets[p].Add(c);
                    if (kv.Value.TryGetValue("Awake", out var aw)) Call(aw, c, null);
                    if (kv.Value.TryGetValue("OnEnable", out var en) && ((Behaviour)c).isActiveAndEnabled) Call(en, c, null);
                    if (proxyStarted.Contains(p) && kv.Value.TryGetValue("Start", out var st)) Call(st, c, null);
                }
        }

        // ── bridge to FishNet for new RPCs (compiled only if the project has FishNet) ──
        static string netDll; static Type netType; static bool netTried; static double netPrepAt;

        static Type NetBridge()
        {
            if (netType != null || netTried) return netType;
            netTried = true;
            if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "FishNet.Runtime")) return null;
            try
            {
                var src = File.ReadAllText(Path.Combine(PackageDir(), "Editor", "Hot", "Compiler~", "HotNet.cs"));
                var dll = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "HotNet-" + Hash(src + Application.unityVersion) + ".dll"));
                if (!File.Exists(dll))
                {
                    Roslyn.Load();
                    var err = Roslyn.Build(src, Roslyn.With(References()), dll, "FlexLabHotNet");
                    if (err != null) { FlexLog.LogWarning("[hot] FishNet bridge did not compile (new RPCs need a restart): " + err); return null; }
                }
                netType = Assembly.Load(File.ReadAllBytes(dll)).GetType("FlexLab.Live.HotRuntime.HotNet");
                netDll = dll;
                netType.GetField("Receive").SetValue(null, new Func<object, string, object, object, bool>(NetReceive));
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] FishNet bridge: " + e.Message); }
            return netType;
        }

        static readonly Dictionary<(Type, string), MethodInfo> rpcRecv = new();
        static bool NetReceive(object self, string method, object reader, object conn)
        {
            for (var t = self.GetType(); t != null; t = t.BaseType)
            {
                // Brand-new class (not in the game assembly) — its RPCs are in the class itself.
                var hot = latest.TryGetValue(t, out var h) ? h : t.Assembly.GetName().Name.StartsWith("FlexLabHot") ? t : null;
                if (hot == null) continue;
                if (!rpcRecv.TryGetValue((hot, method), out var m))
                    rpcRecv[(hot, method)] = m = hot.GetMethod("__rpcrecv_" + method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (m == null) continue;
                m.Invoke(null, new[] { self, reader, conn });
                return true;
            }
            return false;
        }

        static void PrepareNet()
        {
            if (netType == null || EditorApplication.timeSinceStartup - netPrepAt < 1) return;
            netPrepAt = EditorApplication.timeSinceStartup;
            try { netType.GetMethod("Prepare").Invoke(null, null); } catch { }
        }

        static Type ProxyType()
        {
            if (proxyType != null) return proxyType;
            try
            {
                var src = File.ReadAllText(Path.Combine(PackageDir(), "Editor", "Hot", "Compiler~", "HotMessages.cs"));
                var dll = Path.Combine("Library", "FlexLabLive", "HotMessages-" + Hash(src + Application.unityVersion) + ".dll");
                if (!File.Exists(dll))
                {
                    Roslyn.Load();
                    var err = Roslyn.Build(src, Roslyn.With(References()), dll, "FlexLabHotMessages");
                    if (err != null) { FlexLog.LogWarning("[hot] message relay did not compile: " + err); return null; }
                }
                proxyType = Assembly.Load(File.ReadAllBytes(dll)).GetType("FlexLab.Live.HotRuntime.HotMessages");
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] message relay: " + e.Message); }
            return proxyType;
        }

        static Action<object, object> Invoker2(MethodInfo m)
        {
            var ps = m.GetParameters();
            var dm = new DynamicMethod("hot_msg_" + m.Name, null, new[] { typeof(object), typeof(object) }, m.Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            if (ps.Length == 1)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(ps[0].ParameterType.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, ps[0].ParameterType);
            }
            il.Emit(OpCodes.Call, m);
            if (m.ReturnType != typeof(void)) il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            return (Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>));
        }

        static bool HasMessage(Type t, string name)
        {
            for (; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                if (t.GetMethods(All).Any(m => m.Name == name)) return true;
            return false;
        }

        static bool Same(ParameterInfo[] a, ParameterInfo[] b) => a.Length == b.Length && a.Zip(b, (x, y) => Equivalent(x.ParameterType, y.ParameterType)).All(x => x);

        // ── result for the agent: Claude Code / Codex reads the file and sees whether the edit applied and what errors there are ──
        public const string StatusFile = "Library/FlexLabLive/hot-status.txt";
        /// kind: OK — applied; RESTART — applied except the RESTART lines (needs a Play restart: RestartFile);
        /// ERROR — did not compile (the game keeps running the old code); then come errors and notes.
        /// When an edit last applied to the running game, and when this Play began: a restart after such an edit isn't needed for the code.
        internal static DateTime LiveAppliedAt, PlayEnteredAt;
        [InitializeOnLoadMethod] static void NotePlay() => EditorApplication.playModeStateChanged += st => { if (st == PlayModeStateChange.EnteredPlayMode) PlayEnteredAt = DateTime.UtcNow; };
        internal static bool EditLiveThisPlay => EditorApplication.isPlaying && LiveAppliedAt > PlayEnteredAt && !StatusText().Split('\n')[0].Contains(" RESTART");

        internal static void Report(string kind, string status, IEnumerable<string> lines)
        {
            lastHead = $"{DateTime.Now:HH:mm:ss} {kind} {status}";
            if (kind == "OK" && EditorApplication.isPlaying) LiveAppliedAt = DateTime.UtcNow;
            lastLines = lines.ToList();
            WriteStatus();
        }

        static string lastHead = ""; static List<string> lastLines = new();
        static void WriteStatus()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatusFile));
                var sb = new StringBuilder();
                sb.AppendLine(lastHead);
                lock (gameErrors)
                    foreach (var e in gameErrors.Values.OrderByDescending(x => x.count).Take(8))
                        sb.AppendLine($"GAME_ERROR ({e.count}x{(e.old ? ", also before the edit" : "")}): {e.text}");
                foreach (var l in lastLines) sb.AppendLine(l);
                foreach (var src in ExtraStatus.ToList()) { try { foreach (var l in src()) sb.AppendLine(l); } catch { } }
                File.WriteAllText(StatusFile, sb.ToString());
            }
            catch { }
        }

        // ── game errors after an edit: the agent sees its code failing in the game (not just that it compiled) ──
        static readonly Dictionary<string, (int count, string text, bool old)> gameErrors = new();
        static readonly HashSet<string> errorsBefore = new();
        static volatile bool errorsDirty;
        static double errorsWrittenAt;

        static void OnLog(string message, string stack, LogType type)
        {
            if (type != LogType.Exception && type != LogType.Error && type != LogType.Assert) return;
            if (message.StartsWith("[hot]") || message.StartsWith("[live]")) return;
            var where = System.Text.RegularExpressions.Regex.Match(stack ?? "", @"\(at (Assets/[^:)]+):(\d+)\)");
            var msg = System.Text.RegularExpressions.Regex.Replace(message.Split('\n')[0], @"__hot\d+", "");
            var text = msg + (where.Success ? $" — {where.Groups[1].Value}:{where.Groups[2].Value}" : "");
            lock (gameErrors)
            {
                gameErrors.TryGetValue(text, out var e);
                bool old = errorsBefore.Contains(text);
                gameErrors[text] = (e.count + 1, text, old);
                if (!old && rollbackArmed) { newErrors++; firstNew ??= text; }
                if (gameErrors.Count > 200) gameErrors.Remove(gameErrors.Keys.First());
            }
            errorsDirty = true;
        }

        // ── auto-rollback: an edit that makes the game spew new errors right away is undone automatically ──
        public static bool AutoRollback { get => EditorPrefs.GetBool("FlexLab.Hot.AutoRollback", true); set => EditorPrefs.SetBool("FlexLab.Hot.AutoRollback", value); }
        static double appliedAt; static int newErrors; static string firstNew; static bool rollbackArmed;

        static void CheckRollback()
        {
            if (!rollbackArmed) return;
            if (EditorApplication.timeSinceStartup - appliedAt > 3) { rollbackArmed = false; return; }
            if (newErrors < 30 || !AutoRollback || !CanUndo) return;
            rollbackArmed = false;
            var why = firstNew;
            LastRollbackAt = EditorApplication.timeSinceStartup;
            UndoLast();
            rollbackReason = $"ROLLBACK: the edit caused errors right away ({newErrors} in {(EditorApplication.timeSinceStartup - appliedAt):F1} s) — rolled back: {why}";
            FlexLog.LogWarning("[hot] " + rollbackReason);
        }
        static string rollbackReason;
        /// When the last auto-rollback happened (FlexLab doesn't send teammates an edit that triggered one).
        public static double LastRollbackAt { get; private set; } = -1;

        /// New edit: errors are counted from scratch (earlier ones are marked "also before the edit").
        static void ResetGameErrors()
        {
            lock (gameErrors) { foreach (var k in gameErrors.Keys) errorsBefore.Add(k); gameErrors.Clear(); }
        }

        static void FlushGameErrors()
        {
            if (!errorsDirty || EditorApplication.timeSinceStartup - errorsWrittenAt < 0.5) return;
            errorsDirty = false; errorsWrittenAt = EditorApplication.timeSinceStartup;
            WriteStatus();
        }

        static Action<object> Invoker(MethodInfo m)
        {
            var dm = new DynamicMethod("hot_call_" + m.Name, null, new[] { typeof(object) }, m.Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, m);
            il.Emit(OpCodes.Ret);
            return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
        }

        // ── our own Update/LateUpdate/FixedUpdate for new methods ──
        struct HotUpdate { } struct HotLate { } struct HotFixed { } struct HotFrame { } struct HotStepEnd { }

        static void InstallLoop(bool on)
        {
            var root = PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < root.subSystemList.Length; i++)
            {
                var sys = root.subSystemList[i];
                var list = sys.subSystemList?.Where(s => s.type != typeof(HotUpdate) && s.type != typeof(HotLate) && s.type != typeof(HotFixed) && s.type != typeof(HotFrame) && s.type != typeof(HotStepEnd)).ToList() ?? new List<PlayerLoopSystem>();
                if (on)
                {
                    if (sys.type == typeof(UnityEngine.PlayerLoop.Initialization)) list.Insert(0, new PlayerLoopSystem { type = typeof(HotFrame), updateDelegate = HotFields.NewFrame });
                    if (sys.type == typeof(UnityEngine.PlayerLoop.Update)) list.Add(new PlayerLoopSystem { type = typeof(HotUpdate), updateDelegate = () => Run("Update") });
                    else if (sys.type == typeof(UnityEngine.PlayerLoop.PreLateUpdate)) list.Add(new PlayerLoopSystem { type = typeof(HotLate), updateDelegate = () => Run("LateUpdate") });
                    else if (sys.type == typeof(UnityEngine.PlayerLoop.FixedUpdate)) list.Add(new PlayerLoopSystem { type = typeof(HotFixed), updateDelegate = () => { if (global::Hot.WaitFasting) global::Hot.FixedSteps++; Run("FixedUpdate"); } });
                    else if (sys.type == typeof(UnityEngine.PlayerLoop.PostLateUpdate)) list.Add(new PlayerLoopSystem { type = typeof(HotStepEnd), updateDelegate = StepEnd });
                }
                sys.subSystemList = list.ToArray();
                root.subSystemList[i] = sys;
            }
            PlayerLoop.SetPlayerLoop(root);
        }

        // end of a game frame: a check waiting for Hot.Step goes on right after its n-th frame
        static void StepEnd()
        {
            if (running == null) return;
            long a = System.Diagnostics.Stopwatch.GetTimestamp(), b = GC.GetAllocatedBytesForCurrentThread();
            try { global::Hot.World.Frame(); if (running != null && waitToken is global::Hot.StepWait && Time.frameCount >= stepsLeft) StepRun(); }
            finally { global::Hot.World.Own(System.Diagnostics.Stopwatch.GetTimestamp() - a, GC.GetAllocatedBytesForCurrentThread() - b); }
        }

        static double lastError;
        static void Run(string loop)
        {
            if (loop == "Update" && EditorApplication.isPlaying) { AttachProxies(); PrepareNet(); }
            if (runners.Count == 0 || !EditorApplication.isPlaying || EditorApplication.isPaused) return;
            foreach (var kv in runners)
            {
                if (kv.Key.Item2 != loop) continue;
                var type = kv.Key.Item1;
                if (!instances.TryGetValue(type, out var c) || EditorApplication.timeSinceStartup - c.at > 0.5)
                    instances[type] = c = (EditorApplication.timeSinceStartup, Object.FindObjectsByType(type, FindObjectsInactive.Exclude, FindObjectsSortMode.None));
                foreach (var o in c.list)
                {
                    if (o is not Behaviour b || !b || !b.isActiveAndEnabled) continue;
                    try { kv.Value(o); }
                    catch (Exception e)
                    {
                        if (EditorApplication.timeSinceStartup - lastError > 1) { lastError = EditorApplication.timeSinceStartup; FlexLog.LogException(e, o); }
                    }
                }
            }
        }

        // ── game reference assemblies (internal access) ──
        static readonly Dictionary<string, string> refAsms = new();           // assembly name → path of the reference copy
        static readonly HashSet<string> refTried = new();
        static Dictionary<string, (string[] files, string[] defines, bool unsafeCode)> asmInfo;
        static Dictionary<string, string> snapshot;
        static readonly HashSet<string> editorFiles = new();                 // files of editor assemblies — not the game                          // sources on entering Play (before edits)
        static System.Threading.Tasks.Task snapshotTask;

        static void Snapshot()
        {
            try
            {
                asmInfo = new();
                foreach (var a in UnityEditor.Compilation.CompilationPipeline.GetAssemblies(UnityEditor.Compilation.AssembliesType.Editor))
                {
                    var files = a.sourceFiles.Where(f => f.StartsWith("Assets/")).ToArray();
                    if (files.Length == 0 || files.Length != a.sourceFiles.Length) continue;
                    asmInfo[a.name] = (files, a.defines, a.compilerOptions.AllowUnsafeCode);
                    if ((a.flags & UnityEditor.Compilation.AssemblyFlags.EditorAssembly) != 0) foreach (var f in files) editorFiles.Add(f);
                }
                var all = asmInfo.Values.SelectMany(v => v.files).ToArray();
                snapshotTask = System.Threading.Tasks.Task.Run(() =>
                {
                    var d = new Dictionary<string, string>();
                    foreach (var f in all) try { d[f] = File.ReadAllText(f); } catch { }
                    snapshot = d;
                });
            }
            catch (Exception e) { FlexLog.LogWarning("[hot] could not snapshot sources: " + e.Message); }
        }

        static bool BuildRefs(IEnumerable<string> changed)
        {
            if (asmInfo == null || snapshotTask == null) return false;
            snapshotTask.Wait(10000);
            if (snapshot == null) return false;
            var need = asmInfo.Where(kv => kv.Value.files.Intersect(changed).Any() && !refTried.Contains(kv.Key)).Select(kv => kv.Key).ToList();
            if (need.Count == 0) return false;
            var build = Compiler().DeclaringType.GetMethod("BuildRef");
            bool any = false;
            foreach (var n in need)
            {
                refTried.Add(n);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var (files, defines, unsafeCode) = asmInfo[n];
                var dir = Path.GetFullPath(Path.Combine("Library", "FlexLabLive", "Hot", "ref"));
                Directory.CreateDirectory(dir);
                var outDll = Path.Combine(dir, n + ".dll");
                var refs = References().Where(r => Path.GetFileNameWithoutExtension(r) != n).ToArray();
                var err = (string)build.Invoke(null, new object[] { n, files, files.Select(f => snapshot.TryGetValue(f, out var t) ? t : "").ToArray(), refs, defines, unsafeCode, 5000, outDll });
                if (err != null) { FlexLog.LogWarning($"[hot] reference assembly {n} did not compile (internal classes in new code — after Play):\n{err}"); continue; }
                refAsms[n] = outDll; any = true;
                FlexLog.Log($"[hot] reference assembly {n} with internal access: {sw.ElapsedMilliseconds} ms (once per Play)");
            }
            return any;
        }

        // ── compiler ──
        static MethodInfo compiler;

        static MethodInfo Compiler()
        {
            if (compiler != null) return compiler;
            var src = File.ReadAllText(Path.Combine(PackageDir(), "Editor", "Hot", "Compiler~", "HotCompiler.cs"));
            Roslyn.Load();
            var cacheDir = Path.Combine("Library", "FlexLabLive");
            Directory.CreateDirectory(cacheDir);
            var cached = Path.Combine(cacheDir, "HotCompiler-" + Hash(src + Application.unityVersion) + ".dll");
            if (!File.Exists(cached))
            {
                var err = Roslyn.Build(src, Roslyn.With(References()), cached);
                if (err != null) throw new Exception("hot-edit compiler did not compile:\n" + err);
            }
            var asm = Assembly.Load(File.ReadAllBytes(cached));
            compiler = asm.GetType("FlexLab.Live.HotCompiler.Compiler").GetMethod("Compile");
            return compiler;
        }

        internal static string PackageDir()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(HotReload).Assembly);
            return info != null ? info.resolvedPath : Path.GetFullPath("Packages/com.flexlab.live");
        }

        static List<string> References()
        {
            var seen = new HashSet<string>();
            var list = new List<string>();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic) continue;
                string loc;
                try { loc = a.Location; } catch { continue; }
                if (string.IsNullOrEmpty(loc) || !File.Exists(loc)) continue;
                var n = a.GetName().Name;
                if (n.StartsWith("FlexLabHot") || n.StartsWith("HotCompiler") || !seen.Add(n)) continue;
                list.Add(loc);
            }
            foreach (var f in Roslyn.Facades()) if (seen.Add(Path.GetFileNameWithoutExtension(f))) list.Add(f);
            list.AddRange(hotDlls);
            if (netDll != null) list.Add(netDll);
            return list.Select(p => refAsms.TryGetValue(Path.GetFileNameWithoutExtension(p), out var r) ? r : p).ToList();
        }

        static string Hash(string s) { using var sha = SHA256.Create(); return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").Substring(0, 16); }
    }
}
