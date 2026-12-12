using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using FlexLab.Live.Hot;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// FlexLab AI's own tools as a local MCP server (http://127.0.0.1:<port>/mcp, handed to the agent with --mcp-config): `run` a check
    /// in the game and get its text and its screenshots in the same reply — no CLI round trip (~1.3 s a call) and no separate step to
    /// open a picture; with no code it reruns kept checks (`recheck`), changes Play (`play:"on"|"off"|"restart"`) or gives the last code edit's outcome. Only this machine can reach it; it lives as long as the editor.
    [InitializeOnLoad]
    static class AgentMcp
    {
        static HttpListener http;
        static int port;
        static string token;   // a secret part of the address: only the agent FlexLab started knows it
        static readonly ConcurrentQueue<Action> onMain = new();
        /// A text answer over 40k characters (a returned list of 20k objects came back as 550k once — it filled the agent's
        /// context): its start and end go back, the whole of it to a file the agent can grep.
        const int MaxAnswer = 40000;
        static JToken Capped(string name, JToken result)
        {
            if (result?["content"] is not JArray parts) return result;
            foreach (var part in parts)
            {
                var text = (string)part["text"];
                if ((string)part["type"] != "text" || text == null || text.Length <= MaxAnswer) continue;
                string file = null;
                try
                {
                    var dir = System.IO.Path.GetFullPath(System.IO.Path.Combine("Library", "FlexLabLive", "agent", "answers"));
                    System.IO.Directory.CreateDirectory(dir);
                    foreach (var old in new System.IO.DirectoryInfo(dir).GetFiles().OrderByDescending(f => f.LastWriteTime).Skip(9)) old.Delete();
                    file = System.IO.Path.Combine(dir, $"{name}-{DateTime.Now:HHmmss-fff}.txt");
                    System.IO.File.WriteAllText(file, text);
                }
                catch { file = null; }
                part["text"] = text.Substring(0, 30000) +
                    $"\n\n… {text.Length - 38000} characters cut here (the answer was {text.Length}){(file != null ? " — all of it: " + file + " (grep it, don't read it whole)" : "")}. Return less next time: counts, the first few, what differs.\n\n" +
                    text.Substring(text.Length - 8000);
            }
            return result;
        }

        /// Under 1 GB free on the project's disk: Unity's own writes start failing (scene saves, Play's scene copy — a scene can come
        /// back with "broken PrefabInstance" errors). Checked at most every 10 s.
        static double diskAt = -100; static string diskLow;
        static string DiskLow()
        {
            var now = Environment.TickCount / 1000.0;
            if (now - diskAt < 10) return diskLow;
            diskAt = now;
            try
            {
                var free = new System.IO.DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath("."))).AvailableFreeSpace;
                diskLow = free < 1L << 30 ? $"ERROR the disk is almost full ({free / (1 << 20)} MB free). Unity's own writes fail now (scene saves, entering Play can break the scene's prefabs) — nothing was run. Tell the person to free disk space, then go on." : null;
            }
            catch { diskLow = null; }
            return diskLow;
        }

        /// The task list shown: and what the person will see wrong in it (several at once in progress; tasks closed in a batch at the end
        /// show "not checked" in yellow — the person then can't tell what works).
        static string TasksReply(JArray t)
        {
            int now = t.Count(x => (string)x["status"] == "in_progress");
            var say = "Shown to the person.";
            if (now > 1) say += $" {now} tasks are in_progress: keep ONE in_progress, the rest pending.";
            if (t.Any(x => (string)x["status"] == "completed"))
                say += " A task gets its proof from the checks since it went in_progress: mark each completed right after its own check — closed without one (or several at once) it shows \"not checked\" in yellow.";
            return say;
        }

        /// A tool that threw answers with what went wrong (the agent saw only "server answered 500" before) — a full disk said plainly.
        static async Task<JToken> CountedSafe(string name, JObject args)
        {
            var low = DiskLow();
            if (low != null && name is "run" or "pausepoint" or "play") return new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = low }), ["isError"] = true };
            try { return Capped(name, await Counted(name, args)); }
            catch (Exception e)
            {
                var msg = FlexLab.Live.Hot.HotReload.IsDiskFull(e)
                    ? "ERROR the disk is full — Unity can't write files (" + e.Message + "). Tell the person to free disk space; nothing works until then."
                    : $"ERROR {name} failed inside Unity: {e.GetType().Name}: {e.Message}";
                FlexLog.LogWarning("[live] FlexLab AI tools: " + msg);
                return new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = msg }), ["isError"] = true };
            }
        }

        static DateTime lastRunStamp;
        const string PortKey = "FlexLab.AgentMcp.Port";

        static AgentMcp()
        {
            EditorApplication.update += Pump;
            // a `play` call waiting for Play keeps its request's socket over the reload (before the server closes it)
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                closing = true;
                try { AgentPlay.BeforeReload(); } catch (Exception e) { FlexLog.LogException(e); }
                try { AgentCompile.BeforeReload(); } catch (Exception e) { FlexLog.LogException(e); }   // a `run` waiting for saved scripts
                try { AgentPermission.BeforeReload(); AgentTests.BeforeReload(); } catch (Exception e) { FlexLog.LogException(e); }   // waiting permission cards, a test run
                try { AnswerOpen(); } catch (Exception e) { FlexLog.LogException(e); }   // every other call still open gets its answer now
                Stop();
            };
            EditorApplication.quitting += Stop;
            AssemblyReloadEvents.beforeAssemblyReload += () => { watch?.Dispose(); watch = null; };
            watch = new System.Threading.Timer(Watch, null, 1000, 1000);
            // always on in the editor (the person's own Claude Code may use it); after a script reload the same address comes back;
            // in a batchmode editor FlexLab's tools front reopened after a freeze too: the agents waiting there go on with it
            if (!Application.isBatchMode || SessionState.GetInt(PortKey, 0) > 0 || File.Exists(Path.Combine("Library", "FlexLabLive", "restarting"))) Start();
        }

        /// The "flexlab" entry for --mcp-config, or null when the server can't start.
        public static string ConfigEntry()
        {
            Start();
            // alwaysLoad: its tools are in the agent's hands from the first turn, not found later with a tool search
            return port > 0 ? $"\"flexlab\":{{\"type\":\"http\",\"url\":\"http://127.0.0.1:{port}/mcp/{token}\",\"alwaysLoad\":true}}" : null;
        }

        static void Start()
        {
            if (http != null) return;
            // one address per project, kept in Library/FlexLabLive (FlexConnect): the person's own Claude Code can keep it registered
            var (saved, ports) = FlexConnect.Address();
            token = saved;
            // FlexLab's front holds the public address over script reloads (every agent's calls wait through a compile); the server
            // here listens behind it. Without one, the server takes the public address itself.
            int front = McpRelay.Front(ports, Listen, Stop);
            if (front > 0) port = front;
            else foreach (var p in ports) if (Listen(p)) { port = p; break; }
            if (http != null) { SessionState.SetInt(PortKey, port); FlexConnect.Started(port, token); Listen(http); }
            else port = 0;
        }

        static bool Listen(int p)
        {
            try { var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/"); h.Start(); http = h; NoInherit(p); return true; }
            catch { return false; }
        }

        // Windows: a process started from Unity (a chat's Claude Code, its shells, the tools front) gets a copy of every inheritable
        // handle, this server's listening socket too. After a script reload that copy keeps the port taken and nobody answers it: a
        // chat's calls hang. So the socket is made non-inheritable as soon as it listens. Mono's HttpListener keeps it in
        // System.Net.EndPointManager; found by its port.
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        internal static void NoInherit(int p)
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) return;
            var s = ListeningSocket(p);
            if (s == null || !SetHandleInformation(s.Handle, 1 /* HANDLE_FLAG_INHERIT */, 0))
                FlexLog.LogWarning($"[live] FlexLab: couldn't keep the tools port {p} from programs Unity starts; after a script reload a running chat may need Stop");
        }
        internal static System.Net.Sockets.Socket ListeningSocket(int p)
        {
            try
            {
                var manager = typeof(HttpListener).Assembly.GetType("System.Net.EndPointManager");
                if (manager == null) return null;
                foreach (var f in manager.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                    if (FindSocket(f.GetValue(null), p, 0) is { } found) return found;
            }
            catch { }
            return null;
        }
        static System.Net.Sockets.Socket FindSocket(object v, int p, int depth)
        {
            if (v == null || depth > 4) return null;
            if (v is System.Net.Sockets.Socket s)
                try { return !s.Connected && s.LocalEndPoint is IPEndPoint end && end.Port == p ? s : null; } catch (ObjectDisposedException) { return null; }
            if (v is System.Collections.IDictionary d)
            {
                foreach (System.Collections.DictionaryEntry e in d) if (FindSocket(e.Value, p, depth + 1) is { } found) return found;
                return null;
            }
            var t = v.GetType();
            if (t.IsPrimitive || v is string || t.Assembly != typeof(HttpListener).Assembly) return null;
            foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                if (FindSocket(f.GetValue(v), p, depth + 1) is { } found) return found;
            return null;
        }

        // tool calls' main-thread steps, a few milliseconds' worth per editor frame: many calls at once never stall typing in Unity
        static readonly System.Diagnostics.Stopwatch frame = new();
        static void Pump()
        {
            UnityPhase.Beat();
            frame.Restart();
            while (frame.ElapsedMilliseconds < 8 && onMain.TryDequeue(out var a))
            {
                UnityPhase.StepBegins();
                try { a(); } catch (Exception e) { FlexLog.LogException(e); }
                UnityPhase.StepEnds();
            }
            HookQueue.Tick();
        }
        /// One step longer than this held Unity's editor (no typing, no redraw): it says so in the console, with the tool.
        const int SlowMs = 250;

        static void Stop() { try { http?.Close(); } catch { } http = null; port = 0; }

        // tool calls not answered yet; whoever takes one out of here answers it (the call itself, or the script reload)
        class Open { public JToken id; public string name; public volatile bool started, reads; }
        static readonly ConcurrentDictionary<HttpListenerContext, Open> open = new();
        static volatile bool closing;
        static readonly string Boot = Guid.NewGuid().ToString("N");   // a new one after every script reload
        /// Its socket goes over the reload (AgentPlay.Carried.Take): the reload must not answer it.
        internal static void Carried(HttpListenerContext c) => open.TryRemove(c, out _);

        // before a script reload closes the server: a call that never began, or only reads, gets 503 (the front or relay sends it
        // again after the reload, so a change runs once); one cut part-way says so — never run twice. Calls already under way get
        // up to 3 s to finish first: their next main-thread steps run here (calls not begun don't start now).
        static void AnswerOpen()
        {
            static bool Waits(string n) => n == "run" || n == "pausepoint" || n == AgentPermission.Tool;
            var until = DateTime.UtcNow.AddSeconds(3);
            while (open.Values.Any(o => o.started && !o.reads && !Waits(o.name)) && DateTime.UtcNow < until)
            {
                while (onMain.TryDequeue(out var a)) try { a(); } catch (Exception e) { FlexLog.LogException(e); }
                System.Threading.Thread.Sleep(2);
            }
            foreach (var kv in open.ToArray())
                if (open.TryRemove(kv.Key, out var o))
                    try
                    {
                        var c = kv.Key;
                        var reply = new JObject { ["jsonrpc"] = "2.0", ["id"] = o.id };
                        // not begun, or only reading (safe to run twice): 503, and the front or relay sends it again to the new server
                        if (!o.started || o.reads || Array.IndexOf(ReadOnly, o.name) >= 0 || o.name is "pins" or "recorder") { c.Response.StatusCode = 503; reply["error"] = new JObject { ["code"] = -32000, ["message"] = "Unity is reloading scripts — call again in a few seconds" }; }
                        else reply["result"] = Text($"Unity reloaded scripts while `{o.name}` was running, so it was cut off. What it had already changed stays: look before calling it again.", true);
                        var b = Encoding.UTF8.GetBytes(reply.ToString(Newtonsoft.Json.Formatting.None));
                        c.Response.ContentType = "application/json"; c.Response.ContentLength64 = b.Length;
                        c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
                    }
                    catch { }
        }

        // Unity's main thread stopped while calls are open (a modal dialog, a hung import, a step that never returns): every main-thread
        // hop of those calls would wait for good, and the agent with them. Once it hasn't run for 5 s an open dialog is read and the
        // calls end with its text; with no dialog to read they end after MainStopSeconds. Never sent again: a call that had begun may
        // have taken effect.
        const double MainStopSeconds = 30;
        static System.Threading.Timer watch;
        static double peekedAt;
        static int watching;
        static void Watch(object _)
        {
            if (open.IsEmpty || System.Threading.Interlocked.Exchange(ref watching, 1) == 1) return;
            try
            {
                var silent = UnityPhase.MainSilentSeconds;
                if (silent < 5) { peekedAt = 0; return; }
                string why = null;
                if (silent - peekedAt >= 3)
                {   // reading a dialog takes up to 1.5 s: not on every tick
                    peekedAt = silent;
                    if (AgentDialog.Peek() is string dialog)
                        why = dialog + "\n\nUnity waits in this dialog, so nothing else runs until it's answered. If you know the person's answer: " +
                              "dialog {press:\"<button>\"}, then go on. Otherwise ask them to answer it in the Unity window.";
                }
                // a `run` had begun, no dialog was read and Unity isn't compiling, reloading or importing: its own code is the likely cause
                if (why == null && silent >= MainStopSeconds && UnityPhase.Phase == null && open.Values.Any(o => o.started && o.name == "run"))
                    why = $"Unity's main thread stopped while a `run` was under way and hasn't run for {silent:0} s: that code itself most likely hangs " +
                          "(a native call, a blocking wait, an endless loop). It can't be stopped from inside Unity. If Unity stays frozen, FlexLab force-quits it and " +
                          "opens the project again by itself in a few minutes (macOS); run {play:\"restart-editor\"} does it now. Scene edits not saved are lost then. " +
                          "Don't send that code again.";
                if (why == null && silent >= MainStopSeconds)
                    why = $"{UnityPhase.Describe()} — a dialog{(AgentDialog.Supported ? " FlexLab can't read" : "")}, a long import or a step that hangs. Ask the person to look at the Unity window.";
                if (why == null) return;
                foreach (var kv in open.ToArray())
                {
                    var o = kv.Value;
                    if (o.name == AgentPermission.Tool || o.name == "dialog") continue;   // the person's card; the dialog tool works without the main thread
                    if (!open.TryRemove(kv.Key, out Open _)) continue;
                    FlexLog.LogWarning($"[live] FlexLab AI tools: `{o.name}` ended — Unity's main thread hasn't run for {silent:0} s");
                    Reply(kv.Key, o.id, Text((o.started ? $"`{o.name}` was running when Unity stopped answering: " : $"`{o.name}` didn't start: ") + why +
                        (o.started ? "\nIt may have taken effect: look before calling it again." : "\nCall it again once Unity answers."), true));
                }
            }
            catch { }
            finally { System.Threading.Interlocked.Exchange(ref watching, 0); }
        }

        static void Reply(HttpListenerContext c, JToken id, JObject result)
        {
            try
            {
                var b = Encoding.UTF8.GetBytes(new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToString(Newtonsoft.Json.Formatting.None));
                c.Response.ContentType = "application/json"; c.Response.ContentLength64 = b.Length;
                c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
            }
            catch { }
        }

        static async void Listen(HttpListener h)
        {
            while (h.IsListening)
            {
                HttpListenerContext c;
                try { c = await h.GetContextAsync().ConfigureAwait(false); } catch { return; }   // off the main thread: requests still come in while a modal dialog holds it
                _ = Task.Run(() => Serve(c));
            }
        }

        static async Task Serve(HttpListenerContext c)
        {
            try
            {
                // only the agent FlexLab started: the address carries its secret; a web page (it sends an Origin) is turned away
                if (!string.IsNullOrEmpty(c.Request.Headers["Origin"])) { c.Response.StatusCode = 403; c.Response.Close(); return; }
                AgentPlay.Carried.NoInherit(c);   // Windows: no program Unity starts from now on holds this connection open
                if (c.Request.Url.AbsolutePath == "/hook/" + token || c.Request.Url.AbsolutePath == "/hook/" + token + "/app" || c.Request.Url.AbsolutePath.StartsWith("/hook/" + token + "/ctx/")) { await Hook(c); return; }
                if (c.Request.HttpMethod == "GET" && c.Request.Url.AbsolutePath == "/mcp/" + token + "/boot") { await Answer(c, Boot); return; }   // the relay sees a restart by it
                if (c.Request.Url.AbsolutePath != "/mcp/" + token) { c.Response.StatusCode = 403; c.Response.Close(); return; }
                if (c.Request.HttpMethod != "POST") { c.Response.StatusCode = 405; c.Response.Close(); return; }   // no server-sent stream
                string body;
                using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();
                if (JToken.Parse(body) is not JObject req)
                {   // a JSON-RPC batch: MCP's HTTP transport doesn't use them
                    var no = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32600,\"message\":\"batches aren't supported: one request per POST\"}}");
                    c.Response.StatusCode = 400; c.Response.ContentType = "application/json"; await c.Response.OutputStream.WriteAsync(no, 0, no.Length); c.Response.Close(); return;
                }
                var id = req["id"];
                if (id == null) { c.Response.StatusCode = 202; c.Response.Close(); return; }   // a notification
                var method = (string)req["method"];
                request.Value = (c, id);
                if (method == "tools/call")
                {
                    if (External(c)) outsideSeen["mcp"] = DateTime.UtcNow;   // an outside agent at work (for the git rule)
                    if (closing) { c.Response.StatusCode = 503; c.Response.Close(); return; }   // a reload is starting: the relay sends it again
                    open[c] = new Open { id = id, name = (string)req["params"]?["name"] };
                }
                JToken result = method switch
                {
                    "initialize" => Initialize(req, External(c)),
                    "tools/list" => new JObject { ["tools"] = Compact(c) ? CompactTools() : ToolsFor(External(c)) },
                    "tools/call" => await CallCompactOr(c, (string)req["params"]?["name"], req["params"]?["arguments"] as JObject ?? new JObject()),
                    "ping" => new JObject(),
                    _ => null,
                };
                if (method == "tools/call" && !open.TryRemove(c, out _)) return;   // the reload answered it already (or its socket was carried over)
                var reply = new JObject { ["jsonrpc"] = "2.0", ["id"] = id };
                if (result != null) reply["result"] = result;
                else reply["error"] = new JObject { ["code"] = -32601, ["message"] = "no method " + method };
                var bytes = Encoding.UTF8.GetBytes(reply.ToString(Newtonsoft.Json.Formatting.None));
                c.Response.ContentType = "application/json";
                c.Response.ContentLength64 = bytes.Length;
                await c.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                c.Response.Close();
            }
            catch (Exception e) { if (!open.TryRemove(c, out _) && closing) return; try { c.Response.StatusCode = 500; c.Response.Close(); } catch { } if (!(e is System.IO.IOException || e is ObjectDisposedException || e is HttpListenerException)) FlexLog.LogWarning("[live] FlexLab AI tools: " + e.Message); }   // the caller went away before the answer (a relay's short status poll while Unity was busy): nothing to report
        }

        /// The command Claude Code runs before each file edit (a PreToolUse hook): it asks this editor whether another chat is
        /// changing that file right now. curl is on macOS and on Windows 10+.
        public static string HookCommand()
        {
            Start();
            AgentGate.WarmUp();
            // over a script reload the front answers by itself; without a front the server is gone for a few seconds: the hook retries
            // a refused connect for a while instead of letting the edit pass unchecked
            return port > 0 ? $"curl -s -m 5 --retry 4 --retry-delay 1 --retry-connrefused --retry-max-time 10 -X POST -H \"Content-Type: application/json\" --data-binary @- http://127.0.0.1:{port}/hook/{token}" : null;
        }

        // which chat is changing which file now: two chats never edit one file at the same time; a chat's files are let go when it finishes
        // a short lease, not the whole request: from a chat's write until a few seconds after it (each write renews it) — enough
        // that two chats never write one file at once, and a chat that only waits holds nothing (two waiting chats can't block each other)
        const double LeaseSeconds = 15;
        static readonly System.Collections.Generic.Dictionary<string, (string chat, DateTime until)> claims = new();   // full path → chat, lease end
        static bool Live((string chat, DateTime until) c) => c.until > DateTime.UtcNow;
        public static void Release(string chat)
        {
            lock (claims) foreach (var k in claims.Where(kv => kv.Value.chat == chat).Select(kv => kv.Key).ToList()) claims.Remove(k);
            lock (objects) foreach (var k in objects.Where(kv => kv.Value.chat == chat).Select(kv => kv.Key).ToList()) objects.Remove(k);
            SaveObjects(); LiveSession.AgentFilesChanged();
        }

        // scene objects a chat changed (scene path#GameObject fileID → chat, name): held until its request ends; kept over script reloads
        static readonly System.Collections.Generic.Dictionary<string, (string chat, string name)> objects = LoadObjects();
        const string ObjectsKey = "FlexLab.Live.AgentObjects";
        static System.Collections.Generic.Dictionary<string, (string chat, string name)> LoadObjects()
        {
            var d = new System.Collections.Generic.Dictionary<string, (string chat, string name)>();
            try { if (JObject.Parse(SessionState.GetString(ObjectsKey, "{}")) is JObject o) foreach (var p in o.Properties()) d[p.Name] = ((string)p.Value["c"], (string)p.Value["n"]); } catch { }
            return d;
        }
        static void SaveObjects()
        {
            var o = new JObject(); lock (objects) foreach (var kv in objects) o[kv.Key] = new JObject { ["c"] = kv.Value.chat, ["n"] = kv.Value.name };
            SessionState.SetString(ObjectsKey, o.ToString(Newtonsoft.Json.Formatting.None));
        }
        public static void ClaimObject(string key, string name, string chat) { if (chat == null) return; lock (objects) objects[key] = (chat, name); SaveObjects(); }
        /// The other working chat that holds a scene object, or null.
        public static string ObjectHolder(string key, string me)
        {
            lock (objects) return objects.TryGetValue(key, out var h) && h.chat != me && LiveAgent.Working(h.chat) ? h.chat : null;
        }
        /// Scene objects a chat is changing now (names, for the other chats' prompts).
        public static string[] ObjectsOf(string chat) { lock (objects) return objects.Values.Where(v => v.chat == chat).Select(v => v.name).Distinct().ToArray(); }
        /// Files this editor's FlexLab AI chats are changing, as project paths (Assets/…) — what the room is told.
        public static string[] ProjectFiles()
        {
            var root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            lock (claims) return claims.Where(kv => Live(kv.Value)).Select(kv => kv.Key.Replace('\\', '/')).Where(k => k.StartsWith(root)).Select(k => k.Substring(root.Length)).ToArray();
        }

        /// Files a chat is changing now (for the other chats' prompts).
        public static string[] FilesOf(string chat) { lock (claims) return claims.Where(kv => kv.Value.chat == chat && Live(kv.Value)).Select(kv => kv.Key).ToArray(); }

        static async Task Answer(HttpListenerContext c, string reply)
        {
            var bytes = Encoding.UTF8.GetBytes(reply ?? "");
            c.Response.ContentType = "application/json"; c.Response.ContentLength64 = bytes.Length;
            await c.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            c.Response.Close();
        }

        // errors that the agent's next file usually fixes (a type or member it hasn't written yet): not worth an interruption
        static readonly System.Text.RegularExpressions.Regex notYet = new(@"error CS(0246|0234|0103|1061|0117):");

        // the time line covers the whole call: what ran before the check (its turn, Play, saved scripts) and after it
        static DateTime checkT0;
        static void WholeTime(JObject res, DateTime callT0)
        {
            if (checkT0 < callT0 || !(res?["content"] is JArray c) || !(c.FirstOrDefault(x => (string)x["type"] == "text") is JObject first)) return;
            var text = (string)first["text"];
            var m = System.Text.RegularExpressions.Regex.Match(text, @"(?m)^(time: .*) = ([\d.]+) s$");
            if (!m.Success || !double.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var check)) return;
            double before = (checkT0 - callT0).TotalSeconds, after = Math.Max(0, (DateTime.UtcNow - checkT0).TotalSeconds - check), whole = (DateTime.UtcNow - callT0).TotalSeconds;
            if (before + after < 0.3) return;
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            first["text"] = text.Substring(0, m.Index) + m.Groups[1].Value + string.Format(ci, " · before the check {0:0.0} (turn, Play, saved scripts) · after {1:0.0} = {2:0.0} s", before, after, whole) + text.Substring(m.Index + m.Length);
        }

        // runs that answered "still running" (past LateAfter), by caller: the caller's next run gives the outcome
        static readonly ConcurrentDictionary<string, (Task<JObject> task, DateTime at)> late = new();
        internal static double LateTest;   // self-tests: a short answer time
        static double LateAfter => LateTest > 0 ? LateTest : 50;
        static string StillRunning(DateTime at) =>
            $"Still running after {(DateTime.UtcNow - at).TotalSeconds + LateAfter:0} s ({AgentTraffic.Describe()}) — the run goes on in Unity. Call run {{}} (no arguments) " +
            $"for its outcome: it waits up to {LateAfter:0} s more. Meanwhile read or edit files; any other run waits for this one.";

        // tool calls being answered now: no background compile starts during one (a run compiles what it needs itself)
        static int calls;
        static async Task<JToken> Counted(string name, JObject a)
        {
            var callT0 = DateTime.UtcNow;
            System.Threading.Interlocked.Increment(ref calls);
            try
            {
                // Unity's own modal dialog: read and answered from this thread (the main thread is the one waiting in it)
                if (name == "dialog") { var (dt, de) = await Task.Run(() => AgentDialog.Call(a)); return Text(dt, de); }
                if (name != AgentPermission.Tool && await Stuck() is string stuck) return Text(stuck, true);
                // an outside agent's turn: what its calls and its own file edits change is recorded for Rewind (AgentTurns)
                bool turn = External(request.Value.c) && name != "changes" && name != "video" && !(name == "input" && (string)a["action"] != "replay");
                bool reads = name is "help" or "api" or "inspect" or "context" or "pins" or "recorder" or "inbox" or "pausepoint" || await Main(() => ProjectTools.IsReadOnly(name), mark: false);
                if (reads && request.Value.c is HttpListenerContext rc0 && open.TryGetValue(rc0, out var oc)) oc.reads = true;   // safe to send again after a reload
                // bookkeeping, not the call's work: a reload now still sends the call again
                if (turn && reads) { await Main(() => { AgentTurns.Touch(); return true; }, mark: false); turn = false; }
                if (turn) await Main(() => AgentTurns.Begin(), mark: false);
                try
                {
                string note = null;
                if (name == "run")
                {
                    // a run that answered "still running": this call waits for it and gives its outcome
                    var lkey = PlayKey(request.Value.c);
                    if (late.TryGetValue(lkey, out var prev))
                    {
                        if (await Task.WhenAny(prev.task, Task.Delay(TimeSpan.FromSeconds(LateAfter))) != prev.task) return Text(StillRunning(prev.at), false);
                        late.TryRemove(lkey, out _);
                        bool bare = new[] { "code", "file", "patch", "play", "recheck", "tests", "stage", "names" }.All(k => a[k] == null || a[k].Type == JTokenType.Null || a[k].Type == JTokenType.String && string.IsNullOrWhiteSpace((string)a[k]));
                        return AgentCompile.WithNote(await prev.task, $"the run of {prev.at.ToLocalTime():HH:mm:ss} that answered \"still running\" finished — its outcome:" +
                            (bare ? "" : " (this call was not run: send it again)"));
                    }
                    var (patched, error, said) = await Main(() => Patch(a));   // SessionState: main thread only
                    if (error != null) return Text(error, true);
                    a = patched; note = said;
                }
                checkT0 = DateTime.MinValue;
                var work = Call(name, a);
                // past ~50 s a run answers before the client cuts the call (60 s in Claude Desktop, Cursor and HTTP MCP clients); the check
                // goes on, and the caller's next run gets its outcome. A call carried over a script reload is answered after the reload.
                if (name == "run" && request.Value.c is HttpListenerContext lc && await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(LateAfter))) != work && open.ContainsKey(lc))
                {
                    var at = DateTime.UtcNow; var said0 = note;
                    late[PlayKey(lc)] = (work.ContinueWith(t => (JObject)AgentCompile.WithNote(t.Result, said0)), at);
                    if (turn) { turn = false; _ = work.ContinueWith(_ => Main(() => { AgentTurns.End(); return true; })); }
                    return Text(StillRunning(at), false);
                }
                var res = await work;
                if (name == "run") WholeTime(res, callT0);
                return note != null ? AgentCompile.WithNote(res, note) : res;
                }
                finally { if (turn) await Main(() => { AgentTurns.End(); return true; }); }
            }
            finally { System.Threading.Interlocked.Decrement(ref calls); }
        }

        /// Unity's main thread stuck (a modal dialog, a long import): say so instead of hanging. A dialog FlexLab can read is told
        /// after 3 s, with its text and buttons; anything else after 20 s. Null when the main thread answers.
        static async Task<string> Stuck()
        {
            var alive = Main(() => true, mark: false);
            if (await Task.WhenAny(alive, Task.Delay(3000)) == alive) return null;
            for (int waited = 3; waited < 20; waited++)
            {
                if (await Task.Run(AgentDialog.Peek) is string dialog)
                    return dialog + "\n\nUnity waits in this dialog, so nothing else runs until it's answered. If you know the person's answer: " +
                        "dialog {press:\"<button>\"}, then call again. Otherwise ask them to answer it in the Unity window.";
                if (await Task.WhenAny(alive, Task.Delay(1000)) == alive) return null;
            }
            return "Unity's editor hasn't answered for 20 s" + (UnityPhase.Phase is string ph ? $" ({UnityPhase.Describe()})" : "") +
                " — a dialog may be open in Unity" + (AgentDialog.Supported ? " that FlexLab can't read" : "") +
                ", or a long import or compile is running. Ask the person to look at the Unity window (close the dialog), then call again.";
        }

        // run {patch:[{old,new}]}: text replacements on the last run's code (or the check kept as `name`), then that runs
        const string CodeKey = "FlexLab.AgentMcp.Code";
        static (JObject args, string error, string note) Patch(JObject a)
        {
            JObject kept; try { kept = JObject.Parse(SessionState.GetString(CodeKey, "{}")); } catch { kept = new JObject(); }
            var name = ((string)a["name"])?.Trim();
            string note = null;
            if (a["patch"] is JArray patches && patches.Count > 0)
            {
                var given = (string)a["code"]; var file = (string)a["file"]; string fileText = null;
                if (string.IsNullOrWhiteSpace(given) && !string.IsNullOrEmpty(file)) try { fileText = File.ReadAllText(Path.GetFullPath(file)); } catch { }
                var (code, from) = !string.IsNullOrWhiteSpace(given) ? (given, "the code given")
                    : fileText != null ? (fileText, Path.GetFileName(file))
                    : !string.IsNullOrEmpty(name) && (string)kept["name:" + name] is string k ? (k, $"the check kept as '{name}'")
                    : ((string)kept["last"], "the last run's code");
                if (string.IsNullOrEmpty(code)) return (null, "patch: there is no earlier run to patch" + (string.IsNullOrEmpty(name) ? "" : $" (no check kept as '{name}')") + " — send the code", null);
                int i = 0;
                foreach (var p in patches.OfType<JObject>())
                {
                    i++;
                    var old = (string)p["old"]; var neu = (string)p["new"] ?? "";
                    if (string.IsNullOrEmpty(old)) return (null, $"patch {i}: `old` is empty — nothing ran", null);
                    int at = code.IndexOf(old, StringComparison.Ordinal);
                    if (at < 0) return (null, $"patch {i}: `old` was not found in {from} — nothing ran. Its text is exactly:\n{code}", null);
                    if (code.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0) return (null, $"patch {i}: `old` is in {from} more than once — give more of the line around it; nothing ran", null);
                    code = code.Substring(0, at) + neu + code.Substring(at + old.Length);
                }
                if (fileText != null) try { File.WriteAllText(Path.GetFullPath(file), code); } catch { }   // the check file keeps the fix
                a = (JObject)a.DeepClone(); a.Remove("patch"); a.Remove("file"); a["code"] = code;
                note = $"patched {from} ({i} replacement{(i == 1 ? "" : "s")}) and ran it";
            }
            var run = (string)a["code"];
            if (string.IsNullOrWhiteSpace(run) && !string.IsNullOrEmpty((string)a["file"])) try { run = File.ReadAllText(Path.GetFullPath((string)a["file"])); } catch { }
            if (!string.IsNullOrWhiteSpace(run))
            {
                kept["last"] = run;
                if (!string.IsNullOrEmpty(name)) kept["name:" + name] = run;
                SessionState.SetString(CodeKey, kept.ToString(Newtonsoft.Json.Formatting.None));
            }
            return (a, null, note);
        }

        /// Outside Play, after a .cs write the gate found compiling: compile in the background while the model thinks, so the next
        /// run finds it done. Only 1.5 s after the last write (each write moves it on, a write that doesn't compile cancels it), only
        /// when the whole project still compiles in memory then, and never while a tool call (a run) is answered or Unity compiles.
        /// A run that comes during it joins it (AgentCompile.BeforeRun); scripts saved during it are newer than its start and are
        /// compiled by the next run, so a write can't be lost to it.
        static double compileAt;
        static int writes;
        internal static void CompileSoon() => onMain.Enqueue(() =>
        {
            writes++;
            bool first = compileAt == 0;
            compileAt = EditorApplication.timeSinceStartup + 1.5;
            if (first) EditorApplication.update += CompileTick;
        });

        static bool Quiet() => !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling && !EditorApplication.isUpdating
                               && System.Threading.Volatile.Read(ref calls) == 0 && !AgentGate.Holding && !TypingHold.Holding;

        static async void CompileTick()
        {
            if (compileAt == 0) { EditorApplication.update -= CompileTick; return; }
            if (EditorApplication.timeSinceStartup < compileAt) return;
            EditorApplication.update -= CompileTick; compileAt = 0;
            if (!Quiet()) return;
            int w = writes;
            try
            {
                var saved = await Main(() => AgentCompile.ScriptsSince(AgentCompile.LastCompile));
                if (saved.Count == 0) return;
                var errs = await AgentGate.Errors(saved, 20000);   // their assemblies as on disk now ("" = compiles)
                await Main(() =>
                {
                    if (errs != "" || w != writes || compileAt != 0 || !Quiet()) return false;
                    FlexLog.Log("[live] FlexLab AI: the saved scripts compile in memory — Unity compiles them now, while the agent goes on");
                    AssetDatabase.Refresh();
                    return true;
                });
            }
            catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI background compile: " + e.Message); }
        }

        static async Task<string> AfterWrite(JObject ev)
        {
            var fp = (string)ev["tool_input"]?["file_path"];
            if (fp != null && (fp.EndsWith(".shader") || fp.EndsWith(".hlsl") || fp.EndsWith(".cginc"))) return await Main(() => ShaderErrors(fp));
            // outside Play: the script gate compiles the project in memory (a shell command's .cs writes too, by file time)
            if ((string)ev["tool_name"] == "Bash" || fp != null && fp.EndsWith(".cs") && !await Main(() => EditorApplication.isPlaying)) return await AgentGate.After(ev);
            if (fp == null || !fp.EndsWith(".cs")) return "";
            var full = Path.GetFullPath(fp);
            var got = new TaskCompletionSource<string>();
            bool Is(string f) { try { return string.Equals(Path.GetFullPath(f), full, StringComparison.OrdinalIgnoreCase); } catch { return false; } }
            Action<string[], System.Collections.Generic.Dictionary<string, string>> on = (ok, bad) =>
            {
                foreach (var kv in bad) if (Is(kv.Key)) { got.TrySetResult(kv.Value); return; }
                if (ok.Any(Is)) got.TrySetResult(null);
            };
            if (!await Main(() => { if (!EditorApplication.isPlaying || !Hot.HotReload.Active) return false; Hot.HotReload.FilesChecked += on; return true; })) return "";
            var first = await Task.WhenAny(got.Task, Task.Delay(3000));
            await Main(() => { Hot.HotReload.FilesChecked -= on; return true; });
            if (first != got.Task || string.IsNullOrEmpty(got.Task.Result)) return "";
            var errs = Hot.HotReload.LastErrors(full).Where(l => !notYet.IsMatch(l)).Take(6).ToList();
            if (errs.Count == 0) return "";
            return new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PostToolUse",
                ["additionalContext"] = $"FlexLab: {Path.GetFileName(full)} doesn't compile in the running game (it keeps the old code):\n" + string.Join("\n", errs) } }.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// After the agent saves a shader or a shader include (in Play or not): import it and give back the shader compiler's errors;
        /// for an include, the errors of the project's shaders that include it.
        static string ShaderErrors(string fp)
        {
            string full; try { full = Path.GetFullPath(fp).Replace('\\', '/'); } catch { return ""; }
            var root = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/') + "/";
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return "";
            var rel = full.Substring(root.Length);
            AssetDatabase.ImportAsset(rel, ImportAssetOptions.ForceSynchronousImport);
            var shaders = new System.Collections.Generic.List<string>();
            if (rel.EndsWith(".shader")) shaders.Add(rel);
            else
            {
                var name = Path.GetFileName(rel);
                // the files on disk: a shader written a moment ago may not be imported yet
                foreach (var file in Directory.EnumerateFiles("Assets", "*.shader", SearchOption.AllDirectories))
                {
                    var p = file.Replace('\\', '/');
                    try { if (!File.ReadAllText(p).Contains(name)) continue; } catch { continue; }
                    AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceSynchronousImport);
                    shaders.Add(p);
                    if (shaders.Count >= 8) break;
                }
            }
            var errs = new System.Collections.Generic.List<string>();
            foreach (var p in shaders)
            {
                var s = AssetDatabase.LoadAssetAtPath<Shader>(p);
                if (s == null) continue;
                foreach (var m in ShaderUtil.GetShaderMessages(s).Where(m => m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error))
                    errs.Add($"{(string.IsNullOrEmpty(m.file) ? p : m.file)}({m.line}): {m.message}" + (rel.EndsWith(".shader") ? "" : $" [in {Path.GetFileName(p)}]"));
            }
            errs = errs.Distinct().Take(6).ToList();
            if (errs.Count == 0) return "";
            return new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PostToolUse",
                ["additionalContext"] = $"FlexLab: {Path.GetFileName(rel)} doesn't compile" + (rel.EndsWith(".shader") ? "" : " in the shaders that include it") + ":\n" + string.Join("\n", errs) } }.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// The files a tool call writes: an edit tool's file, or the project files a shell command writes (sed -i, a script, > …).
        internal static System.Collections.Generic.List<string> WrittenFiles(JObject ev)
        {
            var cwd = (string)ev["cwd"] ?? Directory.GetCurrentDirectory();
            var files = new System.Collections.Generic.List<string>();
            if ((string)ev["tool_input"]?["file_path"] is string fp) files.Add(fp);
            else if ((string)ev["tool_input"]?["notebook_path"] is string np) files.Add(np);
            else if (ShellWrites(ev) && (string)ev["tool_input"]?["command"] is string cmd)
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(cmd, @"(?:[\w./~-]*/)?(?:Assets|Packages|ProjectSettings)/[^\s'"";|&<>()]+\.\w+"))
                    try { files.Add(Path.IsPathRooted(m.Value) ? m.Value : Path.Combine(cwd, m.Value)); } catch { }   // command text: Windows throws on odd characters
            return files;
        }

        /// A shell command that may write files (sed -i, a script, > …).
        static bool ShellWrites(JObject ev) => (string)ev["tool_input"]?["command"] is string cmd &&
            System.Text.RegularExpressions.Regex.IsMatch(cmd, @"sed\s+-i|perl\s+-[a-z]*i|python|(?<![0-9&])>>?\s*(?!/dev/null|&)\S|\btee\b|<<|\bmv\b|\bcp\b|\brm\b");

        static async Task Hook(HttpListenerContext c)
        {
            string body;
            using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();
            var ev = JObject.Parse(body);
            if ((string)ev["hook_event_name"] == "UserPromptSubmit") { await PromptHook(c, ev); return; }
            // an outside Claude Code session's edit or shell command in this project (the Claude app, a terminal: FlexConnect's app guard)
            if (c.Request.Url.AbsolutePath.EndsWith("/app")) { await Answer(c, await WhileMainRuns(AppHook(ev), () => "") ?? ""); return; }
            // a file edit, a shell command, the end of a turn: the agent waits for this answer before it goes on, so it never waits on
            // Unity's main thread for long — once that thread hasn't run for MainDeadline (a reload, entering Play, a dialog, an import)
            // the answer goes without FlexLab's checks; what they do for Rewind still happens when Unity is back (HookQueue)
            var work = HookWork(c, ev);
            await Answer(c, await WhileMainRuns(work, () => HookSkipped(ev)) ?? "");
        }

        /// How long a hook waits for Unity's main thread to run again before it answers without it.
        const double MainDeadline = 1.5;

        /// The work's result, or `skipped()` once Unity's main thread hasn't run for MainDeadline s (the work goes on by itself then).
        static async Task<string> WhileMainRuns(Task<string> work, Func<string> skipped)
        {
            while (!work.IsCompleted)
            {
                await Task.WhenAny(work, Task.Delay(100));
                if (!work.IsCompleted && UnityPhase.MainAwaySeconds > MainDeadline)
                {
                    _ = work.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    return skipped();
                }
            }
            return await work;
        }

        /// A hook's answer while Unity's main thread doesn't run: the call goes ahead (as when Unity is closed), and after a write the
        /// agent is told FlexLab's checks of it were skipped and why.
        static string HookSkipped(JObject ev)
        {
            if ((string)ev["hook_event_name"] != "PostToolUse") return "";
            return new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PostToolUse",
                ["additionalContext"] = $"FlexLab: {UnityPhase.Describe()}, so this write's checks (compile errors, removed serialized fields) were skipped. " +
                    "Go on; `run` compiles and gives the errors once Unity is back." } }.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// f on Unity's main thread, or `fallback` once that thread is gone too long: up to PromptHoldAway s in a known phase (compiling,
        /// a reload, entering Play, an import: it ends by itself), MainDeadline s otherwise (a dialog, a hang). f still runs when it's back.
        /// Every Claude Code message in the project passes the prompt hook: a hung Unity must not hold them (it held them 21 min).
        static bool MainGone => UnityPhase.MainAwaySeconds > (UnityPhase.Phase != null ? PromptHoldAway : MainDeadline);
        static async Task<T> MainOr<T>(Func<T> f, T fallback)
        {
            if (MainGone) return fallback;
            var work = Main(f);
            while (!work.IsCompleted)
            {
                await Task.WhenAny(work, Task.Delay(100));
                if (!work.IsCompleted && MainGone)
                {
                    _ = work.ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    return fallback;
                }
            }
            return await work;
        }

        /// How long an outside message waits for FlexLab AI's turn while Unity's main thread doesn't run at all, before it goes anyway.
        const double PromptHoldAway = 60;

        /// When FlexLab AI's own process last asked for its context (its UserPromptSubmit hooks), per conversation.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> ownPromptAt = new();

        static async Task PromptHook(HttpListenerContext c, JObject ev)
        {
            var session = (string)ev["session_id"] ?? "";
            {
                string Context(string text) => new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "UserPromptSubmit", ["additionalContext"] = text } }.ToString(Newtonsoft.Json.Formatting.None);
                // FlexLab AI's own run: part i of its context for this message (/hook/<token>/ctx/<run>/<i>, LiveAgent.SendAsk);
                // the parts are asked for at once and taken in the order they come back, so part i answers a moment after part i-1
                var ctxPath = c.Request.Url.AbsolutePath.Substring(("/hook/" + token).Length).Split('/');
                if (ctxPath.Length == 4 && ctxPath[1] == "ctx" && int.TryParse(ctxPath[3], out int part))
                {
                    ownPromptAt[session] = DateTime.UtcNow;
                    // Claude Code's notice that another session finished a turn, after FlexLab AI's own turn is over (it asked the person, it's
                    // done): it changes nothing, but it would start a turn ("that was just a notice") that buries the question the person
                    // is to answer. Dropped then; while FlexLab AI works it goes in as usual (it may be waiting for that session).
                    if (part == 0 && ((string)ev["prompt"] ?? "").TrimStart().StartsWith("[Cross-session idle notice]") && !await MainOr(() => LiveAgent.BusyIn(session), true))
                    {
                        await Answer(c, new JObject { ["decision"] = "block", ["reason"] = "FlexLab: another session's idle notice after this chat's turn was over — not a request." }.ToString(Newtonsoft.Json.Formatting.None));
                        return;
                    }
                    // the parts must reach Claude Code in order, so each waits its turn — but only a part that exists: an empty one
                    // answers at once (before, every message waited over a second for part 7 of a one-part context)
                    var text = LiveAgent.ContextPart(ctxPath[2], part);
                    if (text != null) { await Task.Delay(150 * part); }
                    await Answer(c, text == null ? "{}" : Context(text));
                    return;
                }
                // the Claude app or a terminal (FlexConnect.WriteAppGuard): while FlexLab AI answers in this conversation the message waits here,
                // then it goes with what FlexLab AI said meanwhile; nothing is refused
                // Unity's main thread not running (hung, a dialog; a reload past a minute): the message goes — it can't tell whose it is
                string state = "go";
                try { state = await MainOr(() => LiveAgent.PromptState(session, (string)ev["prompt"]), "go"); } catch { }
                if (state == "own") { await Answer(c, "{}"); return; }
                // a message Claude Code puts into FlexLab AI's own running process (another session's message, a notice): it's that
                // process's own turn going on, not a window waiting its turn — holding it would wait for itself (it hung 8 min). Its run's
                // context hooks fire with this one, so a context hook for this conversation just now means it's FlexLab AI's process.
                if (state == "busy")
                    for (int i = 0; i < 15; i++)
                    {
                        if (ownPromptAt.TryGetValue(session, out var at) && (DateTime.UtcNow - at).TotalSeconds < 5)
                        {
                            _ = Main(() => { LiveAgent.DoneWaiting(session); return 0; }).ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                            await Answer(c, "{}"); return;
                        }
                        await Task.Delay(100);
                    }
                try
                {
                    bool waited = state == "busy";
                    var until = DateTime.UtcNow.AddMinutes(20); string stuck = null;
                    while (state == "busy" && DateTime.UtcNow < until)
                    {
                        await Task.Delay(1000);
                        // a reload or entering Play: wait it out; a main thread gone this long is a hang — the message goes then
                        if (UnityPhase.MainAwaySeconds > PromptHoldAway) { state = "go"; stuck = UnityPhase.Describe(); break; }
                        try { state = await MainOr(() => LiveAgent.BusyIn(session), true) ? "busy" : "go"; } catch { state = "go"; }
                    }
                    if (stuck != null)
                    {
                        await Answer(c, Context($"FlexLab: {stuck}, so this message didn't wait for FlexLab AI's turn there (it may still be answering in Unity). " +
                            "Unity may be hung: if it stays so, the person ends it and opens it again."));
                        return;
                    }
                    if (state == "busy")
                    {
                        await Answer(c, new JObject { ["decision"] = "block", ["reason"] = "FlexLab AI is still answering in Unity after 20 minutes. Send this again when it's done there, or stop it there." }.ToString(Newtonsoft.Json.Formatting.None));
                        return;
                    }
                    string more = null, around = null;
                    try { more = await MainOr(() => { if (waited) LiveAgent.Released(session); return LiveAgent.Meanwhile(session); }, null); } catch { }
                    // the project's types and objects the message names or describes, with file:line — fewer searches before the first edit
                    try { around = await MainOr(() => ProjectFacts.Around((string)ev["prompt"]), null); } catch { }
                    if (string.IsNullOrWhiteSpace(around) || around.StartsWith("(facts around")) around = null;
                    more = more == null ? around : around == null ? more : more + "\n\n" + around;
                    await Answer(c, more == null ? "{}" : Context(more));
                }
                finally { _ = Main(() => { LiveAgent.DoneWaiting(session); return 0; }).ContinueWith(t => { var _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted); }
                return;
            }
        }

        // ---- outside agents' edits and git commands (Claude Code in the Claude app or a terminal, through FlexConnect's app guard) ----
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> outsideSeen = new();   // "cc:<session>" or "mcp" → last seen

        static string Deny(string reason) => new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PreToolUse",
            ["permissionDecision"] = "deny", ["permissionDecisionReason"] = "FlexLab: " + reason } }.ToString(Newtonsoft.Json.Formatting.None);

        /// An outside Claude Code session's PreToolUse: a file a FlexLab AI chat (or another session) is changing right now is refused,
        /// its own files are leased so FlexLab AI's chats leave them alone, and broad git commands wait while others work.
        static async Task<string> AppHook(JObject ev)
        {
            var session = (string)ev["session_id"] ?? "";
            if ((string)ev["hook_event_name"] == "Stop")
            {   // an outside Claude Code session ended its turn: if it checked in Play through FlexLab, that Play is left
                if (await Main(() => LiveAgent.Owners(session, "").me) != null) return "";
                if (UsedFlexLabThisTurn((string)ev["transcript_path"])) await Main(() => { AgentPlay.OutsideDone(); return true; });
                return "";
            }
            if ((string)ev["hook_event_name"] != "PreToolUse") return "";
            // FlexLab AI's own processes read this project's settings too: their own hooks do all of this
            if (await Main(() => LiveAgent.Owners(session, "").me) != null) return "";
            var key = "cc:" + session; outsideSeen[key] = DateTime.UtcNow;
            if (await GitGuard(ev, key) is string no) return no;
            foreach (var file in WrittenFiles(ev).Distinct())
            {
                string full; try { full = Path.GetFullPath(file); } catch { continue; }
                string holder = null;
                lock (claims)
                {
                    if (claims.TryGetValue(full, out var h) && h.chat != key && Live(h)) holder = h.chat;
                    else claims[full] = (key, DateTime.UtcNow.AddSeconds(LeaseSeconds));
                }
                if (holder == null) continue;
                var who = holder.StartsWith("cc:") ? "Another Claude Code session" : $"FlexLab AI “{await Main(() => LiveAgent.TitleOf(holder))}” (in Unity)";
                return Deny($"{who} is changing {Path.GetFileName(full)} right now. Don't edit it this moment: do the other parts of your task, " +
                    "then read the file again (in a few seconds) and make your change on top of theirs.");
            }
            return "";
        }

        /// Whether the turn that just ended called FlexLab's MCP tools: the transcript's tail after its last prompt.
        static bool UsedFlexLabThisTurn(string transcript)
        {
            try
            {
                if (string.IsNullOrEmpty(transcript) || !File.Exists(transcript)) return false;
                using var f = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long take = Math.Min(f.Length, 4 << 20); f.Seek(-take, SeekOrigin.End);
                var buf = new byte[take]; int n = 0; while (n < take) { int r = f.Read(buf, n, (int)take - n); if (r <= 0) break; n += r; }
                var lines = Encoding.UTF8.GetString(buf, 0, n).Split('\n');
                // from the end back to the person's last message (a user line whose content is text, not a tool result)
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    var l = lines[i];
                    if (l.Contains("\"name\":\"mcp__flexlab__") || l.Contains("unity command flexlab")) return true;
                    if (l.Contains("\"type\":\"user\"") && !l.Contains("\"tool_result\"") && l.Contains("\"content\":\"")) return false;
                }
                return false;
            }
            catch { return false; }
        }

        // git commands that take or undo everyone's files, not just the caller's
        const string BroadGit = @"\bgit\s+(add\s+(-A\b|--all\b|\.(\s|$|;|&))|commit\s+(-[a-zA-Z]*a[a-zA-Z]*\b|--all\b)|stash(\s|$|;|&)|reset\s+--hard|checkout\s+(--\s+)?\.(\s|$|;|&)|restore\s+(\S+\s+)*\.(\s|$|;|&)|clean\s+-)";

        /// A broad git command while other agents work in this project: refused, with what to do instead. `me`: the caller (a chat id,
        /// "cc:<session>"), null when not known.
        static async Task<string> GitGuard(JObject ev, string me)
        {
            if ((string)ev["tool_input"]?["command"] is not string cmd || !System.Text.RegularExpressions.Regex.IsMatch(cmd, BroadGit)) return null;
            var others = await Main(() => OtherAgents(me));
            if (others == null) return null;
            return Deny($"{others} work in this project now, and this git command would take or undo their files too. " +
                "Commit only your own files: `git add <your files>` then `git commit -m …` (or `unity command flexlab commit --files <your files>`); " +
                "never stash, reset --hard, checkout . or clean while others work.");
        }

        /// The other agents at work in this project now, by name, or null (main thread).
        static string OtherAgents(string me)
        {
            var names = LiveAgent.WorkingChats().Where(ch => ch != me).Select(ch => $"FlexLab AI “{LiveAgent.TitleOf(ch)}”").ToList();
            bool outsider = me != null && me.StartsWith("cc:");
            if (outsideSeen.Any(kv => kv.Key != me && !(outsider && kv.Key == "mcp") && (DateTime.UtcNow - kv.Value).TotalSeconds < 120))
                names.Add("an outside agent (Claude Code in the Claude app or a terminal)");
            return names.Count > 0 ? string.Join(", ", names) : null;
        }

        static async Task<string> HookWork(HttpListenerContext c, JObject ev)
        {
            var session = (string)ev["session_id"] ?? "";
            if ((string)ev["hook_event_name"] == "Stop")
            {   // the agent is about to finish: its task list above the chat must not be left behind (once — then it may stop)
                string left = null, broken = null, added = null;
                if ((bool?)ev["stop_hook_active"] != true)
                {
                    // an answer that ends with a QUESTION waits for the person: the tasks stay pending, nothing to push
                    bool asked = LiveAgentWindow.AsksQuestion((string)ev["last_assistant_message"] ?? LastAnswer((string)ev["transcript_path"]) ?? "");
                    try { if (!asked) left = await Main(() => LiveAgent.UnfinishedTasks(session)); } catch { }
                    try { if (!asked) added = await Main(() => LiveAgent.MidRunUnlisted(session)); } catch { }
                    try { broken = await Main(() => DoneGate.Audit(session)); } catch (Exception e) { onMain.Enqueue(() => FlexLog.LogWarning("[flexlab] done check: " + e.Message)); }
                }
                var reason = broken ?? "";
                if (left != null) reason += (reason.Length > 0 ? "\n\n" : "") + "Your task list above the chat still shows these as not done: " + left + ". First call mcp__flexlab__tasks with the whole list as it " +
                    "really is now (completed for what you did; don't redo work). Then do what is still left now, one at a time as before — the person asked for it. If your answer ended with a QUESTION for " +
                    "the person, only update the list and stop — write nothing, the question stands. Otherwise leave a task only if a chat you opened works on it: say so in one line." +
                    (broken == null ? " Write nothing else about this list or this note." : "");
                if (added != null) reason += (reason.Length > 0 ? "\n\n" : "") + "While you worked the person added: " + added + " — and your task list wasn't sent since. " +
                    "If it is new work, put it into mcp__flexlab__tasks and do it now; if it was a correction or an answer you already followed, write nothing about this and stop.";
                if (reason.Length == 0) onMain.Enqueue(() => LiveAgent.StopPassed(session));   // FlexLab AI's request ends now, not at its answer
                return (reason.Length == 0 ? new JObject() : new JObject { ["decision"] = "block", ["reason"] = reason }).ToString(Newtonsoft.Json.Formatting.None);
            }
            var files = WrittenFiles(ev);
            if ((string)ev["hook_event_name"] == "PostToolUse")
            {   // the files after the tool: what the request changed (RequestChanges, for Rewind)
                try
                {
                    // a shell command's files are compared on the main thread: queued on disk first, so a reload or a dialog now can't drop it
                    if ((string)ev["tool_name"] == "Bash") { HookQueue.Add(ev); onMain.Enqueue(HookQueue.Drain); }
                    else RequestChanges.AfterTool(session, files);
                }
                catch (Exception e) { onMain.Enqueue(() => FlexLog.LogWarning("[flexlab] request changes: " + e.Message)); }
                var after = await AfterWrite(ev);
                var guard = files.Count > 0 ? await Main(() => FieldGuard.After(files.Select(f => { try { return Path.GetFullPath(f); } catch { return f; } }))) : null;
                var tn = await Main(() => LiveAgent.TasksNudge(session));
                var nudge = guard != null && tn != null ? guard + "\n\n" + tn : guard ?? tn;
                if (nudge != null)
                {   // the task list left behind: said beside whatever the write check found
                    var o = after.Length > 0 ? JObject.Parse(after) : new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PostToolUse" } };
                    var h = (JObject)o["hookSpecificOutput"]; h["additionalContext"] = ((string)h["additionalContext"] is string ac && ac.Length > 0 ? ac + "\n\n" : "") + nudge;
                    after = o.ToString(Newtonsoft.Json.Formatting.None);
                }
                return after;
            }
            string reply = "";   // nothing: the call goes ahead
            // a commit takes only this chat's files: without --files, the agent is given them (one commit per task — the person checks each)
            if ((string)ev["tool_input"]?["command"] is string cc && System.Text.RegularExpressions.Regex.IsMatch(cc, @"flexlab\s+commit\b") && !cc.Contains("--files"))
            {
                var mine = await Main(() => { var (me0, _, _) = LiveAgent.Owners(session, ""); return me0 == null ? null : RequestChanges.FilesOfChat(me0); });
                if (mine != null)
                {
                    return new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "deny",
                        ["permissionDecisionReason"] = "FlexLab: commit only this chat's own files, one commit per task: add --files '<paths, comma-separated>'. " +
                            (mine.Count > 0 ? "Files this chat changed: " + string.Join(",", mine) + ". " : "This chat changed no files. ") +
                            "Other chats' work stays out. Only if the person asked to commit everything in the project, use --files all." } }
                        .ToString(Newtonsoft.Json.Formatting.None);
                }
            }
            // a git command that would take or undo other agents' files too, while they work in this project
            if (await GitGuard(ev, await Main(() => LiveAgent.Owners(session, "").me)) is string gitNo) return gitNo;
            // searching scene, prefab or material files as text for an asset's GUID: inspect says who uses an asset, without reading them
            // (only a search command's own words count: a script or heredoc that mentions both elsewhere is fine)
            if ((string)ev["tool_input"]?["command"] is string gc && !gc.Contains("<<") && System.Text.RegularExpressions.Regex.Split(gc, @"[;&|\n]+")
                    .Any(seg => System.Text.RegularExpressions.Regex.IsMatch(seg, @"^\s*\(?\s*(e?grep|rg|ag|ack|git\s+grep)\s") && System.Text.RegularExpressions.Regex.IsMatch(seg, @"\.(unity|prefab|mat)\b")))
            {
                return new JObject { ["hookSpecificOutput"] = new JObject { ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "deny",
                    ["permissionDecisionReason"] = "FlexLab: don't search .unity/.prefab/.mat files as text (Unity has them open, and GUID greps are slow and miss things). " +
                        "mcp__flexlab__inspect {target:\"Assets/…/X.mat\"} (any asset) lists the project files that use it; for an object in the scene, inspect its hierarchy path." } }
                    .ToString(Newtonsoft.Json.Formatting.None);
            }
            foreach (var file in files.Distinct())
            {
                if (reply.Length > 0) break;
                string full; try { full = Path.GetFullPath(file); } catch { continue; }   // not a path Windows can take: nothing to hold
                var (me, other, task) = await Main(() => LiveAgent.Owners(session, full));
                lock (claims)
                {
                    if (other != null && (other.StartsWith("team:") || claims.TryGetValue(full, out var holder) && holder.chat == other && Live(holder)))
                        reply = new JObject
                        {
                            ["hookSpecificOutput"] = new JObject
                            {
                                ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "deny",
                                ["permissionDecisionReason"] = (other.StartsWith("team:") ? $"{task}'s FlexLab AI (a teammate in this FlexLab room) is changing {Path.GetFileName(full)} right now. "
                                    : $"Another FlexLab AI chat is changing {Path.GetFileName(full)} right now (its task: “{task}”). ") +
                                    "Don't edit it now and don't wait or poll: do the other parts of your task, and for this file write down now, briefly, " +
                                    "the exact change you will make (the code and where it goes) — then end your turn saying what is left. FlexLab continues " +
                                    "you automatically as soon as that chat's write is done (seconds): re-read the file then and apply your prepared change on top of theirs.",
                            },
                        }.ToString(Newtonsoft.Json.Formatting.None);
                    else if (me != null && claims.TryGetValue(full, out var oh) && oh.chat.StartsWith("cc:") && Live(oh))
                        reply = Deny($"An outside agent (Claude Code in the Claude app or a terminal) is changing {Path.GetFileName(full)} right now. " +
                            "Don't edit it this moment: do the other parts of your task, then read the file again (in a few seconds) and make your change on top of theirs.");
                    else if (me != null)
                    {
                        bool fresh = !claims.TryGetValue(full, out var was) || !Live(was);
                        claims[full] = (me, DateTime.UtcNow.AddSeconds(LeaseSeconds));
                        if (fresh) onMain.Enqueue(LiveSession.AgentFilesChanged);
                    }
                }
                var note = $"[live] FlexLab AI edit {Path.GetFileName(full)}: chat {me ?? "?"} " + (reply.Length > 0 ? "refused (another chat holds it)" : "allowed");
                if (reply.Length > 0 && me != null && other != null) { var waiter = me; var holderChat = other; var f = full; onMain.Enqueue(() => LiveAgent.WaitFor(waiter, holderChat, f)); }
                onMain.Enqueue(() => FlexLog.Log(note));
            }
            // a shell command's start: the .cs files it writes are checked after it (AgentGate)
            if (reply.Length == 0) AgentGate.Before(ev);
            if (reply.Length == 0) foreach (var f in files) { try { FieldGuard.Before(Path.GetFullPath(f)); } catch { } }   // serialized fields before the edit
            // the files as they are before the tool writes them: what the request changed (RequestChanges, for Rewind)
            // (a shell command: a project snapshot before and after it — the paths in its text are often relative or partial)
            bool shell = (string)ev["tool_name"] == "Bash";
            if (reply.Length == 0 && (shell ? ShellWrites(ev) : files.Count > 0))
                try
                {
                    var (rc, rq, rt) = await Main(() => LiveAgent.RequestOf(session, null));
                    if (shell) await Main(() => { RequestChanges.BeforeShell(session, rc, rq, rt); return true; });
                    else RequestChanges.BeforeTool(session, rc, rq, rt, files);
                }
                catch (Exception e) { onMain.Enqueue(() => FlexLog.LogWarning("[flexlab] request changes: " + e.Message)); }
            return reply;
        }

        static JObject Initialize(JObject req, bool external)
        {
            var o = new JObject
            {
                ["protocolVersion"] = (string)req["params"]?["protocolVersion"] ?? "2025-03-26",
                ["capabilities"] = new JObject { ["tools"] = new JObject() },
                ["serverInfo"] = new JObject { ["name"] = "flexlab", ["version"] = "1" },
            };
            // an agent outside FlexLab AI gets the core rules here, whatever its client (FlexLab AI's chats get them in each request)
            if (external) o["instructions"] = AgentHelp.Instructions();
            return o;
        }

        /// A caller outside FlexLab AI: the person's own Claude Code, Claude Desktop, Cursor… — its address has no `?chat=` (FlexLab AI's
        /// chats get one each, AgentPermission.Entry).
        // ── compact mode (`?compact=1` in the address): two tools instead of the whole list, for agents with a small context ──
        // (Cursor, Codex: each tool's description fills their context on every turn). `tools` lists the names, `call` runs one.
        static bool Compact(HttpListenerContext c) => c?.Request.QueryString["compact"] == "1";

        static JArray CompactTools() => new JArray
        {
            new JObject
            {
                ["name"] = "tools",
                ["description"] = "FlexLab's tools for the open Unity project, in short: their names and what each does. `tools {name:\"run\"}` gives one tool's " +
                    "whole description and its arguments. Start with `tools {name:\"help\"}`. Call a tool with `call`.",
                ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = new JObject { ["name"] = new JObject { ["type"] = "string", ["description"] = "one tool, in full" } } },
                ["annotations"] = new JObject { ["readOnlyHint"] = true },
            },
            new JObject
            {
                ["name"] = "call",
                ["description"] = "Call one of FlexLab's tools (the list: `tools`): {name:\"run\", arguments:{code:\"...\"}}.",
                ["inputSchema"] = new JObject
                {
                    ["type"] = "object", ["required"] = new JArray("name"),
                    ["properties"] = new JObject { ["name"] = new JObject { ["type"] = "string" }, ["arguments"] = new JObject { ["type"] = "object" } },
                },
            },
        };

        static async Task<JToken> CallCompactOr(HttpListenerContext c, string name, JObject a)
        {
            if (!Compact(c) || (name != "tools" && name != "call")) return Hidden(External(c), name) ? NoTool(name) : await CountedSafe(name, a);
            if (name == "call") { var inner = (string)a["name"]; return Hidden(External(c), inner) ? NoTool(inner) : await CountedSafe(inner, a["arguments"] as JObject ?? new JObject()); }
            var all = ToolsFor(External(c));
            if ((string)a["name"] is string one && one.Length > 0)
                return all.FirstOrDefault(t => (string)t["name"] == one) is JToken t
                    ? Text($"{one}: {t["description"]}\narguments: {t["inputSchema"].ToString(Newtonsoft.Json.Formatting.None)}", false)
                    : Text($"no tool {one} — `tools` lists them", true);
            return Text(string.Join("\n", all.Select(t => $"{t["name"]} — {Short((string)t["description"])}"))
                + "\n\nOne in full: tools {name}. Run one: call {name, arguments}.", false);
        }

        /// A description's first sentence (a ". " or ": " outside brackets), at most ~160 characters.
        static string Short(string d)
        {
            d = System.Text.RegularExpressions.Regex.Replace(d, @"^\(this project's own tool, [^)]*\) ", "(project's own) ");
            d = System.Text.RegularExpressions.Regex.Replace(d, @"\s*More: help \{.*$", "");
            int depth = 0;
            for (int i = 0; i < d.Length - 1 && i < 160; i++)
            {
                if (d[i] == '(' || d[i] == '[') depth++; else if (d[i] == ')' || d[i] == ']') depth--;
                else if (depth == 0 && i > 15 && (d[i] == '.' || d[i] == ':') && d[i + 1] == ' ') return d.Substring(0, i);
            }
            return d.Length > 160 ? d.Substring(0, 160) + "…" : d.TrimEnd('.');
        }

        /// Tools a caller doesn't have (ToolsFor leaves them out of its list): FlexLab AI's own for an outside agent, the outside turn's `changes` for a chat.
        static bool Hidden(bool external, string name) => external ? name is "tasks" or "chats" or "message" || name == AgentPermission.Tool : name == "changes";
        static JObject NoTool(string name) => Text($"no tool {name} here", true);

        static bool External(HttpListenerContext c) => c?.Request.QueryString.AllKeys.Contains("chat") != true;

        /// FlexLab AI's chats: their own tools (task list, sub-chats, the permission card). An outside agent: without those, with what the
        /// chats get in each request by themselves (context, pins) and what the window hands them (recorder, inbox).
        static JArray ToolsFor(bool external)
        {
            var all = Tools(external);
            all.Add(Tool("dialog", AgentDialog.Description, AgentDialog.Props));
            all.Add(Tool("video", "An mp4 video of the Game view (with UI) — when the person wants to see or share how something moves, or a bug that a few " +
                "screenshots don't show. `start` (seconds: up to 300, default 300), do the check (`run`, `input` replay) or let the person play, `stop` → the file " +
                "in Library/FlexLabLive/video (give the person its path). Needs ffmpeg on the machine; it says so if there's none. Not for your own checks: " +
                "screenshots and `recorder` frames are cheaper to look at.",
                new JObject
                {
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray("start", "stop", "status") },
                    ["seconds"] = new JObject { ["type"] = "number", ["description"] = "start: stop by itself after this many seconds (max 300)" },
                }));
            all.Add(Tool("input", "The person's recorded play — keys held, mouse movement and buttons, frame by frame (they record it in Play: FlexLab AI window → + → " +
                "Record my input). `list` (default): the recordings with length, scene and keys used. `replay` plays one back in the game (enters Play if needed) at " +
                "`speed` 0.25–4 and answers like `run` with the state after it and its screenshots — to reproduce what they did (\"I jumped here and fell through\") " +
                "or to re-check a fix with their exact input. In a `run` check: yield return Hot.Replay(\"name\", 2); then check what you need.",
                new JObject
                {
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray("list", "replay"), ["description"] = "list (default) or replay" },
                    ["name"] = new JObject { ["type"] = "string", ["description"] = "the recording (replay)" },
                    ["speed"] = new JObject { ["type"] = "number", ["description"] = "0.25–4, default 1" },
                    ["then"] = new JObject { ["type"] = "string", ["description"] = "C# lines run right after the replay ends, in the same check (e.g. return Hot.Find(\"Player\").transform.position;)" },
                }));
            // unused tools stay out of the list (their descriptions cost every request) but still answer if called: `input` until the
            // person has recorded their play, `recorder` while Replay is off
            if (!HasInputRecordings()) all.Remove(all.Last());
            try { foreach (var t in ProjectTools.List()) all.Add(t); }   // the project's own [FlexLabTool] methods, for every agent
            catch (Exception e) { FlexLog.LogWarning("[flexlab] project tools: " + e.Message); }
            if (!external) return all;
            foreach (var t in all.Where(t => (string)t["name"] is "tasks" or "chats" or "message" || (string)t["name"] == AgentPermission.Tool).ToList()) t.Remove();
            foreach (var t in ExternalTools()) if ((string)t["name"] != "recorder" || FlightRecorder.Enabled) all.Add(t);
            return all;
        }

        static bool HasInputRecordings()
        {
            // HotRecord.Dir: HotRecord lives in FlexLab.Live.Input, which this assembly does not reference
            var dir = Path.Combine("Library", "FlexLabLive", "input");
            try { return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.json").Any(); } catch { return true; }
        }

        static JObject[] ExternalTools() => new[]
        {
            Tool("changes", "What your last turn changed in the project, file by file (your `run` calls, the project's tools, and the files you edited yourself " +
                "between calls — a turn ends after 90 s without calls): to check what you touched, or to tell the person. `rewind: true` puts them all back " +
                "(files merged when the person edited them since) — only when the person asks you to undo your work, and after showing them the list: files " +
                "the person edited during your turn are in it too (FlexLab can't tell their edits from yours there). The person can do it too: FlexLab AI " +
                "window menu → Rewind outside agent's last turn.",
                new JObject { ["rewind"] = new JObject { ["type"] = "boolean", ["description"] = "put the files back (only when the person asked)" } }),
            Tool("context", "What happened in Unity since your last `context` call: new Console errors from the project's scripts, the person entering or " +
                "leaving Play, objects they added, moved, deleted or edited in the scene (not by your runs), with paths and positions — and what is selected " +
                "now (\"this\", \"these\" in their words) with its components and values, or the prefab open in Prefab Mode; whether Unity is in Play, the " +
                "scene, waiting Scene marks, parcels and a caught Replay clip. Call it at the start of each request the person makes about the game.",
                new JObject()),
            Tool("pins", "The person's marks in the Scene view (\"put it HERE\", \"a path like THIS\", \"fill THIS area\"): number, kind (pin, path, " +
                "area), name, world points (a path or area: up to 12, and its length) and the object under it. `action:\"add\"`: your own numbered mark (A1, " +
                "A2…) with a caption, the Scene view turned to it. `action:\"clear\"`: all, or one with `n`.",
                new JObject
                {
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray("list", "add", "clear"), ["description"] = "list (default), add (your mark) or clear" },
                    ["n"] = new JObject { ["type"] = new JArray("integer", "string"), ["description"] = "with clear: the person's mark number (\"pin 2\" → 2) or yours (\"A2\"); all the person's when left out" },
                    ["mine"] = new JObject { ["type"] = "boolean", ["description"] = "with clear: all your marks (the person's stay)" },
                    ["at"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" }, ["description"] = "with add: [x,y,z] world point" },
                    ["points"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" } }, ["description"] = "with add: [[x,y,z],…] — a line (a route, an edge)" },
                    ["object"] = new JObject { ["type"] = "string", ["description"] = "with add: a hierarchy path — the mark goes on top of it" },
                    ["label"] = new JObject { ["type"] = "string", ["description"] = "with add: the caption the person reads beside it, short" },
                    ["look"] = new JObject { ["type"] = "boolean", ["description"] = "with add: turn the Scene view to it (default true)" },
                }),
            Tool("recorder", "The flight recorder (off by default: on only when the person turned on Replay in the FlexLab window; in a Play an agent entered it starts at the first recorder call: the last 20 s of the Game view, 10 frames a second, with the state of the moving things). " +
                "Without arguments: the last caught clip — its frames as sheets (images, in order: left to right, top to bottom), how the fastest things on screen " +
                "(or the ones under the person's paint) moved, the console, and the person's Replay marks if they made any (time ranges, \"what\'s wrong\", red paint, " +
                "a crop of the paint). `action:\"clip\"`: catch the last 20 s right now (like the Clip button: the game pauses, Replay opens), then the same answer.",
                new JObject { ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray("clip"), ["description"] = "clip: catch the last 20 s now" } }),
            Tool("inbox", "Parcels the person sent you from Unity (FlexLab → FlexLab MCP, or the FlexLab AI window's ↗): what to do in their words, and what they " +
                "attached — scene objects with their components and values, components with their fields, assets with their real setup, Scene marks, files, " +
                "pictures and screenshots (as images), Replay clips. Gives the new ones and marks them taken; `again:true` — the last one again. When the person " +
                "says \"pick up my FlexLab parcel\", call it.",
                new JObject { ["again"] = new JObject { ["type"] = "boolean", ["description"] = "the last parcel again, even if taken" } }),
        };

        static JArray Tools(bool external)
        {
            var tools = new JArray
        {
            new JObject
            {
                ["name"] = "run",
                ["_meta"] = new JObject { ["anthropic/alwaysLoad"] = true },
                // what it is for and what it returns; how to use it well is in the rules (AGENT.md) and `help`
                ["description"] = "Run C# lines in the open Unity game (in Play) or editor: code just saved is applied first (outside Play it waits for " +
                    "Unity to compile and says how it went). `yield return` waits (game seconds, Hot.Until, Hot.Step); Hot.* helpers. Returns the result " +
                    "text and the check's screenshots as images. Without code: `recheck:true`, `play:\"on\"|\"off\"|\"restart\"|\"restart-editor\"`, or nothing — the last " +
                    "code edit's outcome and whether the game is in Play. A check with Hot.Expect in Play starts from the savepoint (fresh:false goes on " +
                    "from the last run)." + (external ? " Aim for 1–2 runs per task: read everything needed in one run, setup in Hot.Require rows (SETUP = " +
                    "fix the test), then Hot.Expect rows." : ""),
                ["inputSchema"] = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["code"] = new JObject { ["type"] = "string", ["description"] = "C# lines, like a method body" },
                        ["file"] = new JObject { ["type"] = "string", ["description"] = "or a path to a file with these lines" },
                        ["fresh"] = new JObject { ["type"] = "boolean", ["description"] = "start from the savepoint (default for a check with Hot.Expect in Play)" },
                        ["name"] = new JObject { ["type"] = "string", ["description"] = "keep this check under a name for `recheck`; saved to FlexLabChecks once it fully passes in Play" },
                        ["done"] = new JObject { ["description"] = "FlexLab AI: the task (its text in `tasks`) this check proves, or a list of them — marked completed when all its rows pass, the next one goes in progress; no `tasks` call needed" },
                        ["stage"] = new JObject { ["type"] = "string", ["description"] = "save `code` as a named starting state for checks (`yield return Hot.Stage(\"name\");`); its first // line describes it" },
                        ["patch"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "object", ["properties"] = new JObject { ["old"] = new JObject { ["type"] = "string" }, ["new"] = new JObject { ["type"] = "string" } } },
                            ["description"] = "instead of code: [{old, new}] exact replacements in the last run's code (or the check kept as `name`), then it runs; `old` must be found once" },
                        ["play"] = new JObject { ["type"] = new JArray("boolean", "string"), ["description"] = "true (with code, outside Play): enter Play and run the check there; the game stays on, paused between checks, and saved .cs edits apply in it. " +
                            "\"on\"|\"off\"|\"restart\" without code: enter, leave or restart Play (restart: a fresh game, its state not kept); \"restart\" with code " +
                            "restarts, then runs the check. FlexLab leaves this Play when your request ends" + (external ? "; from an app without a turn end (Claude Desktop, Cursor) leave it with play:\"off\"" : "") +
                            ". \"restart-editor\": Unity is frozen (calls get no answer, its main thread stuck): FlexLab force-quits this project's Unity and opens it again — only when it really is frozen; unsaved scene edits are lost" },
                        ["recheck"] = new JObject { ["type"] = "boolean", ["description"] = "rerun the checks kept by name (all, or `names`) against the current code, each as it was run; one table of their Hot.Expect rows, marking rows that changed since the previous run" },
                        ["names"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "with recheck: check names (kept in this Play or saved); all kept when left out" },
                        ["saved"] = new JObject { ["type"] = "boolean", ["description"] = "with recheck: every check saved in FlexLabChecks" },
                        ["confirm"] = new JObject { ["type"] = "boolean", ["description"] = "required for code that deletes or overwrites project data (assets, files, a new scene) — only when the person asked for it" },
                        ["tests"] = new JObject { ["type"] = "string", ["enum"] = new JArray("editmode", "playmode"), ["description"] = "instead of code: run the project's Unity tests; `filter`: a namespace, class or test" },
                        ["filter"] = new JObject { ["type"] = "string", ["description"] = "with tests: only tests whose full name starts with this" },
                        ["everywhere"] = new JObject { ["type"] = "boolean", ["description"] = "with code, in a FlexLab room: run the same lines for everyone (host and guests) and get each one's result by name — \"did the door open for the guest too?\"" },
                    },
                },
            },
            new JObject   // Claude Code's --permission-prompt-tool when full access is off: a card in the chat (AgentPermission)
            {
                ["name"] = AgentPermission.Tool,
                ["description"] = "Used by Claude Code itself to ask the person for permission; don't call it.",
                ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = new JObject { ["tool_name"] = new JObject { ["type"] = "string" }, ["input"] = new JObject { ["type"] = "object" }, ["tool_use_id"] = new JObject { ["type"] = "string" } } },
            },
            Tool("tasks", "The task list the person sees above the chat, with checkmarks: what they asked, in their words (when to make one: your rules). " +
                "ONE in_progress at a time (a task given to a sub-chat stays in_progress); completed shows \"Finished: …\" in the chat. Send the whole list every time.",
                new JObject
                {
                    ["tasks"] = new JObject { ["type"] = "array", ["description"] = "every task, in order", ["items"] = new JObject
                    {
                        ["type"] = "object", ["required"] = new JArray("text", "status"),
                        ["properties"] = new JObject
                        {
                            ["text"] = new JObject { ["type"] = "string", ["description"] = "the task in the person's words, short (\"Raider no longer falls through the floor\")" },
                            ["status"] = new JObject { ["type"] = "string", ["enum"] = new JArray("pending", "in_progress", "completed") },
                        },
                    } },
                }),
            Tool("chats", "Open sub-chats: new FlexLab AI chats under this one that work at the same time as you, one independent task (or one ordered " +
                "group of tasks) each. Only for tasks that share no files, scene objects or system with each other or with what you do yourself — those stay " +
                "with one agent, in order. Not for small tasks (do them yourself) or parts of one task (helpers). At most 3 at work. `plan` is the whole split " +
                "in a few lines (who does what, in what order, what you keep for last) — every sub-chat gets it. `task` is written to the sub-agent and shown in its chat as a note from you: what to do, " +
                "what you already found (files, objects, the cause), what it must not touch — in the person's language, never describing the person (their own message is passed along by itself). Each reports to you when it ends; write to one with message.",
                new JObject
                {
                    ["plan"] = new JObject { ["type"] = "string", ["description"] = "the whole split in a few lines" },
                    ["chats"] = new JObject { ["type"] = "array", ["description"] = "1–3 sub-chats", ["items"] = new JObject
                    {
                        ["type"] = "object", ["required"] = new JArray("title", "task"),
                        ["properties"] = new JObject
                        {
                            ["title"] = new JObject { ["type"] = "string", ["description"] = "short, in the person's words (the chat list shows it)" },
                            ["task"] = new JObject { ["type"] = "string", ["description"] = "the task, what you found, what not to touch" },
                        },
                    } },
                }),
            Tool("message", "Write to another chat of this split: `to` is \"main\" or a sub-chat's title. Only when the other must know or act (you changed " +
                "something it relies on, it blocks you, a question for the main; the main giving a sub-chat more work). It reaches a working chat at once and " +
                "starts an idle one. A sub-chat's end-of-work report goes to the main by itself — don't send it; a report needs no reply.",
                new JObject
                {
                    ["to"] = new JObject { ["type"] = "string", ["description"] = "\"main\" or a sub-chat's title" },
                    ["text"] = new JObject { ["type"] = "string" },
                }),
            Tool("api", "The project's own C# types as cards: namespace, base and interfaces, public and [SerializeField] members with signatures, " +
                "/// docs and file:line, derived types, scene objects that carry it. Includes classes changed or added in Play. " +
                "Use it to learn a class's API before using or extending it. " +
                "Or `usages`: where types and members are used, found by meaning (not text — no false hits from same-named things): every use with its file:line, " +
                "the member it sits in and whether it calls, reads or writes; derived types, implementers, overrides. Several at once. Use it instead of grep for " +
                "\"who calls / who changes / who uses X\" in the project's scripts.",
                new JObject
                {
                    ["types"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "type names, e.g. [\"GunTool\",\"HeldTool\"]" },
                    ["members"] = new JObject { ["type"] = "string", ["enum"] = new JArray("public", "all"), ["description"] = "public (default: public, protected and [SerializeField]) or all" },
                    ["usages"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "types or members: [\"Health.TakeDamage\", \"Player.speed\", \"IDamageable\"]" },
                }),
            Tool("inspect", "A scene object or an asset as it is now (Edit mode or Play): components with their serialized values, where references point " +
                "(asset paths, hierarchy paths), children, the prefab it comes from and its overrides. A camera adds its URP data and the Volume " +
                "overrides that reach it; a material lists its shader properties. Use it to see an object's real setup instead of guessing from code.",
                new JObject
                {
                    ["target"] = new JObject { ["type"] = "string", ["description"] = "hierarchy path (\"Player/CameraPivot\", \"Enemy[2]\") or asset path (\"Assets/…/X.prefab\", a material, a ScriptableObject, a scene)" },
                    ["depth"] = new JObject { ["type"] = "integer", ["description"] = "levels of children to list (default 2, 0 = none)" },
                    ["fields"] = new JObject { ["type"] = "boolean", ["description"] = "serialized values of each component (default true)" },
                    ["lights"] = new JObject { ["type"] = "boolean", ["description"] = "instead: what lights the target — each light that reaches it (intensity, colour, range, distance, attenuation, shadows, culling mask, what blocks it), ambient, environment, fog, tonemapping and exposure from the Volumes" },
                    ["point"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "number" }, ["description"] = "[x,y,z]: the lighting at this point (alone, or a point on the target)" },
                }),
            Tool("help", "FlexLab's rules on one topic, on demand (the core rules list the topics). Read a topic before the work it covers. " +
                "Without `topic`: the list of topics.",
                new JObject { ["topic"] = new JObject { ["type"] = "string", ["description"] = "one of: rules, " + AgentHelp.TopicNames() + " (several: comma-separated; this project's own tools too)" } }),
            Tool("pausepoint", "A breakpoint that reads without editing (Play only): a probe before the statement at file:line, in memory. Answers " +
                "when the game reaches it with the parameters, locals, fields of `this`, the watch values, the call path and the frame; gone after `hits` " +
                "hits or `timeout` s of game time. `run`: check lines run meanwhile to drive the game there. More: help `pausepoint`.",
                new JObject
                {
                    ["file"] = new JObject { ["type"] = "string", ["description"] = "a game script: its Assets/… path or file name" },
                    ["line"] = new JObject { ["type"] = "integer", ["description"] = "1-based line; the probe runs before that statement (to see a local, probe the line after its assignment)" },
                    ["condition"] = new JObject { ["type"] = "string", ["description"] = "C# bool in that scope: only hits where it's true, e.g. \"speed > 3 && move.y > 0\"" },
                    ["hits"] = new JObject { ["type"] = "integer", ["description"] = "how many hits to capture before removing it (default 1, max 50)" },
                    ["watch"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "more C# expressions to read there, e.g. [\"cc.velocity\", \"transform.position.y\"]" },
                    ["timeout"] = new JObject { ["type"] = "number", ["description"] = "seconds of game time to wait (default 20)" },
                    ["pause"] = new JObject { ["type"] = "boolean", ["description"] = "pause the game (Unity's Pause) on the last hit; Hot.Resume() in a check continues" },
                    ["run"] = new JObject { ["type"] = "string", ["description"] = "C# check lines run while waiting, like run's code: \"Hot.LockCursor(); Hot.Hold(\\\"W\\\"); yield return 2f;\"" },
                    ["wait"] = new JObject { ["type"] = "boolean", ["description"] = "false: answer once it is set; `action:\"list\"` later gives what it caught" },
                    ["action"] = new JObject { ["type"] = "string", ["enum"] = new JArray("set", "list", "clear"), ["description"] = "set (default), list, or clear (all, or `id`)" },
                    ["id"] = new JObject { ["type"] = "integer", ["description"] = "for list/clear: one pause point (#id)" },
                }),
        };
            var props = (JObject)tools[0]["inputSchema"]["properties"];
            if (external) props.Remove("done");   // FlexLab AI's task list: outside agents have no `tasks`
            if (!LiveSession.Active) props.Remove("everywhere");   // only in a FlexLab room
            return tools;
        }

        // tools that only read: Claude Code may call several of them at once (api + inspect + probe in one step)
        // the agent's last text in its transcript (Claude Code writes it before the Stop hook runs); null when unreadable
        static string LastAnswer(string transcript)
        {
            try
            {
                if (string.IsNullOrEmpty(transcript) || !File.Exists(transcript)) return null;
                using var fs = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Seek(Math.Max(0, fs.Length - 262144), SeekOrigin.Begin);
                var lines = new StreamReader(fs, Encoding.UTF8).ReadToEnd().Split('\n');
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    if (!lines[i].Contains("\"assistant\"")) continue;
                    JObject j; try { j = JObject.Parse(lines[i]); } catch { continue; }
                    if ((string)j["type"] != "assistant") continue;
                    var text = string.Join("\n", (j["message"]?["content"] as JArray ?? new JArray()).Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
                    if (text.Trim().Length > 0) return text;
                }
            }
            catch { }
            return null;
        }

        static readonly string[] ReadOnly = { "api", "inspect", "help" };   // `dialog` may press a button: not read-only
        static JObject Tool(string name, string description, JObject properties) => new JObject
        {
            ["name"] = name,
            ["_meta"] = new JObject { ["anthropic/alwaysLoad"] = true },
            ["description"] = description,
            ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = properties },
            ["annotations"] = new JObject { ["readOnlyHint"] = Array.IndexOf(ReadOnly, name) >= 0 },
        };

        static async Task<JObject> Call(string name, JObject a)
        {
            if (name == AgentPermission.Tool) { var (pc, pid) = request.Value; return await AgentPermission.Request(a, pc, pid); }
            if (name == "pausepoint") { var (ppText, ppError) = await AgentProbePoint.Run(a); return Text(ppText, ppError); }
            if (name == "api" && a["usages"] is JArray uq && uq.Count > 0)
            {
                var found = await AgentGate.Usages(uq.Select(x => (string)x).ToArray());
                if (a["types"] == null) return Text(found, false);
                return Text(found + "\n\n" + await Main(() => AgentApi.Run(a)), false);
            }
            if (Array.IndexOf(AgentExternal.Names, name) >= 0) return await Main(() => AgentExternal.Call(name, a));
            if (await Main(() => ProjectTools.Has(name), mark: false)) { var (pt, pe) = await Main(() => ProjectTools.Call(name, a)); return Text(pt, pe); }
            if (Query(name) is Func<JObject, string> query) return Text(await Main(() => { try { return query(a); } catch (Exception e) { return $"{name} failed: {e.GetType().Name}: {e.Message}"; } }), false);
            if (name == "chats" || name == "message")
            {   // they need the caller's chat
                var from = request.Value.c?.Request.QueryString["chat"];
                return Text(await Main(() => name == "chats" ? LiveAgent.OpenChats(from, (string)a["plan"], a["chats"] as JArray) : LiveAgent.Message(from, (string)a["to"], (string)a["text"])), false);
            }
            if (name == "changes") { var (ct, ce) = await Main(() => AgentTurns.Changes((bool?)a["rewind"] == true)); return Text(ct, ce); }
            if (name == "video")
            {
                var va = new AgentVideo.JObjectArgs { action = (string)a["action"], seconds = (float?)a["seconds"] ?? 0 };
                var (vt, ve) = await Main(() => AgentVideo.Call(va));
                return Text(vt, ve);
            }
            if (name == "input")
            {
                if ((string)a["action"] != "replay") return Text(await Main(() => { try { return global::Hot.Recordings(); } catch (Exception e) { return e.Message; } }), false);
                var rn = ((string)a["name"] ?? "").Replace("\\", "").Replace("\"", "");
                if (rn.Length == 0) return Text("replay needs `name` — `input` lists the recordings", true);
                var speed = Mathf.Clamp((float?)a["speed"] ?? 1, 0.25f, 4f);
                return await Call("run", new JObject { ["play"] = true, ["code"] = $"yield return Hot.Replay(\"{rn}\", {speed.ToString(System.Globalization.CultureInfo.InvariantCulture)}f);\nHot.Shot(\"after-replay\");\n{(string)a["then"]}" });
            }
            if (name != "run") return Text("no tool " + name, true);
            if ((bool?)a["recheck"] == true || a["tests"] != null)
            {
                var (tc, tid) = request.Value;
                // recheck with play:"restart" (or play on while the game is off): Play first, then the recheck in it — the play part is never dropped
                var rp = a["tests"] != null || a["play"] == null || a["play"].Type == JTokenType.Null ? null
                    : a["play"].Type == JTokenType.Boolean ? ((bool)a["play"] ? "on" : null) : ((string)a["play"]).Trim().ToLowerInvariant();
                if (rp == "true") rp = "on";
                if (rp == "restart" || (rp == "on" && !await Main(() => EditorApplication.isPlaying)))
                {
                    var rkey = PlayKey(tc);
                    if ((rp == "restart" ? await Main(() => AgentPlay.OthersIn(rkey)) : null) == null)
                    {
                        await Main(() => { AgentPlay.Use(rkey); return true; });
                        return await await Main(() => AgentPlay.StartRun(a, tc, tid, null, state: rp));
                    }
                }
                using var rt = await AgentTraffic.Take(Guid.NewGuid().ToString("N"), await Who(tc), a["tests"] != null ? "Unity tests" : "recheck", WaitFor(tc));
                if (rt == null) return Text(AgentTraffic.Waiting(WaitFor(tc)), false);
                if (a["tests"] != null)
                {   // the project's Unity tests (AgentTests) — on the code as saved: Unity in the background may not have compiled the last edits yet
                    var (tEarly, tNote) = await AgentCompile.BeforeRun(tc, tid, a);
                    if (tEarly != null) return tEarly;
                    var tRes = await AgentTests.Run(a, tc, tid);
                    return tNote != null ? AgentCompile.WithNote(tRes, tNote) : tRes;
                }
                var rRes = await Recheck((a["names"] as JArray)?.Select(x => (string)x).ToArray(), (bool?)a["saved"] == true);
                // recheck {done}: every rechecked check fully passing closes the task(s), like a passing run does
                if ((bool?)a["_outside"] != true && tc?.Request.QueryString["chat"] is string rChat && rRes?["content"] is JArray rrc && rrc.FirstOrDefault(x => (string)x["type"] == "text") is JObject rrt)
                {
                    var rTxt = (string)rrt["text"]; var rm = System.Text.RegularExpressions.Regex.Match(rTxt, @"(\d+) check\(s\), (\d+) fully pass; rows (\d+)/");
                    bool rPass = rm.Success && rm.Groups[1].Value == rm.Groups[2].Value && rm.Groups[1].Value != "0" && rm.Groups[3].Value != "0";
                    foreach (var dTask in DoneTasks(a))
                    {
                        var said = rPass ? await Main(() => LiveAgent.MarkDone(rChat, dTask)) : $"task “{dTask}” not marked: not every rechecked check fully passed";
                        if (said != null) rrt["text"] = ((string)rrt["text"]).TrimEnd() + "\n" + said;
                    }
                }
                return rRes;
            }
            var code = (string)a["code"];
            if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrEmpty((string)a["file"])) code = File.ReadAllText(Path.GetFullPath((string)a["file"]));
            // play: true, or a Play state "on" | "off" | "restart"
            var playArg = a["play"];
            string playState = playArg == null || playArg.Type == JTokenType.Null ? null
                : playArg.Type == JTokenType.Boolean ? ((bool)playArg ? "on" : null) : ((string)playArg).Trim().ToLowerInvariant();
            if (playState == "true" || playState == "false" || playState == "") playState = playState == "true" ? "on" : null;
            // reaches Unity only when no tools front runs here (the front does it, outside Unity): an editor that answers isn't frozen
            if (playState == "restart-editor")
                return Text("Unity answers, so it isn't frozen and wasn't restarted. play:\"restart-editor\" is for a Unity that gives no answer at all " +
                    "(FlexLab's tools front does it from outside Unity); a call that hangs waits for something in Unity: " + UnityPhase.Describe() + ".", true);
            if (playState != null && playState != "on" && playState != "off" && playState != "restart")
                return Text($"play: \"{playArg}\" — use true, \"on\", \"off\", \"restart\" or \"restart-editor\"", true);
            if (string.IsNullOrWhiteSpace(code))
            {
                if (playState != null)
                {
                    var (c, id) = request.Value;
                    using var pt = await AgentTraffic.Take(Guid.NewGuid().ToString("N"), await Who(c), "Play " + playState, WaitFor(c));
                    if (pt == null) return Text(AgentTraffic.Waiting(WaitFor(c)), false);
                    var key = PlayKey(c);
                    // another agent checks in this Play: it isn't stopped or restarted under it
                    var others = await Main(() => playState == "on" ? null : AgentPlay.OthersIn(key));
                    if (others != null)
                    {
                        await Main(() => { if (playState == "off") AgentPlay.Drop(key); else AgentPlay.Use(key); return true; });
                        return Text(playState == "off"
                            ? $"Play stays on: {others} uses it now. You're done with it; FlexLab leaves Play when they are done too."
                            : $"Play was not restarted: {others} uses it now (a restart would reset their game). Restart when they are done, or check in the running game.", false);
                    }
                    if (playState != "off") await Main(() => { AgentPlay.Use(key); return true; });
                    return await await Main(() => AgentPlay.Start(playState, c, id));
                }
                return Text(await Main(() => HotReload.StatusText() + (EditorApplication.isPlaying ? "playing: yes" : "playing: no")), false);
            }
            if (playState == "off") return Text("play: \"off\" takes no code — leave Play with run {play:\"off\"}, then run the code", true);
            bool restart = playState == "restart";
            a = (JObject)a.DeepClone(); a.Remove("play"); if (playState != null) a["play"] = true;
            // code that deletes or overwrites project data runs only when confirmed (the agent says what goes)
            var risky = System.Text.RegularExpressions.Regex.Matches(code, @"AssetDatabase\.(DeleteAsset|DeleteAssets|MoveAssetToTrash)|\bFile\.Delete|\bDirectory\.Delete|FileUtil\.Delete\w*|DestroyImmediate\s*\([^;]*,\s*true\s*\)|EditorSceneManager\.NewScene|PrefabUtility\.UnpackPrefabInstance")
                .Cast<System.Text.RegularExpressions.Match>()
                // deleting a temporary file (the check's own scratch, Temp/, Library/) is not project data
                .Where(m => { int s0 = code.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1, e0 = code.IndexOf('\n', m.Index); var line = code.Substring(s0, (e0 < 0 ? code.Length : e0) - s0);
                    return !System.Text.RegularExpressions.Regex.IsMatch(line, @"GetTempPath|GetTempFileName|""Temp/|""Library/|/tmp/|scratchpad|temporaryCachePath"); })
                .Select(m => m.Value).Distinct().ToList();
            if (risky.Count > 0 && (bool?)a["confirm"] != true)
                return Text("Not run: this code deletes or overwrites project data (" + string.Join(", ", risky) + "). If the person asked for that, run it again with confirm: true " +
                    "and say in your answer exactly what was removed or replaced; otherwise do it without deleting.", true);
            // outside Play: scripts just saved are compiled first (over a script reload, if one comes)
            var (c0, id0) = request.Value;
            // who asked rides with the args: a run carried over a script reload (into Play, after a compile) has no request left
            if (c0 != null) a["_outside"] = External(c0);
            bool outside = (bool?)a["_outside"] == true;
            // Unity's turn, before anything here touches the shared editor (compile, Play, the check); a run carried over a reload
            // (into Play, after a compile) comes back with its token and goes on in the same turn
            if (a["_turn"] == null) a["_turn"] = Guid.NewGuid().ToString("N");
            var turnToken = (string)a["_turn"];
            var who = (string)a["_who"] ?? await Who(c0); a["_who"] = who;
            var turn = await AgentTraffic.Take(turnToken, who, (bool?)a["play"] == true ? "run in Play" : "run", WaitFor(c0), keep: true);
            if (turn == null) return Text(AgentTraffic.Waiting(WaitFor(c0)), false);
            try {
            if (c0 != null) a["_key"] = PlayKey(c0);
            var playKey = (string)a["_key"];
            await Main(() => { if (EditorApplication.isPlaying || (bool?)a["play"] == true) AgentPlay.Use(playKey); return true; });
            AgentTraffic.Doing(turnToken, "compiling saved scripts");
            var (early, note) = await AgentCompile.BeforeRun(c0, id0, a);
            if (early != null) return early;
            // play:"restart" in Play: a fresh Play, then the check
            // …unless another agent checks in this Play: then the check runs in the game as it is
            var sharedWith = await Main(() => AgentPlay.OthersIn(playKey));
            if (restart && sharedWith != null) note = (note == null ? "" : note + "\n") + $"Play was not restarted: {sharedWith} uses it now — this check ran in the running game.";
            else if (restart && c0 != null && await Main(() => EditorApplication.isPlaying))
            {
                // a restart right after an edit that already applied to the running game: ~10 s for nothing the code needed — said, once per call
                if (await Main(() => HotReload.EditLiveThisPlay))
                    note = (note == null ? "" : note + "\n") + "Play was restarted as asked, but the last code edit had already applied to the running game: a check alone runs the new code, " +
                        "and a check with Hot.Expect rows starts from the savepoint (fresh) — no restart needed for either. Restart only for start-up code (Awake/Start, scene load) or a full clean game.";
                return await await Main(() => AgentPlay.StartRun(a, c0, id0, note, state: "restart"));
            }
            // play:true outside Play: into Play, the check, out again (over the script reload entering Play brings)
            if ((bool?)a["play"] == true && c0 != null && !await Main(() => EditorApplication.isPlayingOrWillChangePlaymode))
                return await await Main(() => AgentPlay.StartRun(a, c0, id0, note));
            // in Play, an edit that can't apply to the running game (a changed base class, an edited generic class, new struct fields…):
            // restart Play first and run the check on the fresh game — the agent doesn't have to notice it
            // (once per such edit: its status line carries its time, so the same one never restarts twice)
            // the person postponed that restart: no restart now, the prompt comes back once and the result says the game runs old code
            var postponed = c0 != null ? await Main(RestartPrompt.AgentRun) : null;
            if (postponed == null && sharedWith != null && c0 != null && await Main(() => EditorApplication.isPlaying && HotReload.StatusText().Split('\n')[0].Contains(" RESTART ")))
                postponed = $"The last edit can't apply to the running game, and Play was not restarted: {sharedWith} uses it now. This check ran on the old code; restart with run {{play:\"restart\"}} when they are done.";
            if (postponed == null && c0 != null && await Main(() => EditorApplication.isPlaying && HotReload.StatusText().Split('\n')[0] is var st && st.Contains(" RESTART ")
                    && st != SessionState.GetString("FlexLab.Live.RestartedFor", "")))
            {
                var why = await Main(() => { var st = HotReload.StatusText().Split('\n')[0]; SessionState.SetString("FlexLab.Live.RestartedFor", st); return st.Trim(); });
                return await await Main(() => AgentPlay.StartRun(a, c0, id0, "FlexLab restarted Play first — the last edit can't apply to the running game: " + why, state: "restart"));
            }
            AgentTraffic.Doing(turnToken, "check");
            // everywhere: the same lines for everyone in the FlexLab room (host and guests), answers by name — what the CLI's --everywhere does
            if ((bool?)a["everywhere"] == true)
            {
                var all = await await Main(() => RemoteRun.Everywhere(code));
                return AgentCompile.WithNote(Text(all, all.Contains(" ERROR ") || all.Contains("did not answer")), note);
            }
            // what the run changes in files and open scenes belongs to its request (RequestChanges, for Rewind)
            var chatId = c0?.Request.QueryString["chat"];
            var scope = await Main(() => { var (rc, rq, rt) = outside ? AgentTurns.Now : LiveAgent.RequestOf(null, chatId); return RequestChanges.BeginRun(rq, rc, rt); });
            // one Ctrl+Z takes back all the scene edits of this call
            // (a long check isn't collapsed: the person may have edited meanwhile, and one Ctrl+Z would take theirs too)
            int undoGroup = await Main(() => { Undo.IncrementCurrentGroup(); Undo.SetCurrentGroupName("FlexLab: run"); return Undo.GetCurrentGroup(); });
            var undoFrom = DateTime.UtcNow;
            JObject res = null; string busy = null;
            // a check (Hot.Expect rows) in Play starts from the savepoint by default: what earlier runs left (a moved player, a broken engine,
            // a crate on the car) doesn't fail it; fresh:false keeps that state on purpose
            bool fresh = a["stage"] != null || ((bool?)a["fresh"] ?? (code != null && System.Text.RegularExpressions.Regex.IsMatch(code, @"\bHot\.Expect\(") && await Main(() => EditorApplication.isPlaying)));
            // a fresh check in a Play another agent uses: their game is put back afterwards as it was before this check
            var shared = fresh ? await Main(() => AgentPlay.OthersIn(playKey)) : null;
            var aside = shared != null ? await Main(() => global::Hot.SaveAside()) : null;
            try { res = AgentCompile.WithNote(AgentCompile.WithNote(await RunCheck(code, fresh, (string)a["name"], (string)a["stage"]), note), postponed); }
            finally
            {
                if (aside != null)
                {
                    var back = await Main(() => EditorApplication.isPlaying ? global::Hot.RestoreAside(aside) : null);
                    if (back != null) res = AgentCompile.WithNote(res, $"{shared} uses this Play too: after this fresh check the game was put back as it was before it ({back}).");
                }
                if ((DateTime.UtcNow - undoFrom).TotalSeconds < 10) await Main(() => { Undo.CollapseUndoOperations(undoGroup); return true; }); if (scope != null) busy = await Main(() => RequestChanges.EndRun(scope)); if (outside) LastOutsideCheck = DateTime.UtcNow; }
            // run {done:"task"}: a check whose rows all pass closes its task in the plan (no separate `tasks` call)
            // (a list: one check that proves several tasks closes them together, instead of a rerun per task)
            var doneTasks = DoneTasks(a);
            if (doneTasks.Count > 0 && !outside && chatId != null && res?["content"] is JArray rc && rc.FirstOrDefault(x => (string)x["type"] == "text") is JObject rt)
            {
                var txt = (string)rt["text"]; var rows = System.Text.RegularExpressions.Regex.Match(txt, @"Checks: (\d+)/(\d+) pass");
                bool pass = rows.Success && rows.Groups[1].Value == rows.Groups[2].Value && rows.Groups[2].Value != "0" && !txt.Split('\n')[0].Contains(" ERROR") && (bool?)res["isError"] != true;
                foreach (var doneTask in doneTasks)
                {
                    var said = pass ? await Main(() => LiveAgent.MarkDone(chatId, doneTask)) : $"task “{doneTask}” not marked: " + (rows.Success ? "not every row passed" : "no Hot.Expect rows ran");
                    if (said != null) rt["text"] = ((string)rt["text"]).TrimEnd() + "\n" + said;
                }
            }
            return busy == null ? res : AgentCompile.WithNote(res, busy);
            } finally { turn.Dispose(); }
        }

        // who asks, for the turn queue's "who is ahead": a FlexLab AI chat by its title, an outside agent through FlexLab MCP
        static async Task<string> Who(HttpListenerContext c)
        {
            if (c == null) return "a run carried over a script reload";
            var chat = c.Request.QueryString["chat"];
            if (string.IsNullOrEmpty(chat)) return "an outside agent (FlexLab MCP)";
            return await Main(() => $"FlexLab AI “{LiveAgent.TitleOf(chat)}”");
        }

        // who uses Play, for AgentPlay's users: a FlexLab AI chat by id, any outside agent as one
        static string PlayKey(HttpListenerContext c) => c?.Request.QueryString["chat"] is string ch && ch.Length > 0 ? ch : "outside";

        // how long a call waits for its turn before it answers "not run yet": under an outside client's own tool timeout
        static double WaitFor(HttpListenerContext c) => WaitTest > 0 ? WaitTest : c == null ? 600 : External(c) ? 45 : 240;
        // run {done}: one task or a list of them
        static System.Collections.Generic.List<string> DoneTasks(JObject a) => (a["done"] is JArray da ? da.Select(x => x.Type == JTokenType.String ? (string)x : null) : new[] { a["done"]?.Type == JTokenType.String ? (string)a["done"] : null }).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

        internal static double WaitTest;   // self-tests: a short wait

        // run {recheck:true}: the kept checks again, resumed and paused like a run
        static async Task<JObject> Recheck(string[] names, bool saved = false)
        {
            {
                await Settle(30);
                await Main(() => { if (EditorApplication.isPlaying && EditorApplication.isPaused && SessionState.GetBool(PausedKey, false)) { EditorApplication.isPaused = false; SessionState.SetBool(PausedKey, false); } return true; });
                var all = await Main(() => HotReload.RecheckAsync(names, saved)); var text = await all;
                await Main(() => { if (EditorApplication.isPlaying && !EditorApplication.isPaused && PauseAfterCheck) { EditorApplication.isPaused = true; SessionState.SetBool(PausedKey, true); } return true; });
                return Text(text, false);
            }
        }

        /// A tool call from the editor itself (a `run` carried over a script reload is run again here).
        internal static async Task<JObject> CallTool(string name, JObject args) => await Stuck() is string stuck ? Text(stuck, true) : await Call(name, args);
        internal static Task<T> OnMain<T>(Func<T> f) => Main(f);

        // the HTTP request a tool call came in (`run {play}` answers it itself when scripts reload in between)
        static readonly System.Threading.AsyncLocal<(HttpListenerContext c, JToken id)> request = new();

        // tools that read the project on the main thread and answer with text
        static Func<JObject, string> Query(string name) => name switch
        {
            "api" => AgentApi.Run,
            "inspect" => AgentInspect.Run,
            "help" => AgentHelp.Run,
            "tasks" => a => a["tasks"] is JArray t && t.Count > 0 ? TasksReply(t) : "tasks: give the whole list [{text, status}]",
            _ => null,
        };

        // no script reload in the middle of a check (another agent's saved script, Unity refreshing when the person clicks into it):
        // it waits until the check is done. Not for code that compiles or reloads on purpose (it would wait for itself).
        static async Task<JObject> RunCheck(string code, bool fresh = false, string checkName = null, string stage = null)
        {
            bool hold = code == null || !System.Text.RegularExpressions.Regex.IsMatch(code, @"AssetDatabase\.(Refresh|ImportAsset)|RequestScriptReload|RequestScriptCompilation");
            if (hold) await Main(() => { EditorApplication.LockReloadAssemblies(); return true; });
            try { return await CheckNow(code, fresh, checkName, stage); }
            // let go a moment later: the reply goes out first (a reload right away would cut this call off before it answers)
            finally { if (hold) _ = Task.Delay(1500).ContinueWith(_ => Main(() => { EditorApplication.UnlockReloadAssemblies(); return true; })); }
        }

        static async Task<JObject> CheckNow(string code, bool fresh, string checkName, string stage = null)
        {
            // code just saved is applied first; a new outcome of that edit that isn't OK comes on top
            var t0 = DateTime.UtcNow; checkT0 = t0;
            var status = await Settle(30);
            var applyS = (DateTime.UtcNow - t0).TotalSeconds;
            var stamp = Stamp();
            var edit = status == null ? "code: still applying the last edit after 30 s — this check ran on the previous code\n"
                     : stamp != lastRunStamp && Kind(status) != "OK" ? "code: " + status.Trim() + "\n\n" : "";
            lastRunStamp = stamp;
            // the Play FlexLab AI entered stands paused between its checks (no game running while the model thinks): a check resumes it
            await Main(() => { if (EditorApplication.isPlaying && EditorApplication.isPaused && SessionState.GetBool(PausedKey, false)) { EditorApplication.isPaused = false; SessionState.SetBool(PausedKey, false); } return true; });
            var run = await Main(() => HotReload.RunAsync(code, fresh, checkName, stage));
            // a check that stops ticking (Unity lost it) must never hold the one-check lock for good: the next run would wait forever
            if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(200))) != run)
                await Main(() => HotReload.DropCheck("ERROR the check stopped answering after 200 s — dropped it; run it again"));
            var check = await run;
            // failed under Hot.Fast: speed changes collisions, hits and input, so the FAIL may be the speed's — run it once more at
            // normal speed right away (from the savepoint in Play), and answer with that run
            var fastRows = System.Text.RegularExpressions.Regex.Match(check, @"Checks: (\d+)/(\d+) pass");
            bool broke = check.Split('\n')[0].Contains("stepped wait broke its proof");
            if ((broke || check.Split('\n')[0].Contains("(Hot.Fast)") && fastRows.Success && fastRows.Groups[1].Value != fastRows.Groups[2].Value) && await Main(() => EditorApplication.isPlaying))
            {
                await Main(() => { global::Hot.NoFast = true; return true; });
                try
                {
                    var again = await Main(() => HotReload.RunAsync(code, true, checkName));
                    if (await Task.WhenAny(again, Task.Delay(TimeSpan.FromSeconds(200))) != again)
                        await Main(() => HotReload.DropCheck("ERROR the check stopped answering after 200 s — dropped it; run it again"));
                    check = (broke ? "a stepped wait broke its proof (above the rows); FlexLab ran the check again at normal speed from the savepoint — this is that run:\n"
                                   : $"at {check.Split('\n')[0].Split(new[] { " — ran at " }, StringSplitOptions.None).ElementAtOrDefault(1)?.Split(' ')[0] ?? "4x"} speed (Hot.Fast) it gave {fastRows.Value}; FlexLab ran it again at normal speed from the savepoint — this is that run (Hot.Fast was skipped):\n") + await again;
                }
                finally { await Main(() => { global::Hot.NoFast = false; return true; }); }
            }
            await Main(() =>
            {
                if (EditorApplication.isPlaying && !EditorApplication.isPaused && PauseAfterCheck)
                { EditorApplication.isPaused = true; SessionState.SetBool(PausedKey, true); }
                return true;
            });
            check += await Main(() => HelperCards(code, check) + NameHints(check));
            var text = edit + check.TrimEnd() + (string.IsNullOrWhiteSpace(checkName) ? ""
                                                                              : $"\nkept as '{checkName.Trim()}' — `run {{recheck:true}}` reruns it");
            // every row passes: say so plainly, and what counts as proof
            var all = System.Text.RegularExpressions.Regex.Match(check, @"Checks: (\d+)/(\d+) pass");
            if (all.Success && all.Groups[1].Value == all.Groups[2].Value && all.Groups[1].Value != "0")
            {
                var errs = System.Text.RegularExpressions.Regex.Match(check, @"console during the check: (\d+) new error");
                var lag = System.Text.RegularExpressions.Regex.Match(check, @"lag: .*? · (\d+) hitch\w* (?:· (\d+) GC spike)?");
                int hitchN = lag.Success ? int.Parse(lag.Groups[1].Value) : 0, spikeN = lag.Success && lag.Groups[2].Success ? int.Parse(lag.Groups[2].Value) : 0;
                var lagNote = hitchN + spikeN > 0 ? $" — but lag: {(hitchN > 0 ? $"{hitchN} hitch{(hitchN == 1 ? "" : "es")}" : "")}{(hitchN > 0 && spikeN > 0 ? ", " : "")}{(spikeN > 0 ? $"{spikeN} GC spike{(spikeN == 1 ? "" : "s")}" : "")} (above): if your change causes it, fix it (pool, spread the work over frames) or report it" : "";
                text = Passing(text) + (errs.Success && errs.Groups[1].Value != "0"
                    ? $"\nall {all.Groups[1].Value} rows pass, but {errs.Groups[1].Value} new error(s) were logged while the check ran (console during the check) — a requirement is not proven while its code throws: fix it, or say why it is unrelated."
                    : check.Contains("BAD PICTURE")
                    ? $"\nall {all.Groups[1].Value} rows pass, but a shot does not show its target (BAD PICTURE above) — don't report the look from it."
                    : $"\nall {all.Groups[1].Value} requirements pass — values the request named, read back, are the proof; a look check is only for requests about the look.") + lagNote;
            }
            var shots0 = DateTime.UtcNow;
            var images = await Main(() => Pictures(text));
            // where this call's time went: the agent sees what to make cheaper (a long apply, compile, wait or picture)
            var timing = await Main(() => HotReload.LastTiming);
            text += $"\ntime: apply {applyS:0.0} · {timing} · shots {(DateTime.UtcNow - shots0).TotalSeconds:0.0} = {(DateTime.UtcNow - t0).TotalSeconds:0.0} s";
            var result = Text(text, Kind(check) == "ERROR");
            foreach (var img in images) ((JArray)result["content"]).Add(new JObject { ["type"] = "image", ["data"] = img, ["mimeType"] = "image/jpeg" });
            return result;
        }

        /// A check's compile error CS1061 (no such member) or CS1503 (wrong argument) on a line that calls Hot.*: the real signatures of
        /// the helpers on that line (what they take and give back), so the fix needs no lookup.
        static string HelperCards(string code, string result)
        {
            try
            {
                var lines = code.Replace("\r", "").Split('\n');
                var names = new System.Collections.Generic.List<string>();
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(result, @"run\.cs\((\d+),\d+\): error CS(1061|1503)"))
                {
                    int l = int.Parse(m.Groups[1].Value) - 1;
                    if (l < 0 || l >= lines.Length) continue;
                    foreach (System.Text.RegularExpressions.Match h in System.Text.RegularExpressions.Regex.Matches(lines[l], @"\bHot\.(\w+)"))
                        if (!names.Contains(h.Groups[1].Value)) names.Add(h.Groups[1].Value);
                }
                if (names.Count == 0) return "";
                string T(Type t) => t == typeof(void) ? "void" : t == typeof(object) ? "object" : t == typeof(float) ? "float" : t == typeof(int) ? "int" : t == typeof(bool) ? "bool" : t == typeof(string) ? "string"
                    : t.IsGenericType ? t.Name.Split('`')[0] + "<" + string.Join(", ", t.GetGenericArguments().Select(T)) + ">" : t.Name;
                var sigs = names.Take(4).SelectMany(n => typeof(global::Hot).GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(x => x.Name == n).Select(x =>
                    x is System.Reflection.MethodInfo mi ? $"{T(mi.ReturnType)} Hot.{mi.Name}{(mi.IsGenericMethod ? "<" + string.Join(", ", mi.GetGenericArguments().Select(T)) + ">" : "")}(" +
                        string.Join(", ", mi.GetParameters().Select(p => T(p.ParameterType) + " " + p.Name + (p.HasDefaultValue ? " = " + (p.DefaultValue ?? "null") : ""))) + ")" +
                        (mi.ReturnType == typeof(object) && n != "Var" ? "  — a wait: `yield return` it" : "")
                    : x is System.Reflection.PropertyInfo pi ? $"{T(pi.PropertyType)} Hot.{pi.Name}" : x is System.Reflection.FieldInfo fi ? $"{T(fi.FieldType)} Hot.{fi.Name}" : null)
                    .Where(x => x != null)).Distinct().Take(10).ToList();
                return sigs.Count == 0 ? "" : "\nthe helpers on that line:\n  " + string.Join("\n  ", sigs) + "\n";
            }
            catch { return ""; }
        }

        /// A check that didn't compile because a name was guessed (no such member, type or name): the real names, so the next try compiles.
        /// CS0117/CS1061 — the type's members closest to the wrong one; CS0103/CS0246 — types with that name and their namespace;
        /// CS7036 — the method's real parameters.
        static string NameHints(string result)
        {
            try
            {
                var R = System.Text.RegularExpressions.Regex.Matches(result, @"error CS(0117|1061|0103|0246|7036): ([^\n]+)");
                if (R.Count == 0) return "";
                var types = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && !a.FullName.StartsWith("__hot"))
                    .SelectMany(a => { try { return a.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { return e.Types.Where(t => t != null).ToArray(); } catch { return new Type[0]; } })
                    .Where(t => t.IsPublic || t.IsNestedPublic).ToList();
                // the game's own code (not the engine, .NET or tools): what a guessed name most likely meant
                bool Ours(Type t) { var n = t.Assembly.GetName().Name; return !(n.StartsWith("Unity") || n.StartsWith("System") || n.StartsWith("Microsoft") || n.StartsWith("Mono") || n.StartsWith("mscorlib") || n.StartsWith("netstandard") || n.StartsWith("nunit") || n.StartsWith("FlexLab") || n.StartsWith("Newtonsoft") || n.StartsWith("Bee.") || n.StartsWith("ExCSS")); }
                const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.FlattenHierarchy;
                int Dist(string a, string b)
                {
                    a = a.ToLowerInvariant(); b = b.ToLowerInvariant();
                    if (Math.Min(a.Length, b.Length) >= 3 && (a.Contains(b) || b.Contains(a))) return Math.Abs(a.Length - b.Length) / 4;
                    var d = new int[a.Length + 1, b.Length + 1];
                    for (int i = 0; i <= a.Length; i++) d[i, 0] = i; for (int j = 0; j <= b.Length; j++) d[0, j] = j;
                    for (int i = 1; i <= a.Length; i++) for (int j = 1; j <= b.Length; j++) d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                    return d[a.Length, b.Length];
                }
                string Member(System.Reflection.MemberInfo m) => m switch
                {
                    System.Reflection.MethodInfo mi => $"{mi.Name}({string.Join(", ", mi.GetParameters().Select(x => x.ParameterType.Name + " " + x.Name))})" + (mi.IsStatic ? " static" : ""),
                    System.Reflection.PropertyInfo pi => $"{pi.Name} ({pi.PropertyType.Name})",
                    System.Reflection.FieldInfo fi => $"{fi.Name} ({fi.FieldType.Name})" + (fi.IsStatic ? " static" : "") + (fi.IsPublic ? "" : " private"),
                    _ => m.Name,
                };
                var outp = new System.Collections.Generic.List<string>();
                foreach (System.Text.RegularExpressions.Match m in R)
                {
                    var code = m.Groups[1].Value; var msg = m.Groups[2].Value;
                    var q = System.Text.RegularExpressions.Regex.Matches(msg, "'([^']+)'").Cast<System.Text.RegularExpressions.Match>().Select(x => x.Groups[1].Value).ToList();
                    if ((code == "1061" || code == "0117") && q.Count >= 2)
                    {
                        var tn = q[0]; var want = q[1];
                        var t = types.FirstOrDefault(x => x.FullName == tn) ?? types.FirstOrDefault(x => x.Name == tn.Split('.').Last());
                        if (t == null) continue;
                        // the type's own members and those of its game base classes first; the engine's only when it has none
                        var own = new System.Collections.Generic.List<System.Reflection.MemberInfo>();
                        for (var bt = t; bt != null && Ours(bt); bt = bt.BaseType) own.AddRange(bt.GetMembers(All | System.Reflection.BindingFlags.DeclaredOnly));
                        var pool = own.Count > 0 ? own.ToArray() : t.GetMembers(All);
                        var near = pool.Where(x => !x.Name.Contains("<") && !x.Name.StartsWith("get_") && !x.Name.StartsWith("set_") && !x.Name.StartsWith("add_") && !x.Name.StartsWith("remove_") && x.MemberType != System.Reflection.MemberTypes.Constructor)
                            .GroupBy(x => x.Name).Select(g => g.First()).OrderBy(x => Dist(x.Name, want)).Take(6).Select(Member);
                        outp.Add($"{t.Name} has no '{want}'; its closest members: " + string.Join(", ", near));
                    }
                    else if ((code == "0103" || code == "0246") && q.Count >= 1)
                    {
                        var want = q[0];
                        var hits = types.Where(x => x.Name == want).Select(x => x.FullName).Distinct().Take(4).ToList();
                        if (hits.Count == 0) hits = types.Where(x => Ours(x) && Dist(x.Name, want) <= 2).OrderBy(x => Dist(x.Name, want)).Select(x => x.FullName).Distinct().Take(4).ToList();
                        if (hits.Count > 0) outp.Add($"'{want}': " + string.Join(", ", hits) + " — write the full name or the namespace");
                    }
                    else if (code == "7036" && q.Count >= 2)
                    {   // "There is no argument given that corresponds to the required parameter 'x' of 'Type.Method(...)'"
                        outp.Add("the method takes: " + q[1]);
                    }
                }
                return outp.Count == 0 ? "" : "\nreal names:\n  " + string.Join("\n  ", outp.Distinct().Take(6)) + "\n";
            }
            catch { return ""; }
        }

        /// A result whose Hot.Expect rows all pass: the "world during the check" block becomes one line and a `say:` line said again and
        /// again is given once with its count (both stay in full when a row fails — then they are the clues).
        internal static string Passing(string text)
        {
            var lines = text.Split('\n');
            var res = new System.Collections.Generic.List<string>();
            var says = new System.Collections.Generic.Dictionary<string, int>();
            for (int i = 0; i < lines.Length; i++)
            {
                var l = lines[i];
                if (l.StartsWith("world during the check (") && l.TrimEnd().EndsWith(":"))
                {
                    // sounds, animations, effects and the frame's cost stay: they are evidence a passing check is read for
                    int n = 0; var keep = new System.Collections.Generic.List<string>();
                    while (i + 1 < lines.Length && lines[i + 1].StartsWith("  "))
                    {
                        i++;
                        if (System.Text.RegularExpressions.Regex.IsMatch(lines[i], @"^  (lag: |  hitch |  GC spike |  up since |~?\S+ \S+ (sound|animation|particles) )")) keep.Add(lines[i]); else n++;
                    }
                    var frames = System.Text.RegularExpressions.Regex.Match(l, @"\((\d+) frames").Groups[1].Value;
                    res.Add(n > 0 ? $"world during the check ({frames} frames): {n} more line(s) of events — given in full when a row fails" + (keep.Count > 0 ? ";" : "")
                                  : $"world during the check ({frames} frames):");
                    res.AddRange(keep);
                    continue;
                }
                if (l.StartsWith("say: "))
                {
                    if (says.TryGetValue(l, out var c)) { says[l] = c + 1; continue; }
                    says[l] = 1;
                }
                res.Add(l);
            }
            for (int i = 0; i < res.Count; i++) if (says.TryGetValue(res[i], out var c) && c > 1) res[i] += $"  (×{c})";
            return string.Join("\n", res);
        }

        internal const string PausedKey = "FlexLab.Live.PausedBetweenChecks";
        /// After a check the game stands paused while FlexLab AI goes on (it edits or thinks) — only in the Play FlexLab entered, never the person's.
        static bool PauseAfterCheck => SessionState.GetBool(AgentPlay.AgentPlayKey, false);
        /// A check is waiting for its turn or running.
        internal static bool CheckBusy => AgentTraffic.Busy;
        /// When an outside agent's check (the Claude app, VS Code, a terminal through FlexLab MCP) last ended: its game isn't stopped under it.
        internal static DateTime LastOutsideCheck = DateTime.MinValue;

        // the check's pictures for the reply: the sheet of all its shots if there is one, else up to three shots
        static string[] Pictures(string text)
        {
            var lines = text.Split('\n').Select(l => l.Trim()).ToList();
            var sheet = lines.Where(l => l.StartsWith("sheet: ")).Select(l => l.Substring(7).Split(" (")[0]).FirstOrDefault();
            var files = sheet != null ? new[] { sheet } : lines.Where(l => l.StartsWith("shot: ")).Select(l => l.Substring(6)).Take(3).ToArray();
            return files.Where(File.Exists).Select(f => Jpg64(f)).Where(x => x != null).ToArray();
        }

        /// A picture file as base64 JPG for an image block (main thread); smaller for the model: at most `max` wide. Null when unreadable.
        internal static string Jpg64(string f, int max = 1280)
        {
            var t = new Texture2D(2, 2);
            try
            {
                if (!t.LoadImage(File.ReadAllBytes(f))) return null;
                if (t.width > max)
                {
                    int w = max, h = Mathf.RoundToInt(t.height * (float)max / t.width);
                    var rt = RenderTexture.GetTemporary(w, h); Graphics.Blit(t, rt); var was = RenderTexture.active; RenderTexture.active = rt;
                    var s = new Texture2D(w, h, TextureFormat.RGB24, false); s.ReadPixels(new Rect(0, 0, w, h), 0, 0); s.Apply();
                    RenderTexture.active = was; RenderTexture.ReleaseTemporary(rt); UnityEngine.Object.DestroyImmediate(t); t = s;
                }
                return Convert.ToBase64String(t.EncodeToJPG(85));
            }
            catch { return null; }
            finally { UnityEngine.Object.DestroyImmediate(t); }
        }

        // saved code still being applied (in Play) or compiled (outside it): wait until it is, up to `seconds`; null on timeout
        static async Task<string> Settle(double seconds)
        {
            bool playing = await Main(() => EditorApplication.isPlaying);
            await Task.Delay(playing ? 150 : 500);   // a save reaches the watcher in ~10–40 ms, then it is queued
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                var (busy, text) = await Main(() =>
                {
                    var t = HotReload.StatusText();
                    return (Kind(t) == "RESTARTING" || (EditorApplication.isPlaying ? !HotReload.Idle : EditorApplication.isCompiling || EditorApplication.isUpdating), t);
                });
                if (!busy) return text;
                await Task.Delay(30);
            }
            return null;
        }

        static DateTime Stamp() { try { return File.GetLastWriteTimeUtc(HotReload.StatusFile); } catch { return default; } }

        static string Kind(string text)
        {
            var parts = (text ?? "").Split('\n')[0].Trim().Split(' ');
            return parts.Length > 1 ? parts[1] : "";
        }

        static JObject Text(string text, bool error) => new JObject
        {
            ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = text } },
            ["isError"] = error,
        };

        static Task<T> Main<T>(Func<T> f, bool mark = true)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            // the call's work begins with its first main-thread job: from then on a reload says "cut off" instead of sending it again
            var o = request.Value.c is HttpListenerContext rc && open.TryGetValue(rc, out var x) ? x : null;
            onMain.Enqueue(() =>
            {
                if (closing && mark && o != null && !o.started) return;   // a reload is under way: a call not begun waits for its 503 and is sent again
                if (mark && o != null) o.started = true;
                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); }
                var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000 / System.Diagnostics.Stopwatch.Frequency;
                if (ms > SlowMs && o != null) FlexLog.Log($"[flexlab] the `{o.name}` call held Unity for {ms} ms");
            });
            return tcs.Task;
        }
    }
}
