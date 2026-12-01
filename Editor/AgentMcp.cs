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
    /// open a picture; `status` — the last code edit's outcome. Only this machine can reach it; it lives as long as the editor.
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
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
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
        static async Task<string> AfterWrite(JObject ev)
        {
            var fp = (string)ev["tool_input"]?["file_path"];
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
                ["description"] = "Run C# lines in the open Unity game (in Play) or editor, like `unity command flexlab run`: code just saved is applied first; " +
                    "`yield return` waits (seconds of game time, Hot.Until, Hot.Step); Hot.* helpers. Returns the result text and the screenshots the check took, as images.",
                ["inputSchema"] = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["code"] = new JObject { ["type"] = "string", ["description"] = "C# lines, like a method body" },
                        ["file"] = new JObject { ["type"] = "string", ["description"] = "or a path to a file with these lines" },
                    },
                },
            },
            new JObject
            {
                ["name"] = "status",
                ["_meta"] = new JObject { ["anthropic/alwaysLoad"] = true },
                ["description"] = "The outcome of the last code edit (OK / ERROR with the compile errors / RESTART), whether the game is in Play.",
                ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = new JObject() },
            },
        };

        static async Task<JObject> Call(string name, JObject a)
        {
            if (name == "status") return Text(await Main(() => HotReload.StatusText() + (EditorApplication.isPlaying ? "playing: yes" : "playing: no")), false);
            if (name != "run") return Text("no tool " + name, true);
            var code = (string)a["code"];
            if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrEmpty((string)a["file"])) code = File.ReadAllText(Path.GetFullPath((string)a["file"]));
            if (string.IsNullOrWhiteSpace(code)) return Text("code or file is required", true);
            await oneCheck.WaitAsync();
            try { return await RunCheck(code); } finally { oneCheck.Release(); }
        }

        static async Task<JObject> RunCheck(string code)
        {
            // code just saved is applied first; a new outcome of that edit that isn't OK comes on top
            var status = await Settle(30);
            var stamp = Stamp();
            var edit = status == null ? "code: still applying the last edit after 30 s — this check ran on the previous code\n"
                     : stamp != lastRunStamp && Kind(status) != "OK" ? "code: " + status.Trim() + "\n\n" : "";
            lastRunStamp = stamp;
            var run = await Main(() => HotReload.RunAsync(code));
            var check = await run;
            var text = edit + check;
            var result = Text(text, Kind(check) == "ERROR");
            var images = await Main(() => Pictures(text));
            foreach (var img in images) ((JArray)result["content"]).Add(new JObject { ["type"] = "image", ["data"] = img, ["mimeType"] = "image/jpeg" });
            return result;
        }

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
