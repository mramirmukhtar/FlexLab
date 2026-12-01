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
        static readonly System.Threading.SemaphoreSlim oneCheck = new(1, 1);   // checks run one after another, not "already running"
        static DateTime lastRunStamp;
        const string PortKey = "FlexLab.AgentMcp.Port", TokenKey = "FlexLab.AgentMcp.Token";

        static AgentMcp()
        {
            EditorApplication.update += () => { while (onMain.TryDequeue(out var a)) try { a(); } catch (Exception e) { Debug.LogException(e); } };
            // a `play` call waiting for Play keeps its request's socket over the reload (before the server closes it)
            AssemblyReloadEvents.beforeAssemblyReload += () =>
            {
                try { AgentPlay.BeforeReload(); } catch (Exception e) { Debug.LogException(e); }
                try { AgentCompile.BeforeReload(); } catch (Exception e) { Debug.LogException(e); }   // a `run` waiting for saved scripts
                try { AgentPermission.BeforeReload(); AgentTests.BeforeReload(); } catch (Exception e) { Debug.LogException(e); }   // waiting permission cards, a test run
                Stop();
            };
            EditorApplication.quitting += Stop;
            // after a script reload the same address comes back, so an agent that is working keeps its tools
            if (SessionState.GetInt(PortKey, 0) > 0) Start();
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
            token = SessionState.GetString(TokenKey, "");
            if (token.Length == 0) { token = Guid.NewGuid().ToString("N"); SessionState.SetString(TokenKey, token); }
            int saved = SessionState.GetInt(PortKey, 0);
            for (int i = 0; i < 20 && http == null; i++)
            {
                var p = i == 0 && saved > 0 ? saved : UnityEngine.Random.Range(47000, 49000);
                try { var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/"); h.Start(); http = h; port = p; SessionState.SetInt(PortKey, p); }
                catch { }
            }
            if (http != null) Listen(http);
        }

        static void Stop() { try { http?.Close(); } catch { } http = null; port = 0; }

        static async void Listen(HttpListener h)
        {
            while (h.IsListening)
            {
                HttpListenerContext c;
                try { c = await h.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => Serve(c));
            }
        }

        static async Task Serve(HttpListenerContext c)
        {
            try
            {
                // only the agent FlexLab started: the address carries its secret; a web page (it sends an Origin) is turned away
                if (!string.IsNullOrEmpty(c.Request.Headers["Origin"])) { c.Response.StatusCode = 403; c.Response.Close(); return; }
                if (c.Request.Url.AbsolutePath == "/hook/" + token) { await Hook(c); return; }
                if (c.Request.Url.AbsolutePath != "/mcp/" + token) { c.Response.StatusCode = 403; c.Response.Close(); return; }
                if (c.Request.HttpMethod != "POST") { c.Response.StatusCode = 405; c.Response.Close(); return; }   // no server-sent stream
                string body;
                using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();
                var req = JObject.Parse(body);
                var id = req["id"];
                if (id == null) { c.Response.StatusCode = 202; c.Response.Close(); return; }   // a notification
                var method = (string)req["method"];
                request.Value = (c, id);
                JToken result = method switch
                {
                    "initialize" => new JObject
                    {
                        ["protocolVersion"] = (string)req["params"]?["protocolVersion"] ?? "2025-03-26",
                        ["capabilities"] = new JObject { ["tools"] = new JObject() },
                        ["serverInfo"] = new JObject { ["name"] = "flexlab", ["version"] = "1" },
                    },
                    "tools/list" => new JObject { ["tools"] = Tools() },
                    "tools/call" => await Call((string)req["params"]?["name"], req["params"]?["arguments"] as JObject ?? new JObject()),
                    "ping" => new JObject(),
                    _ => null,
                };
                var reply = new JObject { ["jsonrpc"] = "2.0", ["id"] = id };
                if (result != null) reply["result"] = result;
                else reply["error"] = new JObject { ["code"] = -32601, ["message"] = "no method " + method };
                var bytes = Encoding.UTF8.GetBytes(reply.ToString(Newtonsoft.Json.Formatting.None));
                c.Response.ContentType = "application/json";
                c.Response.ContentLength64 = bytes.Length;
                await c.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
                c.Response.Close();
            }
            catch (Exception e) { try { c.Response.StatusCode = 500; c.Response.Close(); } catch { } Debug.LogWarning("[live] FlexLab AI tools: " + e.Message); }
        }

        /// The command Claude Code runs before each file edit (a PreToolUse hook): it asks this editor whether another chat is
        /// changing that file right now. curl is on macOS and on Windows 10+.
        public static string HookCommand()
        {
            Start();
            AgentGate.WarmUp();
            return port > 0 ? $"curl -s -m 5 -X POST -H \"Content-Type: application/json\" --data-binary @- http://127.0.0.1:{port}/hook/{token}" : null;
        }

        // which chat is changing which file now: two chats never edit one file at the same time; a chat's files are let go when it finishes
        // a short lease, not the whole request: from a chat's write until a few seconds after it (each write renews it) — enough
        // that two chats never write one file at once, and a chat that only waits holds nothing (two waiting chats can't block each other)
        const double LeaseSeconds = 15;
        static readonly System.Collections.Generic.Dictionary<string, (string chat, DateTime until)> claims = new();   // full path → chat, lease end
        static bool Live((string chat, DateTime until) c) => c.until > DateTime.UtcNow;
        public static void Release(string chat) { lock (claims) foreach (var k in claims.Where(kv => kv.Value.chat == chat).Select(kv => kv.Key).ToList()) claims.Remove(k); LiveSession.AgentFilesChanged(); }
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

        /// After the agent saves a .cs in Play: wait for the hot compile of that file (up to 3 s) and give its errors back with the write.
        static double compileAt;
        static void CompileSoon()
        {
            bool first = compileAt == 0;
            compileAt = EditorApplication.timeSinceStartup + 1.5;   // each new save moves it on: a multi-file edit compiles once
            if (!first) return;
            void Tick()
            {
                if (EditorApplication.timeSinceStartup < compileAt) return;
                EditorApplication.update -= Tick; compileAt = 0;
                if (!EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling) AssetDatabase.Refresh();
            }
            EditorApplication.update += Tick;
        }

        static async Task<string> AfterWrite(JObject ev)
        {
            var fp = (string)ev["tool_input"]?["file_path"];
            if (fp != null && (fp.EndsWith(".shader") || fp.EndsWith(".hlsl") || fp.EndsWith(".cginc"))) return await Main(() => ShaderErrors(fp));
            if (fp == null || !fp.EndsWith(".cs")) return "";
            var full = Path.GetFullPath(fp);
            // outside Play: start compiling a moment after the last save, while the agent goes on writing (the next run finds it done)
            // (no background compile here: it raced the agent's next writes; run compiles saved scripts itself and the gate stops broken ones)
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

        static async Task Hook(HttpListenerContext c)
        {
            string body;
            using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();
            var ev = JObject.Parse(body);
            if ((string)ev["hook_event_name"] == "PostToolUse") { await Answer(c, await AfterWrite(ev)); return; }
            var session = (string)ev["session_id"] ?? "";
            var cwd = (string)ev["cwd"] ?? Directory.GetCurrentDirectory();
            // the files this call writes: an edit tool's file, or the project files a shell command writes (sed -i, a script, > …)
            var files = new System.Collections.Generic.List<string>();
            if ((string)ev["tool_input"]?["file_path"] is string fp) files.Add(fp);
            else if ((string)ev["tool_input"]?["notebook_path"] is string np) files.Add(np);
            else if ((string)ev["tool_input"]?["command"] is string cmd && System.Text.RegularExpressions.Regex.IsMatch(cmd, @"sed\s+-i|perl\s+-[a-z]*i|python|(?<![0-9&])>>?\s*(?!/dev/null|&)\S|\btee\b|<<|\bmv\b|\bcp\b|\brm\b"))
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(cmd, @"(?:[\w./~-]*/)?(?:Assets|Packages|ProjectSettings)/[^\s'"";|&<>()]+\.\w+"))
                    try { files.Add(Path.IsPathRooted(m.Value) ? m.Value : Path.Combine(cwd, m.Value)); } catch { }   // command text: Windows throws on odd characters
            string reply = "";   // nothing: the call goes ahead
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
                    else if (me != null)
                    {
                        bool fresh = !claims.TryGetValue(full, out var was) || !Live(was);
                        claims[full] = (me, DateTime.UtcNow.AddSeconds(LeaseSeconds));
                        if (fresh) onMain.Enqueue(LiveSession.AgentFilesChanged);
                    }
                }
                var note = $"[live] FlexLab AI edit {Path.GetFileName(full)}: chat {me ?? "?"} " + (reply.Length > 0 ? "refused (another chat holds it)" : "allowed");
                if (reply.Length > 0 && me != null) { var waiter = me; var holderChat = other; var f = full; onMain.Enqueue(() => LiveAgent.WaitFor(waiter, holderChat, f)); }
                onMain.Enqueue(() => Debug.Log(note));
            }
            // outside Play a .cs reaches the disk only if it compiles (AgentGate)
            if (reply.Length == 0) reply = await AgentGate.Check(ev) ?? "";
            var bytes = Encoding.UTF8.GetBytes(reply);
            c.Response.ContentType = "application/json"; c.Response.ContentLength64 = bytes.Length;
            await c.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            c.Response.Close();
        }

        static JArray Tools() => new JArray
        {
            new JObject
            {
                ["name"] = "run",
                ["_meta"] = new JObject { ["anthropic/alwaysLoad"] = true },
                ["description"] = "Run C# lines in the open Unity game (in Play) or editor, like `unity command flexlab run`: code just saved is applied first " +
                    "(outside Play it waits for Unity to compile the saved scripts and says how it went; no separate wait needed); " +
                    "`yield return` waits (seconds of game time, Hot.Until, Hot.Step); Hot.* helpers. Returns the result text and the screenshots the check took, as images. " +
                    "Without code: `recheck:true` reruns the kept checks, `play:\"on\"|\"off\"|\"restart\"` changes Play, nothing else gives the last code edit's outcome (OK / ERROR with the compile errors / RESTART) and whether the game is in Play.",
                ["inputSchema"] = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["code"] = new JObject { ["type"] = "string", ["description"] = "C# lines, like a method body" },
                        ["file"] = new JObject { ["type"] = "string", ["description"] = "or a path to a file with these lines" },
                        ["fresh"] = new JObject { ["type"] = "boolean", ["description"] = "put the scene back to the savepoint (Hot.Save) before running; the first fresh run takes the savepoint" },
                        ["name"] = new JObject { ["type"] = "string", ["description"] = "keep this check under a name for this Play, so `run {recheck:true}` can rerun it" },
                        ["play"] = new JObject { ["type"] = new JArray("boolean", "string"), ["description"] = "true (with code, outside Play): enter Play and run the check there; the game stays on (paused between checks) so the .cs edits you save next apply in it in about half a second; FlexLab leaves this Play when your request ends — no need to turn it off. " +
                            "\"on\" | \"off\" | \"restart\" without code: enter, leave or restart Play; answers once the first frames have run (or the editor is back, scripts recompiled), with the console errors on the way; restart is a fresh start, the game's state is not kept. \"restart\" with code: restart, then run the check on the fresh game" },
                        ["recheck"] = new JObject { ["type"] = "boolean", ["description"] = "rerun the checks kept by name (all, or `names`) against the current code, each as it was run; one table of their Hot.Expect rows, marking rows that changed since the previous run" },
                        ["names"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "with recheck: check names; all when left out" },
                        ["confirm"] = new JObject { ["type"] = "boolean", ["description"] = "required for code that deletes or overwrites project data (assets, files, a new scene) — only when the person asked for it" },
                        ["tests"] = new JObject { ["type"] = "string", ["enum"] = new JArray("editmode", "playmode"), ["description"] = "instead of code: run the project's Unity tests (Test Runner) and get passed/failed/skipped, each failure's message and first stack line; `filter`: a namespace, class or test (\"MyGame.Tests.InventoryTests\")" },
                        ["filter"] = new JObject { ["type"] = "string", ["description"] = "with tests: only tests whose full name starts with this" },
                    },
                },
            },
            new JObject   // Claude Code's --permission-prompt-tool when full access is off: a card in the chat (AgentPermission)
            {
                ["name"] = AgentPermission.Tool,
                ["description"] = "Used by Claude Code itself to ask the person for permission; don't call it.",
                ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = new JObject { ["tool_name"] = new JObject { ["type"] = "string" }, ["input"] = new JObject { ["type"] = "object" }, ["tool_use_id"] = new JObject { ["type"] = "string" } } },
            },
            Tool("api", "The project's own C# types as cards: namespace, base and interfaces, public and [SerializeField] members with signatures, " +
                "/// docs and file:line, derived types, scene objects that carry it. Includes classes changed or added in Play. " +
                "Or `find`: one type's or member's declaration and body. Use it to learn a class's API before using or extending it.",
                new JObject
                {
                    ["types"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" }, ["description"] = "type names, e.g. [\"GunTool\",\"HeldTool\"]" },
                    ["members"] = new JObject { ["type"] = "string", ["enum"] = new JArray("public", "all"), ["description"] = "public (default: public, protected and [SerializeField]) or all" },
                    ["find"] = new JObject { ["type"] = "string", ["description"] = "a type or member name (\"Fire\", \"GunTool.Fire\"): its signature, file:line and body" },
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
            Tool("probe", "Spatial questions answered by the scene's physics (Edit mode or Play; triggers and moving bodies skipped). rays: what each ray hits " +
                "(object, point, normal, distance), how far that surface stays flat left/right/up/down (sampled), the floor below, free room in front. " +
                "surfaces: walls or floors with a clear flat area of at least minW×minH, nearest first, with centre, normal, size, floor in front. " +
                "Use it to place or check things in the level (a portal on a wall, a spawn point on a floor) by measurement.",
                new JObject
                {
                    ["rays"] = new JObject { ["type"] = "array", ["description"] = "[{from:[x,y,z], dir:[x,y,z], max:50, below:3, front:10}]", ["items"] = new JObject { ["type"] = "object" } },
                    ["surfaces"] = new JObject { ["type"] = "object", ["description"] = "{minW:1.2, minH:2, facing:\"wall\"|\"floor\"|\"any\", standable:true, near:[x,y,z], within:30, limit:12}" },
                }),
            Tool("help", "FlexLab's rules on one topic, on demand (the core rules list the topics). Read a topic before the work it covers. " +
                "Without `topic`: the list of topics.",
                new JObject { ["topic"] = new JObject { ["type"] = "string", ["description"] = "a topic from the core rules' list (several: comma-separated)" } }),
            Tool("pausepoint", "A breakpoint that reads without editing (Play only): puts a probe before the statement at file:line — in memory, the file on disk " +
                "is never changed — and answers when the game reaches it, with the parameters, locals assigned there, the fields of `this`, the watch values, " +
                "the call path and the frame. The probe goes after `hits` hits (default 1) or `timeout` s of game time (default 20; then it says the line " +
                "wasn't reached). A line without a statement (comment, brace) takes the next statement and says so. `run`: a check run meanwhile to drive the " +
                "game there (hold a key). A .cs edit you save replaces the probed version. action list/clear: probes set and what they caught.",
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

        static JObject Tool(string name, string description, JObject properties) => new JObject
        {
            ["name"] = name,
            ["_meta"] = new JObject { ["anthropic/alwaysLoad"] = true },
            ["description"] = description,
            ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = properties },
        };

        static async Task<JObject> Call(string name, JObject a)
        {
            if (name == AgentPermission.Tool) { var (pc, pid) = request.Value; return await AgentPermission.Request(a, pc, pid); }
            // Unity's main thread stuck (a modal dialog, a long import): say so instead of hanging
            var alive = Main(() => true);
            if (await Task.WhenAny(alive, Task.Delay(20000)) != alive)
                return Text("Unity's editor hasn't answered for 20 s — a dialog may be open in Unity, or a long import or compile is running. " +
                    "Ask the person to look at the Unity window (close the dialog), then call again.", true);
            if (name == "pausepoint") { var (ppText, ppError) = await AgentProbePoint.Run(a); return Text(ppText, ppError); }
            if (Query(name) is Func<JObject, string> query) return Text(await Main(() => { try { return query(a); } catch (Exception e) { return $"{name} failed: {e.GetType().Name}: {e.Message}"; } }), false);
            if (name != "run") return Text("no tool " + name, true);
            if ((bool?)a["recheck"] == true) return await Recheck((a["names"] as JArray)?.Select(x => (string)x).ToArray());
            if (a["tests"] != null) { var (tc, tid) = request.Value; return await AgentTests.Run(a, tc, tid); }   // the project's Unity tests (AgentTests)
            var code = (string)a["code"];
            if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrEmpty((string)a["file"])) code = File.ReadAllText(Path.GetFullPath((string)a["file"]));
            // play: true, or a Play state "on" | "off" | "restart"
            var playArg = a["play"];
            string playState = playArg == null || playArg.Type == JTokenType.Null ? null
                : playArg.Type == JTokenType.Boolean ? ((bool)playArg ? "on" : null) : ((string)playArg).Trim().ToLowerInvariant();
            if (playState == "true" || playState == "false" || playState == "") playState = playState == "true" ? "on" : null;
            if (playState != null && playState != "on" && playState != "off" && playState != "restart")
                return Text($"play: \"{playArg}\" — use true, \"on\", \"off\" or \"restart\"", true);
            if (string.IsNullOrWhiteSpace(code))
            {
                if (playState != null) { var (c, id) = request.Value; return await await Main(() => AgentPlay.Start(playState, c, id)); }
                return Text(await Main(() => HotReload.StatusText() + (EditorApplication.isPlaying ? "playing: yes" : "playing: no")), false);
            }
            if (playState == "off") return Text("play: \"off\" takes no code — leave Play with run {play:\"off\"}, then run the code", true);
            bool restart = playState == "restart";
            a = (JObject)a.DeepClone(); a.Remove("play"); if (playState != null) a["play"] = true;
            // code that deletes or overwrites project data runs only when confirmed (the agent says what goes)
            var risky = System.Text.RegularExpressions.Regex.Matches(code, @"AssetDatabase\.(DeleteAsset|DeleteAssets|MoveAssetToTrash)|\bFile\.Delete|\bDirectory\.Delete|FileUtil\.Delete\w*|DestroyImmediate\s*\([^;]*,\s*true\s*\)|EditorSceneManager\.NewScene|PrefabUtility\.UnpackPrefabInstance")
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value).Distinct().ToList();
            if (risky.Count > 0 && (bool?)a["confirm"] != true)
                return Text("Not run: this code deletes or overwrites project data (" + string.Join(", ", risky) + "). If the person asked for that, run it again with confirm: true " +
                    "and say in your answer exactly what was removed or replaced; otherwise do it without deleting.", true);
            // outside Play: scripts just saved are compiled first (over a script reload, if one comes)
            var (c0, id0) = request.Value;
            var (early, note) = await AgentCompile.BeforeRun(c0, id0, a);
            if (early != null) return early;
            // play:"restart" in Play: a fresh Play, then the check
            if (restart && c0 != null && await Main(() => EditorApplication.isPlaying))
                return await await Main(() => AgentPlay.StartRun(a, c0, id0, note, state: "restart"));
            // play:true outside Play: into Play, the check, out again (over the script reload entering Play brings)
            if ((bool?)a["play"] == true && c0 != null && !await Main(() => EditorApplication.isPlayingOrWillChangePlaymode))
                return await await Main(() => AgentPlay.StartRun(a, c0, id0, note));
            // in Play, an edit that can't apply to the running game (a changed base class, an edited generic class, new struct fields…):
            // restart Play first and run the check on the fresh game — the agent doesn't have to notice it
            // (once per such edit: its status line carries its time, so the same one never restarts twice)
            // the person postponed that restart: no restart now, the prompt comes back once and the result says the game runs old code
            var postponed = c0 != null ? await Main(RestartPrompt.AgentRun) : null;
            if (postponed == null && c0 != null && await Main(() => EditorApplication.isPlaying && HotReload.StatusText().Split('\n')[0] is var st && st.Contains(" RESTART ")
                    && st != SessionState.GetString("FlexLab.Live.RestartedFor", "")))
            {
                var why = await Main(() => { var st = HotReload.StatusText().Split('\n')[0]; SessionState.SetString("FlexLab.Live.RestartedFor", st); return st.Trim(); });
                return await await Main(() => AgentPlay.StartRun(a, c0, id0, "FlexLab restarted Play first — the last edit can't apply to the running game: " + why, state: "restart"));
            }
            await oneCheck.WaitAsync();
            try { return AgentCompile.WithNote(AgentCompile.WithNote(await RunCheck(code, (bool?)a["fresh"] ?? false, (string)a["name"]), note), postponed); } finally { oneCheck.Release(); }
        }

        // run {recheck:true}: the kept checks again, resumed and paused like a run
        static async Task<JObject> Recheck(string[] names)
        {
            await oneCheck.WaitAsync();
            try
            {
                await Settle(30);
                await Main(() => { if (EditorApplication.isPlaying && EditorApplication.isPaused && SessionState.GetBool(PausedKey, false)) { EditorApplication.isPaused = false; SessionState.SetBool(PausedKey, false); } return true; });
                var all = await Main(() => HotReload.RecheckAsync(names)); var text = await all;
                await Main(() => { if (EditorApplication.isPlaying && !EditorApplication.isPaused && SessionState.GetBool(AgentPlay.AgentPlayKey, false)) { EditorApplication.isPaused = true; SessionState.SetBool(PausedKey, true); } return true; });
                return Text(text, false);
            }
            finally { oneCheck.Release(); }
        }

        /// A tool call from the editor itself (a `run` carried over a script reload is run again here).
        internal static Task<JObject> CallTool(string name, JObject args) => Call(name, args);
        internal static Task<T> OnMain<T>(Func<T> f) => Main(f);

        // the HTTP request a tool call came in (`run {play}` answers it itself when scripts reload in between)
        static readonly System.Threading.AsyncLocal<(HttpListenerContext c, JToken id)> request = new();

        // tools that read the project on the main thread and answer with text
        static Func<JObject, string> Query(string name) => name switch
        {
            "api" => AgentApi.Run,
            "inspect" => AgentInspect.Run,
            "probe" => AgentProbe.Run,
            "help" => AgentHelp.Run,
            _ => null,
        };

        static async Task<JObject> RunCheck(string code, bool fresh = false, string checkName = null)
        {
            // code just saved is applied first; a new outcome of that edit that isn't OK comes on top
            var status = await Settle(30);
            var stamp = Stamp();
            var edit = status == null ? "code: still applying the last edit after 30 s — this check ran on the previous code\n"
                     : stamp != lastRunStamp && Kind(status) != "OK" ? "code: " + status.Trim() + "\n\n" : "";
            lastRunStamp = stamp;
            // the Play FlexLab AI entered stands paused between its checks (no game running while the model thinks): a check resumes it
            await Main(() => { if (EditorApplication.isPlaying && EditorApplication.isPaused && SessionState.GetBool(PausedKey, false)) { EditorApplication.isPaused = false; SessionState.SetBool(PausedKey, false); } return true; });
            var run = await Main(() => HotReload.RunAsync(code, fresh, checkName));
            var check = await run;
            await Main(() =>
            {
                if (EditorApplication.isPlaying && !EditorApplication.isPaused && SessionState.GetBool(AgentPlay.AgentPlayKey, false))
                { EditorApplication.isPaused = true; SessionState.SetBool(PausedKey, true); }
                return true;
            });
            var text = edit + check.TrimEnd() + (string.IsNullOrWhiteSpace(checkName) ? ""
                                                                              : $"\nkept as '{checkName.Trim()}' — `run {{recheck:true}}` reruns it");
            // every row passes: say so plainly, and what counts as proof
            var all = System.Text.RegularExpressions.Regex.Match(check, @"Checks: (\d+)/(\d+) pass");
            if (all.Success && all.Groups[1].Value == all.Groups[2].Value && all.Groups[1].Value != "0")
                text += $"\nall {all.Groups[1].Value} requirements pass — values the request named, read back, are the proof; a look check is only for requests about the look.";
            var result = Text(text, Kind(check) == "ERROR");
            var images = await Main(() => Pictures(text));
            foreach (var img in images) ((JArray)result["content"]).Add(new JObject { ["type"] = "image", ["data"] = img, ["mimeType"] = "image/jpeg" });
            return result;
        }

        const string PausedKey = "FlexLab.Live.PausedBetweenChecks";

        // the check's pictures for the reply: the sheet of all its shots if there is one, else up to three shots
        static string[] Pictures(string text)
        {
            var lines = text.Split('\n').Select(l => l.Trim()).ToList();
            var sheet = lines.Where(l => l.StartsWith("sheet: ")).Select(l => l.Substring(7).Split(" (")[0]).FirstOrDefault();
            var files = sheet != null ? new[] { sheet } : lines.Where(l => l.StartsWith("shot: ")).Select(l => l.Substring(6)).Take(3).ToArray();
            return files.Where(File.Exists).Select(f =>
            {
                var t = new Texture2D(2, 2);
                try
                {
                    if (!t.LoadImage(File.ReadAllBytes(f))) return null;
                    if (t.width > 1280)
                    {   // smaller for the model: the same picture at most 1280 wide
                        int w = 1280, h = Mathf.RoundToInt(t.height * 1280f / t.width);
                        var rt = RenderTexture.GetTemporary(w, h); Graphics.Blit(t, rt); var was = RenderTexture.active; RenderTexture.active = rt;
                        var s = new Texture2D(w, h, TextureFormat.RGB24, false); s.ReadPixels(new Rect(0, 0, w, h), 0, 0); s.Apply();
                        RenderTexture.active = was; RenderTexture.ReleaseTemporary(rt); UnityEngine.Object.DestroyImmediate(t); t = s;
                    }
                    return Convert.ToBase64String(t.EncodeToJPG(85));
                }
                finally { UnityEngine.Object.DestroyImmediate(t); }
            }).Where(x => x != null).ToArray();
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

        static Task<T> Main<T>(Func<T> f)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            onMain.Enqueue(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
            return tcs.Task;
        }
    }
}
