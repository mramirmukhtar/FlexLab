using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using CAssembly = UnityEditor.Compilation.Assembly;
using RoslynC = FlexLab.Live.Hot.Roslyn;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// The script gate: outside Play, the agent's .cs writes (Write, Edit, or a shell command — found by file time) always reach the
    /// disk; after each one the whole assembly of the changed files is compiled in memory with Unity's Roslyn (Compiler~/GateCompiler.cs).
    /// While it doesn't compile, Unity's auto refresh is held (AssetDatabase.DisallowAutoRefresh), so a change written one file at a
    /// time (a signature and then its callers) never starts a compile and a script reload half-way; the errors go back with the write
    /// (PostToolUse) and `run` refuses until the project compiles. The hold is let go as soon as it compiles, and on a script reload,
    /// Play, quitting and the end of the agent's request. On a timeout or any failure of its own it holds nothing (fails open).
    /// In Play it stays out: hot reload reports errors there.
    [InitializeOnLoad]
    static class AgentGate
    {
        const int BudgetMs = 3500, MaxErrors = 8, AllErrors = 400;
        const string UsedKey = "FlexLab.AgentGate.Used";
        static MethodInfo project, usages;
        static Task warming;
        static CAssembly[] assemblies;    // the project's script assemblies; read again after each compile
        static string root;
        static bool holding;                                      // Unity's auto refresh held by the gate (balanced: one Disallow, one Allow)
        static readonly HashSet<string> broken = new();           // assemblies that didn't compile at the last look
        static readonly Dictionary<string, DateTime> shells = new();   // a shell command's start, by tool call: .cs files written since are its
        // errors this in-memory compile reports for code Unity compiled fine (generated code, a compiler difference): per assembly, the
        // error lines without their position, taken when its scripts were as Unity last compiled them; never counted
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<string>> baseline = new();

        /// Unity's auto refresh is held now because the project doesn't compile.
        public static bool Holding => holding;

        static AgentGate()
        {
            CompilationPipeline.compilationFinished += _ => assemblies = null;
            AssemblyReloadEvents.beforeAssemblyReload += Release;
            AssemblyReloadEvents.beforeAssemblyReload += StopChecks;
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.ExitingEditMode) Release(); };
            EditorApplication.quitting += Release;
            // after a script reload an agent that is working gets a warm gate again
            if (SessionState.GetBool(UsedKey, false)) EditorApplication.delayCall += WarmUp;
        }

        /// Before a script reload: the background check must end now — a thread still compiling makes Unity's reload wait for it
        /// forever (the editor hangs on "Reloading assemblies"). It stops within a moment when told to; wait at most 3 s.
        static void StopChecks()
        {
            try { project?.DeclaringType?.GetMethod("Cancel")?.Invoke(null, null); } catch { }
            var t = Task.WhenAll(new[] { warming, running }.Where(x => x != null && !x.IsCompleted));
            try { t.Wait(3000); } catch { }
        }
        static Task running;   // the check of the agent's last write, if it runs

        /// Let Unity refresh again (main thread).
        public static void Release()
        {
            broken.Clear();
            if (!holding) return;
            holding = false;
            try { AssetDatabase.AllowAutoRefresh(); } catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI script check: " + e.Message); }
            Log("auto refresh released");
        }

        static void Hold()
        {
            if (holding) return;
            try { AssetDatabase.DisallowAutoRefresh(); holding = true; Log("auto refresh held until the project compiles"); }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI script check: couldn't hold auto refresh: " + e.Message); }
        }

        /// Load the compiler and parse the main assembly in the background, so the agent's first write is checked in time.
        public static void WarmUp()
        {
            SessionState.SetBool(UsedKey, true);
            if (warming != null && !(warming.IsCompleted && project == null)) return;   // warm, warming, or try again after a failure
            try
            {
                RoslynC.Load();
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AgentGate).Assembly);
                var src = Path.Combine(pkg != null ? pkg.resolvedPath : Path.GetFullPath("Packages/com.flexlab.live"), "Editor", "Hot", "Compiler~", "GateCompiler.cs");
                root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
                var refs = RoslynC.With(References());
                // the project's own assemblies as Unity last compiled them (no script saved since, and that compile passed): their baseline
                var stale = new HashSet<string>(AgentCompile.ScriptsSince(AgentCompile.LastCompile).Select(Owner).Where(n => n != null));
                var jobs = EditorUtility.scriptCompilationFailed ? new List<Job>()
                    : Ordered(Project().Where(a => a.sourceFiles.Length > 0 && a.sourceFiles[0].StartsWith("Assets/") && !stale.Contains(a.name)).Select(JobFor).ToList());
                warming = Task.Run(() =>
                {
                    try
                    {
                        Load(src, refs);
                        foreach (var j in jobs) baseline[j.name] = Sigs(Run(j, new string[0], AllErrors, 60000));
                    }
                    catch (Exception e) { if (Why(e) is string why) FlexLog.LogWarning("[live] FlexLab AI script check: couldn't start: " + why); }
                });
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI script check: couldn't start: " + e.Message); }
        }

        /// PreToolUse: a shell command's start time, so the .cs files it writes are found after it. Never refuses anything.
        public static void Before(JObject ev)
        {
            if ((string)ev["tool_name"] != "Bash") return;
            lock (shells) shells[Key(ev)] = DateTime.UtcNow;
        }

        static string Key(JObject ev) => (string)ev["tool_use_id"] ?? (string)ev["session_id"] ?? "";

        /// PostToolUse after a write outside Play: compile the changed files' assemblies; hold or release Unity's auto refresh and give
        /// the errors back as the hook's additional context. "" when there is nothing to say (or the check couldn't answer in time).
        public static async Task<string> After(JObject ev)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var tool = (string)ev["tool_name"];
                var files = new List<string>();
                if (tool == "Bash")
                {
                    DateTime since;
                    lock (shells) { if (!shells.TryGetValue(Key(ev), out since)) return ""; shells.Remove(Key(ev)); }
                    files.AddRange(await AgentMcp.OnMain(() => EditorApplication.isPlayingOrWillChangePlaymode ? new List<string>() : AgentCompile.ScriptsSince(since.AddSeconds(-0.5))));
                }
                else if ((string)ev["tool_input"]?["file_path"] is string fp && fp.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) files.Add(fp);
                if (files.Count == 0) return "";
                var errors = await Errors(files, BudgetMs);
                if (errors == null) return "";   // no answer: nothing held
                if (errors.Length == 0) { AgentMcp.CompileSoon(); return ""; }
                FlexLog.Log($"[live] FlexLab AI script check ({sw.ElapsedMilliseconds} ms): the project doesn't compile yet, Unity waits\n{errors}");
                return new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PostToolUse",
                    ["additionalContext"] = "FlexLab: the project doesn't compile yet:\n" + errors +
                        "\n— Unity waits until it does (no compile or script reload starts meanwhile), and run refuses until then. " +
                        "If the rest of this change (another file, the callers of a changed signature) fixes these, write it; otherwise fix them." } }
                    .ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception e) { Log("couldn't check, nothing held: " + e.Message); await AgentMcp.OnMain(() => { Release(); return true; }); return ""; }
        }

        /// The project's compile errors now (the assemblies of `files` and those broken at the last look): "" when it compiles, the
        /// error lines otherwise, null when there is no answer within `budgetMs` (then nothing is held). Holds or releases auto refresh.
        public static async Task<string> Errors(IEnumerable<string> files, int budgetMs)
        {
            var paths = files.Select(f => { try { return Path.GetFullPath(f).Replace('\\', '/'); } catch { return null; } }).Where(f => f != null).ToList();
            var jobs = await AgentMcp.OnMain(() =>
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode) return null;
                WarmUp();
                root ??= Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
                var names = new HashSet<string>(broken);
                foreach (var full in paths) if (Owner(full) is string n) names.Add(n);
                // assemblies with scripts saved since Unity's last compile are referenced from memory, and checked too; the project's own
                // assemblies that reference a changed one are checked with it (a changed signature breaks its callers there)
                var saved = AgentCompile.ScriptsSince(AgentCompile.LastCompile).Select(f => Path.GetFullPath(f).Replace('\\', '/')).Concat(paths).Distinct().ToList();
                var stale = new HashSet<string>(saved.Select(Owner).Where(n => n != null));
                names.UnionWith(stale);
                foreach (var a in Project())
                    if (a.sourceFiles.Length > 0 && a.sourceFiles[0].StartsWith("Assets/") && a.assemblyReferences.Any(r => names.Contains(r.name))) names.Add(a.name);
                var list = Ordered(Project().Where(a => names.Contains(a.name)).Select(JobFor).ToList());
                foreach (var j in list)
                {
                    j.live = stale.ToArray();
                    // a new script Unity hasn't imported yet isn't in its assembly's list: add it
                    j.files = j.files.Concat(saved.Where(p => p.EndsWith(".cs") && File.Exists(p) && !j.files.Contains(p) && Owner(p) == j.name)).ToArray();
                }
                return list;
            });
            if (jobs == null || jobs.Count == 0) return null;
            var run = Task.Run(() =>
            {
                if (warming != null && !warming.Wait(budgetMs)) throw new TimeoutException("still warming up");
                if (project == null) throw new Exception("the gate compiler isn't loaded");
                return jobs.Select(j => (j.name, err: Count(j.name, Run(j, j.live, AllErrors, budgetMs)))).ToList();
            });
            running = run;
            if (await Task.WhenAny(run, Task.Delay(budgetMs)) != run) { Log($"no answer in {budgetMs} ms, nothing held"); await AgentMcp.OnMain(() => { Release(); return true; }); return null; }
            if (run.IsFaulted) { Log($"{Why(run.Exception) ?? "stopped for a script reload"}, nothing held"); await AgentMcp.OnMain(() => { Release(); return true; }); return null; }
            var res = run.Result;
            return await AgentMcp.OnMain(() =>
            {
                foreach (var r in res) { if (r.err == null) broken.Remove(r.name); else broken.Add(r.name); }
                if (broken.Count == 0) { Release(); return ""; }
                Hold();
                return string.Join("\n", res.Where(r => r.err != null).Select(r => r.err)).Replace(root, "");
            });
        }

        /// api {usages}: where project symbols are used, by meaning (the gate's compilation of the scripts as they are on disk). Any thread.
        public static async Task<string> Usages(string[] queries)
        {
            var jobs = await AgentMcp.OnMain(() =>
            {
                WarmUp();
                assemblies = null;   // scripts added since the last look
                return Ordered(Project().Where(a => a.sourceFiles.Length > 0 && a.sourceFiles[0].StartsWith("Assets/")).Select(JobFor).ToList());
            });
            return await Task.Run(() =>
            {
                if (warming != null && !warming.Wait(90000)) return "usages: the code index is still warming up — try again in a moment";
                if (usages == null) return "usages: the code index couldn't start (see the Console) — use grep";
                var res = (string)usages.Invoke(null, new object[] { jobs.Select(j => j.name).ToArray(), jobs.Select(j => j.files).ToArray(), jobs.Select(j => j.refs).ToArray(),
                    jobs.Select(j => j.defines).ToArray(), jobs.Select(j => j.unsafeCode).ToArray(), queries, 24000, 60000 });
                return (root != null ? res.Replace(root, "") : res).TrimEnd();
            });
        }

        // the assembly a script belongs to (Unity knows it by its folder, also before importing it)
        static string Owner(string path)
        {
            try
            {
                root ??= Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
                var full = Path.GetFullPath(path).Replace('\\', '/');
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                var n = CompilationPipeline.GetAssemblyNameFromScriptPath(full.Substring(root.Length));
                return string.IsNullOrEmpty(n) ? null : Path.GetFileNameWithoutExtension(n);
            }
            catch { return null; }
        }

        // an error line without its position: "file: error CSxxxx: message"
        static string Sig(string line) => System.Text.RegularExpressions.Regex.Replace(line, @"^(.*?)\(\d+,\d+\)", "$1");
        static List<string> Sigs(string errors) => errors == null ? new List<string>() : errors.Split('\n').Where(l => l.Contains(": error CS")).Select(Sig).ToList();

        // the errors that count: those not in the assembly's baseline (each baseline line takes away one like it); null when none
        static string Count(string asm, string errors)
        {
            if (errors == null) return null;
            var known = baseline.TryGetValue(asm, out var b) ? new List<string>(b) : new List<string>();
            var left = new List<string>();
            foreach (var l in errors.Split('\n').Where(l => l.Contains(": error CS")))
            {
                int i = known.IndexOf(Sig(l));
                if (i >= 0) known.RemoveAt(i); else left.Add(l);
            }
            if (left.Count == 0) return null;
            return string.Join("\n", left.Take(MaxErrors)) + (left.Count > MaxErrors ? $"\n… {left.Count - MaxErrors} more" : "");
        }

        // referenced assemblies before the ones that reference them
        static List<Job> Ordered(List<Job> jobs)
        {
            var res = new List<Job>(); var left = new List<Job>(jobs);
            while (left.Count > 0)
            {
                var next = left.FirstOrDefault(j => !j.deps.Any(d => left.Any(o => o.name == d))) ?? left[0];
                res.Add(next); left.Remove(next);
            }
            return res;
        }

        static void Log(string s) => FlexLog.Log("[live] FlexLab AI script check: " + s);

        // the real cause behind the compiler's reflection and task wrappers; null when it was only stopped for a script reload (StopChecks)
        static string Why(Exception e)
        {
            while ((e is AggregateException || e is TargetInvocationException) && e.InnerException != null) e = e.InnerException;
            return e is OperationCanceledException ? null : e.Message;
        }

        // what a check needs from Unity, read on the main thread: the assembly, its source files, references, defines
        sealed class Job { public string name; public string[] files, refs, defines, deps, live = new string[0]; public bool unsafeCode; }

        static Job JobFor(CAssembly a)
            => new Job { name = a.name, files = a.sourceFiles.Select(f => Path.GetFullPath(f).Replace('\\', '/')).ToArray(), refs = a.allReferences.Select(Path.GetFullPath).ToArray(),
                defines = a.defines, unsafeCode = a.compilerOptions.AllowUnsafeCode, deps = a.assemblyReferences.Select(r => r.name).ToArray() };

        static string Run(Job j, string[] live, int max, int waitMs)
            => (string)project.Invoke(null, new object[] { j.name, j.files, j.refs, j.defines, j.unsafeCode, live, max, waitMs });

        static CAssembly[] Project() => assemblies ??= CompilationPipeline.GetAssemblies(AssembliesType.Editor);

        // the gate compiler, built once per version of its source and cached in Library/FlexLabLive
        static void Load(string srcPath, string[] refs)
        {
            if (project != null) return;
            var src = File.ReadAllText(srcPath);
            var dir = Path.Combine("Library", "FlexLabLive");
            Directory.CreateDirectory(dir);
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(src + UnityEngine.Application.unityVersion))).Replace("-", "").Substring(0, 16);
            var dll = Path.Combine(dir, "GateCompiler-" + hash + ".dll");
            if (!File.Exists(dll))
            {
                var err = RoslynC.Build(src, refs, dll, "FlexLabGateCompiler");
                if (err != null) throw new Exception("the gate compiler did not compile:\n" + err);
            }
            var gate = System.Reflection.Assembly.Load(File.ReadAllBytes(dll)).GetType("FlexLab.Live.GateCompiler.Gate");
            project = gate.GetMethod("Project"); usages = gate.GetMethod("Usages");
        }

        static List<string> References()
        {
            var seen = new HashSet<string>();
            var list = new List<string>();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic) continue;
                string loc; try { loc = a.Location; } catch { continue; }
                if (string.IsNullOrEmpty(loc) || !File.Exists(loc)) continue;
                var n = a.GetName().Name;
                if (n.StartsWith("FlexLabHot") || n.StartsWith("HotCompiler") || n.StartsWith("FlexLabGate") || !seen.Add(n)) continue;
                list.Add(loc);
            }
            foreach (var f in RoslynC.Facades()) if (seen.Add(Path.GetFileNameWithoutExtension(f))) list.Add(f);
            return list;
        }
    }
}
