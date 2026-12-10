using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace FlexLab.Live
{
    /// FlexLab's tools in the person's other Claude Code (terminal, VS Code, the desktop app): one stable address for FlexLab's
    /// MCP server per project — the port comes from the project's path and is kept, with its secret token, in
    /// Library/FlexLabLive/mcp.json (not in git), so it survives Unity restarts. "Connect" registers that address with
    /// `claude mcp add --scope local` (this person, this project only: never a committed .mcp.json, the token is a secret) and
    /// writes the rules for agents into CLAUDE.local.md (kept out of git via .git/info/exclude); "Disconnect" removes both.
    public static class FlexConnect
    {
        public const string Name = "flexlab";
        const int Low = 47000, Range = 2000;
        static string File => Path.Combine("Library", "FlexLabLive", "mcp.json");
        const string Begin = "<!-- FlexLab rules: begin (FlexLab writes this block; Disconnect in FlexLab → Settings removes it) -->";
        const string End = "<!-- FlexLab rules: end -->";
        public static event Action Changed;
        public static int Port { get; private set; }
        public static string Token { get; private set; } = "";
        public static string Url => Port > 0 ? $"http://127.0.0.1:{Port}/mcp/{Token}" : null;
        public static string Note { get; private set; } = "";
        public static bool Busy => working != null && !working.IsCompleted;
        static Task working;

        internal static JObject Read() { try { return System.IO.File.Exists(File) ? JObject.Parse(System.IO.File.ReadAllText(File)) : new JObject(); } catch { return new JObject(); } }
        internal static void Write(JObject j) { try { Directory.CreateDirectory(Path.GetDirectoryName(File)); System.IO.File.WriteAllText(File, j.ToString()); } catch (Exception e) { FlexLog.LogWarning("[flexlab] " + e.Message); } }
        public static bool Connected => (bool?)Read()["connected"] == true;

        /// This project's token (made once and kept) and the ports to try in order: the saved one, the project's own (from a
        /// hash of its path, inside 47000–48999), then the ones after it — another program on that port is passed over.
        public static (string token, IEnumerable<int> ports) Address()
        {
            var j = Read();
            // a project folder copied with its Library carries the other one's address and token: two editors would share them,
            // and a chat would reach the wrong one. A file made for another folder starts over here (Claude Code is registered anew).
            var here = ProjectPath();
            var made = (string)j["project"];
            if (made != null ? made != here : j["port"] != null && (int?)j["port"] != OwnPort())
            {
                if (j.HasValues) FlexLog.Log("[flexlab] FlexLab's address here came from another folder (a copied project): making this project its own");
                j = new JObject();
            }
            if (made != here) { j["project"] = here; Write(j); }
            var token = (string)j["token"];
            if (string.IsNullOrEmpty(token)) { token = Guid.NewGuid().ToString("N"); j["token"] = token; Write(j); }
            int saved = (int?)j["port"] ?? 0, own = OwnPort();
            IEnumerable<int> Ports()
            {
                if (saved >= Low && saved < Low + Range) yield return saved;
                for (int i = 0; i < 30; i++) { var p = Low + (own - Low + i) % Range; if (p != saved) yield return p; }
            }
            return (token, Ports());
        }

        /// The project's own port: an FNV-1a hash of its full path (the same on every start, different for two projects).
        static string ProjectPath()
        {
            var path = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/');
            return Application.platform == RuntimePlatform.WindowsEditor ? path.ToLowerInvariant() : path;
        }

        public static int OwnPort()
        {
            var path = ProjectPath();
            uint h = 2166136261;
            foreach (var b in Encoding.UTF8.GetBytes(path)) { h ^= b; h *= 16777619; }
            return Low + (int)(h % Range);
        }

        /// The server is up on this port: remember it; when the address the person's Claude Code knows is now different, register it again.
        public static void Started(int port, string token)
        {
            Port = port; Token = token;
            var j = Read();
            if ((int?)j["port"] != port) { j["port"] = port; Write(j); }
            if ((bool?)j["connected"] == true && !Application.isBatchMode)
            {
                // also when an earlier FlexLab registered Claude Code through the stdio relay: the plain address waits over reloads now (the front)
                bool relayMoved = LiveAgent.ClaudePath.Length > 0 && j["claudeRelay"] != null;
                if ((int?)j["registeredPort"] != port || (string)j["registeredToken"] != token || relayMoved) { FlexLog.Log("[flexlab] FlexLab tools moved to port " + port + ": registering them again"); Connect(FlexClients.All().Any(c => c.Has)); }
                else EditorApplication.delayCall += () =>
                {
                    // Claude Code's own config can lose the entry (a running Claude Code writes its whole file back from memory):
                    // look at what it really holds, off the main thread, and register again when it isn't this address
                    var want = Url; var root = Path.GetFullPath("."); bool win = Application.platform == RuntimePlatform.WindowsEditor;
                    if (want != null && LiveAgent.ClaudePath.Length > 0)
                        System.Threading.Tasks.Task.Run(() => ClaudeKnows(root, want, win)).ContinueWith(t =>
                        {
                            if (t.Result == false) FlexSetup.OnMain(() => { FlexLog.Log("[flexlab] Claude Code's entry for this project points elsewhere: registering FlexLab's tools again"); Connect(false); });
                        });
                    try { WriteRules(); } catch { }   // keeps the rules the same as this FlexLab version's
                    try { WriteAppGuard(); } catch (Exception e) { FlexLog.LogWarning("[flexlab] .claude/settings.local.json: " + e.Message); }
                    // the other agents start the relay by its path: a new Unity version or FlexLab update builds a new one
                    try
                    {
                        if (FlexClients.All().Any(c => c.Has) && McpRelay.Stdio(Url)?.args[0] is string exe && exe != (string)Read()["registeredRelay"])
                        {
                            FlexLog.Log("[flexlab] FlexLab's relay changed: updating the other agents' entries");
                            FlexClients.Connect(Url);
                            var j2 = Read(); j2["registeredRelay"] = exe; Write(j2);
                        }
                    }
                    catch (Exception e) { FlexLog.LogWarning("[flexlab] other agents: " + e.Message); }
                };
            }
            else if (j["auto"] == null && !Application.isBatchMode)
                EditorApplication.delayCall += () => Auto("FlexLab started");   // once per project: no button to press
        }

        /// The person's Claude Code (any: VS Code, a terminal, the Claude app) gets FlexLab's tools in this project by itself —
        /// tried once per project, and again when their Claude Code connects itself to FlexLab (the connect prompt).
        public static void Auto(string why)
        {
            if (Busy || Connected || Url == null || LiveAgent.ClaudePath.Length == 0) return;
            var j = Read(); j["auto"] = true; Write(j);
            FlexLog.Log("[flexlab] " + why + ": giving your Claude Code FlexLab's tools in this project");
            Connect(false);   // Claude Code only: the other agents' files in the person's home are written only from the Connect button
        }

        /// Does Claude Code's config (~/.claude.json, this project's local entry) hold FlexLab at this address? Null when it can't tell.
        static bool? ClaudeKnows(string root, string url, bool win)
        {
            try
            {
                var f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
                if (!System.IO.File.Exists(f)) return null;
                var j = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(f));
                if (j["projects"] is not Newtonsoft.Json.Linq.JObject projects) return null;
                bool shared = SharedGit(root, out var main);
                var key = (shared ? main : root).Replace('\\', '/').TrimEnd('/');
                var p = projects.Properties().FirstOrDefault(x => string.Equals(x.Name.Replace('\\', '/').TrimEnd('/'), key, win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                var local = (string)p?.Value["mcpServers"]?[Name]?["url"];
                if (!shared) return local == url;
                // a worktree: no shared local entry (it would win over the folder's file), and the folder's .mcp.json at this address
                var mj = Path.Combine(root, ".mcp.json");
                return local == null && System.IO.File.Exists(mj) && (string)JObject.Parse(System.IO.File.ReadAllText(mj))["mcpServers"]?[Name]?["url"] == url;
            }
            catch { return null; }
        }

        /// Is this project's git shared with other worktrees (it is one, or it has some)? `main`: the main working folder.
        static bool SharedGit(string root, out string main)
        {
            main = root;
            try
            {
                var dot = Path.Combine(root, ".git");
                if (System.IO.File.Exists(dot))
                {   // a worktree: "gitdir: <main>/.git/worktrees/<name>"
                    var line = System.IO.File.ReadAllText(dot).Trim();
                    var gd = line.StartsWith("gitdir:") ? line.Substring(7).Trim().Replace('\\', '/') : "";
                    int k = gd.IndexOf("/.git/worktrees/", StringComparison.Ordinal);
                    if (k < 0) return false;
                    main = gd.Substring(0, k);
                    return true;
                }
                var wt = Path.Combine(dot, "worktrees");
                return Directory.Exists(wt) && Directory.GetDirectories(wt).Length > 0;
            }
            catch { return false; }
        }

        /// FlexLab's entry in the folder's .mcp.json (other servers kept), approved for Claude Code in .claude/settings.local.json,
        /// both kept out of git (the repository's info/exclude).
        static void WriteMcpJson(string root, string url)
        {
            var mj = Path.Combine(root, ".mcp.json");
            var j = System.IO.File.Exists(mj) ? JObject.Parse(System.IO.File.ReadAllText(mj)) : new JObject();
            if (j["mcpServers"] is not JObject servers) j["mcpServers"] = servers = new JObject();
            servers[Name] = new JObject { ["type"] = "http", ["url"] = url };
            System.IO.File.WriteAllText(mj, j.ToString());
            var sl = Path.Combine(root, ".claude", "settings.local.json");
            var s = System.IO.File.Exists(sl) ? JObject.Parse(System.IO.File.ReadAllText(sl)) : new JObject();
            if (s["enabledMcpjsonServers"] is not JArray on) s["enabledMcpjsonServers"] = on = new JArray();
            if (!on.Any(x => (string)x == Name)) { on.Add(Name); Directory.CreateDirectory(Path.GetDirectoryName(sl)); System.IO.File.WriteAllText(sl, s.ToString()); }
            Exclude(root, "/.mcp.json"); Exclude(root, "/.claude/settings.local.json");
        }

        static void RemoveMcpJson(string root)
        {
            var mj = Path.Combine(root, ".mcp.json");
            if (!System.IO.File.Exists(mj)) return;
            var j = JObject.Parse(System.IO.File.ReadAllText(mj));
            if (j["mcpServers"] is JObject servers && servers.Remove(Name))
            {
                if (!servers.HasValues && j.Properties().Count() == 1) System.IO.File.Delete(mj);
                else System.IO.File.WriteAllText(mj, j.ToString());
            }
        }

        /// A line in the repository's info/exclude (shared by its worktrees), unless git already ignores or tracks that path.
        static void Exclude(string root, string pattern)
        {
            if (!SharedGit(root, out var main)) return;
            var path = pattern.TrimStart('/');
            if (FlexSetup.Exec(FlexSetup.Git, new[] { "-C", root, "check-ignore", "-q", path }, 10000).code == 0) return;   // ignored already
            if (FlexSetup.Exec(FlexSetup.Git, new[] { "-C", root, "ls-files", "--error-unmatch", path }, 10000).code == 0) return;   // tracked: leave it
            var ex = Path.Combine(main, ".git", "info", "exclude");
            var lines = System.IO.File.Exists(ex) ? System.IO.File.ReadAllLines(ex) : new string[0];
            if (lines.Contains(pattern)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(ex));
            System.IO.File.AppendAllText(ex, (lines.Length > 0 && !System.IO.File.ReadAllText(ex).EndsWith("\n") ? "\n" : "") + pattern + "\n");
        }

        public static void Connect() => Connect(true);

        /// Register FlexLab's tools with the person's Claude Code for this project (the rules into CLAUDE.local.md) and, with `others`,
        /// with their other installed agents: Claude Desktop, Cursor, Codex (FlexClients).
        public static void Connect(bool others)
        {
            if (Busy) return;
            var claude = LiveAgent.ClaudePath;
            if (Url == null) { Note = "FlexLab's tools aren't running (restart Unity)"; Changed?.Invoke(); return; }
            var url = Url; int port = Port; var token = Token;
            var said = new List<string>();
            if (others)
            {
                try { said = FlexClients.Connect(url); } catch (Exception e) { said.Add("other agents: " + e.Message); }
                foreach (var s in said) FlexLog.Log("[flexlab] " + s);   // names and steps only: the address (its token) never goes to the log
                var relayExe = McpRelay.Stdio(url)?.args[0];
                if (relayExe != null) { var jr = Read(); jr["registeredRelay"] = relayExe; Write(jr); }
            }
            string Others() => said.Count > 0 ? "; " + string.Join("; ", said) : "";
            bool othersOk = FlexClients.All().Any(c => c.Has);
            if (claude.Length == 0)
            {
                var j0 = Read(); j0["connected"] = othersOk; if (othersOk) { j0["registeredPort"] = port; j0["registeredToken"] = token; } Write(j0);
                Note = (othersOk ? "connected" : "no agent to connect") + " (Claude Code isn't installed)" + Others();
                Changed?.Invoke(); FlexSetup.Refresh(); return;
            }
            Note = "connecting…"; Changed?.Invoke();
            var add = AddArgs(url);
            var root = Path.GetFullPath(".");
            bool shared = SharedGit(root, out _);
            working = Task.Run(() =>
            {
                FlexSetup.Exec(claude, new[] { "mcp", "remove", Name, "--scope", "local" }, 20000);   // an older address, if any
                // a repository with worktrees: Claude Code keeps one local entry for all of them (under the main folder's path), so
                // two editors would take it from each other. Each folder gets its own .mcp.json instead (kept out of git).
                if (shared) { try { WriteMcpJson(root, url); return (0, ""); } catch (Exception e) { return (1, e.Message); } }
                var (code, output) = FlexSetup.Exec(claude, add, 30000);
                return (code, output);
            }).ContinueWith(t =>
            {
                var (code, output) = t.IsFaulted ? (-1, t.Exception?.InnerException?.Message ?? "") : t.Result;
                FlexSetup.OnMain(() =>
                {
                    if (code != 0)
                    {
                        Note = "Claude Code: couldn't connect: " + Last(output) + Others(); FlexLog.LogWarning("[flexlab] claude mcp add failed (exit " + code + ")");
                        if (othersOk) { var jo = Read(); jo["connected"] = true; jo["registeredPort"] = port; jo["registeredToken"] = token; Write(jo); }
                    }
                    else
                    {
                        var j = Read(); j["connected"] = true; j["registeredPort"] = port; j["registeredToken"] = token;
                        j.Remove("claudeRelay");
                        Write(j);
                        try { WriteAppGuard(); } catch (Exception e) { FlexLog.LogWarning("[flexlab] .claude/settings.local.json: " + e.Message); }
                        try { WriteRules(); Note = "connected — start Claude Code in this project's folder" + Others(); }
                        catch (Exception e) { Note = "connected, but CLAUDE.local.md couldn't be written: " + e.Message; }
                        FlexLog.Log("[flexlab] FlexLab tools registered for Claude Code in this project (" + Name + " → port " + port + (shared ? ", this folder's .mcp.json: a git worktree" : "") + ")");
                    }
                    Changed?.Invoke(); FlexSetup.Refresh();
                });
            });
        }

        /// The exact `claude mcp add` arguments (local scope; the working directory is the project root). The plain address: FlexLab's
        /// front holds it while Unity compiles or enters Play, so a tool call then waits instead of failing.
        public static string[] AddArgs(string url) => new[] { "mcp", "add", "--transport", "http", "--scope", "local", Name, url };

        /// Remove the registration and the rules block.
        public static void Disconnect()
        {
            if (Busy) return;
            var claude = LiveAgent.ClaudePath;
            FlexClients.Disconnect();   // Claude Desktop, Cursor, Codex: only FlexLab's entry goes
            Note = "disconnecting…"; Changed?.Invoke();
            working = Task.Run(() => claude.Length > 0 ? FlexSetup.Exec(claude, new[] { "mcp", "remove", Name, "--scope", "local" }, 20000) : (0, "")).ContinueWith(t =>
            {
                FlexSetup.OnMain(() =>
                {
                    try { RemoveMcpJson(Path.GetFullPath(".")); } catch (Exception e) { FlexLog.LogWarning("[flexlab] .mcp.json: " + e.Message); }
                    var j = Read(); j["connected"] = false; j.Remove("registeredPort"); j.Remove("registeredToken"); j.Remove("registeredRelay"); Write(j);
                    try { RemoveRules(); } catch (Exception e) { FlexLog.LogWarning("[flexlab] CLAUDE.local.md: " + e.Message); }
                    try { RemoveAppGuard(); } catch (Exception e) { FlexLog.LogWarning("[flexlab] .claude/settings.local.json: " + e.Message); }
                    Note = "disconnected"; FlexLog.Log("[flexlab] FlexLab tools removed from Claude Code in this project");
                    Changed?.Invoke(); FlexSetup.Refresh();
                });
            });
        }

        /// Is the registration there, with this address? (`claude mcp get flexlab` in the project folder; blocking, a few seconds.)
        public static (bool ok, string why) Registered()
        {
            var claude = LiveAgent.ClaudePath;
            if (claude.Length == 0) return (false, "Claude Code isn't installed");
            var (code, output) = FlexSetup.Exec(claude, new[] { "mcp", "get", Name }, 30000);
            if (code != 0) return (false, "not registered: " + Last(output));
            if (Url != null && !output.Contains(Url)) return (false, "registered with another address (Connect again)");
            return (true, "registered for this project (local scope)");
        }

        // ── the rules for agents in CLAUDE.local.md ──

        static string RulesText()
        {
            var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(FlexConnect).Assembly);
            var f = pkg != null ? Path.Combine(pkg.resolvedPath, "AGENT.md") : null;
            if (f == null || !System.IO.File.Exists(f)) throw new Exception("AGENT.md of the package not found");
            var all = System.IO.File.ReadAllText(f).Replace("\r\n", "\n");
            var at = all.IndexOf("\n## Objects in the scene", StringComparison.Ordinal) + 1;
            var rules = (at > 0 ? all.Substring(at) : all).TrimEnd();
            // the details, one section per topic: a copy inside the project (the package folder's name changes with updates)
            var more = Path.Combine(pkg.resolvedPath, "AGENT-MORE.md");
            if (System.IO.File.Exists(more))
            {
                var copy = Path.Combine("Library", "FlexLabLive", "agent-more.md");
                Directory.CreateDirectory(Path.GetDirectoryName(copy)); System.IO.File.Copy(more, copy, true);
                rules += "\n\n`AGENT-MORE.md` is at `Library/FlexLabLive/agent-more.md` (in this project).";
            }
            return rules + "\n\nFlexLab's MCP tools are the `flexlab` server (`run`, …); they work while Unity is open with this project.";
        }

        static string LocalMd => Path.Combine(Path.GetFullPath("."), "CLAUDE.local.md");

        public static void WriteRules()
        {
            var block = Begin + "\n" + RulesText() + "\n" + End;
            var old = System.IO.File.Exists(LocalMd) ? System.IO.File.ReadAllText(LocalMd).Replace("\r\n", "\n") : "";
            int b = old.IndexOf(Begin, StringComparison.Ordinal), e = old.IndexOf(End, StringComparison.Ordinal);
            var now = b >= 0 && e > b ? old.Substring(0, b) + block + old.Substring(e + End.Length)
                    : (old.Length > 0 ? old.TrimEnd() + "\n\n" : "") + block + "\n";
            if (now == old) return;
            System.IO.File.WriteAllText(LocalMd, now);
            ExcludeFromGit("CLAUDE.local.md");
        }

        public static void RemoveRules()
        {
            if (!System.IO.File.Exists(LocalMd)) return;
            var old = System.IO.File.ReadAllText(LocalMd).Replace("\r\n", "\n");
            int b = old.IndexOf(Begin, StringComparison.Ordinal), e = old.IndexOf(End, StringComparison.Ordinal);
            if (b < 0 || e < b) return;
            var now = (old.Substring(0, b).TrimEnd() + "\n\n" + old.Substring(e + End.Length).TrimStart()).Trim();
            if (now.Length == 0) System.IO.File.Delete(LocalMd); else System.IO.File.WriteAllText(LocalMd, now + "\n");
        }

        // The Claude app and a terminal in this project ask FlexLab before each message they send (a UserPromptSubmit hook in
        // .claude/settings.local.json, the person's own file — FlexLab's entry only): while FlexLab AI works on that same
        // conversation the message waits until it's done instead of splitting it in two, then goes with what FlexLab AI said meanwhile
        // (AgentMcp's hook, LiveAgent.PromptState and Meanwhile). Unity closed: the message goes at once.
        static string SettingsLocal => Path.Combine(Path.GetFullPath("."), ".claude", "settings.local.json");
        static bool OurHook(JObject h) => ((string)h["command"] ?? "") is var c && c.Contains("http://127.0.0.1:") && c.Contains("/hook/");
        /// Takes FlexLab's entries out of the file's UserPromptSubmit hooks; true if it had any.
        static bool DropAppGuard(JObject s)
        {
            bool had = false;
            foreach (var ev in new[] { "UserPromptSubmit", "PreToolUse", "Stop" })
            {
                if (s["hooks"]?[ev] is not JArray ups) continue;
                foreach (var g in ups.OfType<JObject>().ToList())
                    if (g["hooks"] is JArray hs)
                    {
                        foreach (var h in hs.OfType<JObject>().Where(OurHook).ToList()) { h.Remove(); had = true; }
                        if (!hs.HasValues) g.Remove();
                    }
                if (!ups.HasValues) ((JObject)s["hooks"]).Remove(ev);
            }
            if (s["hooks"] is JObject ho && !ho.HasValues) s.Remove("hooks");
            return had;
        }
        static void WriteAppGuard()
        {
            if (Port <= 0 || string.IsNullOrEmpty(Token)) return;
            // while FlexLab AI answers in that conversation the check holds the message (up to 20 minutes) and lets it go when it's done;
            // Unity closed: the message goes as usual
            var cmd = $"curl -s -m 1260 -X POST -H \"Content-Type: application/json\" --data-binary @- http://127.0.0.1:{Port}/hook/{Token} || exit 0";
            JObject s;
            try { s = System.IO.File.Exists(SettingsLocal) ? JObject.Parse(System.IO.File.ReadAllText(SettingsLocal)) : new JObject(); }
            catch { return; }   // a file that doesn't read as JSON: the person's to fix, left as it is
            var before = s.ToString();
            DropAppGuard(s);
            if (s["hooks"] is not JObject hooks) s["hooks"] = hooks = new JObject();
            if (hooks["UserPromptSubmit"] is not JArray ups) hooks["UserPromptSubmit"] = ups = new JArray();
            ups.Add(new JObject { ["hooks"] = new JArray { new JObject { ["type"] = "command", ["command"] = cmd, ["timeout"] = 1300,
                ["statusMessage"] = "FlexLab AI: if it's answering in Unity, your message goes when it finishes" } } });
            // its edits and shell commands: a file FlexLab AI is changing right now waits, and broad git commands wait while others work
            // (answered at once; Unity closed or busy: the call goes ahead)
            if (hooks["PreToolUse"] is not JArray pre) hooks["PreToolUse"] = pre = new JArray();
            pre.Add(new JObject { ["matcher"] = "Edit|Write|MultiEdit|NotebookEdit|Bash", ["hooks"] = new JArray { new JObject { ["type"] = "command",
                ["command"] = $"curl -s -m 5 -X POST -H \"Content-Type: application/json\" --data-binary @- http://127.0.0.1:{Port}/hook/{Token}/app || exit 0", ["timeout"] = 10 } } });
            // the end of its turn: the Play FlexLab entered for its checks is left (it can't tell FlexLab otherwise)
            if (hooks["Stop"] is not JArray stop) hooks["Stop"] = stop = new JArray();
            stop.Add(new JObject { ["hooks"] = new JArray { new JObject { ["type"] = "command",
                ["command"] = $"curl -s -m 5 -X POST -H \"Content-Type: application/json\" --data-binary @- http://127.0.0.1:{Port}/hook/{Token}/app || exit 0", ["timeout"] = 10 } } });
            if (s.ToString() == before) return;
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsLocal));
            System.IO.File.WriteAllText(SettingsLocal, s.ToString());
            ExcludeFromGit(".claude/settings.local.json");
        }
        static void RemoveAppGuard()
        {
            if (!System.IO.File.Exists(SettingsLocal)) return;
            var s = JObject.Parse(System.IO.File.ReadAllText(SettingsLocal));
            if (!DropAppGuard(s)) return;
            if (s.HasValues) System.IO.File.WriteAllText(SettingsLocal, s.ToString());
            else System.IO.File.Delete(SettingsLocal);   // only FlexLab's check was in it
        }

        /// One line in this clone's .git/info/exclude (personal: not in .gitignore, which the team shares).
        static void ExcludeFromGit(string line)
        {
            var exclude = FlexSetup.GitExe != null ? FlexSetup.Exec(FlexSetup.GitExe, new[] { "rev-parse", "--git-path", "info/exclude" }, 10000) : (1, "");
            string path = exclude.Item1 == 0 ? exclude.Item2.Trim().Split('\n').Last().Trim() : (Directory.Exists(".git") ? ".git/info/exclude" : null);
            if (string.IsNullOrEmpty(path)) return;   // not a git project
            if (!Path.IsPathRooted(path)) path = Path.Combine(Path.GetFullPath("."), path);
            var lines = System.IO.File.Exists(path) ? System.IO.File.ReadAllLines(path) : new string[0];
            if (lines.Any(l => l.Trim() == line || l.Trim() == "/" + line)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            System.IO.File.AppendAllText(path, (lines.Length > 0 && !System.IO.File.ReadAllText(path).EndsWith("\n") ? "\n" : "") + line + "\n");
        }

        static string Last(string s) => (s ?? "").Trim().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
    }
}
