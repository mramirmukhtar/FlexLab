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
///   sees a reload. Ends with the editor — unless it is restarting a frozen editor itself: then it holds the address until the new
///   editor takes it over (Frozen editor, below).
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
    static volatile int editorPid; static volatile bool editorGone; static bool front;

    static string ownSession;   // a stdio relay: its agent's session id, sent to the front with each request
    class Waiting { public bool carried, hook; public long staleAt; public volatile bool lost, silent; }
    static readonly List<Waiting> waiting = new List<Waiting>();

    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--ping") { Console.Out.WriteLine("ok"); return 0; }   // FlexLab's start-up check
        if (args.Length == 4 && args[0] == "--front") return Front(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]));
        // a look only, from the project's folder: would this editor count as frozen? (the restart's own test, a person's question)
        if (args.Length >= 2 && args[0] == "--frozen")
        {
            editorPid = int.Parse(args[1]);
            var c = Frozen(args.Length > 2 ? int.Parse(args[2]) : AskedWatchSeconds, strict: args.Length > 3 && args[3] == "strict");
            Console.Out.WriteLine((c.frozen ? "frozen: " : "not frozen: ") + c.why);
            return c.frozen ? 0 : 1;
        }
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
            // a restart of a frozen editor: the new one takes this front over; one that wasn't reopened (no memory) is waited for a while
            while (Alive(editorPid) || restarting || DateTime.UtcNow < holdUntil) Thread.Sleep(500);
            editorGone = true;   // waiting requests end with "Unity was closed"
            Thread.Sleep(1500);
            Environment.Exit(0);
        }) { IsBackground = true }.Start();
        new Thread(Watch) { IsBackground = true }.Start();
        new Thread(Guard) { IsBackground = true }.Start();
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
            if (q.HttpMethod == "GET" && abs.StartsWith("/flexlab-front/adopt/")) { Reply(c, 200, Adopt(abs)); return; }   // a reopened editor takes this front over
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
        if (method == "tools/call" && id != null) Interlocked.Exchange(ref lastCallAt, DateTime.UtcNow.Ticks);
        // run {play:"restart-editor"}: done here, outside Unity — the Unity it is for may be frozen
        bool restartAsked = front && tool == "run" && args != null && args.TryGetValue("play", out var pv) && pv is string ps && ps.Trim().ToLowerInvariant() == "restart-editor";
        if (method != "tools/call" || tool != "run" || id == null) return Told(who ?? path, method, Pass(line, path, out status));
        status = 200; var key = who ?? path;
        LateRun prev; lock (lateRuns) lateRuns.TryGetValue(key, out prev);
        if (prev != null)
        {
            if (!prev.done.WaitOne(TimeSpan.FromSeconds(LateSeconds))) return StillRunning(id, prev.at);
            lock (lateRuns) if (lateRuns.TryGetValue(key, out var x) && x == prev) lateRuns.Remove(key);
            bool bare = args == null || !new[] { "code", "file", "patch", "play", "recheck", "tests", "stage", "names" }.Any(k => args.ContainsKey(k) && args[k] != null && !(args[k] is string s && s.Trim().Length == 0));
            return Told(key, method, Outcome(prev, id, "the run of " + prev.at.ToString("HH:mm:ss") + " that answered \"still running\" finished — its outcome:" + (bare ? "" : " (this call was not run: send it again)")));
        }
        var run = new LateRun { at = DateTime.Now };
        new Thread(() =>
        {
            try { int st; run.reply = restartAsked ? Result(id, RestartAsked(), false) : Pass(line, path, out st); }
            catch (Exception e) { run.reply = Fail(id, method, "the run ended without an answer: " + e.Message); }
            if (restartAsked) lock (told) told.Add(key);   // its own answer tells it
            run.done.Set();
        }) { IsBackground = true }.Start();
        if (run.done.WaitOne(TimeSpan.FromSeconds(LateSeconds))) return Told(key, method, run.reply);
        lock (lateRuns) lateRuns[key] = run;
        return StillRunning(id, run.at);
    }

    static string StillRunning(object id, DateTime at)
    {
        var text = restarting
            ? "Still going after " + (DateTime.Now - at).TotalSeconds.ToString("0") + " s: FlexLab is restarting this project's frozen Unity (" + restartNote +
              "). Call run {} (no arguments) for the outcome: it waits up to " + LateSeconds + " s more."
            : "Still running after " + (DateTime.Now - at).TotalSeconds.ToString("0") + " s" + Why() + " — the run goes on in Unity. Call run {} (no arguments) " +
              "for its outcome: it waits up to " + LateSeconds + " s more. Meanwhile read or edit files; any other run waits for this one.";
        return Result(id, text, false);
    }

    static string Result(object id, string text, bool error)
    {
        var js = new JavaScriptSerializer();
        return "{\"jsonrpc\":\"2.0\",\"id\":" + js.Serialize(id) + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + js.Serialize(text) + "}],\"isError\":" + (error ? "true" : "false") + "}}";
    }

    /// A late run's answer under this call's id, with a line on top saying which run it is.
    static string Outcome(LateRun run, object id, string note)
    {
        try
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var m = js.Deserialize<Dictionary<string, object>>(run.reply);
            m["id"] = id;
            return Prepend(js.Serialize(m), note) ?? Fail(id, "tools/call", note + " no answer came back from Unity (it may have taken effect: look before running it again).");
        }
        catch { return Fail(id, "tools/call", note + " no answer came back from Unity (it may have taken effect: look before running it again)."); }
    }

    /// A tool's answer with a text line put on top; null when it isn't a tool answer.
    static string Prepend(string reply, string note)
    {
        try
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var m = js.Deserialize<Dictionary<string, object>>(reply);
            if (!(m.TryGetValue("result", out var r) && r is Dictionary<string, object> res && res.TryGetValue("content", out var c) && c is System.Collections.IEnumerable items)) return null;
            var list = items.Cast<object>().ToList();
            list.Insert(0, new Dictionary<string, object> { ["type"] = "text", ["text"] = note });
            res["content"] = list;
            return js.Serialize(m);
        }
        catch { return null; }
    }

    /// After FlexLab restarted a frozen Unity, each client's first tool answer says so once (its own call may have ended before).
    static readonly HashSet<string> told = new HashSet<string>();
    static string Told(string who, string method, string reply)
    {
        var last = lastRestart;
        if (last == null || method != "tools/call" || reply == null || DateTime.UtcNow - lastRestartAt > TimeSpan.FromMinutes(30)) return reply;
        lock (told) if (!told.Add(who)) return reply;
        return Prepend(reply, "FlexLab notice (" + lastRestartAt.ToLocalTime().ToString("HH:mm") + "): " + last) ?? reply;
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
                if (closedNote != null && !restarting && !Alive(editorPid)) return Fail(id, method, closedNote);
                // a frozen Unity force-quit under this call: its answer is gone with it
                if ((restarting || DateTime.UtcNow - lastRestartAt < TimeSpan.FromMinutes(2)) && w.staleAt != -1 && method == "tools/call")
                    return Fail(id, method, "Unity froze while this call was running, and FlexLab " + (restarting ? "is restarting it (" + restartNote + ")" : "restarted it") +
                        ". Its answer was lost; it may have taken effect in part, and scene edits not saved before the freeze are lost. Call run {} to wait for Unity, then look before calling it again.");
                if (w.silent) return Fail(id, method, "Unity hasn't answered at all for 2 minutes" + Why() + ", so this call was ended. The call may have taken effect: look before calling it again. " +
                    (Mac ? "If Unity is frozen (its main thread stuck, no processor use) FlexLab force-quits and reopens it by itself in a few minutes; run {play:\"restart-editor\"} does it now." : "Check that Unity isn't stuck."));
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

    // ---- a frozen editor (macOS): found from here, force-quit and the project opened again ----
    // Unity's main thread can deadlock for good (2026-12-11: ProfilerRecorder → MemoryManager::Allocate → __psynch_mutexwait at 0%
    // processor): every call then waits and nothing inside Unity can help. The front runs outside it and looks for itself:
    // - Unity's main thread touches Library/FlexLabLive/main-beat every second (UnityPhase): silent = it doesn't run;
    // - Unity with its own helper processes (import workers, compilers) uses almost no processor for the whole watch = nothing is
    //   being worked on: not a compile, a script reload or an import, however long those take;
    // - `sample` shows its main thread waiting on a lock in every sample — not in a dialog (a person's answer), no debugger attached.
    // Then only this editor is killed (its pid, its -projectPath; its own import workers too), and with enough free memory the project
    // opens in the same Unity. The new editor takes this front over (McpRelay.cs: Adopt), so every agent keeps its address and the
    // calls waiting here go on with it. Automatic when a call came in the last 10 min and the main thread stayed silent
    // AutoSilentSeconds (a dialog asks the person first; nobody there for a minute: restart); now with run {play:"restart-editor"}.
    const int AutoSilentSeconds = 90, AutoWatchSeconds = 20, AskedWatchSeconds = 10, AskSeconds = 60, ReopenMinutes = 10;
    const double MinFreeGb = 3, MinDiskGb = 1, IdleCpuPercent = 5;
    static volatile bool restarting;
    static volatile string restartNote;            // what the restart does now ("opening the project — 40 s")
    static volatile string lastRestart;            // the outcome of the last one, told once to each client
    static DateTime lastRestartAt = DateTime.MinValue, noAutoUntil = DateTime.MinValue, holdUntil = DateTime.MinValue;
    static volatile string closedNote;            // the frozen editor was ended and not reopened: calls get this at once
    static long lastCallAt;
    static volatile int adoptedPid;
    static readonly object restartLock = new object();
    static ManualResetEvent restartDone; static string restartResult;

    static bool Mac => !Win && File.Exists("/usr/bin/sample");
    static string ProjectDir => Environment.CurrentDirectory;   // the front runs in the project's folder (started by its editor)
    static string LiveDir => Path.Combine(ProjectDir, "Library", "FlexLabLive");
    static string BeatFile => Path.Combine(LiveDir, "main-beat");
    static string RestartMark => Path.Combine(LiveDir, "restarting");   // the editor's own watchdog (Watchdog.cs) keeps out meanwhile

    static void Log(string s) { try { File.AppendAllText(Path.Combine(LiveDir, "restart.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + "\n"); } catch { } }

    /// Seconds since Unity's main thread last ran; 0 when not known (an editor without the beat yet).
    static double BeatAge() { try { var f = BeatFile; return File.Exists(f) ? Math.Max(0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalSeconds) : 0; } catch { return 0; } }
    static long BeatStamp() { try { return File.GetLastWriteTimeUtc(BeatFile).Ticks; } catch { return 0; } }

    static void Guard()
    {
        for (;;)
        {
            Thread.Sleep(5000);
            try
            {
                if (restarting || editorGone || !Mac || DateTime.UtcNow < noAutoUntil) continue;
                bool used; lock (waiting) used = waiting.Count > 0;
                used |= DateTime.UtcNow.Ticks - Interlocked.Read(ref lastCallAt) < TimeSpan.TicksPerMinute * 10;
                if (!used || BeatAge() < AutoSilentSeconds) continue;
                var c = Frozen(AutoWatchSeconds, strict: true);
                if (!c.frozen) { Log("Unity's main thread silent " + c.silent.ToString("0") + " s, not restarted: " + c.why); noAutoUntil = DateTime.UtcNow.AddMinutes(c.dialog || c.debugger ? 10 : 1); continue; }
                // someone at the computer decides (a debugger they forgot, a reason of their own); nobody there for a minute: restart
                // (a self-test's editor, FLEXLAB_RESTART_NO_ASK=1: no dialog on the person's screen)
                if (Environment.GetEnvironmentVariable("FLEXLAB_RESTART_NO_ASK") == "1") { Log("not asked (FLEXLAB_RESTART_NO_ASK)"); if (BeatStamp() == c.beat) RestartEditor(c); continue; }
                // the script from a file: an -e argument would go through Mono's own argument splitting
                var ask = Path.Combine(LiveDir, "ask-restart.applescript");
                File.WriteAllText(ask, "display dialog \"Unity (" + Path.GetFileName(ProjectDir) + ") is frozen: " + c.why.Replace("\"", "'").Replace("\\", "/") +
                    ".\n\nFlexLab will force-quit it and open the project again. Scene edits not saved are lost.\" with title \"FlexLab\" buttons {\"Wait\", \"Restart\"} default button \"Restart\" giving up after " + AskSeconds + "\n");
                var ans = RunOut("/usr/bin/osascript", Q(ask), (AskSeconds + 15) * 1000).Trim();
                Log("asked the person: " + (ans.Length > 0 ? ans : "no dialog could be shown"));
                if (ans.Contains("Wait")) { noAutoUntil = DateTime.UtcNow.AddMinutes(10); continue; }
                if (BeatStamp() != c.beat) { Log("Unity came back while asking: not restarted"); continue; }
                RestartEditor(c);
            }
            catch (Exception e) { Log("guard: " + e.Message); }
        }
    }

    /// run {play:"restart-editor"}: an agent asks — restarted when Unity is frozen, else why not.
    static string RestartAsked()
    {
        if (!Mac) return "FlexLab restarts a frozen Unity only on macOS so far. Ask the person to end Unity and open the project again.";
        if (restarting) return RestartEditor(null);   // one already runs: its outcome
        var age = BeatAge();
        if (age < 3) return "Unity isn't frozen: its editor ran " + age.ToString("0.#") + " s ago, so it wasn't restarted. If a call hangs, it waits for something in Unity (" + (Phase() ?? "a dialog, a long step") + ").";
        var c = Frozen(AskedWatchSeconds, strict: false);
        if (!c.frozen) return "Unity wasn't restarted: " + c.why + "." + (c.dialog ? " Read it with dialog {}; press a button only when you know the person's answer, else ask them." : "");
        Log("restart asked by an agent");
        return RestartEditor(c);
    }

    class Check { public bool frozen, dialog, debugger; public string why, stack; public double cpu, silent; public long beat; }

    /// Is this editor frozen: watched for `seconds`, then its main thread sampled. strict: only a lock wait counts (automatic restarts).
    static Check Frozen(int seconds, bool strict)
    {
        var c = new Check(); int pid = editorPid;
        if (!Alive(pid)) { c.why = "Unity isn't running"; return c; }
        c.beat = BeatStamp(); double cpu0 = CpuSeconds(pid); var t0 = DateTime.UtcNow;
        Thread.Sleep(seconds * 1000);
        double cpu1 = CpuSeconds(pid);
        c.silent = BeatAge(); var ph = Phase(); var phase = ph == null ? "" : ", " + ph.Replace("Unity is ", "");
        if (BeatStamp() != c.beat) { c.why = "Unity's editor ran again meanwhile"; return c; }
        if (cpu0 < 0 || cpu1 < 0) { c.why = "its processor use couldn't be read"; return c; }
        c.cpu = Math.Max(0, cpu1 - cpu0) / (DateTime.UtcNow - t0).TotalSeconds * 100;
        if (c.cpu > IdleCpuPercent) { c.why = "Unity is busy, not frozen (it and its import workers and compilers use " + c.cpu.ToString("0") + "% processor" + phase + ")"; return c; }
        if (Debugger(pid)) { c.debugger = true; c.why = "a debugger is attached to Unity (stopped at a breakpoint?)"; return c; }
        var (stack, waits, modal) = MainStack(pid);
        c.stack = stack;
        if (modal) { c.dialog = true; c.why = "Unity waits in a dialog for an answer"; return c; }
        if (stack == null) { c.why = "Unity's main thread couldn't be read (sample)"; return c; }
        if (strict && !waits) { c.why = "Unity's main thread isn't waiting on a lock (" + stack + ")"; return c; }
        c.frozen = true;
        c.why = "its main thread hasn't run for " + c.silent.ToString("0") + " s and " + (waits ? "waits on a lock" : "is stuck") + " (" + stack + "), at " + c.cpu.ToString("0.#") + "% processor" + phase;
        return c;
    }

    // processor seconds used so far by Unity and every process under it (import workers, compilers, the shader compiler); -1 unknown
    static double CpuSeconds(int pid)
    {
        var all = RunOut("/bin/ps", "-axo pid=,ppid=,time=", 5000);
        if (all.Length == 0) return -1;
        var kids = new Dictionary<int, List<int>>(); var time = new Dictionary<int, double>();
        foreach (var l in all.Split('\n'))
        {
            var f = l.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 3 || !int.TryParse(f[0], out var p) || !int.TryParse(f[1], out var pp)) continue;
            time[p] = Clock(f[2]);
            if (!kids.TryGetValue(pp, out var k)) kids[pp] = k = new List<int>();
            k.Add(p);
        }
        if (!time.ContainsKey(pid)) return -1;
        double sum = 0; var todo = new Stack<int>(); todo.Push(pid); var seen = new HashSet<int>();
        while (todo.Count > 0) { var p = todo.Pop(); if (!seen.Add(p)) continue; sum += time.TryGetValue(p, out var t) ? t : 0; if (kids.TryGetValue(p, out var k)) foreach (var x in k) todo.Push(x); }
        return sum;
    }

    // ps time: [[dd-]hh:]mm:ss.ss
    static double Clock(string s)
    {
        double days = 0; var d = s.IndexOf('-');
        if (d > 0) { double.TryParse(s.Substring(0, d), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out days); s = s.Substring(d + 1); }
        double sum = 0;
        foreach (var part in s.Split(':')) { double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v); sum = sum * 60 + v; }
        return days * 86400 + sum;
    }

    // Unity's debugger listens on 56000 + pid % 1000: a connection to it = an IDE attached (a breakpoint stops the main thread too)
    static bool Debugger(int pid) => RunOut("/usr/sbin/lsof", "-nP -a -p " + pid + " -iTCP -sTCP:ESTABLISHED", 10000).Contains(":" + (56000 + pid % 1000) + "->");

    static readonly string[] LockWaits = { "__psynch_mutexwait", "_pthread_mutex_firstfit_lock_wait", "__psynch_cvwait", "__psynch_rw_", "__ulock_wait", "semaphore_wait_trap", "__semwait_signal" };
    static readonly string[] Modal = { "runModal", "RunModal", "ModalSession", "modalSession", "NSAlert", "DisplayDialog", "NSSavePanel", "NSOpenPanel" };

    /// The main thread's stack over 2 s of samples (kept in Library/FlexLabLive/frozen-sample.txt): its deepest frames present in
    /// (nearly) every sample, leaf first; whether that leaf is a lock wait; whether a modal dialog is anywhere on it.
    static (string stack, bool waits, bool modal) MainStack(int pid)
    {
        var f = Path.Combine(LiveDir, "frozen-sample.txt");
        try { File.Delete(f); } catch { }
        RunOut("/usr/bin/sample", pid + " 2 -mayDie -f " + Q(f), 30000);
        string[] lines; try { lines = File.ReadAllLines(f); } catch { return (null, false, false); }
        int at = Array.FindIndex(lines, l => l.Contains("com.apple.main-thread"));
        if (at < 0) return (null, false, false);
        var head = System.Text.RegularExpressions.Regex.Match(lines[at], @"^\s*(\d+)\s");
        if (!head.Success) return (null, false, false);
        int total = int.Parse(head.Groups[1].Value);
        var frames = new List<string>(); bool modal = false;
        for (int i = at + 1; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Trim().Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(l, @"^\s*\d+\s+Thread_")) break;
            if (Modal.Any(l.Contains)) modal = true;
            var m = System.Text.RegularExpressions.Regex.Match(l, @"^[\s+!:|]*(\d+)\s+(.+?)\s+\(in [^)]+\)");
            if (m.Success && int.Parse(m.Groups[1].Value) >= total * 0.9) frames.Add(m.Groups[2].Value);
        }
        if (frames.Count == 0) return (null, false, modal);
        bool waits = LockWaits.Any(frames[frames.Count - 1].Contains);
        var shown = Enumerable.Reverse(frames).Where(x => !x.StartsWith("???")).Take(5).Select(x => { var p = x.IndexOf('('); return p > 0 ? x.Substring(0, p) : x; });
        return (string.Join(" ← ", shown), waits, modal);
    }

    /// One restart at a time: a second asker gets the same outcome. c == null: only waits for the one running.
    static string RestartEditor(Check c)
    {
        ManualResetEvent mine;
        lock (restartLock)
        {
            if (restartDone != null && !restartDone.WaitOne(0)) mine = null;
            else if (c == null) return lastRestart ?? "No restart is running.";
            else { mine = restartDone = new ManualResetEvent(false); restarting = true; restartNote = "force-quitting it"; }
        }
        if (mine == null) { restartDone.WaitOne(); return restartResult; }
        try
        {
            restartResult = Reopen(c);
            // not reopened: the front keeps the address 10 min (the person may open the project: it takes the front over)
            if (!Alive(editorPid)) { closedNote = restartResult; holdUntil = DateTime.UtcNow.AddMinutes(10); }
        }
        catch (Exception e) { restartResult = "FlexLab's restart of the frozen Unity failed: " + e.Message + ". Ask the person to look at Unity."; }
        finally
        {
            try { File.Delete(RestartMark); } catch { }
            lastRestart = restartResult; lastRestartAt = DateTime.UtcNow; lock (told) told.Clear();
            Log(restartResult);
            restartNote = null; restarting = false; mine.Set();
        }
        return restartResult;
    }

    static string Reopen(Check c)
    {
        int pid = editorPid; var proj = ProjectDir; var t0 = DateTime.UtcNow;
        // only this project's own editor: its pid, its command line naming this folder, not one of its import workers
        var cmd = RunOut("/bin/ps", "-o command= -p " + pid, 5000).Trim();
        if (!OwnEditor(cmd, proj, pid)) return "Unity wasn't restarted: process " + pid + " isn't this project's Unity (" + (cmd.Length > 160 ? cmd.Substring(0, 160) + "…" : cmd) + ").";
        int mac = cmd.IndexOf(".app/Contents/MacOS/", StringComparison.Ordinal);
        if (mac < 0) return "Unity wasn't restarted: its app couldn't be told from its command line.";
        var app = cmd.Substring(0, mac + 4);
        var version = System.Text.RegularExpressions.Regex.Match(app, @"/(\d+\.\d+\.\d+[a-z]\d+)/").Groups[1].Value;
        bool batch = cmd.IndexOf("-batchmode", StringComparison.OrdinalIgnoreCase) >= 0, nographics = cmd.IndexOf("-nographics", StringComparison.OrdinalIgnoreCase) >= 0;
        Directory.CreateDirectory(LiveDir); File.WriteAllText(RestartMark, pid.ToString());
        Log("Unity " + pid + " frozen: " + c.why + "; force-quitting it");
        RunOut("/bin/kill", "-9 " + pid, 5000);
        for (var until = DateTime.UtcNow.AddSeconds(20); Alive(pid) && DateTime.UtcNow < until; ) Thread.Sleep(250);
        if (Alive(pid)) return "Unity (pid " + pid + ") is frozen (" + c.why + ") and didn't end when force-quit. Ask the person to end it in Activity Monitor and open the project again.";
        // its import workers, now orphaned (they would hold the project's import database)
        foreach (var l in RunOut("/bin/ps", "-axo pid=,ppid=,command=", 5000).Split('\n'))
        {
            var f = l.Trim().Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 3 && (f[1] == pid.ToString() || f[1] == "1") && f[2].Contains("AssetImportWorker") && (Names(f[2], proj) || Cwd(int.Parse(f[0])) == proj.TrimEnd('/'))) RunOut("/bin/kill", "-9 " + f[0], 5000);
        }
        // no recovery question on the next start: Unity's scene backups go aside (nothing is deleted); a phase or reload mark of the
        // dead editor ("entering Play") must not outlive it; the lock file of a killed editor would stop the new one
        string backups = null;
        try
        {
            var b = Path.Combine(proj, "Temp", "__Backupscenes");
            if (Directory.Exists(b)) { backups = Path.Combine(LiveDir, "scene-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss")); Directory.CreateDirectory(Path.GetDirectoryName(backups)); Directory.Move(b, backups); }
        }
        catch { }
        foreach (var x in new[] { Path.Combine(proj, "Temp", "UnityLockfile"), Path.Combine(LiveDir, "phase.json"), Path.Combine(LiveDir, "reloading"), BeatFile })
            try { File.Delete(x); } catch { }
        var froze = "Unity froze: " + c.why + ". FlexLab force-quit this project's Unity (pid " + pid + ")";
        var lost = " Scene and prefab edits not saved before the freeze are lost" + (backups != null ? " (Unity's own scene backup was put aside in " + backups.Substring(proj.Length + 1) + ")" : "") +
                   "; files on disk are kept, and the game is out of Play. A call that was running when it froze may have taken effect in part: look before calling it again.";
        // memory: the frozen editor's is given back over a few seconds; a new one needs room (the freeze came with ~120 MB free)
        restartNote = "waiting for free memory";
        double gb = FreeGb();
        for (var until = DateTime.UtcNow.AddSeconds(60); gb >= 0 && gb < MinFreeGb && DateTime.UtcNow < until; gb = FreeGb()) Thread.Sleep(2000);
        if (gb >= 0 && gb < MinFreeGb)
            return froze + ", but did NOT open the project again: only " + gb.ToString("0.0") + " GB of memory is free (it needs " + MinFreeGb + " GB). Tell the person: close something, then open the project; FlexLab's address stays the same." + lost;
        double disk = -1; try { disk = new DriveInfo(proj).AvailableFreeSpace / 1073741824.0; } catch { }
        if (disk >= 0 && disk < MinDiskGb)
            return froze + ", but did NOT open the project again: only " + disk.ToString("0.0") + " GB of disk is free. Tell the person to free disk space, then open the project." + lost;
        // the same Unity, the same way it ran (a window, or batchmode for a test editor); never the Hub's one-time arguments
        restartNote = "opening the project";
        adoptedPid = 0;
        var t1 = DateTime.UtcNow;
        if (batch)
        {
            var psi = new ProcessStartInfo(app + "/Contents/MacOS/Unity", "-batchmode" + (nographics ? " -nographics" : "") + " -projectPath " + Q(proj) + " -logFile " + Q(Path.Combine(proj, "Logs", "editor-restarted.log"))) { UseShellExecute = false, CreateNoWindow = true };
            psi.EnvironmentVariables.Remove("MONO_PATH");   // the front's own: not Unity's
            Process.Start(psi);
        }
        else
        {   // FlexLab's own switches the frozen editor ran with (a test editor's FLEXLAB_NO_VOICE…) go along; `open` passes no other
            var env = new StringBuilder();
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (((string)e.Key).StartsWith("FLEXLAB_", StringComparison.Ordinal)) env.Append(" --env " + Q(e.Key + "=" + e.Value));
            RunOut("/usr/bin/open", "-na " + Q(app) + env + " --args -projectPath " + Q(proj), 30000);
        }
        // the new editor takes this front over once FlexLab starts in it, then answers
        for (var until = t1.AddMinutes(ReopenMinutes); DateTime.UtcNow < until; Thread.Sleep(1000))
        {
            restartNote = "opening the project — " + (DateTime.UtcNow - t1).TotalSeconds.ToString("0") + " s";
            if (adoptedPid == 0 || !Alive(adoptedPid)) continue;
            string r = null; var bp = bootPath;
            if (bp != null) try { if (Post("GET", bp, null, null, 1000, out r) != 200) r = null; } catch { r = null; }
            if (string.IsNullOrEmpty(r) && bp != null || BeatAge() > 10 || !File.Exists(BeatFile)) continue;
            return froze + " and opened the project again in Unity " + version + " (pid " + adoptedPid + "): it answers again after " + (DateTime.UtcNow - t0).TotalSeconds.ToString("0") + " s." + lost;
        }
        return froze + " and started it again (Unity " + version + "), but it hasn't come back in " + ReopenMinutes + " min. Ask the person to look at the Unity window (a license, a safe-mode or a crash dialog)." + lost;
    }

    static bool Names(string cmd, string proj)
    {
        var m = System.Text.RegularExpressions.Regex.Match(cmd, @"-projectpath\s+(""[^""]+""|\S+(?:\s(?!-)\S+)*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        var p = m.Groups[1].Value.Trim('"').TrimEnd('/');
        return string.Equals(p, proj.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }
    // an editor of this project, not one of its import workers: -projectPath names this folder, or (a path through a link, /tmp →
    // /private/tmp) its working folder is this one
    static bool OwnEditor(string cmd, string proj, int pid) => cmd.Contains("/Contents/MacOS/Unity") && !cmd.Contains("AssetImportWorker") && (Names(cmd, proj) || Cwd(pid) == proj.TrimEnd('/'));
    static string Cwd(int pid)
    {
        foreach (var l in RunOut("/usr/sbin/lsof", "-a -p " + pid + " -d cwd -Fn", 10000).Split('\n')) if (l.StartsWith("n/")) return l.Substring(1).TrimEnd('/');
        return null;
    }

    // free + inactive + speculative memory in GB (vm_stat); -1 unknown
    static double FreeGb()
    {
        var s = RunOut("/usr/bin/vm_stat", "", 5000);
        var ps = System.Text.RegularExpressions.Regex.Match(s, @"page size of (\d+)");
        if (!ps.Success) return -1;
        double pages = 0;
        foreach (var k in new[] { "Pages free", "Pages inactive", "Pages speculative" })
        {
            var m = System.Text.RegularExpressions.Regex.Match(s, k + @":\s+(\d+)");
            if (m.Success) pages += double.Parse(m.Groups[1].Value);
        }
        return pages * double.Parse(ps.Groups[1].Value) / 1073741824.0;
    }

    /// GET /flexlab-front/adopt/<editor pid>/<inner port>: the editor that just opened this project takes the front over, once its
    /// last editor is gone (a restart from here, or one not reopened that the person opens) — the same public address for every agent.
    static string Adopt(string abs)
    {
        var p = abs.Substring("/flexlab-front/adopt/".Length).Split('/');
        if (p.Length < 2 || !int.TryParse(p[0], out var pid) || !int.TryParse(p[1], out var inner)) return "no";
        if (Alive(editorPid) && editorPid != pid) return "busy";
        if (!OwnEditor(RunOut("/bin/ps", "-o command= -p " + pid, 5000).Trim(), ProjectDir, pid)) return "no";
        port = inner; editorPid = pid; adoptedPid = pid; closedNote = null; holdUntil = DateTime.MinValue;
        Log("Unity " + pid + " took the front over (inner port " + inner + ")");
        return "adopted " + Process.GetCurrentProcess().Id + " " + System.Reflection.Assembly.GetEntryAssembly().Location;
    }

    static string Why() { var p = front ? (restarting ? "FlexLab is restarting the frozen Unity: " + restartNote : Phase()) : null; return p == null ? "" : " (" + p + ")"; }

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
