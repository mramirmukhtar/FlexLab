using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

/// Keeps FlexLab's tools answering while Unity reloads scripts (its server in the editor is gone for a few seconds then).
/// Two ways to run, both built and started by McpRelay.cs on the Mono inside the Unity install:
/// - `--front <port> <inner port> <editor pid>`: holds the project's tools address (the port every agent knows) for as long as the
///   editor runs, and passes each request on to the editor's server behind it. A request that can't get through while Unity reloads
///   waits and goes when the server is back, so any agent on the plain address (an open Claude Code chat, Cursor, Codex…) never
///   sees a reload. Ends with the editor.
/// - `<address> [<mcp.json>]`: a stdio MCP server for one agent process (Claude Desktop, FlexLab AI's chats) doing the same, for
///   agents that only start programs. With the project's Library/FlexLabLive/mcp.json it follows FlexLab's port when that moves
///   (another program took it while Unity restarted): the agent's config keeps the old address, the relay reads the new one.
/// Plain sockets towards Unity, not WebRequest: a request lost in a reload must be ended from outside, and a WebRequest can't be.
static class McpRelay
{
    static string host = "127.0.0.1", bootPath, cfg; static int port;
    static Stream stdout;
    static readonly UTF8Encoding utf8 = new UTF8Encoding(false);
    static int waitSeconds = 60;   // the longest a message waits for Unity to come back
    static int editorPid; static volatile bool editorGone; static bool front;

