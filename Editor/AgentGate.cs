using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FlexLab.Live.Hot;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using CAssembly = UnityEditor.Compilation.Assembly;
using RoslynC = FlexLab.Live.Hot.Roslyn;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// The script gate: outside Play, a .cs the agent writes (Write, Edit, MultiEdit) reaches the disk only if it compiles — so a
    /// broken edit never starts Unity's compile and script reload. The PreToolUse hook asks it before the write; it compiles the
    /// file's new text in memory with Unity's Roslyn (Compiler~/GateCompiler.cs) together with the other files of its assembly as
    /// they are on disk. Errors from names nobody has written yet are left out (a multi-file edit writes them next). On a timeout
    /// (~1.5 s) or any failure of its own it lets the write through. In Play it stays out: hot reload reports errors there.
    [InitializeOnLoad]
    static class AgentGate
    {
        const int BudgetMs = 1500, MaxErrors = 6;
        const string UsedKey = "FlexLab.AgentGate.Used";
        static MethodInfo check;
        static Task warming;
        static CAssembly[] assemblies;    // the project's script assemblies; read again after each compile
        static string root;

        static AgentGate()
        {
            CompilationPipeline.compilationFinished += _ => assemblies = null;
            // after a script reload an agent that is working gets a warm gate again
            if (SessionState.GetBool(UsedKey, false)) EditorApplication.delayCall += WarmUp;
        }

        /// Load the compiler and parse the main assembly in the background, so the agent's first write is checked in time.
        public static void WarmUp()
        {
            SessionState.SetBool(UsedKey, true);
            if (warming != null && !(warming.IsCompleted && check == null)) return;   // warm, warming, or try again after a failure
            try
            {
                RoslynC.Load();
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AgentGate).Assembly);
                var src = Path.Combine(pkg != null ? pkg.resolvedPath : Path.GetFullPath("Packages/com.flexlab.live"), "Editor", "Hot", "Compiler~", "GateCompiler.cs");
                root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
                var refs = RoslynC.With(References());
                var first = Project().FirstOrDefault(a => a.name == "Assembly-CSharp") ?? Project().FirstOrDefault();
                var job = first == null ? null : JobFor(first, first.sourceFiles.FirstOrDefault());
                warming = Task.Run(() =>
                {
                    try
                    {
                        Load(src, refs);
                        if (job != null) Run(job, File.ReadAllText(job.target), 60000);
                    }
                    catch (Exception e) { Debug.LogWarning("[live] FlexLab AI script check: couldn't start: " + e.Message); }
                });
            }
            catch (Exception e) { Debug.LogWarning("[live] FlexLab AI script check: couldn't start: " + e.Message); }
        }

        /// The PreToolUse hook's question for an edit tool: null — let it through; otherwise the hook's deny JSON with the errors.
        public static async Task<string> Check(JObject ev)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var tool = (string)ev["tool_name"];
                var input = ev["tool_input"] as JObject;
                var fp = (string)input?["file_path"];
                if (input == null || fp == null || !fp.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || tool != "Write" && tool != "Edit" && tool != "MultiEdit") return null;
                var full = Path.GetFullPath(fp).Replace('\\', '/');
                var main = AgentMcp.OnMain(() =>
                {
                    if (EditorApplication.isPlayingOrWillChangePlaymode) return (Job)null;
                    WarmUp();
                    root ??= Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
                    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                    var rel = full.Substring(root.Length);
                    var name = CompilationPipeline.GetAssemblyNameFromScriptPath(rel);
                    if (string.IsNullOrEmpty(name)) return null;
                    name = Path.GetFileNameWithoutExtension(name);
                    var asm = Project().FirstOrDefault(a => a.name == name);
                    return asm == null ? null : JobFor(asm, full);
                });
                if (await Task.WhenAny(main, Task.Delay(BudgetMs)) != main || main.Result == null) return null;
                var job = main.Result;
                var text = NewText(tool, input, full);
                if (text == null) return null;
                var left = BudgetMs - (int)sw.ElapsedMilliseconds;
                if (left <= 50) return null;
                var run = Task.Run(() =>
                {
                    if (warming != null && !warming.Wait(left)) throw new TimeoutException("still warming up");
                    if (check == null) throw new Exception("the gate compiler isn't loaded");
                    return Run(job, text, Math.Max(1, BudgetMs - (int)sw.ElapsedMilliseconds));
                });
                if (await Task.WhenAny(run, Task.Delay(left)) != run) { Log($"{Path.GetFileName(full)}: no answer in {BudgetMs} ms, allowed"); return null; }
                if (run.IsFaulted) { Log($"{Path.GetFileName(full)}: {run.Exception?.GetBaseException().Message}, allowed"); return null; }
                var errors = run.Result;
                if (string.IsNullOrEmpty(errors)) { Log($"{Path.GetFileName(full)} compiles ({sw.ElapsedMilliseconds} ms), allowed"); return null; }
                var lines = errors.Split('\n').Select(l => l.Replace(root, "")).ToList();
                Debug.Log($"[live] gate refused {Path.GetFileName(full)} ({sw.ElapsedMilliseconds} ms): {lines.FirstOrDefault(l => l.Trim().Length > 0)}\n" + string.Join("\n", lines));
                return new JObject
                {
                    ["hookSpecificOutput"] = new JObject
                    {
                        ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "deny",
                        ["permissionDecisionReason"] = $"FlexLab: not written — with this change {Path.GetFileName(full)} doesn't compile, and a broken script " +
                            "would stop Unity's next compile. Fix these and write it again (the file on disk is unchanged):\n" + string.Join("\n", lines) +
                            "\n(Names that no project file declares yet are not counted, so files of one change can be written in any order.)",
                    },
                }.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception e) { Log("couldn't check, allowed: " + e.Message); return null; }
        }

        static void Log(string s) => Debug.Log("[live] FlexLab AI script check: " + s);

        // the file's text after the edit; null when the edit can't be applied (the tool itself will say so)
        static string NewText(string tool, JObject input, string full)
        {
            if (tool == "Write") return (string)input["content"];
            if (!File.Exists(full)) return null;
            var text = File.ReadAllText(full);
            var edits = tool == "Edit" ? new[] { input } : (input["edits"] as JArray)?.OfType<JObject>().ToArray();
            if (edits == null) return null;
            foreach (var e in edits)
            {
                var from = (string)e["old_string"]; var to = (string)e["new_string"] ?? "";
                if (string.IsNullOrEmpty(from)) { if (text.Length == 0) { text = to; continue; } return null; }
                int at = text.IndexOf(from, StringComparison.Ordinal);
                if (at < 0) return null;
                text = (bool?)e["replace_all"] == true ? text.Replace(from, to) : text.Substring(0, at) + to + text.Substring(at + from.Length);
            }
            return text;
        }

        // what a check needs from Unity, read on the main thread: the assembly, its source files, references, defines, the written file
        sealed class Job { public string name, target; public string[] files, refs, defines; public bool unsafeCode; }

        static Job JobFor(CAssembly a, string target)
        {
            if (target == null) return null;
            return new Job { name = a.name, files = a.sourceFiles.Select(f => Path.GetFullPath(f).Replace('\\', '/')).ToArray(), refs = a.allReferences.Select(Path.GetFullPath).ToArray(),
                defines = a.defines, unsafeCode = a.compilerOptions.AllowUnsafeCode, target = Path.GetFullPath(target).Replace('\\', '/') };
        }

        static string Run(Job j, string text, int waitMs)
            => (string)check.Invoke(null, new object[] { j.name, j.files, j.refs, j.defines, j.unsafeCode, j.target, text, MaxErrors, waitMs });

        static CAssembly[] Project() => assemblies ??= CompilationPipeline.GetAssemblies(AssembliesType.Editor);

        // the gate compiler, built once per version of its source and cached in Library/FlexLabLive
        static void Load(string srcPath, string[] refs)
        {
            if (check != null) return;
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
            check = System.Reflection.Assembly.Load(File.ReadAllBytes(dll)).GetType("FlexLab.Live.GateCompiler.Gate").GetMethod("Check");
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
