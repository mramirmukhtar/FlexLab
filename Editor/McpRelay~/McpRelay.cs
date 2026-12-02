using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

/// FlexLab AI's tools for one Claude Code process, as a stdio MCP server that passes every message on to FlexLab's server in the
/// Unity editor (argument: its address). While Unity reloads scripts that server is gone for a few seconds: a message that
/// can't connect waits and is sent when it is back, so no tool call fails because of a reload. Built and started by McpRelay.cs.
/// Plain sockets, not WebRequest: a request lost in a reload must be ended from outside, and a WebRequest can't be.
static class McpRelay
{
    static string host, path, bootPath; static int port;
    static Stream stdout;
    static readonly UTF8Encoding utf8 = new UTF8Encoding(false);
    const int WaitSeconds = 60;   // the longest a message waits for Unity to come back

    class Waiting { public bool carried; public long staleAt; public volatile bool lost; }
    static readonly List<Waiting> waiting = new List<Waiting>();

    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--ping") { Console.Out.WriteLine("ok"); return 0; }   // FlexLab's start-up check
        var u = new Uri(args[0]); host = u.Host; port = u.Port; path = u.PathAndQuery; bootPath = u.AbsolutePath + "/boot";
        new Thread(Watch) { IsBackground = true }.Start();
        stdout = Console.OpenStandardOutput();
        var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
        string line;
        while ((line = stdin.ReadLine()) != null)   // Claude Code closed it: the end
            if (line.Trim().Length > 0) { var l = line; new Thread(() => One(l)) { IsBackground = true }.Start(); }
        return 0;
    }

    // one HTTP request on its own connection; status 0 and an exception when it can't connect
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
            for (;;)
            {   // wait in short steps: in Mono, closing a socket from another thread doesn't wake a blocked Read
                if (w != null && w.lost) throw new IOException("lost");
                if (DateTime.UtcNow > dead) throw new IOException("timed out");
                if (!tcp.Client.Poll(300000, SelectMode.SelectRead)) continue;
                if ((n = s.Read(buf, 0, buf.Length)) <= 0) break;   // the server closes when it has answered
                all.Write(buf, 0, n);
            }
            var text = utf8.GetString(all.ToArray());
            int sp = text.IndexOf(' '), end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (sp < 0 || end < 0) throw new IOException("no answer");
            reply = text.Substring(end + 4);
            return int.Parse(text.Substring(sp + 1, 3));
        }
        finally { if (w != null) lock (waiting) waiting.Remove(w); tcp.Close(); }
    }

    // Unity's server after a script reload is a new one (a new boot id). A request sent before and still unanswered may have been
    // lost with the old one: 10 s after the new server is seen it ends with a clear error instead of waiting for good.
    // Never sent again — it may have begun.
    static void Watch()
    {
        string last = null;
        for (;;)
        {
            string now = null;
            try { string r; if (Post("GET", bootPath, null, null, 1000, out r) == 200) now = r.Trim(); } catch { }
            var t = DateTime.UtcNow.Ticks;
            lock (waiting)
            {
                if (!string.IsNullOrEmpty(now) && last != null && now != last)
                    foreach (var w in waiting) if (!w.carried && w.staleAt == 0) w.staleAt = t;
                foreach (var w in waiting) if (w.staleAt > 0 && t - w.staleAt > TimeSpan.TicksPerSecond * 10 && !w.lost) { w.lost = true; }
            }
            if (!string.IsNullOrEmpty(now)) last = now;
            Thread.Sleep(300);
        }
    }

    static void One(string line)
    {
        object id = null; string method = null, tool = null;
        try
        {
            var m = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(line);
            m.TryGetValue("id", out id); method = m.ContainsKey("method") ? m["method"] as string : null;
            if (m.TryGetValue("params", out var p) && p is Dictionary<string, object> pd && pd.TryGetValue("name", out var n)) tool = n as string;
        }
        catch { }
        // these may wait over a reload on purpose (FlexLab keeps their socket and answers from the new server): never cut
        bool carried = tool == "run" || tool == "permission";
        var until = DateTime.UtcNow.AddSeconds(WaitSeconds);
        for (;;)
        {
            var w = new Waiting { carried = carried, staleAt = -1 };
            try
            {
                string reply;
                var status = Post("POST", path, line, w, 0, out reply);   // no time limit: a permission card waits minutes
                // 503, or an empty 200 for a request that expects an answer: Unity stopped its server before the request reached
                // FlexLab (the listener closes what it still holds that way) — not begun, so send it again
                if (status == 503 || id != null && status == 200 && string.IsNullOrWhiteSpace(reply)) { if (DateTime.UtcNow > until) { Fail(id, method, "Unity is still reloading scripts after " + WaitSeconds + " s."); return; } Thread.Sleep(250); continue; }   // not begun: again
                if (status >= 300) { Fail(id, method, "FlexLab's server in Unity answered " + status + "."); return; }
                Out(reply);
                return;
            }
            catch (Exception e)
            {
                if (w.lost) { Fail(id, method, "Unity reloaded scripts and this call's answer was lost. It may have taken effect: look before calling it again."); return; }
                // written and then cut: it may have begun — not sent twice; not even connected: Unity is reloading, wait and send
                if (w.staleAt != -1 && method == "tools/call") { Fail(id, method, "Unity reloaded scripts while this call was running, so its answer was lost. It may have taken effect: look before calling it again."); return; }
                if (DateTime.UtcNow > until) { Fail(id, method, "Unity hasn't answered for " + WaitSeconds + " s (" + e.Message + "). Is the editor open and not stuck on a dialog?"); return; }
                Thread.Sleep(250);
            }
        }
    }

    static void Fail(object id, string method, string text)
    {
        if (id == null) return;   // a notification: nobody waits
        var js = new JavaScriptSerializer();
        Out("{\"jsonrpc\":\"2.0\",\"id\":" + js.Serialize(id) + (method == "tools/call"
            ? ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + js.Serialize(text) + "}],\"isError\":true}}"
            : ",\"error\":{\"code\":-32000,\"message\":" + js.Serialize(text) + "}}"));
    }

    static void Out(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;   // 202: a notification taken
        var b = utf8.GetBytes(json.Replace("\r", "").Replace("\n", " ") + "\n");
        lock (stdout) { stdout.Write(b, 0, b.Length); stdout.Flush(); }
    }
}
