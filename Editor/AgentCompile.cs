using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace FlexLab.Live
{
    /// `run` outside Play waits for the scripts the agent just saved: if a project .cs changed since the last compile, Unity is
    /// asked to refresh at once (it may be in the background and not have noticed); compile errors come back instead of running
    /// the check on old code; and when the compile ends in a script reload, the waiting request is carried over it (like `play`)
    /// and the check runs and answers from the reloaded scripts.
    [InitializeOnLoad]
    static class AgentCompile
    {
        // "X does not contain a definition for Y": the card of X with what it does have, so the fix needs no lookup
        static string MemberCards(System.Collections.Generic.IEnumerable<string> errors)
        {
            var types = errors.Select(e => System.Text.RegularExpressions.Regex.Match(e, @"CS1061: '([\w.]+)' does not contain")).Where(m => m.Success)
                .Select(m => m.Groups[1].Value.Split('.').Last()).Distinct().Take(2).ToList();
            if (types.Count == 0) return "";
            try
            {
                var card = AgentApi.Run(new Newtonsoft.Json.Linq.JObject { ["types"] = new Newtonsoft.Json.Linq.JArray(types), ["members"] = "public" });
                return "\n\nwhat " + string.Join(", ", types) + " has:\n" + (card.Length > 1800 ? card.Substring(0, 1800) + "\n…" : card);
            }
            catch { return ""; }
        }

        const string StampKey = "FlexLab.AgentCompile.Stamp", OpKey = "FlexLab.AgentCompile.Op", NoteKey = "FlexLab.AgentCompile.Note", CountKey = "FlexLab.AgentCompile.Count";
        const double TimeoutSeconds = 90;
        /// A run waits this long for the person to stop typing (the reload waits for them), then answers why it didn't run.
        const double TypingCapSeconds = 45;
        /// A run waits for saved scripts to compile (and reload).
        internal static bool Waiting => op != null;

        static DateTime stamp;           // start of the last finished compile: files written after it are not in the loaded code
        static DateTime compileStart, refreshAt;
        // the request waiting for a compile: args, id, fd (carried socket, -1 none), started, phase
        static JObject op;
        static TaskCompletionSource<(string text, bool error, bool run)> live;
        static HttpListenerContext liveCtx;
        static readonly List<string> errors = new();

        static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        /// The start of the last finished compile: scripts written after it aren't in the loaded code.
        internal static DateTime LastCompile => stamp;

        static AgentCompile()
        {
            var s = SessionState.GetString(StampKey, "");
            stamp = s.Length > 0 ? new DateTime(long.Parse(s), DateTimeKind.Utc) : DateTime.UtcNow;   // a fresh editor has just compiled everything
            if (s.Length == 0) SessionState.SetString(StampKey, stamp.Ticks.ToString());
            CompilationPipeline.compilationStarted += _ => { compileStart = DateTime.UtcNow; errors.Clear(); };
            CompilationPipeline.compilationFinished += _ =>
            {
                stamp = compileStart == default ? DateTime.UtcNow : compileStart;
                SessionState.SetString(StampKey, stamp.Ticks.ToString());
            };
            CompilationPipeline.assemblyCompilationFinished += (_, msgs) =>
            {
                foreach (var m in msgs.Where(m => m.type == CompilerMessageType.Error))
                    if (errors.Count < 30) errors.Add((m.message.Contains("error CS") ? m.message : $"{m.file}({m.line},{m.column}): {m.message}").Replace(Path.GetFullPath(".").Replace('\\', '/') + "/", ""));
            };
            EditorApplication.update += Tick;
            var saved = SessionState.GetString(OpKey, "");
            if (saved.Length > 0) { try { op = JObject.Parse(saved); op["phase"] = "reloaded"; op["phaseAt"] = Now; } catch { op = null; } SessionState.EraseString(OpKey); }
        }

        /// Project scripts written after `since` (Assets/, embedded and local packages) — a shell command's .cs writes.
        internal static List<string> ScriptsSince(DateTime since)
        {
            var res = new List<string>();
            foreach (var r in Roots())
                foreach (var f in Directory.EnumerateFiles(r, "*.cs", SearchOption.AllDirectories))
                {
                    var rel = f.Replace('\\', '/');
                    if (rel.Contains("~/") || rel.Contains("/.")) continue;
                    try { if (File.GetLastWriteTimeUtc(f) > since) res.Add(Path.GetFullPath(f)); } catch { }
                }
            return res;
        }

        static IEnumerable<string> Roots()
        {
            var roots = new List<string> { "Assets" };
            try
            {
                roots.AddRange(UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                    .Where(p => p.source == UnityEditor.PackageManager.PackageSource.Local || p.source == UnityEditor.PackageManager.PackageSource.Embedded)
                    .Select(p => p.resolvedPath));
            }
            catch { }
            return roots.Distinct().Where(Directory.Exists);
        }

        /// Project scripts written after the last compile started (Assets/, embedded and local packages).
        static List<string> Changed()
        {
            var roots = new List<string> { "Assets" };
            try
            {
                roots.AddRange(UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                    .Where(p => p.source == UnityEditor.PackageManager.PackageSource.Local || p.source == UnityEditor.PackageManager.PackageSource.Embedded)
                    .Select(p => p.resolvedPath));
            }
            catch { }
            var res = new List<string>();
            int count = 0;
            foreach (var r in roots.Distinct())
            {
                if (!Directory.Exists(r)) continue;
                foreach (var f in Directory.EnumerateFiles(r, "*.cs", SearchOption.AllDirectories))
                {
                    var rel = f.Substring(r.Length).Replace('\\', '/');   // below the root only: the project itself may sit in a hidden folder (.claude/worktrees/…)
                    if (rel.Contains("~/") || rel.Contains("/.")) continue;   // Tests~, Samples~, hidden folders: Unity doesn't compile them
                    count++;
                    try { if (File.GetLastWriteTimeUtc(f) > stamp) res.Add(f); } catch { }
                }
            }
            // a deleted script changes no file's time: fewer scripts than at the last look is a change too
            int known = SessionState.GetInt(CountKey, -1);
            if (known >= 0 && count < known) res.Add("(a deleted script)");
            SessionState.SetInt(CountKey, count);
            return res;
        }

        /// Before a `run` outside Play. (null, note): run the check now, with `note` on top of its result (or nothing);
        /// (reply, _): answer this instead (compile errors, or "still compiling" when the request couldn't be carried).
        public static async Task<(JObject early, string note)> BeforeRun(HttpListenerContext ctx, JToken id, JObject args)
        {
            // the script gate holds Unity's refresh while the project doesn't compile: look again (a fix may be in), refuse while it doesn't
            if (await AgentMcp.OnMain(() => AgentGate.Holding && !EditorApplication.isPlayingOrWillChangePlaymode))
            {
                var errs = await AgentGate.Errors(new string[0], 15000);
                if (!string.IsNullOrEmpty(errs))
                    return (new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = "the project doesn't compile yet — the check didn't run (Unity waits until it does):\n" + errs } }, ["isError"] = true }, null);
            }
            var (waiting, note) = await AgentMcp.OnMain<(Task<(string text, bool error, bool run)> wait, string note)>(() =>
            {
                var n = SessionState.GetString(NoteKey, "");
                if (n.Length > 0) { SessionState.EraseString(NoteKey); return (null, n); }
                if (EditorApplication.isPlayingOrWillChangePlaymode || ctx == null) return (null, null);
                if (op != null) return (live?.Task, null);
                var changed = Changed();
                if (changed.Count == 0 && !EditorApplication.isCompiling)
                    return EditorUtility.scriptCompilationFailed
                        ? (Task.FromResult(("scripts don't compile — the check didn't run:\n" + CompileErrorsFromStatus(), true, false)), null)
                        : (null, null);
                bool joined = EditorApplication.isCompiling;   // a compile already running (the background one): wait for it, then for what came after
                op = new JObject { ["args"] = args, ["id"] = id?.ToString(Newtonsoft.Json.Formatting.None), ["fd"] = -1L, ["started"] = Now, ["phase"] = "compiling", ["phaseAt"] = Now, ["files"] = changed.Count, ["joined"] = joined };
                live = new TaskCompletionSource<(string, bool, bool)>(); liveCtx = ctx;
                if (changed.Count > 0 && !joined) TypingHold.When(() => { refreshAt = DateTime.UtcNow; AssetDatabase.Refresh(); });   // not while someone types in the chat: it freezes Unity
                else refreshAt = DateTime.UtcNow;
                return (live.Task, null);
            });
            if (waiting == null) return (null, note);
            var (text, error, run) = await waiting;
            if (!run) return (new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } }, ["isError"] = error }, null);
            return (null, text);
        }

        /// The check's result with the compile line on top.
        public static JObject WithNote(JObject result, string note)
        {
            if (string.IsNullOrEmpty(note) || !(result?["content"] is JArray c)) return result;
            var first = c.FirstOrDefault(x => (string)x["type"] == "text");
            if (first != null) first["text"] = note + "\n" + (string)first["text"];
            else c.Insert(0, new JObject { ["type"] = "text", ["text"] = note });
            return result;
        }

        static void Tick()
        {
            if (op == null) return;
            if (TypingHold.HeldSeconds > TypingCapSeconds)
            { Done($"scripts: not compiled yet — {TypingHold.Reason} (for {TypingHold.HeldSeconds:0} s now). This check didn't run: do other work meanwhile and call run again in a minute.", false, false); return; }
            if (TypingHold.Holding) { op["started"] = (double)op["started"] + (Now - (double)op["phaseAt"]); op["phaseAt"] = Now; return; }   // waiting for the typing to stop is not compiling
            double since = Now - (double)op["phaseAt"], total = Now - (double)op["started"];
            bool busy = EditorApplication.isCompiling || EditorApplication.isUpdating;
            if (total > TimeoutSeconds) { Done($"scripts: still compiling after {TimeoutSeconds:0} s ({UnityPhase.Describe()}) — this check didn't run; call run again", true, false); return; }
            if (busy) { op["phaseAt"] = Now; return; }
            if ((string)op["phase"] == "compiling")
            {
                // no reload came after the compile (it failed, or nothing needed one): answer here
                if (since < 1.0) return;
                if (Again()) return;
                if (EditorUtility.scriptCompilationFailed || errors.Count > 0)
                    Done($"scripts don't compile ({total:0.0} s) — the check didn't run:\n" + (errors.Count > 0 ? string.Join("\n", errors.Distinct().Take(10)) : CompileErrorsFromStatus()) + MemberCards(errors), true, false);
                else
                {
                    // nothing to reload (or a file Unity doesn't compile): don't refresh for these files again
                    if (refreshAt > stamp) { stamp = refreshAt; SessionState.SetString(StampKey, stamp.Ticks.ToString()); }
                    Done($"scripts compiled ({total:0.0} s)", false, true);
                }
                return;
            }
            // reloaded: run the check on the new code and answer the carried request
            if (since < 0.3) return;
            if (Again()) return;
            var o = op; op = null;
            var note = $"scripts compiled ({total:0.0} s)";
            long fd = (long)o["fd"];
            if (fd < 0) { SessionState.SetString(NoteKey, note); return; }   // the agent was told to call run again: the note goes on that one
            var id = (string)o["id"];
            var args = o["args"] as JObject ?? new JObject();
            // run {play:true}: the Play part answers this request
            if ((bool?)args["play"] == true) { AgentPlay.StartRun(args, null, id != null ? JToken.Parse(id) : null, note, fd); return; }
            lock (answerLock) { answering = fd; answeringId = id; answeringNote = note; }
            Task.Run(async () =>
            {
                JObject res;
                try { res = WithNote(await AgentMcp.CallTool("run", args), note); }
                catch (Exception e) { res = new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = note + "\nthe check failed: " + e.Message } }, ["isError"] = true }; }
                lock (answerLock) { if (answering != fd) return; answering = -1; }
                Send(fd, id, res);
            });
        }

        // the carried request's answer while its check runs: a check whose own code reloads the scripts (a compile it asked for,
        // Play) would otherwise leave the request open past that reload, and the agent waits until its own timeout
        static readonly object answerLock = new();
        static long answering = -1; static string answeringId, answeringNote;

        // a run that joined a compile already running: scripts saved while it ran aren't in it — compile them too, once
        static bool Again()
        {
            if ((bool?)op["joined"] != true) return false;
            op["joined"] = false;
            if (EditorUtility.scriptCompilationFailed || errors.Count > 0 || Changed().Count == 0) return false;
            op["phase"] = "compiling"; op["phaseAt"] = Now;
            TypingHold.When(() => { refreshAt = DateTime.UtcNow; AssetDatabase.Refresh(); });
            return true;
        }

        static string CompileErrorsFromStatus()
        {
            var lines = Hot.HotReload.StatusText().Split('\n').Where(l => l.Contains("error CS")).Take(10).ToList();
            return lines.Count > 0 ? string.Join("\n", lines) : "(see the Console)";
        }

        static void Done(string text, bool error, bool run)
        {
            long fd = (long)op["fd"]; var id = (string)op["id"];
            op = null; SessionState.EraseString(OpKey);
            if (live != null) { var l = live; live = null; liveCtx = null; l.TrySetResult((text, error, run)); return; }
            if (fd >= 0) Send(fd, id, new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } }, ["isError"] = error });
        }

        static void Send(long fd, string id, JObject result)
        {
            var json = new JObject { ["jsonrpc"] = "2.0", ["id"] = id != null ? JToken.Parse(id) : null, ["result"] = result }.ToString(Newtonsoft.Json.Formatting.None);
            var body = Encoding.UTF8.GetBytes(json);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            try { AgentPlay.Carried.Write(fd, head.Concat(body).ToArray()); } catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI run: could not answer after the script reload: " + e.Message); }
        }

        /// Right before scripts reload (AgentMcp calls it before closing its server): keep the waiting request's socket.
        public static void BeforeReload()
        {
            long afd; string aid, anote;
            lock (answerLock) { afd = answering; aid = answeringId; anote = answeringNote; answering = -1; }
            if (afd >= 0) Send(afd, aid, new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = anote +
                "\nthe check ran, but Unity reloaded scripts before its answer came back (its code asked for a compile, or Play started): what it changed stays; look before running it again" } }, ["isError"] = false });
            if (op == null) return;
            if (live != null && liveCtx != null)
            {
                long fd = -1;
                try { fd = AgentPlay.Carried.Take(liveCtx); } catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI run: the request can't wait over the script reload: " + e.Message); }
                if (fd >= 0) op["fd"] = fd;
                else
                {
                    // answer now; the next run gets the compile line
                    try
                    {
                        var json = new JObject
                        {
                            ["jsonrpc"] = "2.0", ["id"] = op["id"] != null && op["id"].Type == JTokenType.String ? JToken.Parse((string)op["id"]) : null,
                            ["result"] = new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = "scripts are compiling — call run again (it waits for them); this check didn't run" } }, ["isError"] = false },
                        }.ToString(Newtonsoft.Json.Formatting.None);
                        var b = Encoding.UTF8.GetBytes(json);
                        liveCtx.Response.ContentType = "application/json"; liveCtx.Response.ContentLength64 = b.Length;
                        liveCtx.Response.OutputStream.Write(b, 0, b.Length); liveCtx.Response.Close();
                    }
                    catch { }
                }
                live = null; liveCtx = null;
            }
            SessionState.SetString(OpKey, op.ToString(Newtonsoft.Json.Formatting.None));
        }
    }
}
