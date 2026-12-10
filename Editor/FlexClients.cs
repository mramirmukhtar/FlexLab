using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace FlexLab.Live
{
    /// FlexLab's tools in the person's other agents besides Claude Code: Claude Desktop's chat, Cursor and Codex — each only when it is
    /// installed. Their configs are the person's own files in their home folder (never in git; the address carries the secret token):
    /// only FlexLab's own entry, named after the project (two Unity projects keep two entries), is added or removed — everything else
    /// in the file stays as it was. Each file is copied once beside itself (<file>.before-flexlab) before FlexLab first writes it.
    /// All three start the reload relay (McpRelay) over stdio: Claude Desktop has no HTTP servers in its config, and through the relay
    /// a tool call made while Unity reloads scripts waits instead of failing.
    public static class FlexClients
    {
        public sealed class Client
        {
            public string id, title, file;
            public bool Installed, Has;   // installed; FlexLab's entry is in its config
            public string restart;   // what the person does so it sees the tools
        }

        static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        static bool Windows => Application.platform == RuntimePlatform.WindowsEditor;

        /// The entry's name: "flexlab-<project folder>-<n>" (n from the project's path, as its port: the same project keeps its name).
        public static string Name
        {
            get
            {
                var folder = Path.GetFileName(Path.GetFullPath(".").TrimEnd('/', '\\')).ToLowerInvariant();
                var slug = new string(folder.Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray()).Trim('-');
                while (slug.Contains("--")) slug = slug.Replace("--", "-");
                if (slug.Length > 20) slug = slug.Substring(0, 20).Trim('-');
                return $"flexlab-{(slug.Length > 0 ? slug + "-" : "")}{FlexConnect.OwnPort() - 47000}";
            }
        }

        /// The clients and their state, read again at most every 2 s (the setup panel asks every frame).
        public static List<Client> All()
        {
            if (cache != null && Environment.TickCount - cachedAt < 2000) return cache;
            var list = new List<Client>();
            var desktopDir = Windows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude")
                : Application.platform == RuntimePlatform.OSXEditor ? Path.Combine(Home, "Library", "Application Support", "Claude") : null;
            if (desktopDir != null)
                list.Add(new Client { id = "desktop", title = "Claude Desktop", file = Path.Combine(desktopDir, "claude_desktop_config.json"),
                    Installed = Directory.Exists(desktopDir), restart = "quit Claude Desktop (Cmd/Ctrl+Q) and open it again" });
            var cursorDir = Path.Combine(Home, ".cursor");
            list.Add(new Client { id = "cursor", title = "Cursor", file = Path.Combine(cursorDir, "mcp.json"),
                Installed = Directory.Exists(cursorDir) || Directory.Exists("/Applications/Cursor.app"), restart = "Cursor picks it up in Settings → MCP" });
            var codexDir = Environment.GetEnvironmentVariable("CODEX_HOME") is string ch && ch.Length > 0 ? ch : Path.Combine(Home, ".codex");
            list.Add(new Client { id = "codex", title = "Codex", file = Path.Combine(codexDir, "config.toml"),
                Installed = Directory.Exists(codexDir), restart = "start a new Codex session" });
            foreach (var c in list) c.Has = File.Exists(c.file) && Has(c);
            cachedAt = Environment.TickCount;
            return cache = list;
        }
        static List<Client> cache; static int cachedAt;

        /// Write FlexLab's entry into every installed client's config. One line per client: what happened.
        public static List<string> Connect(string url)
        {
            var said = new List<string>(); cache = null;
            var relay = McpRelay.Stdio(url);
            foreach (var c in All().Where(c => c.Installed))
            {
                try
                {
                    if (relay == null) { said.Add(c.title + ": not connected (FlexLab's relay doesn't start here)"); continue; }
                    Backup(c);
                    var (cmd, args, monoPath) = relay.Value;
                    if (IsCompact(c.id)) args = args.Select(x => x == url ? url + "?compact=1" : x).ToArray();
                    if (c.id == "codex") WriteToml(c.file, Toml(cmd, args, monoPath));
                    else EditJson(c.file, servers => servers[Name] = new JObject { ["command"] = cmd, ["args"] = new JArray(args), ["env"] = new JObject { ["MONO_PATH"] = monoPath } });
                    said.Add($"{c.title}: connected as \"{Name}\" — {c.restart}");
                }
                catch (Exception e) { said.Add($"{c.title}: not connected ({e.Message})"); }
            }
            cache = null;
            return said;
        }

        /// Take FlexLab's entry out of every client's config (installed or not); the rest of each file stays.
        public static void Disconnect()
        {
            cache = null;
            foreach (var c in All().Where(c => File.Exists(c.file)))
                try
                {
                    if (!Has(c)) continue;
                    if (c.id == "codex") WriteToml(c.file, null);
                    else EditJson(c.file, servers => servers.Remove(Name));
                }
                catch (Exception e) { FlexLog.LogWarning($"[flexlab] {c.title}: FlexLab's entry not removed: {e.Message}"); }
            cache = null;
        }

        /// A short tool list for this client: two tools (`tools`, `call`) instead of every tool's description in its context on each turn.
        /// For agents with a small context (Cursor, Codex); off by default. Kept in Library/FlexLabLive/mcp.json ("compact").
        public static bool IsCompact(string id) => (FlexConnect.Read()["compact"] as JArray)?.Any(x => (string)x == id) == true;

        public static void SetCompact(string id, bool on)
        {
            var j = FlexConnect.Read();
            var list = (j["compact"] as JArray)?.Select(x => (string)x).Where(x => x != id).ToList() ?? new List<string>();
            if (on) list.Add(id);
            j["compact"] = new JArray(list);
            FlexConnect.Write(j);
            if (FlexConnect.Url is string u && All().Any(c => c.id == id && c.Has)) Connect(u);   // its entry written again with the new address
        }

        /// "Claude Desktop ✓ · Cursor — · Codex off": ✓ has FlexLab's entry, off installed without it, — not installed.
        public static string Summary() => string.Join(" · ", All().Select(c => c.title + " " + (c.Has ? "✓" + (IsCompact(c.id) ? " (short list)" : "") : c.Installed ? "off" : "—")));

        static bool Has(Client c)
        {
            try
            {
                var text = File.ReadAllText(c.file);
                return c.id == "codex" ? Without(text).Length != text.Replace("\r\n", "\n").TrimEnd().Length
                    : (JObject.Parse(text)["mcpServers"] as JObject)?[Name] != null;
            }
            catch { return false; }
        }

        static void Backup(Client c)
        {
            if (!File.Exists(c.file)) return;
            // beside the file, in the person's own config folder: it may hold other servers' keys, so it never goes into a project
            var to = c.file + ".before-flexlab";
            if (File.Exists(to)) return;   // the first one: the file as it was before FlexLab ever wrote it
            File.Copy(c.file, to);
        }

        // ── JSON (Claude Desktop, Cursor): {"mcpServers": {...}} — only FlexLab's key changes ──
        static void EditJson(string file, Action<JObject> change)
        {
            JObject root; bool newline = true;   // the file's last line break kept as it was
            if (File.Exists(file))
            {
                var text = File.ReadAllText(file);
                newline = text.Length == 0 || text.EndsWith("\n");
                root = text.Trim().Length == 0 ? new JObject() : JObject.Parse(text);   // a file it can't read is left alone (throws)
            }
            else root = new JObject();
            if (root["mcpServers"] is not JObject servers) root["mcpServers"] = servers = new JObject();
            change(servers);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var tmp = file + ".flexlab-tmp";
            File.WriteAllText(tmp, root.ToString(Newtonsoft.Json.Formatting.Indented) + (newline ? "\n" : ""));
            File.Copy(tmp, file, true); File.Delete(tmp);
        }

        // ── TOML (Codex): the [mcp_servers.<name>] table and its sub-tables — every other line stays as it is ──
        static string Lit(string s) => s.Contains('\'') ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : "'" + s + "'";
        static string Toml(string cmd, string[] args, string monoPath) => new StringBuilder()
            .Append($"[mcp_servers.{Name}]\n")
            .Append($"command = {Lit(cmd)}\n")
            .Append($"args = [{string.Join(", ", args.Select(Lit))}]\n")
            .Append("tool_timeout_sec = 900\n\n")
            .Append($"[mcp_servers.{Name}.env]\n")
            .Append($"MONO_PATH = {Lit(monoPath)}\n").ToString();

        /// The file's text without FlexLab's tables (trailing blank lines trimmed).
        static string Without(string text)
        {
            var heads = new[] { $"[mcp_servers.{Name}]", $"[mcp_servers.\"{Name}\"]" };
            var subs = new[] { $"[mcp_servers.{Name}.", $"[mcp_servers.\"{Name}\"." };
            var keep = new List<string>(); bool skip = false;
            foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("[")) skip = heads.Contains(t) || subs.Any(t.StartsWith);
                if (!skip) keep.Add(line);
            }
            return string.Join("\n", keep).TrimEnd();
        }

        static void WriteToml(string file, string block)
        {
            var old = File.Exists(file) ? File.ReadAllText(file) : "";
            var rest = Without(old);
            var now = (rest.Length > 0 ? rest + "\n" : "") + (block != null ? (rest.Length > 0 ? "\n" : "") + block : "");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var tmp = file + ".flexlab-tmp";
            File.WriteAllText(tmp, now);
            File.Copy(tmp, file, true); File.Delete(tmp);
        }
    }
}
