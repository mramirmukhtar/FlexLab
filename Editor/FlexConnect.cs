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

        static JObject Read() { try { return System.IO.File.Exists(File) ? JObject.Parse(System.IO.File.ReadAllText(File)) : new JObject(); } catch { return new JObject(); } }
        static void Write(JObject j) { try { Directory.CreateDirectory(Path.GetDirectoryName(File)); System.IO.File.WriteAllText(File, j.ToString()); } catch (Exception e) { Debug.LogWarning("[flexlab] " + e.Message); } }
        public static bool Connected => (bool?)Read()["connected"] == true;

        /// This project's token (made once and kept) and the ports to try in order: the saved one, the project's own (from a
        /// hash of its path, inside 47000–48999), then the ones after it — another program on that port is passed over.
        public static (string token, IEnumerable<int> ports) Address()
        {
            var j = Read();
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
        public static int OwnPort()
        {
            var path = Path.GetFullPath(".").Replace('\\', '/').TrimEnd('/');
            if (Application.platform == RuntimePlatform.WindowsEditor) path = path.ToLowerInvariant();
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
                if ((int?)j["registeredPort"] != port || (string)j["registeredToken"] != token) { Debug.Log("[flexlab] FlexLab tools moved to port " + port + ": registering them again"); Connect(); }
                else EditorApplication.delayCall += () => { try { WriteRules(); } catch { } };   // keeps the rules the same as this FlexLab version's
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
            Debug.Log("[flexlab] " + why + ": giving your Claude Code FlexLab's tools in this project");
            Connect();
        }

        /// Register FlexLab's tools with the person's Claude Code for this project, and the rules into CLAUDE.local.md.
        public static void Connect()
        {
            if (Busy) return;
            var claude = LiveAgent.ClaudePath;
            if (claude.Length == 0) { Note = "Claude Code isn't installed yet"; Changed?.Invoke(); return; }
            if (Url == null) { Note = "FlexLab's tools aren't running (restart Unity)"; Changed?.Invoke(); return; }
            var url = Url; int port = Port; var token = Token;
            Note = "connecting…"; Changed?.Invoke();
            working = Task.Run(() =>
            {
                FlexSetup.Exec(claude, new[] { "mcp", "remove", Name, "--scope", "local" }, 20000);   // an older address, if any
                var (code, output) = FlexSetup.Exec(claude, AddArgs(url), 30000);
                return (code, output);
            }).ContinueWith(t =>
            {
                var (code, output) = t.IsFaulted ? (-1, t.Exception?.InnerException?.Message ?? "") : t.Result;
                FlexSetup.OnMain(() =>
                {
                    if (code != 0) { Note = "couldn't connect: " + Last(output); Debug.LogWarning("[flexlab] claude mcp add failed: " + output); }
                    else
                    {
                        var j = Read(); j["connected"] = true; j["registeredPort"] = port; j["registeredToken"] = token; Write(j);
                        try { WriteRules(); Note = "connected — start Claude Code in this project's folder"; }
                        catch (Exception e) { Note = "connected, but CLAUDE.local.md couldn't be written: " + e.Message; }
                        Debug.Log("[flexlab] FlexLab tools registered for Claude Code in this project (" + Name + " → port " + port + ")");
                    }
                    Changed?.Invoke(); FlexSetup.Refresh();
                });
            });
        }

        /// The exact `claude mcp add` arguments (local scope; the working directory is the project root).
        public static string[] AddArgs(string url) => new[] { "mcp", "add", "--transport", "http", "--scope", "local", Name, url };

        /// Remove the registration and the rules block.
        public static void Disconnect()
        {
            if (Busy) return;
            var claude = LiveAgent.ClaudePath;
            Note = "disconnecting…"; Changed?.Invoke();
            working = Task.Run(() => claude.Length > 0 ? FlexSetup.Exec(claude, new[] { "mcp", "remove", Name, "--scope", "local" }, 20000) : (0, "")).ContinueWith(t =>
            {
                FlexSetup.OnMain(() =>
                {
                    var j = Read(); j["connected"] = false; j.Remove("registeredPort"); j.Remove("registeredToken"); Write(j);
                    try { RemoveRules(); } catch (Exception e) { Debug.LogWarning("[flexlab] CLAUDE.local.md: " + e.Message); }
                    Note = "disconnected"; Debug.Log("[flexlab] FlexLab tools removed from Claude Code in this project");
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
