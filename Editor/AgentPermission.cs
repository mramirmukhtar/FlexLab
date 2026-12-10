using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Permission cards: with full access off, a tool call that isn't pre-allowed comes here (Claude Code's --permission-prompt-tool
    /// is FlexLab's MCP tool `permission`) and waits for the person's answer on a card in that chat: Allow, Allow for this chat
    /// (the tool plus a pattern, remembered for the chat), Deny. Stopping the chat or 10 minutes without an answer deny it.
    /// A waiting card survives switching chats and a script reload (its request's socket is carried over, like `play`).
    [InitializeOnLoad]
    public static class AgentPermission
    {
        public const string Tool = "permission";
        public const string ToolName = "mcp__flexlab__" + Tool;
        public const double TimeoutSeconds = 600;
        const string PendingKey = "FlexLab.AgentPermission.Pending";
        static string RulesFile => Path.Combine("Library", "FlexLabLive", "agent", "permissions.json");

        [Serializable] public class Ask
        {
            public string id, chat, tool, title, summary, pattern, patternText, input, rpcId;
            public double created;   // unix seconds
            public long fd = -1;     // a socket carried over a script reload (-1: the live request answers)
        }

        static readonly List<Ask> pending = new();
        static readonly Dictionary<string, (HttpListenerContext ctx, TaskCompletionSource<JObject> done)> live = new();
        static double Now => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

        static AgentPermission()
        {
            var saved = SessionState.GetString(PendingKey, "");
            if (saved.Length > 0)
            {
                try { pending.AddRange(JsonConvert.DeserializeObject<List<Ask>>(saved) ?? new List<Ask>()); } catch { }
                SessionState.EraseString(PendingKey);
                pending.RemoveAll(a => a.fd < 0);   // a request that couldn't be carried was answered by the closing server
            }
            EditorApplication.update += Tick;
        }

        /// The --mcp-config entry of FlexLab's server for one chat: the chat goes in the address (cards land in the right chat), and
        /// a long tool timeout (Claude Code's idle limit for HTTP servers is 5 min; a card waits up to 10, a test run can take a while).
        public static string Entry(string entry, string chat)
        {
            if (string.IsNullOrEmpty(entry)) return entry;
            entry = Regex.Replace(entry, "(\"url\":\"[^\"?]+)\"", "$1?chat=" + Uri.EscapeDataString(chat ?? "") + "\"");
            return entry.TrimEnd('}') + ",\"timeout\":900000}";
        }

        /// The waiting cards of a chat, oldest first.
        public static List<Ask> For(string chat) { lock (pending) return pending.Where(a => a.chat == chat).ToList(); }
        public static bool Waiting(string chat) { lock (pending) return pending.Any(a => a.chat == chat); }

        // ── the MCP tool: {tool_name, input, tool_use_id} → one text block with {"behavior":"allow"|"deny", …} ──
        public static Task<JObject> Request(JObject a, HttpListenerContext ctx, JToken rpcId)
        {
            var tool = (string)a["tool_name"] ?? "?";
            var input = a["input"] as JObject ?? new JObject();
            var chat = ctx?.Request.QueryString["chat"] ?? "";
            var (pattern, patternText) = Pattern(tool, input);
            if (Allowed(chat, tool, input)) return Task.FromResult(Allow(input));
            var ask = new Ask
            {
                id = Guid.NewGuid().ToString("N").Substring(0, 10), chat = chat, tool = tool, title = Title(tool), summary = Summary(tool, input),
                pattern = pattern, patternText = patternText, input = input.ToString(Formatting.None), rpcId = rpcId?.ToString(Formatting.None), created = Now,
            };
            var done = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pending) { pending.Add(ask); live[ask.id] = (ctx, done); }
            _ = AgentMcp.OnMain(() =>
            {
                FlexLog.Log($"[live] FlexLab AI asks to use {tool}: {ask.summary}");
                UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                return true;
            });
            return done.Task;
        }

        public enum Choice { Allow, AllowChat, Deny }

        /// The person's answer on a card (main thread).
        public static void Answer(string id, Choice choice)
        {
            Ask ask; lock (pending) ask = pending.FirstOrDefault(a => a.id == id);
            if (ask == null) return;
            if (choice == Choice.AllowChat) Remember(ask.chat, ask.tool, ask.pattern);
            // a rule just added may let other waiting cards of this chat through too
            var also = choice == Choice.AllowChat ? For(ask.chat).Where(o => o.id != id && Allowed(o.chat, o.tool, JObject.Parse(o.input))).ToList() : new List<Ask>();
            Finish(ask, choice == Choice.Deny ? Deny(ask.tool == "ExitPlanMode" ? "The person wants to change the plan. Ask in one line what to change and wait for their answer; don't start the work."
                : "The person denied this. Don't try another way around it; ask them or go on without it.") : Allow(JObject.Parse(ask.input)));
            foreach (var o in also) Finish(o, Allow(JObject.Parse(o.input)));
            FlexLog.Log($"[live] FlexLab AI permission {ask.tool}: {choice}");
        }

        /// Deny every card of a chat (the person stopped it).
        public static void DenyAll(string chat, string why)
        {
            foreach (var a in For(chat)) Finish(a, Deny(why));
        }

        static void Tick()
        {
            List<Ask> old; lock (pending) old = pending.Where(a => Now - a.created > TimeoutSeconds).ToList();
            foreach (var a in old) Finish(a, Deny($"Nobody answered this permission request in {TimeoutSeconds / 60:0} minutes, so it was denied. Go on without it or ask the person."));
        }

        static void Finish(Ask ask, JObject reply)
        {
            (HttpListenerContext ctx, TaskCompletionSource<JObject> done) l = default;
            lock (pending) { if (!pending.Remove(ask)) return; live.Remove(ask.id, out l); }
            var result = new JObject { ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = reply.ToString(Formatting.None) } } };
            if (l.done != null) l.done.TrySetResult(result);
            else if (ask.fd >= 0)
            {
                var json = new JObject { ["jsonrpc"] = "2.0", ["id"] = ask.rpcId != null ? JToken.Parse(ask.rpcId) : null, ["result"] = result }.ToString(Formatting.None);
                var body = Encoding.UTF8.GetBytes(json);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                try { AgentPlay.Carried.Write(ask.fd, head.Concat(body).ToArray()); }
                catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI permission: could not answer after the script reload: " + e.Message); }
            }
            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
        }

        /// Right before scripts reload (AgentMcp calls it before closing its server): the waiting cards keep their requests.
        public static void BeforeReload()
        {
            lock (pending)
            {
                foreach (var a in pending)
                {
                    if (!live.TryGetValue(a.id, out var l) || l.ctx == null) continue;
                    try { a.fd = AgentPlay.Carried.Take(l.ctx); }
                    catch (Exception e) { FlexLog.LogWarning("[live] FlexLab AI permission: the card can't wait over the script reload: " + e.Message); }
                }
                live.Clear();
                SessionState.SetString(PendingKey, JsonConvert.SerializeObject(pending.Where(a => a.fd >= 0).ToList()));
            }
        }

        // ── answers in Claude Code's format ──
        static JObject Allow(JObject input) => input.ToString(Formatting.None).Length < 30000
            ? new JObject { ["behavior"] = "allow", ["updatedInput"] = input }
            : new JObject { ["behavior"] = "allow" };
        static JObject Deny(string message) => new JObject { ["behavior"] = "deny", ["message"] = message };

        // ── what the card says ──
        static string Title(string tool) => tool switch
        {
            "Bash" => "Run a command",
            "Edit" or "MultiEdit" or "Write" or "NotebookEdit" => "Change a file",
            "Read" => "Read a file",
            "WebFetch" => "Open a web page",
            "WebSearch" => "Search the web",
            "ExitPlanMode" => "Start working on this plan?",
            _ when tool.StartsWith("mcp__") => "Use " + string.Join(" › ", tool.Substring(5).Split(new[] { "__" }, StringSplitOptions.None)),
            _ => "Use " + tool,
        };

        static string Summary(string tool, JObject input)
        {
            string s = tool switch
            {
                "Bash" => (string)input["command"],
                "Edit" or "MultiEdit" or "Write" or "Read" => (string)input["file_path"],
                "NotebookEdit" => (string)input["notebook_path"],
                "WebFetch" => (string)input["url"],
                "WebSearch" => (string)input["query"],
                "ExitPlanMode" => (string)input["plan"],
                _ => null,
            } ?? input.ToString(Formatting.None);
            s = s.Trim();
            int max = tool == "ExitPlanMode" ? 4000 : 400;   // the plan is what the person decides on: shown whole
            return s.Length > max ? s.Substring(0, max) + "…" : s;
        }

        // ── "Allow for this chat": the tool plus a pattern ──
        // Bash: the program each part of the command starts with ("git", "npm"); file tools: the file's folder; others: the tool.
        static (string pattern, string text) Pattern(string tool, JObject input)
        {
            if (tool == "Bash")
            {
                var progs = Programs((string)input["command"]);
                return progs.Count == 0 ? ("", "any command") : (string.Join(" ", progs), "commands with " + string.Join(", ", progs));
            }
            var file = (string)input["file_path"] ?? (string)input["notebook_path"];
            if (file != null)
            {
                string dir; try { dir = Path.GetDirectoryName(Path.GetFullPath(file)); } catch { dir = null; }
                if (!string.IsNullOrEmpty(dir)) return (dir, $"{Title(tool).ToLowerInvariant()} in {dir}");
            }
            if (tool == "WebFetch" && Uri.TryCreate((string)input["url"], UriKind.Absolute, out var u)) return (u.Host, "pages on " + u.Host);
            return ("", "any " + tool + " call");
        }

        static List<string> Programs(string cmd) => Regex.Split(cmd ?? "", @"&&|\|\||;|\||\n|\$\(|`")
            .Select(part => Regex.Replace(part.Trim(), @"^(\w+=\S*\s+)*", ""))
            .Select(part => part.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .Where(p => !string.IsNullOrEmpty(p) && !p.StartsWith("(") && !p.StartsWith(")")).Distinct().ToList();

        class Rule { public string tool, pattern; }
        static Dictionary<string, List<Rule>> rules;
        static Dictionary<string, List<Rule>> Rules
        {
            get
            {
                if (rules != null) return rules;
                try { rules = File.Exists(RulesFile) ? JsonConvert.DeserializeObject<Dictionary<string, List<Rule>>>(File.ReadAllText(RulesFile)) : null; } catch { }
                return rules ??= new Dictionary<string, List<Rule>>();
            }
        }

        static void Remember(string chat, string tool, string pattern)
        {
            lock (Rules)
            {
                if (!Rules.TryGetValue(chat ?? "", out var list)) Rules[chat ?? ""] = list = new List<Rule>();
                if (!list.Any(r => r.tool == tool && r.pattern == pattern)) list.Add(new Rule { tool = tool, pattern = pattern });
                try { Directory.CreateDirectory(Path.GetDirectoryName(RulesFile)); File.WriteAllText(RulesFile, JsonConvert.SerializeObject(Rules)); } catch { }
            }
        }

        static bool Allowed(string chat, string tool, JObject input)
        {
            List<Rule> list;
            lock (Rules) { if (!Rules.TryGetValue(chat ?? "", out list)) return false; list = list.Where(r => r.tool == tool).ToList(); }
            if (list.Count == 0) return false;
            if (list.Any(r => r.pattern == "")) return true;
            if (tool == "Bash")
            {   // every program the command runs is one the person allowed
                var ok = list.SelectMany(r => r.pattern.Split(' ')).ToHashSet();
                var progs = Programs((string)input["command"]);
                return progs.Count > 0 && progs.All(ok.Contains);
            }
            var file = (string)input["file_path"] ?? (string)input["notebook_path"];
            if (file != null)
            {
                string full; try { full = Path.GetFullPath(file); } catch { return false; }
                return list.Any(r => full.StartsWith(r.pattern.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            }
            if (tool == "WebFetch" && Uri.TryCreate((string)input["url"], UriKind.Absolute, out var u)) return list.Any(r => r.pattern == u.Host);
            return false;
        }
    }
}
