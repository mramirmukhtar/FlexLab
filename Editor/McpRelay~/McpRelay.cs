using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

    static string ownSession;   // a stdio relay: its agent's session id, sent to the front with each request
    class Waiting { public bool carried, hook; public long staleAt; public volatile bool lost, silent; }
    static readonly List<Waiting> waiting = new List<Waiting>();

    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--ping") { Console.Out.WriteLine("ok"); return 0; }   // FlexLab's start-up check
        if (args.Length == 4 && args[0] == "--front") return Front(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]));
        var u = new Uri(args[0]); host = u.Host; port = u.Port; bootPath = u.AbsolutePath + "/boot";
        ownSession = Guid.NewGuid().ToString("N");   // this agent's own at the front, which every client reaches at the same address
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
        try
        {   // a write cut short (the front or Unity closed in the middle of one) leaves its .tmp behind: none older than a minute stays
            foreach (var d in new[] { UiDir, Path.Combine(UiDir, "chats"), Path.Combine(UiDir, "outbox") })
                if (Directory.Exists(d))
                    foreach (var f in Directory.GetFiles(d, "*.tmp"))
                        try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddMinutes(-1)) File.Delete(f); } catch { }
        }
        catch { }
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
            if (q.Url.AbsolutePath.StartsWith("/ui/")) { Ui(c); return; }   // FlexLab AI's own window (ChatPage.cs): its page and its data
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
                // every outside client shares this address: a session id of its own (given at `initialize`, sent back by MCP clients
                // with each request) keeps one client's "still running" run from being answered to another
                var sid = q.Headers["Mcp-Session-Id"];
                if (string.IsNullOrEmpty(sid) && System.Text.RegularExpressions.Regex.IsMatch(body, "\"method\"\\s*:\\s*\"initialize\""))
                { sid = Guid.NewGuid().ToString("N"); c.Response.AddHeader("Mcp-Session-Id", sid); }
                var reply = Handle(body, path, out status, string.IsNullOrEmpty(sid) ? path : path + "|" + sid);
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

    // ---- FlexLab AI's window: a page served from here, so it stays usable while Unity reloads scripts ----
    // Unity (ChatPage.cs) writes what the page shows into Library/FlexLabLive/ui (state.json, chats/<id>.json) and reads what the
    // page asks for from outbox.jsonl; this front only serves files and passes asks on, so nothing waits on Unity here.
    static string UiDir => Path.Combine(Environment.CurrentDirectory, "Library", "FlexLabLive", "ui");
    static Dictionary<string, object> uiCfg; static DateTime uiCfgAt;
    static Dictionary<string, object> UiCfg()
    {
        try
        {
            var f = Path.Combine(UiDir, "ui.json"); var t = File.GetLastWriteTimeUtc(f);
            if (uiCfg == null || t != uiCfgAt) { uiCfg = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(f)); uiCfgAt = t; }
        }
        catch { }
        return uiCfg;
    }
    static string Cfg(string k) { var m = UiCfg(); return m != null && m.TryGetValue(k, out var v) ? v as string : null; }
    static readonly object outboxLock = new object();

    static void Ui(HttpListenerContext c)
    {
        try
        {
            var q = c.Request; var parts = q.Url.AbsolutePath.Split(new[] { '/' }, 4);   // "", "ui", token, rest
            var token = Cfg("token");
            if (token == null || parts.Length < 3 || parts[2] != token) { Reply(c, 404, ""); return; }
            // a page from anywhere else can't use it: a request with an Origin must come from this very address
            var origin = q.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin) && origin != "http://127.0.0.1:" + q.Url.Port) { Reply(c, 403, ""); return; }
            var rest = parts.Length > 3 ? Uri.UnescapeDataString(parts[3]) : "";
            if (rest == "" && !q.Url.AbsolutePath.EndsWith("/")) { c.Response.Redirect(q.Url.AbsolutePath + "/"); c.Response.Close(); return; }
            switch (rest)
            {
                case "": SendFile(c, Path.Combine(Cfg("page") ?? "", "index.html")); return;
                case "state": State(c); return;
                case "do": if (q.HttpMethod != "POST") break; Outbox(c); return;
                case "upload": if (q.HttpMethod != "POST") break; Upload(c); return;
                case "pick": if (q.HttpMethod != "POST") break; ReplyText(c, 200, Handed(Pick(q.QueryString["folder"] == "1")), "text/plain"); return;
                case "clip": if (q.HttpMethod != "POST") break; ReplyText(c, 200, Handed(ClipFiles()), "text/plain"); return;
                case "drag":
                {
                    if (q.HttpMethod != "POST") break;
                    string names; using (var r = new StreamReader(q.InputStream, utf8)) names = r.ReadToEnd();
                    ReplyText(c, 200, Handed(DragFiles(names)), "text/plain"); return;
                }
                case "file":
                {   // a picture in the chat (an attachment, a check's screenshot): pictures only, and only from the project's folder,
                    // a folder Unity named, or a file the page was given here (picked, pasted, dropped) or Unity shows in a chat
                    string f;
                    try { f = q.QueryString["p"] ?? ""; f = Path.GetFullPath(Path.IsPathRooted(f) ? f : Path.Combine(Environment.CurrentDirectory, f)); } catch { break; }
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if ((ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".gif" || ext == ".webp" || ext == ".bmp") && MayShow(f)) { SendFile(c, f); return; }
                    break;
                }
            }
            if (rest == "text") { Text(c); return; }
            if (rest.StartsWith("a/")) { SendUnder(c, Cfg("page"), rest.Substring(2)); return; }
            if (rest.StartsWith("font/")) { SendUnder(c, Cfg("fonts"), rest.Substring(5)); return; }
            Reply(c, 404, "");
        }
        catch { try { c.Response.Abort(); } catch { } }
    }

    // A text file for the page's side panel (a file link clicked in the chat), as the chat window's preview pane reads it: only
    // the kinds it shows, only from inside the project's folder or a folder Unity named (ui.json "roots": Claude Code's plans),
    // and at most 200 000 characters. "m" is the file's time as the page has it: unchanged, no text is sent again.
    static readonly HashSet<string> TextExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".cs", ".js", ".ts", ".json", ".shader", ".hlsl", ".cginc", ".uss", ".uxml", ".xml", ".yaml", ".yml", ".asmdef", ".py", ".sh", ".log", ".csv", ".ini", ".cfg", ".toml", ".lua", ".luau", ".html", ".css" };
    const int TextMax = 200000;
    static bool Under(string f, string root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        try { var r = Path.GetFullPath(root).TrimEnd('/', '\\') + Path.DirectorySeparatorChar; return f.StartsWith(r, Win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); } catch { return false; }
    }
    // pictures outside the project the page may show: the ones this front gave it the path of (kept in allow-front.txt, so a
    // draft's picture still shows after the front starts again) and the ones Unity shows in a chat (allow.txt)
    static HashSet<string> handed; static HashSet<string> unityAllowed = new HashSet<string>(); static DateTime unityAllowedAt;
    static string Handed(string paths)
    {
        try
        {
            var f = Path.Combine(UiDir, "allow-front.txt");
            lock (outboxLock)
            {
                if (handed == null) { handed = new HashSet<string>(); if (File.Exists(f)) foreach (var l in File.ReadAllLines(f).Reverse().Take(2000)) handed.Add(l); }
                var fresh = (paths ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).Select(x => { try { return Path.GetFullPath(x); } catch { return null; } }).Where(x => x != null && handed.Add(x)).ToList();
                if (fresh.Count > 0) { Directory.CreateDirectory(UiDir); File.AppendAllLines(f, fresh); }
            }
        }
        catch { }
        return paths;
    }
    static bool MayShow(string f)
    {
        if (Under(f, Environment.CurrentDirectory) || (Cfg("roots") ?? "").Split('\n').Any(r => Under(f, r.Trim()))) return true;
        try
        {
            lock (outboxLock)
            {
                if (handed == null) Handed("");
                if (handed != null && handed.Contains(f)) return true;
                var a = Path.Combine(UiDir, "allow.txt"); var t = File.Exists(a) ? File.GetLastWriteTimeUtc(a) : DateTime.MinValue;
                if (t != unityAllowedAt) { unityAllowedAt = t; unityAllowed = t == DateTime.MinValue ? new HashSet<string>() : new HashSet<string>(File.ReadAllLines(a)); }
                return unityAllowed.Contains(f);
            }
        }
        catch { return false; }
    }
    static void Text(HttpListenerContext c)
    {
        var q = c.Request; string f;
        try { f = q.QueryString["p"] ?? ""; f = Path.GetFullPath(Path.IsPathRooted(f) ? f : Path.Combine(Environment.CurrentDirectory, f)); } catch { Reply(c, 404, ""); return; }
        bool allowed = Under(f, Environment.CurrentDirectory) || (Cfg("roots") ?? "").Split('\n').Any(r => Under(f, r.Trim()));
        if (!allowed || !TextExt.Contains(Path.GetExtension(f)) || !File.Exists(f)) { Reply(c, 404, ""); return; }
        var m = File.GetLastWriteTimeUtc(f).Ticks.ToString();
        var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        if (q.QueryString["m"] == m) { ReplyText(c, 200, "{\"m\":\"" + m + "\"}", "application/json"); return; }
        string text;
        try
        {
            // no more than the panel shows is read (a log can be huge): 4 bytes a character at most
            var buf = new char[TextMax + 1]; int n = 0;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, utf8, true))
                for (int k; n < buf.Length && (k = r.Read(buf, n, buf.Length - n)) > 0;) n += k;
            text = n > TextMax ? new string(buf, 0, TextMax) + "\n… (cut: the file is longer)" : new string(buf, 0, n);
        }
        catch (Exception x) { text = "Can't read it: " + x.Message; }
        ReplyText(c, 200, "{\"m\":\"" + m + "\",\"text\":" + js.Serialize(text) + "}", "application/json");
    }

    // a file of the page or a font: only from inside its own folder (a rooted or "../" name doesn't get out)
    static void SendUnder(HttpListenerContext c, string root, string name)
    {
        if (string.IsNullOrEmpty(root)) { Reply(c, 404, ""); return; }
        var r = Path.GetFullPath(root).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
        string f; try { f = Path.GetFullPath(Path.Combine(r, name.TrimStart('/', '\\'))); } catch { Reply(c, 404, ""); return; }
        if (!f.StartsWith(r, StringComparison.OrdinalIgnoreCase)) { Reply(c, 404, ""); return; }
        SendFile(c, f);
    }

    static void SendFile(HttpListenerContext c, string f)
    {
        if (!File.Exists(f)) { Reply(c, 404, ""); return; }
        var ext = Path.GetExtension(f).ToLowerInvariant();
        var type = ext == ".html" ? "text/html; charset=utf-8" : ext == ".js" ? "text/javascript; charset=utf-8" : ext == ".css" ? "text/css; charset=utf-8"
            : ext == ".ttf" ? "font/ttf" : ext == ".png" ? "image/png" : ext == ".gif" ? "image/gif" : ext == ".webp" ? "image/webp" : ext == ".bmp" ? "image/bmp"
            : ext == ".jpg" || ext == ".jpeg" ? "image/jpeg" : ext == ".svg" ? "image/svg+xml" : "application/octet-stream";
        var b = File.ReadAllBytes(f);
        c.Response.StatusCode = 200; c.Response.ContentType = type; c.Response.ContentLength64 = b.Length;
        c.Response.Headers["X-Content-Type-Options"] = "nosniff";
        c.Response.Headers["Cache-Control"] = ext == ".ttf" || type.StartsWith("image/") ? "max-age=3600" : "no-cache";
        if (ext == ".html")
        {   // the page talks only to this front: no script, frame or request elsewhere, even if some text slipped past its escaping
            c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            c.Response.Headers["Referrer-Policy"] = "no-referrer";
        }
        c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
    }

    static void ReplyText(HttpListenerContext c, int status, string body, string type)
    {
        var b = utf8.GetBytes(body ?? "");
        c.Response.StatusCode = status; c.Response.ContentType = type + "; charset=utf-8"; c.Response.ContentLength64 = b.Length;
        c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
    }

    // Unity numbers what it writes ("v" at the start of each file): the page asks for what is newer. Read shared, so Unity can
    // replace the file meanwhile (Windows refuses a replace over a file opened without delete sharing).
    static string ReadShared(string f)
    {
        try
        {
            if (!File.Exists(f)) return null;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, utf8)) return r.ReadToEnd();
        }
        catch { return null; }
    }
    // the number Unity put at the start ({"v":N,…}): only the first bytes are read, so asking often costs nothing
    static long Stamp(string f)
    {
        try
        {
            if (!File.Exists(f)) return 0;
            var b = new byte[40]; int n;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) n = fs.Read(b, 0, b.Length);
            var head = utf8.GetString(b, 0, n);
            var m = System.Text.RegularExpressions.Regex.Match(head, "^\\{\"v\":(\\d+)");
            // no number (an older Unity): its time and size, kept under 2^53 so the page's JavaScript holds it exactly
            return m.Success && long.TryParse(m.Groups[1].Value, out var v) ? v
                : new DateTimeOffset(File.GetLastWriteTimeUtc(f)).ToUnixTimeMilliseconds() * 1000 + new FileInfo(f).Length % 1000;
        }
        catch { return 0; }
    }

    /// What the page shows: Unity's state and the open chat, once one of them is newer than what the page has (waits up to 20 s).
    /// Each call tells Unity the page is open and which chats its windows show (watch.json): Unity writes nothing while no page asks.
    /// Several windows of the page: each has its entry here; the one in front (or the last that was) names the chat Unity looks
    /// after, the others' chats are only listed ("shown"), so one window never takes another's chat away.
    class UiWin { public string chat; public bool seen; public long at; }
    static readonly Dictionary<string, UiWin> uiWins = new Dictionary<string, UiWin>(); static string uiFront;
    static string IdOnly(string s) { var b = new StringBuilder(); foreach (var ch in s ?? "") if (char.IsLetterOrDigit(ch) && ch < 128 || ch == '-' || ch == '_') b.Append(ch); return b.Length > 64 ? b.ToString(0, 64) : b.ToString(); }
    static void State(HttpListenerContext c)
    {
        var q = c.Request; var chat = IdOnly(q.QueryString["chat"]);
        long.TryParse(q.QueryString["s"], out var haveS); long.TryParse(q.QueryString["c"], out var haveC); long.TryParse(q.QueryString["l"], out var haveL);
        var sf = Path.Combine(UiDir, "state.json"); var lf = Path.Combine(UiDir, "live.json");   // the lists (they change seldom), and what moves all the time
        var cf = chat.Length > 0 ? Path.Combine(UiDir, "chats", chat + ".json") : null;
        bool seen = q.QueryString["seen"] == "1";   // the page is in front: what it shows counts as seen
        var win = IdOnly(q.QueryString["w"]);
        string watch;
        lock (outboxLock)
        {
            long now = DateTime.UtcNow.Ticks;
            uiWins[win] = new UiWin { chat = chat, seen = seen, at = now };
            foreach (var k in uiWins.Where(x => now - x.Value.at > TimeSpan.TicksPerSecond * 30).Select(x => x.Key).ToList()) uiWins.Remove(k);   // a window closed
            if (seen || uiFront == null || !uiWins.ContainsKey(uiFront)) uiFront = win;
            var f = uiWins[uiFront];
            watch = "{\"chat\":\"" + f.chat + "\",\"seen\":" + (f.seen ? "true" : "false") + ",\"shown\":[" + string.Join(",", uiWins.Values.Select(x => x.chat).Where(x => x.Length > 0).Distinct().Select(x => "\"" + x + "\"")) + "]}";
        }
        try { Directory.CreateDirectory(UiDir); File.WriteAllText(Path.Combine(UiDir, "watch.json"), watch); } catch { }
        string phase = null;
        for (var until = DateTime.UtcNow.AddSeconds(20); ; Thread.Sleep(80))
        {
            phase = UiPhase();
            if (Stamp(lf) != haveL || Stamp(sf) != haveS || cf != null && Stamp(cf) != haveC || DateTime.UtcNow > until || editorGone) break;
            if (q.QueryString["ph"] != (phase ?? "")) break;   // Unity started or finished a reload: say so at once
        }
        long ns = Stamp(sf), nl = Stamp(lf), nc = cf != null ? Stamp(cf) : 0;
        string Read(string f) => ReadShared(f) ?? "null";
        var js = new JavaScriptSerializer();
        string chatBody = "null";
        if (cf != null && nc != haveC)
        {
            // a long chat: the page that has the version before gets only what changed since (the tail Unity wrote beside the
            // chat: {"v":this version,"prev":the one before,"from":first changed line,…}); any other page, the whole chat
            string tail = haveC != 0 ? ReadShared(Path.Combine(UiDir, "chats", chat + ".tail.json")) : null;
            var tm = tail != null ? System.Text.RegularExpressions.Regex.Match(tail, "^\\{\"v\":(\\d+),\"prev\":(\\d+),") : null;
            chatBody = tm != null && tm.Success && tm.Groups[1].Value == nc.ToString() && tm.Groups[2].Value == haveC.ToString() ? tail : Read(cf);
        }
        var body = "{\"s\":\"" + ns + "\",\"l\":\"" + nl + "\",\"live\":" + (nl != haveL ? Read(lf) : "null") + ",\"c\":\"" + nc + "\",\"phase\":" + js.Serialize(phase ?? "") + ",\"closed\":" + (editorGone ? "true" : "false")
            + ",\"state\":" + (ns != haveS ? Read(sf) : "null") + ",\"chat\":" + chatBody + "}";
        ReplyText(c, 200, body, "application/json");
    }

    // what Unity is doing, for the page: its own word for it, or — Unity's server behind this front not answering (a script reload
    // is under way, the phase file may not have caught it; Watch() asks it every 300 ms) — that it reloads
    static long innerDownSince;
    static string UiPhase()
    {
        var p = Phase();
        if (p != null) return p;
        long d = innerDownSince;
        return d == 0 || DateTime.UtcNow.Ticks - d < TimeSpan.TicksPerMillisecond * 700 ? null : "Unity is reloading scripts — " + (DateTime.UtcNow.Ticks - d) / TimeSpan.TicksPerSecond + " s";
    }

    /// An ask of the page (send, stop, a new chat…) waits in outbox/ — one file each, named by when it came — until Unity does it:
    /// right away, or once a reload is over. Stamped with the time it came, so Unity can drop one too old to still be meant.
    static long outboxN;
    static void Outbox(HttpListenerContext c)
    {
        string body; using (var r = new StreamReader(c.Request.InputStream, utf8)) body = r.ReadToEnd();
        Dictionary<string, object> m;
        try { m = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(body); } catch { Reply(c, 400, ""); return; }
        if (m == null) { Reply(c, 400, ""); return; }
        m["came"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var dir = Path.Combine(UiDir, "outbox");
        lock (outboxLock)
        {
            Directory.CreateDirectory(dir);
            var name = DateTime.UtcNow.Ticks.ToString("D19") + "-" + (++outboxN).ToString("D6");
            var tmp = Path.Combine(dir, name + ".tmp");
            File.WriteAllText(tmp, new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(m), utf8);
            File.Move(tmp, Path.Combine(dir, name + ".json"));
        }
        Reply(c, 200, "{}");
    }

    const long MaxUpload = 50L * 1024 * 1024;   // a dropped video would fill the disk twice over (here, then FlexLab's kept copy)
    /// A file dropped or pasted on the page (its bytes; a web page doesn't get the file's path): kept where FlexLab keeps attachments.
    static void Upload(HttpListenerContext c)
    {
        var name = Path.GetFileName(c.Request.QueryString["name"] ?? "file");
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
        if (name.Length == 0) name = "file";
        var dir = Path.Combine(Environment.CurrentDirectory, "Library", "FlexLabLive", "agent", "media", DateTime.Now.ToString("yyyyMMdd"));
        Directory.CreateDirectory(dir);
        if (c.Request.ContentLength64 > MaxUpload) { Drain(c); ReplyText(c, 413, "over " + MaxUpload / 1048576 + " MB", "text/plain"); return; }
        var f = Path.Combine(dir, DateTime.Now.ToString("HHmmss-fff") + "-" + name);
        long n = 0;
        try
        {
            using (var o = File.Create(f))
            {
                var buf = new byte[81920]; int k;
                while ((k = c.Request.InputStream.Read(buf, 0, buf.Length)) > 0) { n += k; if (n > MaxUpload) throw new IOException("too big"); o.Write(buf, 0, k); }
            }
        }
        catch { try { File.Delete(f); } catch { } Drain(c); ReplyText(c, 413, "over " + MaxUpload / 1048576 + " MB", "text/plain"); return; }
        // a file of the project dropped where the page gets no path (Windows; a drag the system didn't name): the project's own
        // file with that name and exactly these bytes is what the agent gets — to fix a script it must have the script, not a copy
        var twin = ProjectTwin(c.Request.QueryString["name"] ?? "", f, n);
        if (twin != null) { try { File.Delete(f); } catch { } ReplyText(c, 200, twin, "text/plain"); return; }
        Handed(f);
        c.Response.Headers["X-FlexLab-Copy"] = "1";   // the page says so on its tile
        ReplyText(c, 200, f, "text/plain");
    }

    // A browser reads the answer only after it has sent the whole body: one refused early is a network error to the page, not
    // the 413 with its reason. So what is still coming is read and dropped (nothing kept; up to 4 GB or a minute) before the answer.
    static void Drain(HttpListenerContext c)
    {
        try
        {
            var buf = new byte[81920]; long n = 0; int k; var until = DateTime.UtcNow.AddSeconds(60);
            while ((k = c.Request.InputStream.Read(buf, 0, buf.Length)) > 0 && (n += k) < 4L * 1024 * 1048576 && DateTime.UtcNow < until) { }
        }
        catch { }
    }

    static string ProjectTwin(string name, string copy, long size)
    {
        try
        {
            name = Path.GetFileName(name);
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(new[] { '*', '?' }) >= 0) return null;
            foreach (var root in new[] { "Assets", "Packages", "ProjectSettings" })
            {
                var dir = Path.Combine(Environment.CurrentDirectory, root);
                if (!Directory.Exists(dir)) continue;
                foreach (var p in Directory.EnumerateFiles(dir, name, SearchOption.AllDirectories))
                    if (string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase) && new FileInfo(p).Length == size && SameBytes(p, copy)) return p;
            }
        }
        catch { }
        return null;
    }
    static bool SameBytes(string a, string b)
    {
        using (var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var y = File.OpenRead(b))
        {
            var p = new byte[65536]; var q = new byte[65536];
            for (;;)
            {
                int n = x.Read(p, 0, p.Length), m = 0;
                while (m < n) { int k = y.Read(q, m, n - m); if (k <= 0) return false; m += k; }
                if (n == 0) return y.ReadByte() < 0;
                for (int i = 0; i < n; i++) if (p[i] != q[i]) return false;
            }
        }
    }

    static bool Win => Environment.OSVersion.Platform == PlatformID.Win32NT;

    static string RunOut(string exe, string args, int ms)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = utf8 };
            using (var p = Process.Start(psi))
            {
                p.ErrorDataReceived += (s, e) => { }; p.BeginErrorReadLine();
                var read = p.StandardOutput.ReadToEndAsync();
                if (!read.Wait(ms)) { try { p.Kill(); } catch { } return ""; }
                return read.Result;
            }
        }
        catch { return ""; }
    }
    static string Q(string a) => "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    // PowerShell writes redirected output in the console's code page: UTF-8 asked for, so "Пользователь" comes back as itself
    static string PowerShell(string ps, int ms) => RunOut("powershell", "-NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + ps)), ms);

    /// The system's own Open dialog (the page can't give real paths): files, or a folder. The chosen paths, one per line.
    static string Pick(bool folder)
    {
        string got;
        if (Win)
            got = PowerShell(folder
                ? "Add-Type -AssemblyName System.Windows.Forms; $d=New-Object System.Windows.Forms.FolderBrowserDialog; $w=New-Object System.Windows.Forms.Form -Property @{TopMost=$true}; if ($d.ShowDialog($w) -eq 'OK') { $d.SelectedPath }"
                : "Add-Type -AssemblyName System.Windows.Forms; $d=New-Object System.Windows.Forms.OpenFileDialog; $d.Multiselect=$true; $w=New-Object System.Windows.Forms.Form -Property @{TopMost=$true}; if ($d.ShowDialog($w) -eq 'OK') { $d.FileNames -join \"`n\" }", 600000);
        else
        {
            var script = folder
                ? "activate\nset fs to choose folder with prompt \"Attach a folder\" with multiple selections allowed"
                : "activate\nset fs to choose file with prompt \"Attach files\" with multiple selections allowed";
            script += "\nset out to \"\"\nrepeat with f in fs\nset out to out & POSIX path of f & linefeed\nend repeat\nreturn out";
            got = RunOut("/usr/bin/osascript", "-e " + Q(script), 600000);
        }
        return string.Join("\n", (got ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).Select(x => x.Length > 1 ? x.TrimEnd('/', '\\') : x));
    }

    /// Files or folders copied in Finder / Explorer (their real paths), or a copied picture saved as a file — FlexSystem.ClipboardFiles' way.
    static string ClipFiles()
    {
        var dir = Path.Combine(Environment.CurrentDirectory, "Library", "FlexLabLive", "agent", "media", DateTime.Now.ToString("yyyyMMdd"));
        Directory.CreateDirectory(dir);
        var png = Path.Combine(dir, "pasted-" + DateTime.Now.ToString("HHmmss-fff") + ".png");
        string got;
        if (Win)
            got = PowerShell("Add-Type -AssemblyName System.Windows.Forms; $f=[Windows.Forms.Clipboard]::GetFileDropList(); if ($f.Count) { $f -join \"`n\" } elseif ([Windows.Forms.Clipboard]::ContainsImage()) { [Windows.Forms.Clipboard]::GetImage().Save('" + png.Replace("'", "''") + "'); '" + png.Replace("'", "''") + "' }", 20000);
        else
        {
            const string js = "ObjC.import('AppKit');\nfunction run(argv){\n var pb=$.NSPasteboard.generalPasteboard, out=[], items=pb.pasteboardItems;\n for (var i=0;i<items.count;i++){ var u=ObjC.unwrap(items.objectAtIndex(i).stringForType('public.file-url')); if (u) out.push(ObjC.unwrap($.NSURL.URLWithString(u).path)); }\n if (out.length) return out.join('\\n');\n var d=pb.dataForType('public.png');\n if (!d || d.isNil()) { var t=pb.dataForType('public.tiff'); if (t && !t.isNil()) d=$.NSBitmapImageRep.imageRepWithData(t).representationUsingTypeProperties(4, $({})); }\n if (d && !d.isNil()) { d.writeToFileAtomically(argv[0], true); return argv[0]; }\n return '';\n}";
            got = RunOut("/usr/bin/osascript", "-l JavaScript -e " + Q(js) + " " + Q(png), 8000);
        }
        return string.Join("\n", (got ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0 && (File.Exists(x) || Directory.Exists(x))));
    }

    /// The real paths of what is dragged over the page or was just dropped on it (a page gets only a file's name and bytes, and
    /// nothing of a folder). macOS: the system's drag pasteboard holds them (from Finder, and from Unity's Project window), read the
    /// way ClipFiles reads the general one. Called with nothing as the drag comes over the page — what it holds then is kept, in
    /// case it is emptied by the drop — and after the drop with what the page saw, one "name<TAB>size" per line (size -1: a
    /// folder): the answer has a line for each, its path, or empty when no dragged path has that name and size (the page then
    /// keeps a copy of the bytes, as on Windows, where there is no such pasteboard to ask).
    static string[] dragSeen = new string[0]; static long dragSeenAt;
    static string DragFiles(string asked)
    {
        if (Win) return "";
        const string js = "ObjC.import('AppKit');\nfunction run(){\n var pb=$.NSPasteboard.pasteboardWithName('Apple CFPasteboard drag'), out=[], items=pb.pasteboardItems;\n for (var i=0; !items.isNil() && i<items.count; i++){ var u=ObjC.unwrap(items.objectAtIndex(i).stringForType('public.file-url')); if (u) { var p=ObjC.unwrap($.NSURL.URLWithString(u).path); if (p) out.push(p); } }\n if (!out.length) { var l=pb.propertyListForType('NSFilenamesPboardType'); if (l && !l.isNil()) { l=ObjC.deepUnwrap(l); for (var k=0; k<l.length; k++) out.push(l[k]); } }\n return out.join('\\n');\n}";
        var now = (RunOut("/usr/bin/osascript", "-l JavaScript -e " + Q(js), 8000) ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 1).Select(x => x.TrimEnd('/')).ToArray();
        string[] had; long hadAt;
        lock (outboxLock) { had = dragSeen; hadAt = dragSeenAt; if (string.IsNullOrWhiteSpace(asked) || now.Length > 0) { dragSeen = now; dragSeenAt = DateTime.UtcNow.Ticks; } }
        if (string.IsNullOrWhiteSpace(asked)) return "";
        // what the pasteboard holds now, else what it held when this drag came over the page (not an older drag's)
        var paths = (now.Length > 0 ? now : DateTime.UtcNow.Ticks - hadAt < TimeSpan.TicksPerSecond * 120 ? had : new string[0]).ToList();
        var res = new List<string>();
        foreach (var line in asked.Replace("\r", "").Split('\n'))
        {
            var f = line.Split('\t'); var name = f[0].Normalize(); long size = -1; if (f.Length > 1) long.TryParse(f[1], out size);
            string got = "";
            if (name.Length > 0)
                foreach (var p in paths)
                {
                    try
                    {
                        if (Path.GetFileName(p).Normalize() != name) continue;
                        if (size < 0 ? !Directory.Exists(p) : !File.Exists(p) || new FileInfo(p).Length != size) continue;
                        got = p; break;
                    }
                    catch { }
                }
            if (got.Length > 0) paths.Remove(got);
            res.Add(got);
        }
        return string.Join("\n", res);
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
            var head = utf8.GetBytes(method + " " + p + " HTTP/1.1\r\nHost: " + host + ":" + port + "\r\nContent-Type: application/json\r\nAccept: application/json, text/event-stream\r\nContent-Length: " + b.Length + (ownSession != null ? "\r\nMcp-Session-Id: " + ownSession : "") + "\r\nConnection: close\r\n\r\n");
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
            if (bp != null && string.IsNullOrEmpty(now)) { if (innerDownSince == 0) innerDownSince = t; } else innerDownSince = 0;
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

    // A `run` is answered "still running" from here at LateSeconds, wherever it is in Unity — a Play entry's or a compile's script
    // reload included, which Unity's own answer at 50 s (AgentMcp.LateAfter) can't cover: Claude Desktop, Cursor and HTTP MCP clients
    // cut a call at 60 s, and a cut call loses its outcome. The run goes on; the same client's next run gets its outcome.
    const int LateSeconds = 52;
    class LateRun { public string reply; public DateTime at; public readonly ManualResetEvent done = new ManualResetEvent(false); }
    static readonly Dictionary<string, LateRun> lateRuns = new Dictionary<string, LateRun>();   // by the client's address (its chat)

    /// The answer to one message (null for a notification) and the status to give it.
    static string Handle(string line, string path, out int status, string who = null)
    {
        Dictionary<string, object> args = null; object id = null; string method = null, tool = null;
        try
        {
            var m = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(line);
            m.TryGetValue("id", out id); method = m.ContainsKey("method") ? m["method"] as string : null;
            if (m.TryGetValue("params", out var p) && p is Dictionary<string, object> pd && pd.TryGetValue("name", out var n))
            {
                tool = n as string; args = pd.TryGetValue("arguments", out var a) ? a as Dictionary<string, object> : null;
                if (tool == "call" && args != null && args.TryGetValue("name", out var cn)) { tool = cn as string; args = args.TryGetValue("arguments", out var ca) ? ca as Dictionary<string, object> : null; }
            }
        }
        catch { }
        if (method != "tools/call" || tool != "run" || id == null) return Pass(line, path, out status);
        status = 200; var key = who ?? path;
        LateRun prev; lock (lateRuns) lateRuns.TryGetValue(key, out prev);
        if (prev != null)
        {
            if (!prev.done.WaitOne(TimeSpan.FromSeconds(LateSeconds))) return StillRunning(id, prev.at);
            lock (lateRuns) if (lateRuns.TryGetValue(key, out var x) && x == prev) lateRuns.Remove(key);
            bool bare = args == null || !new[] { "code", "file", "patch", "play", "recheck", "tests", "stage", "names" }.Any(k => args.ContainsKey(k) && args[k] != null && !(args[k] is string s && s.Trim().Length == 0));
            return Outcome(prev, id, "the run of " + prev.at.ToString("HH:mm:ss") + " that answered \"still running\" finished — its outcome:" + (bare ? "" : " (this call was not run: send it again)"));
        }
        var run = new LateRun { at = DateTime.Now };
        new Thread(() => { try { int st; run.reply = Pass(line, path, out st); } catch (Exception e) { run.reply = Fail(id, method, "the run ended without an answer: " + e.Message); } run.done.Set(); }) { IsBackground = true }.Start();
        if (run.done.WaitOne(TimeSpan.FromSeconds(LateSeconds))) return run.reply;
        lock (lateRuns) lateRuns[key] = run;
        return StillRunning(id, run.at);
    }

    static string StillRunning(object id, DateTime at)
    {
        var js = new JavaScriptSerializer();
        var text = "Still running after " + (DateTime.Now - at).TotalSeconds.ToString("0") + " s" + Why() + " — the run goes on in Unity. Call run {} (no arguments) " +
                   "for its outcome: it waits up to " + LateSeconds + " s more. Meanwhile read or edit files; any other run waits for this one.";
        return "{\"jsonrpc\":\"2.0\",\"id\":" + js.Serialize(id) + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + js.Serialize(text) + "}],\"isError\":false}}";
    }

    /// A late run's answer under this call's id, with a line on top saying which run it is.
    static string Outcome(LateRun run, object id, string note)
    {
        try
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var m = js.Deserialize<Dictionary<string, object>>(run.reply);
            m["id"] = id;
            if (m.TryGetValue("result", out var r) && r is Dictionary<string, object> res && res.TryGetValue("content", out var c) && c is System.Collections.IEnumerable items)
            {
                var list = items.Cast<object>().ToList();
                list.Insert(0, new Dictionary<string, object> { ["type"] = "text", ["text"] = note });
                res["content"] = list;
            }
            return js.Serialize(m);
        }
        catch { return Fail(id, "tools/call", note + " no answer came back from Unity (it may have taken effect: look before running it again)."); }
    }

    /// One message passed on to Unity, waiting over its script reloads as each kind of call should.
    static string Pass(string line, string path, out int status)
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
