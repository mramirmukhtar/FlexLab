using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// The `play` tool: enter, exit or restart Play and answer once the first frames have run (or the editor is back after
    /// leaving), with the console errors raised on the way. Entering Play usually reloads scripts, which ends the HTTP server
    /// and everything in memory: the waiting request's socket is duplicated at the OS level before the reload, the task is
    /// kept in SessionState, and the reply is written to that socket from the reloaded scripts.
    [InitializeOnLoad]
    static class AgentPlay
    {
        const string OpKey = "FlexLab.AgentPlay.Op";
        const double TimeoutSeconds = 60;

        // the task in progress: want, phase, started, deadline, id (the JSON-RPC id), fd (a carried socket, -1 none), errors, warnings, reloads,
        // frame0; for `run {play:true}`: run (the check's arguments), note, entry, result (the check's reply)
        static JObject op;
        static TaskCompletionSource<JObject> live;   // the reply when no reload came in between
        static HttpListenerContext liveCtx;

        const string MutedKey = "FlexLabLive.playMuted";
        static AgentPlay()
        {
            EditorApplication.playModeStateChanged += st => { if (st == PlayModeStateChange.EnteredEditMode && SessionState.GetBool(MutedKey, false)) { SessionState.SetBool(MutedKey, false); EditorUtility.audioMasterMute = false; } };
            EditorApplication.playModeStateChanged += st => { if (st == PlayModeStateChange.EnteredEditMode) { SessionState.SetBool(AgentPlayKey, false); SessionState.EraseString(UsersKey); } };
            EditorApplication.playModeStateChanged += st => { if (st == PlayModeStateChange.EnteredPlayMode || st == PlayModeStateChange.EnteredEditMode) FocusedBack(); };
            FocusedBack();   // a switch that ended in a script reload
            Application.logMessageReceived += OnLog;
            EditorApplication.update += Tick;
            var saved = SessionState.GetString(OpKey, "");
            if (saved.Length > 0)
            {
                try { op = JObject.Parse(saved); op["reloads"] = (int)op["reloads"] + 1; } catch { op = null; }
                SessionState.EraseString(OpKey);
            }
        }

        static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

        static JObject Reply(string text, bool error) => new JObject
        {
            ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } }, ["isError"] = error,
        };

        /// Set when FlexLab AI entered Play itself (not the person): its Play is left when its request ends.
        public const string AgentPlayKey = "FlexLab.Live.AgentEnteredPlay";
        // ---- who uses Play now: several agents may check in one Play; none restarts or stops it under another ----
        const string UsersKey = "FlexLab.Live.PlayUsers";   // key=ticks;… — a chat id, or "outside" for agents through FlexLab MCP

        /// An agent's call in Play or into it (main thread).
        public static void Use(string who)
        {
            if (string.IsNullOrEmpty(who)) return;
            var m = Users(); m[who] = DateTime.UtcNow; SaveUsers(m);
        }

        /// An outside Claude Code session that checked through FlexLab ended its turn (its Stop hook): the Play an agent entered is left — unless another agent (FlexLab AI working, or an outside check
        /// after this moment) uses it. Never the person's own running game.
        public static void OutsideDone()
        {
            Drop("outside");
            if (!EditorApplication.isPlaying) return;
            var at = DateTime.UtcNow; var until = EditorApplication.timeSinceStartup + 60; var from = EditorApplication.timeSinceStartup + 2;
            EditorApplication.CallbackFunction tick = null;
            tick = () =>
            {
                if (!EditorApplication.isPlaying || EditorApplication.timeSinceStartup > until) { EditorApplication.update -= tick; return; }
                if (EditorApplication.timeSinceStartup < from || AgentMcp.CheckBusy || Busy || TypingHold.Holding) return;   // not while someone types in the chat
                EditorApplication.update -= tick;
                if (!SessionState.GetBool(AgentPlayKey, false) || AgentMcp.LastOutsideCheck > at || OthersIn("outside") != null) return;
                SessionState.SetBool(AgentMcp.PausedKey, false); EditorApplication.isPaused = false; EditorApplication.ExitPlaymode();
                FlexLog.Log("[flexlab] left Play: the outside agent that checked in it finished its turn");
            };
            EditorApplication.update += tick;
        }

        /// When an agent last called into this Play (any of them), or MinValue.
        public static DateTime LastUse { get { var m = Users(); return m.Count > 0 ? m.Values.Max() : DateTime.MinValue; } }

        /// The agent is done with Play (its `play:"off"`).
        public static void Drop(string who) { var m = Users(); if (m.Remove(who ?? "")) SaveUsers(m); }

        /// The other agents using this Play now, by name ("FlexLab AI “Sparks”, an outside agent (FlexLab MCP)"), or null (main thread).
        /// A FlexLab AI chat uses it while its request works; an outside agent for 2 minutes after its last call.
        /// Whether this agent (a chat id, or "outside") used the Play now running.
        public static bool UsedBy(string who) => Users().ContainsKey(who ?? "");

        public static string OthersIn(string who)
        {
            if (!EditorApplication.isPlaying) return null;
            var now = DateTime.UtcNow;
            var names = Users().Where(kv => kv.Key != who && (kv.Key == "outside" ? (now - kv.Value).TotalSeconds < 120
                                                              : LiveAgent.Working(kv.Key) && (now - kv.Value).TotalMinutes < 30))
                .Select(kv => kv.Key == "outside" ? "an outside agent (FlexLab MCP)" : $"FlexLab AI “{LiveAgent.TitleOf(kv.Key)}”").ToList();
            return names.Count > 0 ? string.Join(", ", names) : null;
        }

        static System.Collections.Generic.Dictionary<string, DateTime> Users()
        {
            var m = new System.Collections.Generic.Dictionary<string, DateTime>();
            foreach (var part in SessionState.GetString(UsersKey, "").Split(';'))
            {
                var i = part.LastIndexOf('=');
                if (i > 0 && long.TryParse(part.Substring(i + 1), out var t)) m[part.Substring(0, i)] = new DateTime(t, DateTimeKind.Utc);
            }
            return m;
        }
        static void SaveUsers(System.Collections.Generic.Dictionary<string, DateTime> m) =>
            SessionState.SetString(UsersKey, string.Join(";", m.Select(kv => kv.Key.Replace(";", "").Replace("=", "") + "=" + kv.Value.Ticks)));

        /// FlexLab AI is entering, restarting or leaving Play right now.
        public static bool Busy => op != null;
        // "Play stays on" is said once per Unity session
        static bool StaysNoted { get => SessionState.GetBool("FlexLab.Live.PlayStaysNoted", false); set => SessionState.SetBool("FlexLab.Live.PlayStaysNoted", value); }

        /// Called on the main thread for a `play` call; ctx and id are that request's, so its reply can outlive a script reload.
        public static Task<JObject> Start(string state, HttpListenerContext ctx, JToken id) => Begin(state, ctx, id, null, null, -1);

        /// `run {play:true}` outside Play: enter Play, run the check, leave Play, and answer with what stayed. fd: a request already
        /// carried over a compile's script reload (AgentCompile), answered here.
        public static Task<JObject> StartRun(JObject args, HttpListenerContext ctx, JToken id, string note, long fd = -1, string state = "on")
        {
            var a = (JObject)args.DeepClone(); a.Remove("play");
            return Begin(state, ctx, id, a, note, fd);
        }

        static Task<JObject> Begin(string state, HttpListenerContext ctx, JToken id, JObject run, string note, long fd)
        {
            state = (state ?? "").Trim().ToLowerInvariant();
            if (state != "on" && state != "off" && state != "restart") return Task.FromResult(Reply("state must be on, off or restart", true));
            // FlexLab's own pause between checks doesn't carry into a restart or a new Play
            if (SessionState.GetBool("FlexLab.Live.PausedBetweenChecks", false)) { SessionState.SetBool("FlexLab.Live.PausedBetweenChecks", false); EditorApplication.isPaused = false; }
            if (op != null)
            {
                // a task left without anyone to answer (its reply couldn't be carried over a reload): this call takes it over
                if (live == null && (long)op["fd"] < 0 && fd < 0)
                {
                    live = new TaskCompletionSource<JObject>(); liveCtx = ctx; op["id"] = id?.ToString(Newtonsoft.Json.Formatting.None);
                    return live.Task;
                }
                return Task.FromResult(Reply($"a play change is already running: {op["want"]} ({op["phase"]}, {Now - (double)op["started"]:0.0} s so far)", true));
            }
            bool playing = EditorApplication.isPlaying;
            if (state == "on" && playing) return Task.FromResult(Reply($"Play: already on (frame {Time.frameCount})", false));
            if (state == "off" && !EditorApplication.isPlayingOrWillChangePlaymode) return Task.FromResult(Reply("Play: already off", false));
            op = new JObject
            {
                ["want"] = state == "restart" && !playing ? "on" : state, ["phase"] = playing ? "exiting" : "entering",
                ["started"] = Now, ["deadline"] = Now + TimeoutSeconds, ["id"] = id?.ToString(Newtonsoft.Json.Formatting.None),
                ["fd"] = fd, ["errors"] = new JArray(), ["warnings"] = 0, ["reloads"] = 0, ["frame0"] = -1, ["phaseAt"] = Now,
            };
            if (run != null) { op["run"] = run; op["note"] = note; }
            Task<JObject> task;
            if (fd >= 0) { live = null; liveCtx = null; task = Task.FromResult<JObject>(null); }
            else { live = new TaskCompletionSource<JObject>(); liveCtx = ctx; task = live.Task; }
            TypingHold.When(() =>   // not while someone types in the chat: the switch freezes Unity and the keys would be lost
            {
                if (playing) EditorApplication.ExitPlaymode();
                else { SessionState.SetBool(AgentPlayKey, true); if (fd >= 0) Hot.HotReload.SkipNextReload(); EnterQuiet(); }
            });   // fd: a compile just reloaded
            return task;
        }

        // ── Play started by FlexLab (a check, a restart, a hot restart) doesn't take the keys: Unity's "Play Focused" puts the
        // Game view in front, and whoever was typing in the chat went on typing into the game. Those Game views enter unfocused
        // and are set back once Play is on. ──
        const string UnfocusedKey = "FlexLabLive.playUnfocused";
        static PropertyInfo PlayBehavior => typeof(EditorWindow).Assembly.GetType("UnityEditor.PlayModeView")?.GetProperty("enterPlayModeBehavior", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        /// EditorApplication.EnterPlaymode, without moving the keyboard focus.
        public static void EnterQuiet()
        {
            try
            {
                var p = PlayBehavior;
                if (p != null && p.PropertyType.IsEnum && Enum.IsDefined(p.PropertyType, "PlayUnfocused"))
                {
                    var ids = new System.Collections.Generic.List<string>();
                    foreach (var v in Resources.FindObjectsOfTypeAll(p.DeclaringType))
                        if (p.GetValue(v).ToString() == "PlayFocused") { p.SetValue(v, Enum.Parse(p.PropertyType, "PlayUnfocused")); ids.Add(v.GetInstanceID().ToString()); }
                    if (ids.Count > 0) SessionState.SetString(UnfocusedKey, string.Join(",", ids));
                }
            }
            catch (Exception e) { FlexLog.LogWarning("[live] Play without focus: " + e.Message); }
            // nobody plays in a Play the agent starts for its checks: it runs without sound (the Game view's mute, put back when
            // this Play ends). EditorPrefs "FlexLab.Live.AgentPlaySound" = true keeps the sound.
            if (SessionState.GetBool(AgentPlayKey, false) && !EditorUtility.audioMasterMute && !EditorPrefs.GetBool("FlexLab.Live.AgentPlaySound", false)) { EditorUtility.audioMasterMute = true; SessionState.SetBool(MutedKey, true); }
            EditorApplication.EnterPlaymode();
        }

        static void FocusedBack()
        {
            var ids = SessionState.GetString(UnfocusedKey, "");
            if (ids.Length == 0 || EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying) return;
            SessionState.EraseString(UnfocusedKey);
            try
            {
                var p = PlayBehavior; if (p == null) return;
                foreach (var v in Resources.FindObjectsOfTypeAll(p.DeclaringType))
                    if (ids.Split(',').Contains(v.GetInstanceID().ToString()) && p.GetValue(v).ToString() == "PlayUnfocused") p.SetValue(v, Enum.Parse(p.PropertyType, "PlayFocused"));
            }
            catch { }
        }

        static void OnLog(string message, string stack, LogType type)
        {
            if (FlexLog.Replaying) return;   // FlexLab's own message from another thread, not the game's
            if (op == null || (string)op["phase"] == "checking") return;   // a check's own log is in its result
            if (type == LogType.Warning) { op["warnings"] = (int)op["warnings"] + 1; return; }
            if (type == LogType.Log) return;
            var first = Regex.Replace(message.Split('\n')[0], @"__hot\d+", "");
            var at = Regex.Match(stack ?? "", @"\(at (Assets/[^:)]+:\d+)\)");
            var line = first + (at.Success ? " — " + at.Groups[1].Value : "");
            var errs = (JArray)op["errors"];
            foreach (JObject e in errs) if ((string)e["t"] == line) { e["n"] = (int)e["n"] + 1; return; }
            if (errs.Count < 30) errs.Add(new JObject { ["t"] = line, ["n"] = 1 });
        }

        static void Phase(string p) { op["phase"] = p; op["phaseAt"] = Now; }

        static void Tick()
        {
            if (op == null) return;
            var phase = (string)op["phase"];
            if (TypingHold.Holding) { op["deadline"] = Math.Max((double)op["deadline"], Now + TimeoutSeconds); op["phaseAt"] = Now; }   // waiting for the typing to stop is not a hang
            double since = Now - (double)op["phaseAt"];
            if (Now > (double)op["deadline"])
            {
                if (op["run"] != null && EditorApplication.isPlaying && phase != "checking") EditorApplication.ExitPlaymode();
                Finish($"Play: still {phase} after {TimeoutSeconds:0} s — check the editor (a dialog, a long import, a hang in startup code)", true);
                return;
            }
            bool busy = EditorApplication.isCompiling || EditorApplication.isUpdating;
            switch (phase)
            {
                case "exiting":
                    if (EditorApplication.isPlayingOrWillChangePlaymode || busy || since < 0.3) return;
                    if ((string)op["want"] == "restart")
                    {
                        Phase("entering"); SessionState.SetBool(AgentPlayKey, true);
                        if ((int)op["reloads"] > 0) Hot.HotReload.SkipNextReload();   // scripts recompiled after Play: that reload is enough
                        TypingHold.When(EnterQuiet); return;
                    }
                    var compileFail = EditorUtility.scriptCompilationFailed;
                    Finish($"Play: off — left in {Now - (double)op["started"]:0.0} s" + ((int)op["reloads"] > 0 ? ", scripts recompiled after Play" : "")
                           + (compileFail ? ", but the scripts don't compile now (see status)" : ""), compileFail);
                    return;
                case "entering":
                    if (EditorApplication.isPlaying) { Phase("first frame"); op["frame0"] = Time.frameCount; return; }
                    // Unity refused to enter (compile errors) or the person stopped it: nothing is changing any more
                    if (!EditorApplication.isPlayingOrWillChangePlaymode && !busy && since > 2)
                        Finish("Play: didn't start" + (EditorUtility.scriptCompilationFailed ? " — the scripts have compile errors:\n" + CompileErrors() : ""), true);
                    return;
                case "first frame":
                    if (!EditorApplication.isPlaying) { Finish("Play: stopped right after it started (an exit in startup code, or the person stopped it)", true); return; }
                    if (Time.frameCount < (int)op["frame0"] + 2) return;
                    var entered = $"Play: on — entered in {Now - (double)op["started"]:0.0} s" + ((int)op["reloads"] > 0 ? " (scripts reloaded)" : "") + $", the first frames ran (frame {Time.frameCount})";
                    if (op["run"] is JObject args)
                    {
                        // the check; the game stays on, so the next edits apply in it in a moment (no compile, no Play restart)
                        op["entry"] = entered + Console(true);
                        Phase("checking"); op["deadline"] = Now + 900;
                        var mine = op;
                        Task.Run(async () =>
                        {
                            JObject res;
                            try { res = await AgentMcp.CallTool("run", args); }
                            catch (Exception e) { res = Reply("the check failed: " + e.Message, true); }
                            await AgentMcp.OnMain(() =>
                            {
                                if (op != mine) return false;
                                op["result"] = res; FinishRunStaying();
                                return true;
                            });
                        });
                        return;
                    }
                    Finish(entered, false);
                    return;
                case "leaving":
                    // Hot.Keep writes what it keeps a moment after Play ends
                    if (EditorApplication.isPlayingOrWillChangePlaymode || busy || since < 1.0) return;
                    FinishRun();
                    return;
            }
        }

        static string CompileErrors()
        {
            var s = Hot.HotReload.StatusText();
            var lines = s.Split('\n').Where(l => l.Contains("error CS")).Take(6).ToList();
            return lines.Count > 0 ? string.Join("\n", lines) : s.Trim();
        }

        /// The console errors collected on the way, as lines (and clears them).
        static string Console(bool clear)
        {
            var errs = (JArray)op["errors"];
            int warnings = (int)op["warnings"];
            var sb = new StringBuilder();
            if (errs.Count > 0 || warnings > 0)
            {
                sb.Append($"\nconsole on the way: {errs.Sum(e => (int)e["n"])} error(s), {warnings} warning(s)");
                foreach (var e in errs.Take(10)) sb.Append($"\n  error{((int)e["n"] > 1 ? " ×" + e["n"] : "")}: {e["t"]}");
                if (errs.Count > 10) sb.Append($"\n  … {errs.Count - 10} more different errors");
            }
            else sb.Append("\nconsole on the way: no errors");
            if (clear) { op["errors"] = new JArray(); op["warnings"] = 0; }
            return sb.ToString();
        }

        static void Finish(string text, bool error)
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode) Hot.HotReload.RestoreOptions();   // an entry that skipped its reload but didn't happen
            Send(Reply(text + Console(false), error));
        }

        /// `run {play:true}`: the Play entry and the check's own reply (text and pictures); the game keeps running.
        static void FinishRunStaying()
        {
            var res = op["result"] as JObject ?? Reply("the check didn't run", true);
            var content = res["content"] as JArray ?? new JArray();
            var head = ((string)op["note"] is string note && note.Length > 0 ? note + "\n" : "") + (string)op["entry"];
            content.Insert(0, new JObject { ["type"] = "text", ["text"] = head });
            if (!EditorApplication.isPlaying) content.Add(new JObject { ["type"] = "text", ["text"] = "Play is off now: it ended during the check." });
            else content.Add(new JObject { ["type"] = "text", ["text"] = StaysNoted ? "Play stays on until your request ends." : "Play stays on until your request ends: .cs edits you save now apply in the running game in about half a second (no compile, no restart) — check again with run. " +
                "FlexLab leaves this Play by itself then — don't turn it off, and don't tell the person it is still on; what a check changed in Play is kept only with Hot.Keep." });
            if (EditorApplication.isPlaying) StaysNoted = true;
            res["content"] = content;
            Send(res);
        }

        /// `run {play:true}`: the Play entry, the check's own reply (text and pictures), then what stayed after Play.
        static void FinishRun()
        {
            var res = op["result"] as JObject ?? Reply("the check didn't run", true);
            var content = res["content"] as JArray ?? new JArray();
            var head = ((string)op["note"] is string note && note.Length > 0 ? note + "\n" : "") + (string)op["entry"];
            content.Insert(0, new JObject { ["type"] = "text", ["text"] = head });
            var after = new StringBuilder($"Play: off again ({Now - (double)op["started"]:0.0} s in all)");
            var kept = Hot.HotKeep.TakeReceipt();
            after.Append("\n" + (kept.Length > 0 ? kept : "after Play: nothing kept (Hot.Keep wasn't used) — what the check changed in Play is gone"));
            var dirty = Enumerable.Range(0, UnityEngine.SceneManagement.SceneManager.sceneCount).Select(UnityEngine.SceneManagement.SceneManager.GetSceneAt)
                .Where(s => s.isLoaded && s.isDirty).Select(s => s.name).ToList();
            after.Append(dirty.Count > 0 ? $"\nunsaved changes in scene(s): {string.Join(", ", dirty)}" : "\nopen scenes: no unsaved changes");
            after.Append(Console(false).Replace("console on the way", "console while leaving"));
            content.Add(new JObject { ["type"] = "text", ["text"] = after.ToString() });
            res["content"] = content;
            Send(res);
        }

        static void Send(JObject result)
        {
            long fd = (long)op["fd"];
            var id = (string)op["id"];
            op = null; SessionState.EraseString(OpKey);
            if (live != null) { var l = live; live = null; liveCtx = null; l.TrySetResult(result); return; }
            if (fd >= 0)
            {
                var json = new JObject { ["jsonrpc"] = "2.0", ["id"] = id != null ? JToken.Parse(id) : null, ["result"] = result }.ToString(Newtonsoft.Json.Formatting.None);
                var body = Encoding.UTF8.GetBytes(json);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                try { Carried.Write(fd, head.Concat(body).ToArray()); } catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI play: could not answer after the reload: " + e.Message); }
            }
        }

        /// Right before scripts reload (AgentMcp calls it before closing its server): keep the task, and the waiting request's socket.
        public static void BeforeReload()
        {
            if (op == null) return;
            if (live != null && liveCtx != null)
            {
                long fd = -1;
                try { fd = Carried.Take(liveCtx); } catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI play: the request can't wait over the script reload: " + e.Message); }
                if (fd >= 0) op["fd"] = fd;
                else
                {
                    // answer now: the next `play` call with the same state picks the task up after the reload
                    try
                    {
                        var json = new JObject
                        {
                            ["jsonrpc"] = "2.0", ["id"] = op["id"] != null && op["id"].Type == JTokenType.String ? JToken.Parse((string)op["id"]) : null,
                            ["result"] = new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] =
                                $"Play: Unity is reloading scripts ({op["phase"]}). Call the same tool again: it waits for the result and returns the console errors." } }, ["isError"] = false },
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

        /// A request's socket kept open across a script reload: duplicated at the OS level (dup / WSADuplicateSocket), and the
        /// HttpListener's own copy detached so closing the server doesn't answer or shut it down.
        internal static class Carried
        {
            static bool Windows => Application.platform == RuntimePlatform.WindowsEditor;

            /// The request's connection, its socket field and the socket (Mono's HttpListener keeps it in HttpConnection).
            static (object conn, FieldInfo field, Socket sock) Find(HttpListenerContext ctx)
            {
                object conn = null;
                foreach (var f in typeof(HttpListenerContext).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
                    if (f.FieldType.Name == "HttpConnection") { conn = f.GetValue(ctx); break; }
                if (conn == null) throw new Exception("no HttpConnection in this runtime's HttpListenerContext");
                var sf = conn.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance).FirstOrDefault(f => typeof(Socket).IsAssignableFrom(f.FieldType));
                return (conn, sf, sf?.GetValue(conn) as Socket);
            }

            /// Windows: a request's accepted socket is inheritable, so a program Unity starts while it is open (a chat's Claude Code,
            /// its shells) keeps a copy and the connection never closes for the caller. Taken out of inheritance as it comes in.
            public static void NoInherit(HttpListenerContext ctx)
            {
                if (!Windows) return;
                try { var s = Find(ctx).sock; if (s != null) SetHandleInformation(s.Handle, 1 /* HANDLE_FLAG_INHERIT */, 0); } catch { }
            }

            public static long Take(HttpListenerContext ctx)
            {
                AgentMcp.Carried(ctx);
                var (conn, sf, sock) = Find(ctx);
                if (sock == null) throw new Exception("the request's socket is gone");
                long dup;
                if (Windows)
                {
                    var info = new byte[1024];   // WSAPROTOCOL_INFOW (628 bytes)
                    if (WSADuplicateSocketW(sock.Handle, System.Diagnostics.Process.GetCurrentProcess().Id, info) != 0) throw new Exception("WSADuplicateSocket failed " + Marshal.GetLastWin32Error());
                    var s = WSASocketW(-1, -1, -1, info, 0, 0x81);   // WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT: no child of Unity gets a copy
                    if (s == new IntPtr(-1)) throw new Exception("WSASocket failed " + Marshal.GetLastWin32Error());
                    dup = s.ToInt64();
                }
                else
                {
                    int d = dup_(sock.Handle.ToInt32());
                    if (d < 0) throw new Exception("dup failed " + Marshal.GetLastWin32Error());
                    if (Application.platform == RuntimePlatform.OSXEditor) { int one = 1; setsockopt(d, 0xffff, 0x1022, ref one, 4); }   // SO_NOSIGPIPE
                    dup = d;
                }
                sf.SetValue(conn, null);   // the listener's Close() now leaves this connection alone
                return dup;
            }

            public static void Write(long fd, byte[] data)
            {
                var h = GCHandle.Alloc(data, GCHandleType.Pinned);
                try
                {
                    int off = 0; var until = DateTime.UtcNow.AddSeconds(3);
                    while (off < data.Length && DateTime.UtcNow < until)
                    {
                        var p = h.AddrOfPinnedObject() + off;
                        long n = Windows ? send(new IntPtr(fd), p, data.Length - off, 0) : write((int)fd, p, new IntPtr(data.Length - off)).ToInt64();
                        if (n > 0) { off += (int)n; continue; }
                        System.Threading.Thread.Sleep(5);   // a non-blocking socket that is full for a moment
                    }
                }
                finally
                {
                    h.Free();
                    if (Windows) closesocket(new IntPtr(fd)); else close((int)fd);
                }
            }

            [DllImport("libc", EntryPoint = "dup", SetLastError = true)] static extern int dup_(int fd);
            [DllImport("libc", SetLastError = true)] static extern IntPtr write(int fd, IntPtr buf, IntPtr count);
            [DllImport("libc")] static extern int close(int fd);
            [DllImport("libc")] static extern int setsockopt(int fd, int level, int name, ref int value, int len);
            [DllImport("ws2_32.dll", SetLastError = true)] static extern int WSADuplicateSocketW(IntPtr s, int pid, byte[] info);
            [DllImport("ws2_32.dll", SetLastError = true)] static extern IntPtr WSASocketW(int af, int type, int protocol, byte[] info, int g, int flags);
            [DllImport("ws2_32.dll")] static extern int send(IntPtr s, IntPtr buf, int len, int flags);
            [DllImport("ws2_32.dll")] static extern int closesocket(IntPtr s);
            [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        }
    }
}
