using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace FlexLab.Live
{
    /// The task list of the person's own agent (Claude Code in the Claude app, VS Code or a terminal) working in this project, as its
    /// UI shows it: read from Claude Code's conversation files for this folder (<config>/projects/<project>/<session>.jsonl) —
    /// TodoWrite's list, or TaskCreate / TaskUpdate. All file work is off the main thread: the first look scans a file once, then only
    /// what was added. FlexLab AI's own chats are left out (their list is in FlexLab AI's window).
    public static class OutsideTasks
    {
        public sealed class Session
        {
            public string id, title, where, head;   // head: "where · title", made once
            public DateTime at;                 // the file's last change
            public bool asks;                   // it ended on a question to the person: what isn't done needs their input
            public bool ended;                  // the agent's turn is over (idle, or no process): what isn't done was left open
            public List<TaskChecklist.Item> items;
        }

        /// The sessions with a list, most recently active first (replaced as a whole; read on the main thread).
        public static IReadOnlyList<Session> Active { get; private set; } = Array.Empty<Session>();
        /// Bumped when Active changed (the window repaints).
        public static int Version { get; private set; }

        const double Every = 1.0;               // seconds between looks
        static readonly TimeSpan Recent = TimeSpan.FromMinutes(30);   // a session quiet longer than this isn't shown
        static double next; static volatile bool reading;
        static string dir; static string configDir;

        /// Call from the window's update: a look every second, off the main thread; `changed` on the main thread when the list changed.
        public static void Poll(Action changed)
        {
            var now = EditorApplication.timeSinceStartup;
            if (reading || now < next) return;
            next = now + Every; reading = true;
            if (dir == null)
            {
                var d = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
                configDir = !string.IsNullOrEmpty(d) ? d : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
                dir = Path.Combine(configDir, "projects", Regex.Replace(Path.GetFullPath("."), "[^a-zA-Z0-9]", "-"));
            }
            var own = Own();
            Task.Run(() => Look(own)).ContinueWith(t =>
            {
                reading = false;
                if (t.IsFaulted || t.Result == null) return;
                var list = t.Result;
                FlexSetup.OnMain(() => { if (Same(Active, list)) return; Active = list; Version++; changed?.Invoke(); });
            });
        }

        static int ownAt = -1; static HashSet<string> ownIds = new();
        /// FlexLab AI's own conversations (asked again when its chats change).
        static HashSet<string> Own()
        {
            int n = LiveAgent.Chats.Count;   // cheap enough once a second
            if (n != ownAt)
            {
                ownAt = n;
                ownIds = new HashSet<string>(LiveAgent.Chats.Concat(LiveAgent.Archived).Concat(LiveAgent.OtherBranches).Select(c => c.session).Where(s => s != null));
            }
            return ownIds;
        }

        // ── off the main thread ──

        sealed class File_
        {
            public long offset, length; public DateTime at;
            public string custom, ai, first, entry;
            public List<(string content, string status, string active)> todos;   // TodoWrite's last list
            public readonly List<(string id, string subject, string status, string active)> tasks = new();   // TaskCreate/TaskUpdate
            public readonly Dictionary<string, string> activeOf = new();   // TaskCreate's tool_use id → its activeForm
            public bool tasksLast;                                         // which of the two changed last
            public string stop;                                            // the last assistant message's stop_reason
            public bool asks;                                              // its turn ended on a question to the person
        }
        static readonly Dictionary<string, File_> files = new();

        static List<Session> Look(HashSet<string> own)
        {
            if (!Directory.Exists(dir)) return new List<Session>();
            var cut = DateTime.UtcNow - Recent;
            var recent = new DirectoryInfo(dir).GetFiles("*.jsonl").Where(f => f.LastWriteTimeUtc > cut && !own.Contains(Path.GetFileNameWithoutExtension(f.Name)))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(6).ToList();
            var holders = Holders();
            var list = new List<Session>();
            foreach (var fi in recent)
            {
                var id = Path.GetFileNameWithoutExtension(fi.Name);
                if (!files.TryGetValue(fi.FullName, out var st)) files[fi.FullName] = st = new File_();
                if (fi.Length < st.offset) { files[fi.FullName] = st = new File_(); }   // rewritten: from the start
                if (fi.Length != st.length) Read(fi.FullName, st, fi.Length);
                st.at = fi.LastWriteTime;
                var items = Items(st);
                if (items.Count == 0) continue;
                holders.TryGetValue(id, out var h);
                // ended: Claude Code says it's idle, or no process has it and its last answer ended the turn (or it went quiet a while)
                bool ended = h.status != null ? h.status == "idle" : st.stop == "end_turn" || DateTime.UtcNow - fi.LastWriteTimeUtc > TimeSpan.FromMinutes(2);
                if (ended) foreach (var it in items) if (it.st == "in_progress") it.st = "pending";
                list.Add(new Session
                {
                    id = id, at = fi.LastWriteTime, ended = ended, asks = ended && st.asks, items = items,
                    title = Clip(st.custom ?? h.name ?? st.ai ?? st.first ?? "Claude Code", 80),   // a name the person gave first; never the automatic one
                    where = Where(h.entry ?? st.entry),
                });
            }
            foreach (var s in list) s.head = s.where + "  \u00b7  " + s.title;   // where first: a long title is cut at its end
            // forget files no longer looked at
            foreach (var k in files.Keys.Where(k => !recent.Any(f => f.FullName == k)).ToList()) files.Remove(k);
            return list;
        }

        static List<TaskChecklist.Item> Items(File_ st)
        {
            var items = new List<TaskChecklist.Item>();
            if (st.tasksLast || st.todos == null)
                foreach (var t in st.tasks) items.Add(new TaskChecklist.Item { st = t.status, tx = t.status == "in_progress" && !string.IsNullOrEmpty(t.active) ? t.active : t.subject });
            else
                foreach (var t in st.todos) items.Add(new TaskChecklist.Item { st = t.status, tx = t.status == "in_progress" && !string.IsNullOrEmpty(t.active) ? t.active : t.content });
            return items;
        }

        const int Chunk = 4 << 20;
        static void Read(string path, File_ st, long len)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buf = new byte[(int)Math.Min(Chunk, Math.Max(1, len - st.offset))];
                while (st.offset < len)
                {
                    fs.Seek(st.offset, SeekOrigin.Begin);
                    int n = 0, r; int want = (int)Math.Min(buf.Length, len - st.offset);
                    while (n < want && (r = fs.Read(buf, n, want - n)) > 0) n += r;
                    int end = Array.LastIndexOf(buf, (byte)'\n', Math.Max(0, n - 1));
                    if (end < 0)
                    {   // no whole line yet (one still being written, or a line longer than a chunk: skip it)
                        if (n < buf.Length) break;
                        st.offset += n; continue;
                    }
                    int s = 0;
                    for (int i = 0; i <= end; i++)
                    {
                        if (buf[i] != '\n') continue;
                        if (i - s > 2) Line(buf, s, i - s, st);
                        s = i + 1;
                    }
                    st.offset += end + 1;
                }
                st.length = len;
            }
            catch { }
        }

        static readonly byte[] mTodo = Encoding.ASCII.GetBytes("\"name\":\"TodoWrite\""), mCreate = Encoding.ASCII.GetBytes("\"name\":\"TaskCreate\""),
            mUpdate = Encoding.ASCII.GetBytes("\"name\":\"TaskUpdate\""), mTask = Encoding.ASCII.GetBytes("\"toolUseResult\":{\"task\":{"),
            mTitle = Encoding.ASCII.GetBytes("Title\":"), mUser = Encoding.ASCII.GetBytes("\"type\":\"user\""), mAsst = Encoding.ASCII.GetBytes("\"type\":\"assistant\""),
            mEnd = Encoding.ASCII.GetBytes("\"stop_reason\":\"end_turn\""), mAsk = Encoding.ASCII.GetBytes("\"name\":\"AskUserQuestion\"");

        static void Line(byte[] b, int at, int len, File_ st)
        {
            bool todo = Has(b, at, len, mTodo), create = Has(b, at, len, mCreate), update = Has(b, at, len, mUpdate), task = Has(b, at, len, mTask);
            bool title = !todo && !create && !update && !task && len < 4096 && Has(b, at, len, mTitle);
            bool first = st.first == null && Has(b, at, len, mUser);
            if (!(todo || create || update || task || title || first))
            {   // most lines: only whether the agent's answer ended its turn
                if (Has(b, at, len, mAsst))
                {
                    bool end = Has(b, at, len, mEnd); st.stop = end ? "end_turn" : "tool_use";
                    st.asks = Has(b, at, len, mAsk);   // a question card waits for the answer
                    if (end && !st.asks)
                        try
                        {   // the answer ends on a question to the person
                            var tx = (JObject.Parse(Encoding.UTF8.GetString(b, at, len))["message"]?["content"] as JArray)?.LastOrDefault(x => (string)x["type"] == "text")?["text"]?.ToString();
                            st.asks = tx != null && tx.TrimEnd().TrimEnd('*', '`', ')', '"').EndsWith("?");
                        }
                        catch { }
                }
                return;
            }
            JObject j; try { j = JObject.Parse(Encoding.UTF8.GetString(b, at, len)); } catch { return; }
            if ((bool?)j["isSidechain"] == true) return;
            var type = (string)j["type"];
            if (type == "custom-title") { st.custom = (string)j["customTitle"]; return; }
            if (type == "ai-title") { st.ai = (string)j["aiTitle"]; return; }
            if (type == "user")
            {
                st.entry ??= (string)j["entrypoint"];
                if (task && j["toolUseResult"]?["task"] is JObject t && (string)t["id"] is string tid)
                {   // TaskCreate's result: the new task's id and subject
                    var useId = (j["message"]?["content"] as JArray)?.FirstOrDefault(c => (string)c["type"] == "tool_result")?["tool_use_id"]?.ToString();
                    st.activeOf.TryGetValue(useId ?? "", out var act);
                    st.tasks.RemoveAll(x => x.id == tid);
                    st.tasks.Add((tid, (string)t["subject"] ?? "", "pending", act));
                    st.tasksLast = true;
                }
                if (st.first == null && (bool?)j["isMeta"] != true)
                {
                    var c = j["message"]?["content"];
                    var tx = c?.Type == JTokenType.String ? (string)c : (c as JArray)?.FirstOrDefault(x => (string)x["type"] == "text")?["text"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(tx) && !tx.TrimStart().StartsWith("<")) st.first = tx.Trim().Split('\n')[0];
                }
                return;
            }
            if (type != "assistant") return;
            st.stop = (string)j["message"]?["stop_reason"] ?? st.stop;
            if (j["message"]?["content"] is not JArray parts) return;
            foreach (var c in parts)
            {
                if ((string)c["type"] != "tool_use") continue;
                var name = (string)c["name"]; var input = c["input"] as JObject;
                if (input == null) continue;
                if (name == "TodoWrite" && input["todos"] is JArray todos)
                {
                    st.todos = todos.OfType<JObject>().Select(x => ((string)x["content"] ?? "", (string)x["status"] ?? "pending", (string)x["activeForm"])).ToList();
                    st.tasksLast = false;
                }
                else if (name == "TaskCreate") st.activeOf[(string)c["id"] ?? ""] = (string)input["activeForm"];
                else if (name == "TaskUpdate" && (string)input["taskId"] is string tid)
                {
                    int i = st.tasks.FindIndex(x => x.id == tid);
                    if (i < 0) continue;
                    var t = st.tasks[i];
                    var status = (string)input["status"] ?? t.status;
                    if (status == "deleted") { st.tasks.RemoveAt(i); st.tasksLast = true; continue; }
                    st.tasks[i] = (tid, (string)input["subject"] ?? t.subject, status, (string)input["activeForm"] ?? t.active);
                    st.tasksLast = true;
                }
            }
        }

        static bool Has(byte[] b, int at, int len, byte[] m)
        {
            byte m0 = m[0];
            for (int i = at, last = at + len - m.Length; i <= last; i++)
            {
                if (b[i] != m0) continue;
                int k = 1; while (k < m.Length && b[i + k] == m[k]) k++;
                if (k == m.Length) return true;
            }
            return false;
        }

        /// Claude Code's running processes (<config>/sessions/<pid>.json): each session's status, name and where it runs.
        static Dictionary<string, (string status, string name, string entry)> Holders()
        {
            var map = new Dictionary<string, (string, string, string)>();
            var d = Path.Combine(configDir, "sessions");
            if (!Directory.Exists(d)) return map;
            foreach (var f in Directory.GetFiles(d, "*.json"))
            {
                try
                {
                    var j = JObject.Parse(File.ReadAllText(f));
                    if ((string)j["sessionId"] is not string sid || (int?)j["pid"] is not int pid || !Alive(pid)) continue;
                    map[sid] = ((string)j["status"] ?? "busy", (string)j["nameSource"] == "user" ? (string)j["name"] : null, (string)j["entrypoint"]);
                }
                catch { }
            }
            return map;
        }
        static bool Alive(int pid) { try { return !Process.GetProcessById(pid).HasExited; } catch { return false; } }

        static string Where(string entry) => entry switch
        {
            "claude-desktop" => "Claude app", "cli" or "sdk-cli" => "terminal", "claude-vscode" => "VS Code", null => "Claude Code", _ => entry,   // sdk-cli: `claude -p` (FlexLab AI's own runs are left out above)
        };
        static string Clip(string s, int n) { s = Regex.Replace(s ?? "", @"\s+", " ").Trim(); return s.Length > n ? s.Substring(0, n - 1) + "…" : s; }

        static bool Same(IReadOnlyList<Session> a, List<Session> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                var x = a[i]; var y = b[i];
                if (x.id != y.id || x.title != y.title || x.ended != y.ended || x.asks != y.asks || x.where != y.where || x.items.Count != y.items.Count) return false;
                for (int k = 0; k < x.items.Count; k++) if (x.items[k].st != y.items[k].st || x.items[k].tx != y.items[k].tx) return false;
            }
            return true;
        }
    }
}
