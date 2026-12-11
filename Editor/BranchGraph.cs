using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// FlexLab → Branches: the team's own branch graph ("Branch Storyline", a VS Code extension: Release → Epic → Task, the
    /// workflow rules) in its own window beside Unity. Its page and graph code are used as they are, from where the extension is
    /// installed (or a folder chosen once): nothing of it is copied here. Unity serves them on 127.0.0.1 behind a token and runs the
    /// eight read-only git commands the graph is built from; the page builds the graph itself (BranchGraph~/host.js stands in for
    /// VS Code). View only: the menu's merge, squash, checkout and the rest stay in VS Code or Rider — switching branches under an
    /// open Unity is a risk of its own. Fetch is the one git command that changes anything (remote branches, never pruned).
    [InitializeOnLoad]
    public static class BranchGraph
    {
        const string ExtKey = "FlexLab.Live.BranchesExtension", OnKey = "FlexLab.Live.BranchesOn", TokenKey = "FlexLab.Live.BranchesToken";
        static string PortKey { get { uint h = 2166136261; foreach (var c in Path.GetFullPath(".")) h = (h ^ c) * 16777619; return "FlexLab.Live.BranchesPort." + h.ToString("x"); } }
        static HttpListener http;
        // read on the main thread when the server starts: the request threads use only these
        static string ext, host, root, git, token; static int port; static bool mac, win;   // read on the main thread: requests run on other threads

        static BranchGraph()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            // it was serving before the script reload: the same address again, so the open window just goes on
            if (SessionState.GetBool(OnKey, false)) EditorApplication.update += Resume;
        }

        static int tries; static double nextTry;
        static void Resume()
        {
            if (EditorApplication.timeSinceStartup < nextTry) return;
            nextTry = EditorApplication.timeSinceStartup + 1;
            bool done;
            try { done = !Valid(Extension(false)) || Serve(); }
            catch (Exception e) { done = false; if (tries == 9) FlexLog.LogWarning("[flexlab] Branches: the graph's address didn't come back after the script reload: " + e.Message); }
            if (done || ++tries >= 10) EditorApplication.update -= Resume;
        }

        [MenuItem("FlexLab/Branches", priority = 40)]
        public static void Open()
        {
            var dir = Extension(true);
            if (!Valid(dir)) return;
            if (!Serve()) { EditorUtility.DisplayDialog("FlexLab: Branches", "Couldn't open a local port for the branch graph.", "OK"); return; }
            Show($"http://127.0.0.1:{port}/{token}/");
        }

        // ── where the extension is ──
        static bool Valid(string d) => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "media", "view.html")) && File.Exists(Path.Combine(d, "src", "graph", "build.js"));

        /// The installed extension (newest version) or the folder chosen before; `ask`: if there is none, the person picks it.
        static string Extension(bool ask)
        {
            var saved = EditorPrefs.GetString(ExtKey, "");
            if (Valid(saved)) return saved;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var found = new[] { ".vscode", ".vscode-insiders", ".cursor", ".windsurf", ".vscode-oss" }
                .Select(e => Path.Combine(home, e, "extensions")).Where(Directory.Exists)
                .SelectMany(d => Directory.GetDirectories(d, "flexus.branch-storyline-vscode-*"))
                .Where(Valid).OrderByDescending(d => Version.TryParse(d.Substring(d.LastIndexOf('-') + 1), out var v) ? v : new Version()).FirstOrDefault();
            if (found != null || !ask) return found;
            if (!EditorUtility.DisplayDialog("FlexLab: Branches", "The branch graph comes from the Branch Storyline extension, and it isn't installed in VS Code here.\n\n" +
                "Choose its folder (the one with media and src in it: the extension's repository or an unpacked copy).", "Choose…", "Cancel")) return null;
            var pick = EditorUtility.OpenFolderPanel("Branch Storyline folder", home, "");
            if (string.IsNullOrEmpty(pick)) return null;
            if (!Valid(pick)) { EditorUtility.DisplayDialog("FlexLab: Branches", "That folder has no media/view.html and src/graph/build.js: it isn't Branch Storyline.", "OK"); return null; }
            EditorPrefs.SetString(ExtKey, pick);
            return pick;
        }

        // ── the local server ──
        static bool Serve()
        {
            if (http != null) return true;
            ext = Extension(false); if (!Valid(ext)) return false;
            host = Path.Combine(Hot.HotReload.PackageDir(), "Editor", "BranchGraph~");
            root = Path.GetFullPath("."); git = FlexSetup.Git; mac = Application.platform == RuntimePlatform.OSXEditor; win = Application.platform == RuntimePlatform.WindowsEditor;
            token = SessionState.GetString(TokenKey, ""); if (token.Length == 0) SessionState.SetString(TokenKey, token = Guid.NewGuid().ToString("N"));
            // the same port each time (the page keeps its settings per address), another one when it's taken
            foreach (var p in new[] { EditorPrefs.GetInt(PortKey, 0), FreePort() })
                try { if (p <= 0) continue; var h = new HttpListener(); h.Prefixes.Add($"http://127.0.0.1:{p}/"); h.Start(); http = h; port = p; AgentMcp.NoInherit(p); break; }
                catch { }
            if (http == null) return false;
            EditorPrefs.SetInt(PortKey, port); SessionState.SetBool(OnKey, true);
            var mine = http;
            Task.Run(async () =>
            {
                while (mine.IsListening)
                {
                    HttpListenerContext ctx;
                    try { ctx = await mine.GetContextAsync(); } catch { break; }
                    _ = Task.Run(() => Handle(ctx));
                }
            });
            return true;
        }

        static void Stop()
        {
            try { http?.Stop(); http?.Close(); } catch { }
            http = null;
        }

        static int FreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
        }

        static void Handle(HttpListenerContext ctx)
        {
            var res = ctx.Response;
            try
            {
                var path = Uri.UnescapeDataString(ctx.Request.Url.AbsolutePath);
                if (!path.StartsWith("/" + token + "/")) { res.StatusCode = 404; return; }
                path = path.Substring(token.Length + 2);
                if (path == "") Send(res, "text/html; charset=utf-8", Page());
                else if (path == "snapshot") Send(res, "application/json; charset=utf-8", Snapshot(ctx.Request.QueryString["days"], ctx.Request.QueryString["fetch"] == "1"));
                else if (path == "fingerprint") Send(res, "text/plain; charset=utf-8", Fingerprint(Repo()));
                else if (path.StartsWith("media/")) ServeFile(res, ext, path);
                else if (path.StartsWith("src/graph/") && path.EndsWith(".js")) ServeFile(res, ext, path);
                else if (path.StartsWith("host/")) ServeFile(res, host, path.Substring(5));
                else res.StatusCode = 404;
            }
            catch (Exception e) { try { res.StatusCode = 500; Send(res, "text/plain; charset=utf-8", e.Message); } catch { } }
            finally { try { res.Close(); } catch { } }
        }

        static void Send(HttpListenerResponse res, string type, string body)
        {
            var b = Encoding.UTF8.GetBytes(body);
            res.ContentType = type; res.Headers["Cache-Control"] = "no-store"; res.ContentLength64 = b.Length;
            res.OutputStream.Write(b, 0, b.Length);
        }

        static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
        { [".js"] = "text/javascript; charset=utf-8", [".css"] = "text/css; charset=utf-8", [".svg"] = "image/svg+xml", [".html"] = "text/html; charset=utf-8", [".png"] = "image/png" };
        // a file under `dir` only (no way out of it with ..)
        static void ServeFile(HttpListenerResponse res, string dir, string rel)
        {
            var full = Path.GetFullPath(Path.Combine(dir, rel));
            if (!full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar) || !System.IO.File.Exists(full)) { res.StatusCode = 404; return; }
            var b = System.IO.File.ReadAllBytes(full);
            res.ContentType = Types.TryGetValue(Path.GetExtension(full), out var t) ? t : "application/octet-stream";
            res.Headers["Cache-Control"] = "no-store"; res.ContentLength64 = b.Length;
            res.OutputStream.Write(b, 0, b.Length);
        }

        // the extension's page as VS Code fills it, with host.js in VS Code's place
        static string Page()
        {
            var nonce = Guid.NewGuid().ToString("N");
            var html = System.IO.File.ReadAllText(Path.Combine(ext, "media", "view.html"))
                .Replace("{{nonce}}", nonce).Replace("{{csp}}", "'self'").Replace("{{media}}", $"/{token}/media");
            // its graph code runs in the page (new Function: 'unsafe-eval'); everything else only from this address
            html = System.Text.RegularExpressions.Regex.Replace(html, "<meta http-equiv=\"Content-Security-Policy\"[^>]*>",
                $"<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; script-src 'self' 'unsafe-eval' 'nonce-{nonce}';\">");
            var head = $"<title>Branches</title><link rel=\"stylesheet\" href=\"/{token}/host/host.css\"><script nonce=\"{nonce}\" src=\"/{token}/host/host.js\"></script>";
            var at = html.IndexOf("<link", StringComparison.Ordinal);   // before the extension's own stylesheet: its rules win over the stand-in theme
            return at < 0 ? html.Replace("</head>", head + "</head>") : html.Insert(at, head);
        }

        // ── git (read only; Fetch is the one exception) ──
        static (bool ok, string outp, string err) Git(string dir, params string[] args)
        {
            var psi = new ProcessStartInfo(git) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            if (mac) { var p0 = psi.EnvironmentVariables["PATH"] ?? ""; foreach (var d in new[] { "/opt/homebrew/bin", "/usr/local/bin" }) if (!p0.Split(':').Contains(d)) p0 += ":" + d; psi.EnvironmentVariables["PATH"] = p0; }
            using var p = Process.Start(psi);
            var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } return (false, "", "git didn't finish in 2 minutes"); }
            return (p.ExitCode == 0, o.Result, e.Result.Trim());
        }
        static string Out(string dir, params string[] args) { var r = Git(dir, args); if (!r.ok) throw new Exception(r.err.Length > 0 ? r.err : "git " + args[0] + " failed"); return r.outp; }

        static string Repo() => Out(root, "rev-parse", "--show-toplevel").Trim();
        static readonly string[] Refs = { "for-each-ref", "--format=%(refname)%09%(objectname)%09%(upstream)", "refs/heads", "refs/remotes" };

        static string Fingerprint(string repo)
        {
            var refs = Task.Run(() => Out(repo, Refs)); var head = Task.Run(() => Out(repo, "rev-parse", "HEAD")); var cur = Task.Run(() => Out(repo, "rev-parse", "--abbrev-ref", "HEAD"));
            return refs.Result + "\n" + head.Result.Trim() + "\n" + cur.Result.Trim();
        }

        // the eight commands of the extension's readSnapshot (src/git.js), in parallel
        static string Snapshot(string daysArg, bool fetch)
        {
            try
            {
                int days = int.TryParse(daysArg, out var d) ? Math.Max(1, Math.Min(3650, d)) : 14;
                var repo = Repo();
                if (fetch) { var f = Git(repo, "fetch", "--all"); if (!f.ok) throw new Exception("Fetch failed: " + f.err); }
                string[] all = { "--branches", "--remotes", "HEAD" };
                Task<string> Run(params string[] a) => Task.Run(() => Out(repo, a));
                var refs = Run(Refs);
                var history = Run(new[] { "log" }.Concat(all).Concat(new[] { "--date-order", "--format=%H%x1f%P%x1f%ct%x1f%s" }).ToArray());
                var recent = Run(new[] { "log" }.Concat(all).Concat(new[] { $"--since={days} days ago", "--date-order", "--no-renames", "--raw", "--no-abbrev", "--format=%x1e%H%x1f%an%x1f%at" }).ToArray());
                var head = Run("rev-parse", "HEAD");
                var current = Run("rev-parse", "--abbrev-ref", "HEAD");
                var reflog = Task.Run(() => Git(repo, "reflog", "show", "--all", "--date=unix", "--format=%gD%x1f%H%x1f%gs") is var r && r.ok ? r.outp : "");
                var squash = Run(new[] { "log" }.Concat(all).Concat(new[] { $"--since={days} days ago", "--grep=^Squashed commit of the following", "--format=%x1e%H%x1f%b" }).ToArray());
                var config = Task.Run(() => Git(repo, "config", "--local", "--get-regexp", "^storyline\\.") is var r && r.ok ? r.outp : "");
                var snap = new JObject
                {
                    ["refs"] = refs.Result, ["history"] = history.Result, ["recent"] = recent.Result, ["head"] = head.Result.Trim(), ["current"] = current.Result.Trim(),
                    ["reflog"] = reflog.Result, ["squashLog"] = squash.Result, ["config"] = config.Result,
                };
                return new JObject
                {
                    ["repo"] = Path.GetFileName(repo), ["trunk"] = new JArray(Trunk(repo)), ["snapshot"] = snap,
                    ["fingerprint"] = refs.Result + "\n" + head.Result.Trim() + "\n" + current.Result.Trim(),
                }.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception e) { return new JObject { ["error"] = (e is AggregateException a ? a.InnerException ?? e : e).Message }.ToString(); }
        }

        /// The trunk branches as the extension's setting gives them: its default, the person's VS Code settings, the repo's .vscode/settings.json.
        static string[] Trunk(string repo)
        {
            string[] trunk = { "Release-1.0.0", "main", "master", "develop" };
            string[] From(string file, Func<JObject, JToken> pick)
            {
                try { return System.IO.File.Exists(file) && pick(JObject.Parse(System.IO.File.ReadAllText(file))) is JArray a && a.Count > 0 ? a.Select(x => (string)x).Where(x => !string.IsNullOrEmpty(x)).ToArray() : null; }
                catch { return null; }
            }
            trunk = From(Path.Combine(ext, "package.json"), j => j.SelectToken("contributes.configuration.properties['branchExplorer.trunkBranches'].default")) ?? trunk;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var user = mac ? Path.Combine(home, "Library", "Application Support", "Code", "User", "settings.json")
                     : win ? Path.Combine(appData, "Code", "User", "settings.json") : Path.Combine(home, ".config", "Code", "User", "settings.json");
            trunk = From(user, j => j["branchExplorer.trunkBranches"]) ?? trunk;
            return From(Path.Combine(repo, ".vscode", "settings.json"), j => j["branchExplorer.trunkBranches"]) ?? trunk;
        }

        // ── the window ──
        // its own app window (Chrome or Edge, a profile of its own), or the default browser
        static void Show(string url) => ShowApp(url, "branches-browser", 1400, 800);
        /// A page as an app window of its own (Chrome or Edge, with a profile of its own), or in the default browser.
        internal static void ShowApp(string url, string profileName, int w, int h)
        {
            var b = FlexDictation.Browser();
            if (b == null) { Application.OpenURL(url); return; }
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlexLab", profileName);
            Directory.CreateDirectory(profile);
            var args = $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --window-size={w},{h} --app={url}";
            try
            {
                if (Application.platform == RuntimePlatform.OSXEditor) Process.Start(new ProcessStartInfo("/usr/bin/open", $"-n -a \"{b}\" --args {args}") { UseShellExecute = false });
                else if (Application.platform == RuntimePlatform.LinuxEditor) Process.Start(new ProcessStartInfo(b, args) { UseShellExecute = false });
                else LiveAgent.StartNoInherit(new ProcessStartInfo(b, args));   // not holding Unity's handles (the game's ports)
            }
            catch { Application.OpenURL(url); }
        }
    }
}