    class Waiting { public bool carried, hook; public long staleAt; public volatile bool lost, silent; }
    static readonly List<Waiting> waiting = new List<Waiting>();

    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--ping") { Console.Out.WriteLine("ok"); return 0; }   // FlexLab's start-up check
        if (args.Length == 4 && args[0] == "--front") return Front(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]));
        var u = new Uri(args[0]); host = u.Host; port = u.Port; bootPath = u.AbsolutePath + "/boot";
        if (args.Length >= 2) cfg = args[1];
        new Thread(Watch) { IsBackground = true }.Start();
        stdout = Console.OpenStandardOutput();
        var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
        string line;
        while ((line = stdin.ReadLine()) != null)   // the agent closed it: the end
            if (line.Trim().Length > 0) { var l = line; new Thread(() => { int st; Out(Handle(l, u.PathAndQuery, out st)); }) { IsBackground = true }.Start(); }
        return 0;
    }

    // ---- the front ----

    static readonly string frontBoot = Guid.NewGuid().ToString("N");

    static int Front(int publicPort, int innerPort, int pid)
    {
        port = innerPort; editorPid = pid; waitSeconds = 600; front = true;   // a long compile of a big project still goes through
        HttpListener h = null;
        for (var until = DateTime.UtcNow.AddSeconds(4); ; Thread.Sleep(200))
        {   // the front of the editor's last run may still be letting go of the port
            try { h = new HttpListener(); h.Prefixes.Add("http://127.0.0.1:" + publicPort + "/"); h.Start(); break; }
            catch { try { h.Close(); } catch { } if (DateTime.UtcNow > until) return 2; }
        }
        new Thread(() =>
        {
            while (Alive(editorPid)) Thread.Sleep(500);
            editorGone = true;   // waiting requests end with "Unity was closed"
            Thread.Sleep(1500);
            Environment.Exit(0);
        }) { IsBackground = true }.Start();
        new Thread(Watch) { IsBackground = true }.Start();
        for (;;)
        {
            HttpListenerContext c;
            try { c = h.GetContext(); } catch { if (editorGone) return 0; Thread.Sleep(50); continue; }
            new Thread(() => Serve(c)) { IsBackground = true }.Start();
        }
    }

    static bool Alive(int pid) { try { return !Process.GetProcessById(pid).HasExited; } catch { return false; } }

    static void Serve(HttpListenerContext c)
    {
        try
        {
            var q = c.Request;
            // only agents on this computer that know the address: a web page (it sends an Origin) is turned away
            if (!string.IsNullOrEmpty(q.Headers["Origin"])) { Reply(c, 403, ""); return; }
            var path = q.RawUrl; var abs = q.Url.AbsolutePath;
            if (q.HttpMethod == "GET" && abs == "/flexlab-front") { Reply(c, 200, "flexlab-front " + editorPid); return; }   // the editor's check
            // a stdio relay behind this front sees no restarts: the front itself never goes away during a reload
            if (q.HttpMethod == "GET" && abs.EndsWith("/boot")) { Reply(c, 200, frontBoot); return; }
            string body; using (var r = new StreamReader(q.InputStream, utf8)) body = r.ReadToEnd();
            int status;
            if (q.HttpMethod == "POST" && abs.StartsWith("/mcp/"))
            {
                if (bootPath == null) bootPath = abs + "/boot";   // the editor's restarts are seen by its own boot id
                var reply = Handle(body, path, out status);
                Reply(c, status, reply ?? "");
                return;
            }
            // a file edit's or a shell command's hook while Unity's server is away (a script reload): answered here at once, the edit
            // goes ahead (the agent waits for this answer); a PostToolUse is queued for Unity's bookkeeping (Rewind) when it is back
            var hookEvent = abs.Contains("/hook/") && !abs.Contains("/ctx/") ? HookEvent(body) : null;
            // a hook (a message's, an edit's) is answered by Unity's server off its main thread; when that server stops answering at all
            // (a frozen Unity: a debugger break, a deadlock) a held hook would hold every Claude Code message in the project up to 21 min:
            // Watch ends it once Unity's boot answer has been silent for HookSilentSeconds, and the message or edit goes on
            bool isHook = abs.Contains("/hook/");
            if (isHook && bootPath == null) { var parts = abs.Split('/'); if (parts.Length > 2) bootPath = "/mcp/" + parts[2] + "/boot"; }
            // anything else (the context hooks, a GET the server refuses): passed on, waiting only while it can't connect
            var until = DateTime.UtcNow.AddSeconds(30);
            for (;;)
            {
                var w = isHook ? new Waiting { hook = true, staleAt = -1 } : null;
                try { string r; status = Post(q.HttpMethod, path, body, w, 0, out r); Reply(c, status, r); return; }
                catch
                {
                    if (hookEvent == "PreToolUse" || hookEvent == "PostToolUse") { Reply(c, 200, HookAway(hookEvent, body)); return; }
                    if (w != null && w.lost) { Reply(c, 200, ""); return; }   // Unity stopped answering: the message goes
                    if (DateTime.UtcNow > until || editorGone) { Reply(c, 503, ""); return; }
                    Thread.Sleep(250);
                }
            }
        }
        catch { try { c.Response.Abort(); } catch { } }
    }

    static string HookEvent(string body)
    {
        try { var m = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(body); return m.TryGetValue("hook_event_name", out var e) ? e as string : null; }
        catch { return null; }
    }

    // the front runs in the project's folder (started by the editor): the same files as FlexLab's (HookQueue.cs, UnityPhase.cs)
    static readonly object queueLock = new object();
    static string HookAway(string ev, string body)
    {
        if (ev != "PostToolUse") return "";
        try
        {
            var q = Path.Combine(Environment.CurrentDirectory, "Library", "FlexLabLive", "agent", "hook-queue.jsonl");
            lock (queueLock) { Directory.CreateDirectory(Path.GetDirectoryName(q)); File.AppendAllText(q, body.Replace("\r", "").Replace("\n", " ") + "\n"); }
        }
        catch { }
        var js = new JavaScriptSerializer();
        return "{\"hookSpecificOutput\":{\"hookEventName\":\"PostToolUse\",\"additionalContext\":" + js.Serialize("FlexLab: " + (Phase() ?? "Unity is reloading scripts") +
            ", so this write's checks (compile errors, removed serialized fields) were skipped. Go on; `run` compiles and gives the errors once Unity is back.") + "}}";
    }

    /// What Unity is busy with, from the editor's Library/FlexLabLive/phase.json ("Unity is compiling scripts — 12 s"), or null.
    static string Phase()
    {
        try
        {
            var f = Path.Combine(Environment.CurrentDirectory, "Library", "FlexLabLive", "phase.json");
            if (!File.Exists(f)) return null;
            var m = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(f));
            var p = m.TryGetValue("phase", out var x) ? x as string : null;
            if (string.IsNullOrEmpty(p)) return null;
            long since = Convert.ToInt64(m["since"]);
            var s = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - since) / 1000;
            return "Unity is " + p + " — " + Math.Max(0, s) + " s";
        }
        catch { return null; }
    }

    static void Reply(HttpListenerContext c, int status, string body)
    {
        var b = utf8.GetBytes(body ?? "");
        c.Response.StatusCode = status; c.Response.ContentType = "application/json"; c.Response.ContentLength64 = b.Length;
        if (b.Length > 0) c.Response.OutputStream.Write(b, 0, b.Length);
        c.Response.Close();
    }

    // ---- passing one JSON-RPC message on ----

    // one HTTP request on its own connection; an exception when it can't connect
    static int Post(string method, string p, string body, Waiting w, int timeoutMs, out string reply)
    {
        var tcp = new TcpClient(); reply = null;
        if (w != null) lock (waiting) waiting.Add(w);
        try
        {
            tcp.SendTimeout = 10000;
            if (!tcp.ConnectAsync(host, port).Wait(3000)) throw new IOException("connect timed out");   // a server going away can leave a connect hanging
            var b = utf8.GetBytes(body ?? "");
            var head = utf8.GetBytes(method + " " + p + " HTTP/1.1\r\nHost: " + host + ":" + port + "\r\nContent-Type: application/json\r\nAccept: application/json, text/event-stream\r\nContent-Length: " + b.Length + "\r\nConnection: close\r\n\r\n");
            var s = tcp.GetStream(); s.Write(head, 0, head.Length); s.Write(b, 0, b.Length); s.Flush();
            if (w != null) w.staleAt = 0;   // written: from here it waits for its answer
            var all = new MemoryStream(); var buf = new byte[16384]; int n;
            var dead = timeoutMs > 0 ? DateTime.UtcNow.AddMilliseconds(timeoutMs) : DateTime.MaxValue;
            int bodyAt = -1; long length = -1;
            for (;;)
            {   // wait in short steps: in Mono, closing a socket from another thread doesn't wake a blocked Read
                if (w != null && w.lost) throw new IOException("lost");
                if (DateTime.UtcNow > dead) throw new IOException("timed out");
                if (!tcp.Client.Poll(300000, SelectMode.SelectRead)) continue;
                if ((n = s.Read(buf, 0, buf.Length)) <= 0) break;   // the server closes when it has answered
                all.Write(buf, 0, n);
                // the answer is whole once Content-Length bytes are in: done, even if the connection stays open (on Windows a program
                // started meanwhile may hold a copy of Unity's end of it, and the close never comes)
                if (bodyAt < 0) Head(all, out bodyAt, out length);
                if (bodyAt >= 0 && length >= 0 && all.Length - bodyAt >= length) break;
            }
            var text = utf8.GetString(all.ToArray());
            int sp = text.IndexOf(' '), end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (sp < 0 || end < 0) throw new IOException("no answer");
            reply = text.Substring(end + 4);
            return int.Parse(text.Substring(sp + 1, 3));
        }
        finally { if (w != null) lock (waiting) waiting.Remove(w); tcp.Close(); }
    }

    // where the body starts and its Content-Length (-1 when not known yet / not given)
    static void Head(MemoryStream all, out int bodyAt, out long length)
    {
        bodyAt = -1; length = -1;
        var b = all.GetBuffer(); int len = (int)all.Length;
        for (int i = 3; i < len; i++)
            if (b[i] == '\n' && b[i - 1] == '\r' && b[i - 2] == '\n' && b[i - 3] == '\r') { bodyAt = i + 1; break; }
        if (bodyAt < 0) return;
        foreach (var line in Encoding.ASCII.GetString(b, 0, bodyAt).Split('\n'))
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) && long.TryParse(line.Substring(15).Trim(), out var l)) length = l;
    }

    // Unity's server after a script reload is a new one (a new boot id). A request sent before and still unanswered may have been
    // lost with the old one: 10 s after the new server is seen it ends with a clear error instead of waiting for good.
    // Never sent again — it may have begun.
    const int HookSilentSeconds = 10;
    static void Watch()
    {
        string last = null; long heard = DateTime.UtcNow.Ticks;
        for (;;)
        {
            string now = null;
            var bp = bootPath;
            if (bp != null) try { string r; if (Post("GET", bp, null, null, 1000, out r) == 200) now = r.Trim(); } catch { }
            var t = DateTime.UtcNow.Ticks;
            // FlexLab's server isn't on this port (any more): its port moved. Calls written to the old one get no answer from there.
            if (string.IsNullOrEmpty(now) && Repoint()) lock (waiting) foreach (var w in waiting) if (w.staleAt == 0) w.lost = true;
            if (!string.IsNullOrEmpty(now) || bp == null) heard = t;
            lock (waiting)
            {
                // a call that waits over a reload on purpose (run, permission, input) still ends once Unity hasn't answered at all for
                // 2 minutes (a port left taken on Windows, a hung editor), instead of the client's 15-minute timeout
                if (t - heard > TimeSpan.TicksPerSecond * 120) foreach (var w in waiting) if (w.staleAt == 0) { w.silent = true; w.lost = true; }
                if (t - heard > TimeSpan.TicksPerSecond * HookSilentSeconds) foreach (var w in waiting) if (w.hook) w.lost = true;
                if (!string.IsNullOrEmpty(now) && last != null && now != last)
                    foreach (var w in waiting) if (!w.carried && w.staleAt == 0) w.staleAt = t;
                foreach (var w in waiting) if (w.staleAt > 0 && t - w.staleAt > TimeSpan.TicksPerSecond * 10 && !w.lost) { w.lost = true; }
                if (editorGone) foreach (var w in waiting) w.lost = true;
            }
            if (!string.IsNullOrEmpty(now)) last = now;
            Thread.Sleep(300);
        }
    }

    /// The answer to one message (null for a notification) and the status to give it.
    static string Handle(string line, string path, out int status)
    {
        status = 200;
        object id = null; string method = null, tool = null;
        try
        {
            var m = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(line);
            m.TryGetValue("id", out id); method = m.ContainsKey("method") ? m["method"] as string : null;
            if (m.TryGetValue("params", out var p) && p is Dictionary<string, object> pd && pd.TryGetValue("name", out var n))
            {
                tool = n as string;
                // compact mode: `call {name, arguments}` — the tool inside counts
                if (tool == "call" && pd.TryGetValue("arguments", out var ca) && ca is Dictionary<string, object> cad && cad.TryGetValue("name", out var cn)) tool = cn as string;
            }
        }
        catch { }
        // these may wait over a reload on purpose (FlexLab keeps their socket and answers from the new server): never cut
        bool carried = tool == "run" || tool == "permission" || tool == "input";
        var until = DateTime.UtcNow.AddSeconds(waitSeconds);
        for (;;)
        {
            var w = new Waiting { carried = carried, staleAt = -1 };
            try
            {
                string reply;
                var st = Post("POST", path, line, w, 0, out reply);   // no time limit: a permission card waits minutes
                // 503, or an empty 200 for a request that expects an answer: Unity stopped its server before the request reached
                // FlexLab (the listener closes what it still holds that way) — not begun, so send it again
                if (st == 503 || id != null && st == 200 && string.IsNullOrWhiteSpace(reply))
                {
                    if (editorGone) return Fail(id, method, "Unity was closed. Open the project in Unity and call again.");
                    if (DateTime.UtcNow > until) return Fail(id, method, "Unity is still reloading scripts after " + waitSeconds + " s" + Why() + ".");
                    Thread.Sleep(250); continue;
                }
                if (st >= 300 && st != 202) { if (!front) return Fail(id, method, "FlexLab's server in Unity answered " + st + "."); status = st; return reply; }   // the server's own refusal: as it is for an HTTP agent
                if (st == 202) status = 202;
                return string.IsNullOrWhiteSpace(reply) ? null : reply;
            }
            catch (Exception e)
            {
                if (editorGone) return Fail(id, method, "Unity was closed while this call was running. Open the project in Unity; look before calling it again.");
                if (w.silent) return Fail(id, method, "Unity hasn't answered at all for 2 minutes" + Why() + ", so this call was ended. Check that Unity isn't stuck; the call may have taken effect: look before calling it again.");
                if (w.lost) return Fail(id, method, "Unity reloaded scripts and this call's answer was lost. It may have taken effect: look before calling it again.");
                // written and then cut: it may have begun — not sent twice; not even connected: Unity is reloading, wait and send
                if (w.staleAt != -1 && method == "tools/call") return Fail(id, method, "Unity reloaded scripts while this call was running, so its answer was lost. It may have taken effect: look before calling it again.");
                if (DateTime.UtcNow > until) return Fail(id, method, "Unity hasn't answered for " + waitSeconds + " s (" + e.Message + ")" + Why() + ". Is the project open in Unity?");
                Repoint();
                Thread.Sleep(250);
            }
        }
    }

    // FlexLab's port as the project's mcp.json says now (stdio relay started with it); true when it moved and the relay follows it
    static long repointedAt;
    static bool Repoint()
    {
        if (cfg == null || front) return false;
        lock (queueLock)
        {
            if (DateTime.UtcNow.Ticks - repointedAt < TimeSpan.TicksPerSecond) return false;
            repointedAt = DateTime.UtcNow.Ticks;
            try
            {
                var m = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(cfg));
                int p = m.TryGetValue("port", out var x) ? Convert.ToInt32(x) : 0;
                if (p <= 0 || p == port) return false;
                Console.Error.WriteLine("[flexlab relay] FlexLab moved from port " + port + " to " + p + ": following it");
                port = p; return true;
            }
            catch { return false; }
        }
    }

    static string Why() { var p = front ? Phase() : null; return p == null ? "" : " (" + p + ")"; }

    static string Fail(object id, string method, string text)
    {
        if (id == null) return null;   // a notification: nobody waits
        var js = new JavaScriptSerializer();
        return "{\"jsonrpc\":\"2.0\",\"id\":" + js.Serialize(id) + (method == "tools/call"
            ? ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + js.Serialize(text) + "}],\"isError\":true}}"
            : ",\"error\":{\"code\":-32000,\"message\":" + js.Serialize(text) + "}}");
    }

    static void Out(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;   // 202: a notification taken
        var b = utf8.GetBytes(json.Replace("\r", "").Replace("\n", " ") + "\n");
        lock (stdout) { stdout.Write(b, 0, b.Length); stdout.Flush(); }
    }
}
